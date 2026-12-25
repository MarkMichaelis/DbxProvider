using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dropbox.Api;
using Dropbox.Api.Files;
using FluentAssertions;
using IntelliTect.Dropbox;
using Xunit;

namespace Dbx.Core.UnitTests;

/// <summary>
/// Uploads, existence checks and searches of <see cref="DropboxServiceClient"/>,
/// asserted on the requests that reach Dropbox.
/// </summary>
[Collection(UploadSessionCollection.Name)]
public class DropboxServiceClientFileTests
{
    private static readonly byte[] Content = Enumerable.Range(0, 10).Select(i => (byte)i).ToArray();

    // ---- Uploads ----

    [Fact]
    public async Task Upload_RetriedAfterAServerError_SendsTheWholeFileAgain()
    {
        var stub = new DropboxStub((_, call) => call == 1
            ? DropboxStub.Json(HttpStatusCode.ServiceUnavailable, "busy")
            : DropboxStub.Ok(DropboxStub.File("/a.bin")));

        await stub.Client.UploadAsync("/a.bin", new MemoryStream(Content));

        stub.To("/files/upload").Select(r => r.Body).Should().HaveCount(2).And.AllBeEquivalentTo(Content);
    }

    [Fact]
    public async Task Upload_StartsWhereTheCallerLeftTheStream_AlsoOnARetry()
    {
        var stub = new DropboxStub((_, call) => call == 1
            ? DropboxStub.Json(HttpStatusCode.ServiceUnavailable, "busy")
            : DropboxStub.Ok(DropboxStub.File("/a.bin")));

        await stub.Client.UploadAsync("/a.bin", new MemoryStream(Content) { Position = 4 });

        stub.To("/files/upload").Select(r => r.Body).Should().HaveCount(2).And.AllBeEquivalentTo(Content[4..]);
    }

    [Fact]
    public async Task Upload_LeavesTheCallersStreamOpen()
    {
        var stub = new DropboxStub((_, _) => DropboxStub.Ok(DropboxStub.File("/a.bin")));
        using var content = new MemoryStream(Content);

        await stub.Client.UploadAsync("/a.bin", content);

        content.CanRead.Should().BeTrue();
    }

    [Fact]
    public async Task Upload_OfAStreamThatCannotStartAgain_FailsInsteadOfSendingTheRemainder()
    {
        var stub = new DropboxStub((_, _) => DropboxStub.Json(HttpStatusCode.ServiceUnavailable, "busy"));

        var ex = await Record.ExceptionAsync(() =>
            stub.Client.UploadAsync("/a.bin", new ChoppyStream(Content, 3, canSeek: false)));

        ex.Should().NotBeNull();
        stub.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(3, false)]
    [InlineData(1, true)]
    [InlineData(64, false)]
    public async Task UploadSession_StoresTheWholeFile_WhateverSizeEachReadReturns(int bytesPerRead, bool canSeek)
    {
        using var _ = new SmallSessions(threshold: 0, chunkSize: 4);
        var stub = SessionStub();

        await stub.Client.UploadAsync("/a.bin", new ChoppyStream(Content, bytesPerRead, canSeek));

        stub.Requests.SelectMany(r => r.Body).Should().Equal(Content);
        stub.To("/upload_session/finish").Should().ContainSingle();
    }

    [Fact]
    public async Task UploadSession_SendsEachChunkWithTheOffsetItStartsAt()
    {
        using var _ = new SmallSessions(threshold: 0, chunkSize: 4);
        var stub = SessionStub();

        await stub.Client.UploadAsync("/a.bin", new MemoryStream(Content));

        Offset(stub.To("/append_v2").Single()).Should().Be(4);
        Offset(stub.To("/upload_session/finish").Single()).Should().Be(8);
    }

    [Fact]
    public async Task UploadSession_OfAFileThatFillsItsLastChunk_StoresTheWholeFile()
    {
        using var _ = new SmallSessions(threshold: 0, chunkSize: 5);
        var stub = SessionStub();

        await stub.Client.UploadAsync("/a.bin", new MemoryStream(Content));

        stub.Requests.SelectMany(r => r.Body).Should().Equal(Content);
        stub.To("/append_v2").Should().BeEmpty();
    }

    // ---- Restore ----

    private const string RestoreInProgress = "{\".tag\": \"in_progress\"}";

    [Fact]
    public async Task Restore_WhileDropboxStillWorksOnTheFile_TriesAgain()
    {
        var stub = new DropboxStub((_, n) => n < 4 ? DropboxStub.Error(RestoreInProgress) : DropboxStub.Ok(DropboxStub.File("/a.txt")));

        var item = await stub.Client.RestoreAsync("/a.txt", "0123456789abc");

        item.Path.Should().Be("/a.txt");
        stub.To("files/restore").Should().HaveCount(4);
    }

    [Fact]
    public async Task Restore_ThatNeverEnds_FailsWithDropboxsOwnError()
    {
        var stub = new DropboxStub((_, _) => DropboxStub.Error(RestoreInProgress));

        var act = () => stub.Client.RestoreAsync("/a.txt", "0123456789abc");

        (await act.Should().ThrowAsync<ApiException<RestoreError>>()).Which.ErrorResponse.IsInProgress.Should().BeTrue();
        stub.To("files/restore").Should().HaveCount(8);
    }

