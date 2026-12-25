using System;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using IntelliTect.Dropbox;
using Xunit;

namespace Dbx.Core.UnitTests;

/// <summary>
/// What the client asks Dropbox for, and what the caller gets back, for shared links,
/// shared folders, members, tags, Paper documents, exports and the change cursor.
/// </summary>
public class DropboxServiceClientSharingTests
{
    private const string Permissions = """
        "link_permissions":{"can_revoke":true,"resolved_visibility":{".tag":"team_only"},"visibility_policies":[],"can_set_expiry":true,"can_remove_expiry":true,"allow_download":true,"can_allow_download":true,"can_disallow_download":true,"allow_comments":true,"team_restricts_comments":false}
        """;

    private static string Link(string name) => $$"""
        {".tag":"file","url":"https://example.com/{{name}}","name":"{{name}}","id":"id:{{name}}","path_lower":"/docs/{{name}}","expires":"2030-01-02T03:04:05Z",{{Permissions}},"client_modified":"2024-01-02T03:04:05Z","server_modified":"2024-01-02T03:04:05Z","rev":"0123456789abc","size":1}
        """;

    private static string Folder(string id, string name) => $$$"""
        {"access_type":{".tag":"viewer_no_comment"},"is_inside_team_folder":true,"is_team_folder":false,"name":"{{{name}}}","path_lower":"/{{{name}}}","policy":{"acl_update_policy":{".tag":"owner"},"shared_link_policy":{".tag":"anyone"}},"preview_url":"https://example.com/{{{id}}}","shared_folder_id":"{{{id}}}","time_invited":"2024-01-02T03:04:05Z"}
        """;

    /// <summary>A Dropbox that gives the same answer to every request.</summary>
    private static DropboxStub Answers(string json) => new((_, _) => DropboxStub.Ok(json));

    /// <summary>The arguments of the only request that Dropbox received at <paramref name="pathEnd"/>.</summary>
    private static JsonElement Sent(DropboxStub dropbox, string pathEnd)
    {
        var request = dropbox.To(pathEnd).Should().ContainSingle().Subject;
        return JsonDocument.Parse(request.Arg ?? request.Text).RootElement;
    }

    [Theory]
    [InlineData("public", "public")]
    [InlineData("team_only", "team_only")]
    [InlineData("password", "password")]
    [InlineData(null, null)]
    public async Task CreateSharedLink_AsksForTheVisibilityAndExpiry(string? visibility, string? expected)
    {
        var dropbox = Answers(Link("a.txt"));

        var link = await dropbox.Client.CreateSharedLinkAsync("docs/a.txt", visibility, new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc));

