using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using IntelliTect.Dropbox;
using Xunit;

namespace Dbx.Core.UnitTests;

/// <summary>
/// What <see cref="DropboxServiceClient"/> asks Dropbox for when it searches or reads,
/// and what it makes of the answers, through the real Dropbox SDK.
/// </summary>
public class DropboxServiceClientReadTests
{
    // ---- Search by file name ----

    /// <summary>Dropbox finds a file when each word of the query starts a word of the
    /// file's name, so the query must hold no other text.</summary>
    [Theory]
    [InlineData("report[12]*", "/report1.docx", "report")]
    [InlineData("report[12]final 2024*", "/report1final 2024.docx", "report 2024")]
    [InlineData("report?final_old*", "/reportXfinal_old.docx", "report old")]
    [InlineData("[[]draft] plan*", "/[draft] plan.docx", "plan")]
    [InlineData("`[draft`]*", "/[draft] plan.docx", "draft")]
    [InlineData("re`port plan*", "/report plan.docx", "re plan")]
    [InlineData("a*budget x*", "/a budget x.docx", "budget")]
    [InlineData("half[open*", "/half[open file.docx", "half open")]
    public async Task SearchByFilename_AsksOnlyForWordsThatStartAWordOfTheName(string pattern, string path, string query)
    {
        var stub = new DropboxStub((_, _) => Matches("filename", path));

        var found = await stub.Client.SearchByFilenameAsync(pattern);

        found.Select(f => f.Path).Should().Equal(path);
        using var sent = JsonDocument.Parse(stub.To("/search_v2").Single().Text);
        sent.RootElement.GetProperty("query").GetString().Should().Be(query);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("*.txt")]
    [InlineData("?eport*")]
    [InlineData("[rs]eport.txt")]
    [InlineData("r*")]
    public async Task SearchByFilename_WithNoWordToAskFor_FiltersAListingOfTheWholeFolder(string pattern)
    {
        var stub = new DropboxStub((_, _) => Listing("/Docs/report.txt", "/Docs/other/Report.txt", "/Docs/tale.zip"));

        var found = await stub.Client.SearchByFilenameAsync(pattern, "/Docs", maxResults: 1);

        found.Select(f => f.Path).Should().Equal("/Docs/report.txt");
        var request = stub.Requests.Should().ContainSingle().Subject;
        request.Path.Should().EndWith("/list_folder");
        request.Text.Should().Contain("\"path\":\"/Docs\"").And.Contain("\"recursive\":true");
    }