    [Fact]
    public async Task Restore_WithARateLimitInBetween_DoesNotStartItsWaitsAgain()
    {
        var stub = new DropboxStub((_, n) => n == 5
            ? RateLimited()
            : DropboxStub.Error(RestoreInProgress));

        var act = () => stub.Client.RestoreAsync("/a.txt", "0123456789abc");

        await act.Should().ThrowAsync<ApiException<RestoreError>>();
        stub.To("files/restore").Should().HaveCount(9); // The 8 of a restore that never ends, and the rate limit.
    }

    [Fact]
    public async Task Restore_WithARateLimitInBetween_KeepsOneTimeLimitForAllWaits()
    {
        var saved = Environment.GetEnvironmentVariable("DBX_RETRY_MAX_ELAPSED_SECONDS");
        Environment.SetEnvironmentVariable("DBX_RETRY_MAX_ELAPSED_SECONDS", "2");
        try
        {
            var stub = new DropboxStub((_, n) =>
            {
                if (n == 1) return DropboxStub.Error(RestoreInProgress);
                Thread.Sleep(1200); // The limit counts real time. One more wait of a second does not fit in it.
                return RateLimited();
            });

            var act = () => stub.Client.RestoreAsync("/a.txt", "0123456789abc");

            await act.Should().ThrowAsync<RetryBudgetExhaustedException>();
            stub.To("files/restore").Should().HaveCount(2);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DBX_RETRY_MAX_ELAPSED_SECONDS", saved);
        }
    }

    private static HttpResponseMessage RateLimited() => DropboxStub.Json((HttpStatusCode)429,
        "{\"error_summary\": \"too_many_requests/..\", \"error\": {\"reason\": {\".tag\": \"too_many_requests\"}, \"retry_after\": 1}}");

    [Fact]
    public async Task Restore_OfAnInvalidRevision_IsNotTriedAgain()
    {
        var stub = new DropboxStub((_, _) => DropboxStub.Error("{\".tag\": \"invalid_revision\"}"));

        var act = () => stub.Client.RestoreAsync("/a.txt", "0123456789abc");

        await act.Should().ThrowAsync<ApiException<RestoreError>>();
        stub.To("files/restore").Should().HaveCount(1);
    }

    // ---- Existence ----

    /// <summary>The cached folder listing asks for changes, so a folder deleted elsewhere fails there.</summary>
    [Theory]
    [InlineData("not_found", true)]
    [InlineData("not_folder", true)]
    [InlineData("restricted_content", false)]
    public async Task IsNoFolder_UnderstandsTheErrorOfAContinuedListing(string error, bool expected)
    {
        var stub = new DropboxStub((_, _) => DropboxStub.Error(DropboxStub.PathError(error)));

        var act = () => stub.Client.ListFolderContinueRawAsync("cursor");

        DropboxServiceClient.IsNoFolder((await act.Should().ThrowAsync<Exception>()).Which).Should().Be(expected);
    }

    [Fact]
    public async Task ItemExists_WhenDropboxHasTheItem_IsTrue()
    {
        var stub = new DropboxStub((_, _) => DropboxStub.Ok(DropboxStub.File("/a.txt")));

        (await stub.Client.ItemExistsAsync("/a.txt")).Should().BeTrue();
    }

    [Theory]
    [InlineData("not_found")]
    [InlineData("malformed_path")] // No item can have a name that Dropbox does not allow.
    [InlineData("not_folder")] // A path below a file.
    public async Task ItemExists_WhenNothingCanBeThere_IsFalse(string error)
    {
        var stub = new DropboxStub((_, _) => DropboxStub.Error(DropboxStub.PathError(error)));

        (await stub.Client.ItemExistsAsync("/a.txt")).Should().BeFalse();
    }

    [Fact]
    public async Task ItemExists_WhenDropboxDoesNotSay_Fails()
    {
        var stub = new DropboxStub((_, _) => DropboxStub.Error(DropboxStub.PathError("restricted_content")));

        var ex = await Record.ExceptionAsync(() => stub.Client.ItemExistsAsync("/a.txt"));

        ex.Should().NotBeNull("a caller that hears \"missing\" may write over the file");
    }

    // ---- Search ----

    [Fact]
    public async Task Search_NeverReturnsMoreThanMaxResults()
    {
        var stub = new DropboxStub((r, _) => SearchPage(hasMore: true, "/a1.txt", "/a2.txt"));

        var found = await stub.Client.SearchAsync("a", maxResults: 3);

        found.Select(f => f.Item!.Name).Should().Equal("a1.txt", "a2.txt", "a1.txt");
    }