        var sent = Sent(dropbox, "/sharing/create_shared_link_with_settings");
        sent.GetProperty("path").GetString().Should().Be("/docs/a.txt");
        var settings = sent.GetProperty("settings");
        settings.GetProperty("expires").GetString().Should().Be("2030-01-02T03:04:05Z");
        (settings.TryGetProperty("requested_visibility", out var asked) ? asked.GetProperty(".tag").GetString() : null).Should().Be(expected);
        link.Should().BeEquivalentTo(new DropboxSharedLink
        {
            Url = "https://example.com/a.txt",
            Path = "/docs/a.txt",
            Name = "a.txt",
            Id = "id:a.txt",
            Expires = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            Visibility = "team_only",
        });
    }

    [Fact]
    public async Task ListSharedLinks_ReadsEveryPage()
    {
        var dropbox = new DropboxStub((_, call) => DropboxStub.Ok(call == 1
            ? $$"""{"links":[{{Link("a.txt")}}],"has_more":true,"cursor":"next"}"""
            : $$"""{"links":[{{Link("b.txt")}}],"has_more":false}"""));

        var links = await dropbox.Client.ListSharedLinksAsync("docs");

        links.Select(l => l.Name).Should().Equal("a.txt", "b.txt");
        dropbox.Requests.Should().HaveCount(2);
        JsonDocument.Parse(dropbox.Requests[0].Text).RootElement.GetProperty("path").GetString().Should().Be("/docs");
        JsonDocument.Parse(dropbox.Requests[1].Text).RootElement.GetProperty("cursor").GetString().Should().Be("next");
    }

    [Fact]
    public async Task ListSharedLinks_WithoutAPath_AsksForAllLinks()
    {
        var dropbox = Answers("""{"links":[],"has_more":false}""");

        (await dropbox.Client.ListSharedLinksAsync()).Should().BeEmpty();

        Sent(dropbox, "/sharing/list_shared_links").TryGetProperty("path", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("""{".tag":"complete","access_type":{".tag":"owner"},"is_inside_team_folder":false,"is_team_folder":false,"name":"docs","policy":{"acl_update_policy":{".tag":"owner"},"shared_link_policy":{".tag":"anyone"}},"preview_url":"https://example.com/84528192421","shared_folder_id":"84528192421","time_invited":"2024-01-02T03:04:05Z"}""", "84528192421")]
    [InlineData("""{".tag":"async_job_id","async_job_id":"job-1"}""", "job-1")]
    public async Task ShareFolder_ReturnsTheFoldersId_OrTheJobsIdWhileDropboxStillWorks(string answer, string expected)
    {
        var dropbox = Answers(answer);

        (await dropbox.Client.ShareFolderAsync("docs")).Should().Be(expected);

        Sent(dropbox, "/sharing/share_folder").GetProperty("path").GetString().Should().Be("/docs");
    }

    [Fact]
    public async Task ListSharedFolders_ReadsEveryPage()
    {
        var dropbox = new DropboxStub((request, _) => DropboxStub.Ok(request.Path.EndsWith("/continue", StringComparison.Ordinal)
            ? $$"""{"entries":[{{Folder("2", "two")}}]}"""
            : $$"""{"entries":[{{Folder("1", "one")}}],"cursor":"next"}"""));

        var folders = await dropbox.Client.ListSharedFoldersAsync();

        folders.Select(f => f.SharedFolderId).Should().Equal("1", "2");
        folders[0].Should().BeEquivalentTo(new DropboxSharedFolder
        {
            SharedFolderId = "1",
            Name = "one",
            PathLower = "/one",
            AccessType = "viewer_no_comment",
            IsInsideTeamFolder = true,
            IsTeamFolder = false,
        });
        Sent(dropbox, "/sharing/list_folders/continue").GetProperty("cursor").GetString().Should().Be("next");
    }

    [Theory]
    [InlineData("Editor", "editor")]
    [InlineData("viewer_no_comment", "viewer_no_comment")]
    [InlineData("viewer", "viewer")]
    public async Task AddFolderMember_SendsTheAddressAndTheAccess(string access, string expected)
    {
        var dropbox = Answers("null");

        await dropbox.Client.AddFolderMemberAsync("84528192421", "someone@example.com", access);

        var sent = Sent(dropbox, "/sharing/add_folder_member");
        sent.GetProperty("shared_folder_id").GetString().Should().Be("84528192421");
        var member = sent.GetProperty("members").EnumerateArray().Should().ContainSingle().Subject;
        member.GetProperty("member").GetProperty("email").GetString().Should().Be("someone@example.com");
        member.GetProperty("access_level").GetProperty(".tag").GetString().Should().Be(expected);
    }

    private const string Member = """{".tag":"email","email":"someone@example.com"}""";

    [Fact]
    public async Task AddFileMember_SendsTheAddressAndTheAccess()
    {
        var dropbox = Answers($$$"""[{"member":{{{Member}}},"result":{".tag":"success","success":{".tag":"editor"} } }]""");

        await dropbox.Client.AddFileMemberAsync("docs/a.txt", "someone@example.com", "editor");

        var sent = Sent(dropbox, "/sharing/add_file_member");
        sent.GetProperty("file").GetString().Should().Be("/docs/a.txt");
        sent.GetProperty("members").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("email").GetString().Should().Be("someone@example.com");
        sent.GetProperty("access_level").GetProperty(".tag").GetString().Should().Be("editor");
    }

    [Fact]
    public async Task AddFileMember_WhenDropboxRefusesInsideTheAnswer_Fails()
    {
        var dropbox = Answers($$$"""[{"member":{{{Member}}},"result":{".tag":"member_error","member_error":{".tag":"no_permission"} } }]""");

        var add = () => dropbox.Client.AddFileMemberAsync("/docs/a.txt", "someone@example.com");

        (await add.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("Dropbox did not add 'someone@example.com' as a member of '/docs/a.txt': no_permission.");
    }

    [Fact]
    public async Task RemoveFileMember_WhenDropboxRefusesInsideTheAnswer_Fails()
    {
        var dropbox = Answers("""{".tag":"member_error","member_error":{".tag":"invalid_member"}}""");

        var remove = () => dropbox.Client.RemoveFileMemberAsync("/docs/a.txt", "someone@example.com");

        (await remove.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("Dropbox did not remove 'someone@example.com' as a member of '/docs/a.txt': invalid_member.");
        var sent = Sent(dropbox, "/sharing/remove_file_member_2");
        sent.GetProperty("file").GetString().Should().Be("/docs/a.txt");
        sent.GetProperty("member").GetProperty("email").GetString().Should().Be("someone@example.com");
    }

    [Fact]
    public async Task GetTags_ReturnsEachTagWithItsPath()
    {
        var dropbox = Answers("""
            {"paths_to_tags":[
              {"path":"/a.txt","tags":[{".tag":"user_generated_tag","tag_text":"red"},{".tag":"user_generated_tag","tag_text":"blue"}]},
              {"path":"/b.txt","tags":[]}]}
            """);

        var tags = await dropbox.Client.GetTagsAsync(new[] { "a.txt", "/b.txt" });

        tags.Select(t => (t.Path, t.TagText)).Should().Equal(("/a.txt", "red"), ("/a.txt", "blue"));
        Sent(dropbox, "/files/tags/get").GetProperty("paths").EnumerateArray().Select(p => p.GetString()).Should().Equal("/a.txt", "/b.txt");
    }

    [Theory]
    [InlineData(true, "/files/tags/add")]
    [InlineData(false, "/files/tags/remove")]
    public async Task AddAndRemoveTag_SendThePathAndTheTag(bool add, string endpoint)
    {
        var dropbox = Answers("null");

        await (add ? dropbox.Client.AddTagAsync("a.txt", "red") : dropbox.Client.RemoveTagAsync("a.txt", "red"));

        var sent = Sent(dropbox, endpoint);
        sent.GetProperty("path").GetString().Should().Be("/a.txt");
        sent.GetProperty("tag_text").GetString().Should().Be("red");
    }

    [Theory]
    [InlineData("""{".tag":"async_job_id","async_job_id":"job-1"}""", "job-1")]
    [InlineData("""{".tag":"complete","name":"a.txt","id":"id:a","client_modified":"2024-01-02T03:04:05Z","server_modified":"2024-01-02T03:04:05Z","rev":"0123456789abc","size":1}""", "complete")]
    public async Task SaveUrl_ReturnsTheJobsId_OrThatItIsComplete(string answer, string expected)
    {
        var dropbox = Answers(answer);

        (await dropbox.Client.SaveUrlAsync("a.txt", "https://example.com/a.txt")).Should().Be(expected);

        var sent = Sent(dropbox, "/files/save_url");
        sent.GetProperty("path").GetString().Should().Be("/a.txt");
        sent.GetProperty("url").GetString().Should().Be("https://example.com/a.txt");
    }

    [Theory]
    [InlineData("Markdown", "prepend", "markdown", "prepend")]
    [InlineData("plain_text", "Append", "plain_text", "append")]
    [InlineData("html", "overwrite", "html", "overwrite")]
    public async Task UpdatePaperDoc_SendsTheFormatPolicyAndText(string format, string policy, string expectedFormat, string expectedPolicy)
    {
        var dropbox = Answers("""{"paper_revision":7}""");

        var revision = await dropbox.Client.UpdatePaperDocAsync("notes.paper", Encoding.UTF8.GetBytes("hello"), format, policy);

        revision.Should().Be("revision:7");
        var sent = Sent(dropbox, "/files/paper/update");
        sent.GetProperty("path").GetString().Should().Be("/notes.paper");
        sent.GetProperty("import_format").GetProperty(".tag").GetString().Should().Be(expectedFormat);
        sent.GetProperty("doc_update_policy").GetProperty(".tag").GetString().Should().Be(expectedPolicy);
        dropbox.Requests.Single().Text.Should().Be("hello");
    }

    [Fact]
    public async Task ExportFile_ReturnsTheBytesAndTheOriginalsDetails()
    {
        var dropbox = new DropboxStub((_, _) =>
        {
            var answer = DropboxStub.Ok("exported");
            answer.Headers.Add("Dropbox-API-Result", $$$"""{"export_metadata":{"name":"notes.docx","size":8},"file_metadata":{{{DropboxStub.File("/Docs/Notes.paper", 42)}}}}""");
            return answer;
        });

        var (content, metadata) = await dropbox.Client.ExportFileAsync("docs/notes.paper");

        Encoding.UTF8.GetString(content).Should().Be("exported");
        (metadata.Name, metadata.Length, metadata.Path).Should().Be(("Notes.paper", 42UL, "/Docs/Notes.paper"));
        Sent(dropbox, "/files/export").GetProperty("path").GetString().Should().Be("/docs/notes.paper");
    }

    [Fact]
    public async Task Delete_SendsThePath()
    {
        var dropbox = Answers($$$"""{"metadata":{{{DropboxStub.File("/docs/a.txt")}}}}""");

        await dropbox.Client.DeleteAsync("docs/a.txt");

        Sent(dropbox, "/files/delete_v2").GetProperty("path").GetString().Should().Be("/docs/a.txt");
    }

    [Fact]
    public async Task ListFolderFirstPage_ReadsOnePage_AndSaysThatMoreRemain()
    {
        var dropbox = Answers($$"""{"entries":[{{DropboxStub.File("/docs/a.txt")}}],"cursor":"next","has_more":true}""");

        var page = await dropbox.Client.ListFolderFirstPageAsync("docs", recursive: true, includeMediaInfo: true, includeHasExplicitSharedMembers: true);

        page.Items.Select(i => i.Path).Should().Equal("/docs/a.txt");
        page.Cursor.Should().Be("next");
        page.HasMore.Should().BeTrue();
        var sent = Sent(dropbox, "/files/list_folder");
        sent.GetProperty("path").GetString().Should().Be("/docs");
        sent.GetProperty("recursive").GetBoolean().Should().BeTrue();
        sent.GetProperty("include_media_info").GetBoolean().Should().BeTrue();
        sent.GetProperty("include_has_explicit_shared_members").GetBoolean().Should().BeTrue();
        (sent.TryGetProperty("include_deleted", out var deleted) && deleted.GetBoolean()).Should().BeFalse("nobody asked for deleted files");
        (sent.TryGetProperty("include_mounted_folders", out var mounted) && !mounted.GetBoolean()).Should().BeFalse("shared folders are part of the listing");
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, """{"error_summary":"reset/..","error":{".tag":"reset"}}""")]
    [InlineData(HttpStatusCode.BadRequest, "Error in call to API function: Invalid cursor")]
    public async Task ListFolderContinue_WithACursorThatDropboxRejects_AsksForAFullRefresh(HttpStatusCode status, string answer)
    {
        var dropbox = new DropboxStub((_, _) => DropboxStub.Json(status, answer));

        var delta = await dropbox.Client.ListFolderContinueRawAsync("old");

        delta.ResetRequired.Should().BeTrue();
        delta.AddsOrUpdates.Should().BeEmpty();
        delta.Removes.Should().BeEmpty();
    }

    [Fact]
    public async Task ListFolderContinue_WithAnotherError_Fails()
    {
        var dropbox = new DropboxStub((_, _) => DropboxStub.Error(DropboxStub.PathError("not_found")));

        var read = () => dropbox.Client.ListFolderContinueRawAsync("cursor");

        await read.Should().ThrowAsync<global::Dropbox.Api.DropboxException>();
    }

    [Fact]
    public async Task GetMetadata_OfTheRoot_NeedsNoCall()
    {
        var dropbox = Answers("{}");

        var root = await dropbox.Client.GetMetadataAsync("/");

        (root.Path, root.IsFolder, root.Name, root.Id).Should().Be(("/", true, "", "root"));
        dropbox.Requests.Should().BeEmpty();
    }
}