    [Theory]
    [InlineData("report.docx", "docx")]
    [InlineData("report.do*", null)]
    [InlineData("report.do?", null)]
    [InlineData("report.[dx]", null)]
    [InlineData("report", null)]
    [InlineData("report.", null)]
    public async Task SearchByFilename_LimitsTheSearchToAnExtensionThatThePatternSpellsOut(string pattern, string? extension)
    {
        var stub = new DropboxStub((_, _) => Matches("filename"));

        await stub.Client.SearchByFilenameAsync(pattern, "Docs");

        using var sent = JsonDocument.Parse(stub.To("/search_v2").Single().Text);
        var options = sent.RootElement.GetProperty("options");
        options.GetProperty("filename_only").GetBoolean().Should().BeTrue();
        options.GetProperty("path").GetString().Should().Be("/Docs");
        options.GetProperty("max_results").GetInt32().Should().Be(1000, "any number of the hits may not fit the pattern");
        var extensions = options.TryGetProperty("file_extensions", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(e => e.GetString()).ToArray()
            : Array.Empty<string>();
        extensions.Should().Equal(extension == null ? Array.Empty<string>() : new[] { extension });
    }

    // ---- Search ----

    [Theory]
    [InlineData("filename", "Filename")]
    [InlineData("file_content", "Content")]
    [InlineData("filename_and_content", "FilenameAndContent")]
    [InlineData("image_content", "ImageContent")]
    [InlineData("something_new", "Unknown")]
    public async Task Search_SaysWhereTheMatchWasFound(string tag, string expected)
    {
        var stub = new DropboxStub((_, _) => Matches(tag, "/a.txt"));

        var found = await stub.Client.SearchAsync("a");

        found.Should().ContainSingle().Which.MatchType.Should().Be(expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Search_AsksForHighlightsOnlyWhenWanted(bool wanted)
    {
        var stub = new DropboxStub((_, _) => Matches("filename"));

        await stub.Client.SearchAsync("a", includeHighlights: wanted);

        stub.Requests.Single().Text.Contains("\"include_highlights\":true").Should().Be(wanted);
    }

    [Fact]
    public async Task Search_ThatHasEnoughResults_DoesNotAskForMore()
    {
        var stub = new DropboxStub((_, _) => DropboxStub.Ok(
            $"{{\"matches\": [{Match("filename", DropboxStub.File("/a.txt"))}], \"has_more\": true, \"cursor\": \"next\"}}"));

        (await stub.Client.SearchAsync("a", maxResults: 1)).Should().HaveCount(1);

        stub.Requests.Should().ContainSingle();
    }

    // ---- Items ----

    [Theory]
    [InlineData("{\".tag\": \"pending\"}", "pending")]
    [InlineData("{\".tag\": \"metadata\", \"metadata\": {\".tag\": \"photo\"}}", "photo")]
    [InlineData("{\".tag\": \"metadata\", \"metadata\": {\".tag\": \"video\"}}", "video")]
    public async Task GetMetadata_OfAFile_KeepsEverythingDropboxSays(string mediaInfo, string mediaTag)
    {
        var stub = new DropboxStub((_, _) => DropboxStub.Ok($$"""
            {".tag": "file", "name": "A.jpg", "id": "id:1", "path_lower": "/x/a.jpg", "path_display": "/X/A.jpg",
             "client_modified": "2024-01-02T03:04:05Z", "server_modified": "2024-02-03T04:05:06Z",
             "rev": "0123456789abc", "size": 42, "content_hash": "{{new string('a', 64)}}",
             "has_explicit_shared_members": true, "is_downloadable": false, "parent_shared_folder_id": "77",
             "symlink_info": {"target": "/elsewhere"}, "media_info": {{mediaInfo}}}
            """));

        var item = await stub.Client.GetMetadataAsync("/X/A.jpg");

        item.Should().BeEquivalentTo(new
        {
            Name = "A.jpg", Path = "/X/A.jpg", Id = "id:1", IsFolder = false, IsDeleted = false, Length = 42UL,
            ClientModified = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            ServerModified = new DateTime(2024, 2, 3, 4, 5, 6, DateTimeKind.Utc),
            Rev = "0123456789abc", ContentHash = new string('a', 64), HasExplicitSharedMembers = true,
            IsDownloadable = false, ParentSharedFolderId = "77", SymlinkTarget = "/elsewhere", MediaInfoTag = mediaTag,
        });
    }

    [Fact]
    public async Task GetMetadata_OfASharedFolder_KeepsItsIds()
    {
        var stub = new DropboxStub((_, _) => DropboxStub.Ok(
            """{".tag": "folder", "name": "Docs", "id": "id:2", "path_lower": "/docs", "shared_folder_id": "88"}"""));

        var item = await stub.Client.GetMetadataAsync("/Docs");

        item.Should().BeEquivalentTo(new { Name = "Docs", Path = "/docs", Id = "id:2", IsFolder = true, IsDeleted = false, SharedFolderId = "88" });
    }

    // ---- Revisions ----

    private static HttpResponseMessage Revisions() => DropboxStub.Ok($$"""
        {"is_deleted": true, "entries": [{"name": "a.txt", "id": "id:1", "path_lower": "/a.txt", "path_display": "/A.txt",
          "client_modified": "2024-01-02T03:04:05Z", "server_modified": "2024-02-03T04:05:06Z",
          "rev": "0123456789abc", "size": 42, "content_hash": "{{new string('b', 64)}}"}]}
        """);

    [Fact]
    public async Task ListRevisions_ByPath_AsksForThePathAndKeepsEverythingDropboxSays()
    {
        var stub = new DropboxStub((_, _) => Revisions());

        var revisions = await stub.Client.ListRevisionsAsync(@"\A.txt", 7);

        revisions.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Name = "a.txt", Path = "/A.txt", Rev = "0123456789abc", Length = 42UL, IsDeleted = true,
            ContentHash = new string('b', 64),
            ClientModified = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            ServerModified = new DateTime(2024, 2, 3, 4, 5, 6, DateTimeKind.Utc),
        });
        AssertRevisionsRequest(stub, "/A.txt", "path", 7);
        stub.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ListRevisions_ById_LooksUpTheIdOfThePathFirst()
    {
        var stub = new DropboxStub((r, _) => r.Path.EndsWith("/get_metadata", StringComparison.Ordinal)
            ? DropboxStub.Ok(DropboxStub.File("/a.txt")) : Revisions());

        await stub.Client.ListRevisionsAsync("/a.txt", 10, RevisionListMode.Id);

        AssertRevisionsRequest(stub, "id:aaaaaaaaaaaaaaaaaaaa", "id", 10);
    }

    [Fact]
    public async Task ListRevisions_ByIdOfADeletedFile_AsksForThePath()
    {
        var stub = new DropboxStub((r, _) => r.Path.EndsWith("/get_metadata", StringComparison.Ordinal)
            ? DropboxStub.Error(DropboxStub.PathError("not_found")) : Revisions());

        await stub.Client.ListRevisionsAsync("/a.txt", 10, RevisionListMode.Id);

        AssertRevisionsRequest(stub, "/a.txt", "path", 10);
    }

    [Fact]
    public async Task ListRevisions_GivenAnId_UsesItAsItIs()
    {
        var stub = new DropboxStub((_, _) => Revisions());

        await stub.Client.ListRevisionsAsync("id:aaaaaaaaaaaaaaaaaaaa", 10, RevisionListMode.Id);

        AssertRevisionsRequest(stub, "id:aaaaaaaaaaaaaaaaaaaa", "id", 10);
        stub.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ListRevisions_ByIdOfAFolder_SaysThatOnlyFilesHaveRevisions()
    {
        var stub = new DropboxStub((_, _) => DropboxStub.Ok(
            """{".tag": "folder", "name": "Docs", "id": "id:2", "path_lower": "/docs"}"""));

        var list = () => stub.Client.ListRevisionsAsync("/Docs", 10, RevisionListMode.Id);

        await list.Should().ThrowAsync<ArgumentException>().WithMessage("'/Docs' is a folder*");
    }

    private static void AssertRevisionsRequest(DropboxStub stub, string path, string mode, int limit)
    {
        using var sent = JsonDocument.Parse(stub.To("/list_revisions").Single().Text);
        sent.RootElement.GetProperty("path").GetString().Should().Be(path);
        sent.RootElement.GetProperty("mode").GetProperty(".tag").GetString().Should().Be(mode);
        sent.RootElement.GetProperty("limit").GetInt32().Should().Be(limit);
    }

    // ---- Thumbnails ----

    [Theory]
    [InlineData("w32h32", "jpeg", "w32h32", "jpeg")]
    [InlineData("w64h64", "PNG", "w64h64", "png")]
    [InlineData("w128h128", "jpeg", "w128h128", "jpeg")]
    [InlineData("w256h256", "jpeg", "w256h256", "jpeg")]
    [InlineData("w480h320", "jpeg", "w480h320", "jpeg")]
    [InlineData("w640h480", "jpeg", "w640h480", "jpeg")]
    [InlineData("w960h640", "jpeg", "w960h640", "jpeg")]
    [InlineData("w1024h768", "jpeg", "w1024h768", "jpeg")]
    [InlineData("w2048h1536", "png", "w2048h1536", "png")]
    public async Task GetThumbnail_AsksForTheSizeAndFormat(string size, string format, string expectedSize, string expectedFormat)
    {
        var stub = new DropboxStub((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1, 2, 3 }) };
            response.Headers.Add("Dropbox-API-Result",
                $$"""{"file_metadata": {{DropboxStub.File("/a.jpg")}}, "link_metadata": null}""");
            return response;
        });

        (await stub.Client.GetThumbnailAsync("a.jpg", size, format)).Should().Equal(1, 2, 3);

        using var sent = JsonDocument.Parse(stub.Requests.Single().Arg!);
        sent.RootElement.GetProperty("resource").GetProperty("path").GetString().Should().Be("/a.jpg");
        sent.RootElement.GetProperty("size").GetProperty(".tag").GetString().Should().Be(expectedSize);
        sent.RootElement.GetProperty("format").GetProperty(".tag").GetString().Should().Be(expectedFormat);
    }

