using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Dbx.Core.UnitTests;
using Xunit;

namespace DbxProvider.ProviderHostTests;

/// <summary>
/// The cmdlets that each call one Dropbox endpoint: what they send, and what they
/// return. Only the HTTP answers are stubbed, so the service client and the Dropbox
/// SDK are covered too.
/// </summary>
public class ApiCmdletTests
{
    private const string Member =
        "{\"access_type\": {\".tag\": \"editor\"}, \"is_inherited\": true, \"user\": " +
        "{\"account_id\": \"dbid:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\", \"email\": \"a@example.com\", \"display_name\": \"Ann\", \"same_team\": false}}";

    private const string Members = "{\"users\": [" + Member + "], \"groups\": [], \"invitees\": []}";

    private const string SharedFolder =
        "{\"access_type\": {\".tag\": \"viewer_no_comment\"}, \"is_inside_team_folder\": true, \"is_team_folder\": false, " +
        "\"name\": \"Plans\", \"policy\": {\"acl_update_policy\": {\".tag\": \"owner\"}, \"shared_link_policy\": {\".tag\": \"anyone\"}}, " +
        "\"preview_url\": \"https://example.com/p\", \"shared_folder_id\": \"84528192421\", \"path_lower\": \"/plans\", " +
        "\"time_invited\": \"2024-01-02T03:04:05Z\"}";

    private static string Link(string name) =>
        "{\".tag\": \"file\", \"url\": \"https://example.com/" + name + "\", \"id\": \"id:a4ayc_80_OEAAAAAAAAAXw\", \"name\": \"" + name + "\", " +
        "\"path_lower\": \"/a/" + name + "\", \"expires\": \"2030-01-02T03:04:05Z\", " +
        "\"link_permissions\": {\"can_revoke\": true, \"resolved_visibility\": {\".tag\": \"team_only\"}}, " +
        "\"client_modified\": \"2024-01-02T03:04:05Z\", \"server_modified\": \"2024-01-02T03:04:05Z\", \"rev\": \"0123456789abc\", \"size\": 1}";

    private const string Account =
        "{\"account_id\": \"dbid:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\", \"email\": \"a@example.com\", \"email_verified\": true, \"disabled\": false, " +
        "\"name\": {\"given_name\": \"Ann\", \"surname\": \"B\", \"familiar_name\": \"Ann\", \"display_name\": \"Ann B\", \"abbreviated_name\": \"AB\"}, " +
        "\"country\": \"US\", \"locale\": \"en\", \"referral_link\": \"https://example.com/r\", \"is_paired\": true, \"is_teammate\": false, " +
        "\"account_type\": {\".tag\": \"business\"}, \"root_info\": {\".tag\": \"user\", \"root_namespace_id\": \"1\", \"home_namespace_id\": \"1\"}}";

    private const string Revisions =
        "{\"is_deleted\": false, \"entries\": [{\"name\": \"b.txt\", \"id\": \"id:a4ayc_80_OEAAAAAAAAAXw\", \"client_modified\": \"2024-01-02T03:04:05Z\", " +
        "\"server_modified\": \"2024-01-03T03:04:05Z\", \"rev\": \"0123456789abc\", \"size\": 7, \"path_display\": \"/A/b.txt\"}]}";

    // ---- What a command returns ----