    [Fact]
    public async Task SearchByFilename_KeepsLookingUntilAMatchFitsThePattern()
    {
        // Dropbox matches the start of a word, so its first hits need not fit the pattern.
        var stub = new DropboxStub((r, _) => r.Path.EndsWith("continue_v2", StringComparison.Ordinal)
            ? SearchPage(hasMore: false, "/report.docx", "/other/report.docx")
            : SearchPage(hasMore: true, "/report-old.docx"));

        var found = await stub.Client.SearchByFilenameAsync("report.docx", maxResults: 1);

        found.Select(f => f.Path).Should().Equal("/report.docx");
    }

    [Theory]
    [InlineData(5000, 1000)] // Dropbox refuses a page of more than 1000.
    [InlineData(20, 20)]
    public async Task Search_AsksForAPageSizeThatDropboxAccepts(int maxResults, int expected)
    {
        var stub = new DropboxStub((_, _) => SearchPage(hasMore: false));

        await stub.Client.SearchAsync("a", maxResults: maxResults);

        using var sent = JsonDocument.Parse(stub.Requests.Single().Text);
        sent.RootElement.GetProperty("options").GetProperty("max_results").GetInt32().Should().Be(expected);
    }

    // ---- Members ----

    [Fact]
    public async Task ListFolderMembers_ReadsEveryPage()
    {
        var stub = new DropboxStub((r, _) => r.Path.EndsWith("/continue", StringComparison.Ordinal)
            ? Members(cursor: null, "b@example.com")
            : Members(cursor: "next", "a@example.com"));

        var members = await stub.Client.ListFolderMembersAsync("123");

        members.Select(m => m.Email).Should().Equal("a@example.com", "b@example.com");
        stub.To("/list_folder_members/continue").Single().Text.Should().Contain("next");
    }

    [Fact]
    public async Task ListFileMembers_ReadsEveryPage()
    {
        var stub = new DropboxStub((r, _) => r.Path.EndsWith("/continue", StringComparison.Ordinal)
            ? Members(cursor: null, "b@example.com")
            : Members(cursor: "next", "a@example.com"));

        var members = await stub.Client.ListFileMembersAsync("/a.txt");

        members.Select(m => m.Email).Should().Equal("a@example.com", "b@example.com");
        stub.To("/list_file_members/continue").Single().Text.Should().Contain("next");
    }

    private static System.Net.Http.HttpResponseMessage Members(string? cursor, string email) =>
        DropboxStub.Ok(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["users"] = new[]
            {
                new Dictionary<string, object>
                {
                    ["access_type"] = new Dictionary<string, object> { [".tag"] = "viewer" },
                    ["user"] = new
                    {
                        account_id = "dbid:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                        email,
                        display_name = email,
                        same_team = false,
                    },
                    ["is_inherited"] = false,
                },
            },
            ["groups"] = Array.Empty<object>(),
            ["invitees"] = Array.Empty<object>(),
            ["cursor"] = cursor ?? "",
        }));

    private static System.Net.Http.HttpResponseMessage SearchPage(bool hasMore, params string[] paths)
    {
        var matches = paths.Select(p =>
            $"{{\"metadata\": {{\".tag\": \"metadata\", \"metadata\": {DropboxStub.File(p)}}}, \"match_type\": {{\".tag\": \"filename\"}}}}");
        return DropboxStub.Ok(
            $"{{\"matches\": [{string.Join(",", matches)}], \"has_more\": {(hasMore ? "true, \"cursor\": \"next\"" : "false")}}}");
    }

    private static DropboxStub SessionStub() => new((r, _) =>
        r.Path.EndsWith("/start", StringComparison.Ordinal) ? DropboxStub.Ok("{\"session_id\": \"s1\"}")
        : r.Path.EndsWith("/append_v2", StringComparison.Ordinal) ? DropboxStub.Ok("null")
        : DropboxStub.Ok(DropboxStub.File("/a.bin")));

    private static int Offset(DropboxStub.Request request)
    {
        using var arg = JsonDocument.Parse(request.Arg!);
        return arg.RootElement.GetProperty("cursor").GetProperty("offset").GetInt32();
    }

    /// <summary>Makes a small file go through an upload session, until disposed.</summary>
    private sealed class SmallSessions : IDisposable
    {
        public SmallSessions(long threshold, int chunkSize)
        {
            DropboxServiceClient.UploadSessionThresholdOverride = threshold;
            DropboxServiceClient.UploadSessionChunkSizeOverride = chunkSize;
        }

        public void Dispose()
        {
            DropboxServiceClient.UploadSessionThresholdOverride = null;
            DropboxServiceClient.UploadSessionChunkSizeOverride = null;
        }
    }

    /// <summary>Returns at most a few bytes for each read, as a network stream may.</summary>
    private sealed class ChoppyStream : MemoryStream
    {
        private readonly int _bytesPerRead;
        private readonly bool _canSeek;

        public ChoppyStream(byte[] content, int bytesPerRead, bool canSeek) : base(content)
        {
            _bytesPerRead = bytesPerRead;
            _canSeek = canSeek;
        }

        public override bool CanSeek => _canSeek;

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer, offset, Math.Min(count, _bytesPerRead)));
    }
}

/// <summary>The upload session sizes and the retry time limit are process-wide, so nothing runs beside a test that changes them.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public class UploadSessionCollection
{
    public const string Name = "Upload session sizes";
}