    // ---- Account ----

    [Theory]
    [InlineData("""{".tag": "individual", "allocated": 5000000000}""", 5000000000UL, "Individual")]
    [InlineData("""{".tag": "team", "used": 7, "allocated": 9000000000, "user_within_team_space_allocated": 0, "user_within_team_space_limit_type": {".tag": "off"}, "user_within_team_space_used_cached": 0}""", 9000000000UL, "Team")]
    [InlineData("""{".tag": "something_new"}""", 0UL, "")]
    public async Task GetSpaceUsage_KeepsWhatIsUsedAndAllowed(string allocation, ulong allocated, string label)
    {
        var stub = new DropboxStub((_, _) => DropboxStub.Ok($$"""{"used": 123, "allocation": {{allocation}}}"""));

        var usage = await stub.Client.GetSpaceUsageAsync();

        usage.Should().BeEquivalentTo(new { Used = 123UL, Allocated = allocated, AllocationLabel = label });
    }

    [Fact]
    public async Task GetCurrentAccount_KeepsEverythingDropboxSays()
    {
        var stub = new DropboxStub((_, _) => DropboxStub.Ok("""
            {"account_id": "dbid:AAH4f99T0taONIb-OurWxbNQ6ywGRopQngc", "email": "someone@example.com", "email_verified": true, "disabled": false,
             "name": {"given_name": "Some", "surname": "One", "familiar_name": "Some", "display_name": "Some One", "abbreviated_name": "SO"},
             "locale": "en", "referral_link": "https://example.com/r", "is_paired": true, "country": "US",
             "profile_photo_url": "https://example.com/p", "account_type": {".tag": "business"},
             "root_info": {".tag": "user", "root_namespace_id": "1", "home_namespace_id": "1"}}
            """));

        var account = await stub.Client.GetCurrentAccountAsync();

        account.Should().BeEquivalentTo(new
        {
            AccountId = "dbid:AAH4f99T0taONIb-OurWxbNQ6ywGRopQngc", DisplayName = "Some One", Email = "someone@example.com",
            EmailVerified = true, ProfilePhotoUrl = "https://example.com/p", Country = "US", Locale = "en",
            AccountType = "business", ReferralLink = "https://example.com/r", IsPaired = true,
        });
    }

    private static string Match(string tag, string metadata) =>
        $"{{\"metadata\": {{\".tag\": \"metadata\", \"metadata\": {metadata}}}, \"match_type\": {{\".tag\": \"{tag}\"}}}}";

    private static HttpResponseMessage Matches(string tag, params string[] paths) =>
        DropboxStub.Ok($"{{\"matches\": [{string.Join(",", paths.Select(p => Match(tag, DropboxStub.File(p))))}], \"has_more\": false}}");

    private static HttpResponseMessage Listing(params string[] paths) =>
        DropboxStub.Ok($"{{\"entries\": [{string.Join(",", paths.Select(p => DropboxStub.File(p)))}], \"cursor\": \"end\", \"has_more\": false}}");
}