    [Theory]
    [InlineData("Get-DropboxMember -FilePath /A/b.txt", "list_file_members", Members,
        "Email=a@example.com;DisplayName=Ann;AccessLevel=editor;IsInherited=True")]
    [InlineData("Get-DropboxMember -SharedFolderId 84528192421", "list_folder_members", Members,
        "Email=a@example.com;AccessLevel=editor")]
    [InlineData("Get-DropboxSharedFolder 84528192421", "get_folder_metadata", SharedFolder,
        "SharedFolderId=84528192421;Name=Plans;PathLower=/plans;AccessType=viewer_no_comment;IsInsideTeamFolder=True;IsTeamFolder=False")]
    [InlineData("Get-DropboxAccount", "get_current_account", Account,
        "DisplayName=Ann B;Email=a@example.com;EmailVerified=True;Country=US;Locale=en;AccountType=business;IsPaired=True")]
    [InlineData("Get-DropboxAccount dbid:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "get_account", Account,
        "DisplayName=Ann B;Email=a@example.com;EmailVerified=True")]
    [InlineData("Get-DropboxSpaceUsage", "get_space_usage",
        "{\"used\": 5, \"allocation\": {\".tag\": \"individual\", \"allocated\": 20}}", "Used=5;Allocated=20;AllocationLabel=Individual")]
    [InlineData("Get-DropboxSpaceUsage", "get_space_usage",
        "{\"used\": 5, \"allocation\": {\".tag\": \"team\", \"used\": 9, \"allocated\": 30, \"user_within_team_space_allocated\": 0, " +
        "\"user_within_team_space_limit_type\": {\".tag\": \"off\"}, \"user_within_team_space_used_cached\": 0}}", "Used=5;Allocated=30;AllocationLabel=Team")]
    [InlineData("Get-DropboxTag /A/b.txt", "tags/get",
        "{\"paths_to_tags\": [{\"path\": \"/a/b.txt\", \"tags\": [{\".tag\": \"user_generated_tag\", \"tag_text\": \"urgent\"}]}]}",
        "Path=/a/b.txt;TagText=urgent")]
    [InlineData("Get-DropboxRevision /A/b.txt", "list_revisions", Revisions, "Name=b.txt;Path=/A/b.txt;Rev=0123456789abc;Length=7;IsDeleted=False")]
    public void Command_ReturnsWhatDropboxSaid(string command, string endpoint, string answer, string expected)
    {
        var (stub, result) = Run(command, endpoint, answer);

        Assert.Empty(result.Errors);
        Assert.Single(Sent(stub));
        var item = Assert.Single(result.Output);
        foreach (var pair in expected.Split(';').Select(p => p.Split('=', 2)))
            Assert.Equal(pair[1], item.Properties[pair[0]].Value?.ToString());
    }

    [Theory]
    [InlineData("New-DropboxSharedLink /A/b.txt", "create_shared_link_with_settings")]
    [InlineData("Get-DropboxSharedLink -Url https://example.com/b.txt", "get_shared_link_metadata")]
    public void SharedLink_IsReturned(string command, string endpoint)
    {
        var (_, result) = Run(command, endpoint, Link("b.txt"));

        Assert.Empty(result.Errors);
        var link = Assert.Single(result.Output);
        Assert.Equal("https://example.com/b.txt", link.Properties["Url"].Value);
        Assert.Equal("b.txt", link.Properties["Name"].Value);
        Assert.Equal("/a/b.txt", link.Properties["Path"].Value);
        Assert.Equal("team_only", link.Properties["Visibility"].Value);
        Assert.Equal(new DateTime(2030, 1, 2, 3, 4, 5), link.Properties["Expires"].Value);
    }

    [Theory]
    [InlineData("Get-DropboxTemporaryLink /A/b.txt", "get_temporary_link", "TEMPORARY", "https://example.com/t")]
    [InlineData("Save-DropboxUrl /A/b.txt https://example.com/x", "save_url", "{\".tag\": \"async_job_id\", \"async_job_id\": \"job1\"}", "job1")]
    [InlineData("Add-DropboxSharedFolder /A", "share_folder", "{\".tag\": \"async_job_id\", \"async_job_id\": \"job2\"}", "job2")]
    [InlineData("Add-DropboxSharedFolder /A", "share_folder", "FOLDER", "84528192421")]
    [InlineData("New-DropboxPaper /A/n.paper '# Hi'", "paper/create",
        "{\"url\": \"https://example.com/paper\", \"result_path\": \"/A/n.paper\", \"file_id\": \"id:a4ayc_80_OEAAAAAAAAAXw\", \"paper_revision\": 1}",
        "https://example.com/paper")]
    [InlineData("Set-DropboxPaper /A/n.paper '# Hi'", "paper/update", "{\"paper_revision\": 12}", "revision:12")]
    public void Command_ReturnsText(string command, string endpoint, string answer, string expected)
    {
        answer = answer switch
        {
            "TEMPORARY" => $"{{\"metadata\": {DropboxStub.File("/A/b.txt")}, \"link\": \"https://example.com/t\"}}",
            "FOLDER" => "{\".tag\": \"complete\", " + SharedFolder[1..],
            _ => answer,
        };

        var (_, result) = Run(command, endpoint, answer);

        Assert.Empty(result.Errors);
        Assert.Equal(expected, Assert.Single(result.Output).BaseObject);
    }

    // ---- What a command sends ----

    [Theory]
    [InlineData("Add-DropboxTag Dbx:\\A\\b.txt urgent", "tags/add", "path=/A/b.txt;tag_text=urgent")]
    [InlineData("Remove-DropboxTag /A/b.txt urgent", "tags/remove", "path=/A/b.txt;tag_text=urgent")]
    [InlineData("Remove-DropboxSharedLink https://example.com/l", "revoke_shared_link", "url=https://example.com/l")]
    [InlineData("New-DropboxSharedLink /A/b.txt -Visibility team_only", "create_shared_link_with_settings",
        "path=/A/b.txt;settings.requested_visibility..tag=team_only")]
    [InlineData("New-DropboxSharedLink /A/b.txt -Visibility public -Expires ([datetimeoffset]'2030-01-02T03:04:05Z').LocalDateTime", "create_shared_link_with_settings",
        "settings.requested_visibility..tag=public;settings.expires=2030-01-02T03:04:05Z")]
    [InlineData("Remove-DropboxSharedFolder 84528192421", "unshare_folder", "shared_folder_id=84528192421;leave_a_copy=False")]
    [InlineData("Remove-DropboxSharedFolder 84528192421 -LeaveACopy", "unshare_folder", "leave_a_copy=True")]
    [InlineData("Add-DropboxMember -SharedFolderId 84528192421 -Email a@example.com -AccessLevel editor", "add_folder_member",
        "shared_folder_id=84528192421;members.0.member.email=a@example.com;members.0.access_level..tag=editor")]
    [InlineData("Add-DropboxMember -SharedFolderId 84528192421 -Email a@example.com", "add_folder_member", "members.0.access_level..tag=viewer")]
    [InlineData("Add-DropboxMember -FilePath /A/b.txt -Email a@example.com -AccessLevel viewer_no_comment", "add_file_member",
        "file=/A/b.txt;members.0.email=a@example.com;access_level..tag=viewer_no_comment")]
    [InlineData("Remove-DropboxMember -SharedFolderId 84528192421 -Email a@example.com", "remove_folder_member",
        "shared_folder_id=84528192421;member.email=a@example.com;leave_a_copy=False")]
    [InlineData("Remove-DropboxMember -FilePath /A/b.txt -Email a@example.com", "remove_file_member_2", "file=/A/b.txt;member.email=a@example.com")]
    [InlineData("Save-DropboxUrl /A/b.txt https://example.com/x", "save_url", "path=/A/b.txt;url=https://example.com/x")]
    [InlineData("Get-DropboxRevision /A/b.txt -Limit 3", "list_revisions", "path=/A/b.txt;limit=3")]
    [InlineData("Restore-DropboxRevision /A/b.txt 0123456789abc", "restore", "path=/A/b.txt;rev=0123456789abc")]
    [InlineData("New-DropboxPaper /A/n.paper '# Hi'", "paper/create", "path=/A/n.paper;import_format..tag=markdown")]
    [InlineData("Set-DropboxPaper /A/n.paper '# Hi' -ImportFormat plain_text -UpdatePolicy append", "paper/update",
        "path=/A/n.paper;import_format..tag=plain_text;doc_update_policy..tag=append")]
    [InlineData("Set-DropboxPaper /A/n.paper '# Hi' -ImportFormat html -UpdatePolicy prepend", "paper/update",
        "import_format..tag=html;doc_update_policy..tag=prepend")]
    [InlineData("Set-DropboxPaper /A/n.paper '# Hi'", "paper/update", "doc_update_policy..tag=overwrite")]
    [InlineData("Get-DropboxThumbnail /A/b.png -Size w640h480 -Format png", "get_thumbnail_v2",
        "resource.path=/A/b.png;format..tag=png;size..tag=w640h480")]
    [InlineData("Get-DropboxThumbnail /A/b.png", "get_thumbnail_v2", "format..tag=jpeg;size..tag=w64h64")]
    public void Command_SendsWhatItWasGiven(string command, string endpoint, string expected)
    {
        var (stub, result) = Run(command, endpoint, "{}");

        Assert.True(Sent(stub).Count == 1, "Requests: " + Sent(stub).Count + ". " + result.ErrorText);
        var request = Sent(stub)[0];
        using var sent = JsonDocument.Parse(request.Arg ?? request.Text);
        foreach (var pair in expected.Split(';').Select(p => p.Split('=', 2)))
            Assert.Equal(pair[1], Value(sent.RootElement, pair[0]));
    }

    [Theory]
    [InlineData("Remove-DropboxTag /A/b.txt urgent")]
    [InlineData("Remove-DropboxSharedLink https://example.com/l")]
    [InlineData("Remove-DropboxSharedFolder 84528192421")]
    [InlineData("Remove-DropboxMember -FilePath /A/b.txt -Email a@example.com")]
    [InlineData("Restore-DropboxRevision /A/b.txt 0123456789abc")]
    public void WhatIf_SendsNothing(string command)
    {
        var (stub, result) = Run(command + " -WhatIf", "", "{}");

        Assert.Empty(result.Errors);
        Assert.Empty(Sent(stub));
    }

    // ---- Errors ----

    public static TheoryData<string, string> CommandsAndTheirErrors => new()
    {
        { "Add-DropboxTag /A urgent", "AddTagFailed" },
        { "Remove-DropboxTag /A urgent", "RemoveTagFailed" },
        { "Get-DropboxTag /A", "GetTagFailed" },
        { "New-DropboxSharedLink /A", "CreateSharedLinkFailed" },
        { "Get-DropboxSharedLink /A", "GetSharedLinkFailed" },
        { "Remove-DropboxSharedLink https://example.com/l", "RevokeSharedLinkFailed" },
        { "Add-DropboxSharedFolder /A", "ShareFolderFailed" },
        { "Remove-DropboxSharedFolder 1", "UnshareFolderFailed" },
        { "Get-DropboxSharedFolder", "GetSharedFolderFailed" },
        { "Add-DropboxMember -FilePath /A -Email a@example.com", "AddMemberFailed" },
        { "Remove-DropboxMember -FilePath /A -Email a@example.com", "RemoveMemberFailed" },
        { "Get-DropboxMember -FilePath /A", "GetMemberFailed" },
        { "Get-DropboxTemporaryLink /A", "GetTemporaryLinkFailed" },
        { "Save-DropboxUrl /A https://example.com/x", "SaveUrlFailed" },
        { "New-DropboxPaper /A x", "CreatePaperFailed" },
        { "Set-DropboxPaper /A x", "UpdatePaperFailed" },
        { "Get-DropboxPreview /A", "GetPreviewFailed" },
        { "Get-DropboxThumbnail /A", "GetThumbnailFailed" },
        { "Get-DropboxAccount", "GetAccountFailed" },
        { "Get-DropboxSpaceUsage", "GetSpaceUsageFailed" },
        { "Get-DropboxRevision /A", "GetRevisionFailed" },
        { "Restore-DropboxRevision /A 0123456789abc", "RestoreRevisionFailed" },
    };

    [Theory]
    [MemberData(nameof(CommandsAndTheirErrors))]
    public void Command_ReportsARefusal(string command, string errorId)
    {
        var stub = Stub((_, _) => DropboxStub.Json(HttpStatusCode.BadRequest, "\"no\""));

        var result = ProviderHost.Run(stub.Client, command);

        Assert.StartsWith(errorId + ",", Assert.Single(result.Errors).FullyQualifiedErrorId);
        Assert.Empty(result.Output);
    }

    [Theory]
    [MemberData(nameof(CommandsAndTheirErrors))]
    public void Command_WhenStopped_DoesNotCallItAFailure(string command, string errorId)
    {
        // A cancelled request is what Ctrl+C gives.
        var stub = Stub((_, _) => throw new OperationCanceledException());

        var result = ProviderHost.Run(stub.Client, command);

        Assert.DoesNotContain(result.Errors, e => e.FullyQualifiedErrorId.StartsWith(errorId, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Add-DropboxMember -FilePath /A/b.txt -Email a@example.com", "add_file_member",
        "[{\"member\": {\".tag\": \"email\", \"email\": \"a@example.com\"}, \"result\": {\".tag\": \"member_error\", \"member_error\": {\".tag\": \"no_permission\"}}}]")]
    [InlineData("Remove-DropboxMember -FilePath /A/b.txt -Email a@example.com", "remove_file_member_2",
        "{\".tag\": \"member_error\", \"member_error\": {\".tag\": \"no_permission\"}}")]
    public void FileMember_WhenDropboxRefusesThePerson_IsAnError(string command, string endpoint, string answer)
    {
        // Dropbox answers such a request with success, and puts the refusal inside the answer.
        var (_, result) = Run(command, endpoint, answer);

        Assert.Contains("no_permission", Assert.Single(result.Errors).ToString());
    }

    [Theory]
    [InlineData("Add-DropboxMember -FilePath /A/b.txt -Email a@example.com", "add_file_member",
        "[{\"member\": {\".tag\": \"email\", \"email\": \"a@example.com\"}, \"result\": {\".tag\": \"success\", \"success\": {\".tag\": \"viewer\"}}}]")]
    [InlineData("Remove-DropboxMember -FilePath /A/b.txt -Email a@example.com", "remove_file_member_2", "{\".tag\": \"success\", \"success\": {}}")]
    public void FileMember_WhenDropboxAccepts_IsNoError(string command, string endpoint, string answer)
    {
        var (_, result) = Run(command, endpoint, answer);

        Assert.Empty(result.Errors);
    }

    // ---- Several pages ----

    [Fact]
    public void GetDropboxSharedLink_ReadsEveryPage()
    {
        var stub = Stub((_, n) => DropboxStub.Ok(n == 1
            ? $"{{\"links\": [{Link("1")}], \"has_more\": true, \"cursor\": \"next\"}}"
            : $"{{\"links\": [{Link("2")}], \"has_more\": false}}"));

        var result = ProviderHost.Run(stub.Client, "Get-DropboxSharedLink /A");

        Assert.Equal(new[] { "1", "2" }, result.Output.Select(l => l.Properties["Name"].Value));
        Assert.Contains("\"/A\"", Sent(stub)[0].Text);
        Assert.Contains("next", Sent(stub)[1].Text);
    }

    [Fact]
    public void GetDropboxSharedFolder_ReadsEveryPage()
    {
        var stub = Stub((request, _) => DropboxStub.Ok(request.Path.EndsWith("list_folders", StringComparison.Ordinal)
            ? $"{{\"entries\": [{SharedFolder}], \"cursor\": \"next\"}}"
            : $"{{\"entries\": [{SharedFolder}]}}"));

        var result = ProviderHost.Run(stub.Client, "Get-DropboxSharedFolder");

        Assert.Empty(result.Errors);
        Assert.Equal(2, result.Output.Count);
        Assert.Contains("next", Assert.Single(stub.To("list_folders/continue")).Text);
    }

    // ---- Search ----

    private const string Found =
        "{\"has_more\": false, \"matches\": [{\"match_type\": {\".tag\": \"file_content\"}, \"metadata\": {\".tag\": \"metadata\", \"metadata\": " +
        "{\".tag\": \"file\", \"name\": \"plan.txt\", \"id\": \"id:a4ayc_80_OEAAAAAAAAAXw\", \"client_modified\": \"2024-01-02T03:04:05Z\", " +
        "\"server_modified\": \"2024-01-03T03:04:05Z\", \"rev\": \"0123456789abc\", \"size\": 7, \"path_display\": \"/A/plan.txt\"}}}]}";

    [Theory]
    [InlineData("", "path=;max_results=100;order_by..tag=relevance;file_status..tag=active;filename_only=False")]
    [InlineData("-Path Dbx:\\A -MaxResults 5 -FilenameOnly", "path=/A;max_results=5;filename_only=True")]
    [InlineData("-FileStatus Deleted -OrderBy LastModifiedTime", "file_status..tag=deleted;order_by..tag=last_modified_time")]
    [InlineData("-FileExtensions pdf,docx", "file_extensions.0=pdf;file_extensions.1=docx")]
    [InlineData("-FileCategory Image,Document,Pdf,Spreadsheet,Presentation", "file_categories.0..tag=image;file_categories.1..tag=document;" +
        "file_categories.2..tag=pdf;file_categories.3..tag=spreadsheet;file_categories.4..tag=presentation")]
    [InlineData("-FileCategory Audio,Video,Folder,Paper,Others", "file_categories.0..tag=audio;file_categories.1..tag=video;" +
        "file_categories.2..tag=folder;file_categories.3..tag=paper;file_categories.4..tag=others")]
    public void SearchDropbox_NoCache_SendsItsFilters(string arguments, string expected)
    {
        var (stub, result) = Run("Search-Dropbox budget -NoCache " + arguments, "search_v2", Found);

        Assert.Empty(result.Errors);
        var item = Assert.Single(result.Output);
        Assert.Equal("Content", item.Properties["MatchType"].Value);
        var sent = JsonDocument.Parse(Assert.Single(Sent(stub)).Text).RootElement;
        Assert.Equal("budget", sent.GetProperty("query").GetString());
        var options = sent.GetProperty("options");
        foreach (var pair in expected.Split(';').Select(p => p.Split('=', 2)))
        {
            if (pair[1].Length == 0) Assert.False(options.TryGetProperty(pair[0], out _));
            else Assert.Equal(pair[1], Value(options, pair[0]));
        }
    }

    [Theory]
    [InlineData("-FileStatus Deleted -FileCategory Pdf", "-FileCategory, -FileStatus")]
    [InlineData("", null)]
    public void SearchDropbox_NoCacheWithAWildcard_SaysWhichFiltersItIgnores(string arguments, string? ignored)
    {
        var (_, result) = Run("Search-Dropbox 'plan*' -NoCache " + arguments, "search_v2", Found);

        Assert.Empty(result.Errors);
        Assert.Single(result.Output);
        if (ignored == null) Assert.Empty(result.Warnings);
        else Assert.EndsWith($"Ignored: {ignored}.", Assert.Single(result.Warnings));
    }

    // ---- Disconnect ----

    [Fact]
    public void DisconnectDropbox_RemovesTheDropboxDrive()
    {
        var result = ProviderHost.Run(Stub((_, _) => DropboxStub.Ok("{}")).Client,
            "Disconnect-Dropbox Dbx; [bool](Get-PSDrive Dbx -ErrorAction Ignore)");

        Assert.Empty(result.Errors);
        Assert.Equal(false, Assert.Single(result.Output).BaseObject);
    }

    [Fact]
    public void DisconnectDropbox_LeavesAnotherKindOfDrive()
    {
        var result = ProviderHost.Run(Stub((_, _) => DropboxStub.Ok("{}")).Client,
            "New-PSDrive Other FileSystem ([IO.Path]::GetTempPath()) -Scope Global | Out-Null; " +
            "Disconnect-Dropbox Other; [bool](Get-PSDrive Other -ErrorAction Ignore)");

        Assert.Contains("DisconnectFailed", Assert.Single(result.Errors).FullyQualifiedErrorId);
        Assert.Equal(true, Assert.Single(result.Output).BaseObject);
    }

    // ---- Files ----

    [Theory]
    [InlineData("Directory")]
    [InlineData("Folder")]
    [InlineData("Container")]
    public void NewItem_OfAFolderType_CreatesAFolder(string type)
    {
        var (stub, result) = Run($"New-Item 'Dbx:\\c' -ItemType {type} | ForEach-Object IsFolder", "create_folder_v2",
            "{\"metadata\": {\"name\": \"c\", \"id\": \"id:a4ayc_80_OEAAAAAAAAAXw\", \"path_display\": \"/c\"}}");

        Assert.Empty(result.Errors);
        Assert.Contains("\"/c\"", Assert.Single(stub.To("create_folder_v2")).Text);
        Assert.Equal(true, Assert.Single(result.Output).BaseObject);
    }

    [Theory]
    [InlineData("Get-DropboxPreview", "get_preview")]
    [InlineData("Get-DropboxThumbnail", "get_thumbnail_v2")]
    public void Picture_IsReturnedOrWrittenToOutFile(string command, string endpoint)
    {
        var bytes = new byte[] { 1, 2, 3 };
        var metadata = endpoint == "get_preview" ? DropboxStub.File("/A/b.png")
            : $"{{\".tag\": \"file\", \"metadata\": {DropboxStub.File("/A/b.png")}}}";
        DropboxStub NewStub() => Stub((_, _) => Download(metadata, bytes));
        var outFile = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

        try
        {
            var returned = ProviderHost.Run(NewStub().Client, command + " /A/b.png");
            var written = ProviderHost.Run(NewStub().Client, $"{command} /A/b.png -OutFile '{outFile}'");

            Assert.Equal(bytes, returned.Output.Select(o => o.BaseObject).SelectMany(o => o is byte[] all ? all : new[] { (byte)o }));
            Assert.Equal(outFile, Assert.Single(written.Output).BaseObject.ToString());
            Assert.Equal(bytes, File.ReadAllBytes(outFile));
        }
        finally { File.Delete(outFile); }
    }

    private static HttpResponseMessage Download(string metadata, byte[] content)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
        response.Headers.Add("Dropbox-API-Result", metadata);
        return response;
    }

    /// <summary>A stub that also answers the account request with which the drive starts.</summary>
    private static DropboxStub Stub(Func<DropboxStub.Request, int, HttpResponseMessage> respond) =>
        new((request, n) => request.Path.EndsWith("/get_current_account", StringComparison.Ordinal) && n == 1
            ? DropboxStub.Ok(Account)
            : respond(request, n));

    /// <summary>The requests that the command sent, without the one with which the drive started.</summary>
    private static List<DropboxStub.Request> Sent(DropboxStub stub) => stub.Requests.Skip(1).ToList();

    private static (DropboxStub Stub, ProviderHost.Result Result) Run(string command, string endpoint, string answer)
    {
        var stub = Stub((request, _) => request.Path.EndsWith("/" + endpoint, StringComparison.Ordinal)
            ? DropboxStub.Ok(answer)
            : DropboxStub.Json(HttpStatusCode.BadRequest, "\"unexpected endpoint " + request.Path + "\""));
        return (stub, ProviderHost.Run(stub.Client, command));
    }

    /// <summary>The value at a path such as <c>members.0.access_level..tag</c>; <c>..tag</c> is the union tag.</summary>
    private static string? Value(JsonElement json, string path)
    {
        var steps = path.Replace("..tag", "/.tag").Replace('.', '/').Replace("//tag", "/.tag").Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var step in steps)
        {
            if (step == ".tag" && json.ValueKind == JsonValueKind.String) break; // a union without data is sent as its tag
            json = int.TryParse(step, out var index) ? json[index] : json.GetProperty(step);
        }
        return json.ToString();
    }
}
