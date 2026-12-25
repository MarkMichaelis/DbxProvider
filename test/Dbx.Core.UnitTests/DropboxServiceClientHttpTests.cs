using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dropbox.Api;
using FluentAssertions;
using IntelliTect.Dropbox;
using Xunit;

namespace Dbx.Core.UnitTests;

/// <summary>
/// Drives <see cref="DropboxServiceClient"/> through the real Dropbox SDK against a
/// stubbed HTTP endpoint, so the tests see the exceptions and request shapes the
/// SDK really produces: "path not found" is recognized only when Dropbox says so,
/// and a version upload is sent in update-if-rev mode and resent whole on retry.
/// </summary>
[Collection(UploadSessionCollection.Name)]
public class DropboxServiceClientHttpTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _respond;
        public List<(string Path, string? Arg, byte[] Body)> Requests { get; } = new();

        public StubHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) => _respond = respond;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var arg = request.Headers.TryGetValues("Dropbox-API-Arg", out var values) ? values.First() : null;
            var body = request.Content == null ? Array.Empty<byte>() : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            Requests.Add((request.RequestUri!.AbsolutePath, arg, body));
            return _respond(request, Requests.Count(r => r.Path == request.RequestUri!.AbsolutePath));
        }
    }

    private sealed class NoDelay : IDelay
    {
        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static DropboxServiceClient Client(StubHandler handler)
    {
        var config = new DropboxClientConfig("DbxProviderTests") { HttpClient = new HttpClient(handler), MaxRetriesOnError = 0 };
        var client = new DropboxServiceClient(new DropboxClient("test-token", config));
        client.SetDelay(new NoDelay());
        return client;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private const string PathNotFound =
        "{\"error_summary\": \"path/not_found/..\", \"error\": {\".tag\": \"path\", \"path\": {\".tag\": \"not_found\"}}}";

    [Fact]
    public async Task GetMetadata_WhenDropboxSaysPathNotFound_IsPathNotFound()
    {
        var client = Client(new StubHandler((_, _) => Json(HttpStatusCode.Conflict, PathNotFound)));

        var ex = await Record.ExceptionAsync(() => client.GetMetadataAsync("/missing.txt"));

        ex.Should().NotBeNull();
        DropboxServiceClient.IsPathNotFound(ex).Should().BeTrue();
    }

    [Fact]
    public async Task ListRevisions_WhenDropboxSaysPathNotFound_IsPathNotFound()
    {
        var client = Client(new StubHandler((_, _) => Json(HttpStatusCode.Conflict, PathNotFound)));

        var ex = await Record.ExceptionAsync(() => client.ListRevisionsAsync("/missing.txt", 100));

        ex.Should().NotBeNull();
        DropboxServiceClient.IsPathNotFound(ex).Should().BeTrue();
    }

    [Fact]
    public async Task GetMetadata_OtherPathError_IsNotPathNotFound()
    {
        const string restricted =
            "{\"error_summary\": \"path/restricted_content/..\", \"error\": {\".tag\": \"path\", \"path\": {\".tag\": \"restricted_content\"}}}";
        var client = Client(new StubHandler((_, _) => Json(HttpStatusCode.Conflict, restricted)));

        var ex = await Record.ExceptionAsync(() => client.GetMetadataAsync("/blocked.txt"));

        ex.Should().NotBeNull();
        DropboxServiceClient.IsPathNotFound(ex).Should().BeFalse();
    }

    [Fact]
    public void IsPathNotFound_PlainFileNotFound_IsNotAbsenceInDropbox()
    {
        // For example a missing assembly or local file: not evidence that Dropbox lacks the path.
        DropboxServiceClient.IsPathNotFound(new FileNotFoundException("Could not load file or assembly")).Should().BeFalse();
        DropboxServiceClient.IsPathNotFound(new HttpRequestException("connection reset")).Should().BeFalse();
        DropboxServiceClient.IsPathNotFound(null).Should().BeFalse();
    }

    [Fact]
    public void IsPathNotFound_DropboxPathNotFoundException_IsTrue_EvenWhenWrapped()
    {
        DropboxServiceClient.IsPathNotFound(new DropboxPathNotFoundException("/x")).Should().BeTrue();
        DropboxServiceClient.IsPathNotFound(new AggregateException(new DropboxPathNotFoundException("/x"))).Should().BeTrue();
    }

    private const string Rev = "0123456789abc";

    private static string UploadedMetadata(int size, string hash) =>
        "{\"name\": \"a.txt\", \"id\": \"id:abc123\", \"client_modified\": \"2019-05-06T07:08:09Z\", " +
        "\"server_modified\": \"2026-12-14T10:00:00Z\", \"rev\": \"0fedcba98765\", \"size\": " + size + ", " +
        "\"path_lower\": \"/a.txt\", \"path_display\": \"/a.txt\", \"content_hash\": \"" + hash + "\"}";

    [Fact]
    public async Task UploadVersion_SendsUpdateIfRevMode_StrictConflict_Mute_ClientModified_AndContentHash()
    {
        var bytes = Encoding.UTF8.GetBytes("local content");
        var hash = DropboxContentHasher.Compute(new MemoryStream(bytes));
        var handler = new StubHandler((_, _) => Json(HttpStatusCode.OK, UploadedMetadata(bytes.Length, hash)));
        var client = Client(handler);

        var item = await client.UploadVersionAsync("/a.txt", new MemoryStream(bytes), Rev,
            new DateTime(2019, 5, 6, 7, 8, 9, 750, DateTimeKind.Utc), hash);

        item.ContentHash.Should().Be(hash);
        var upload = handler.Requests.Single(r => r.Path == "/2/files/upload");
        upload.Body.Should().Equal(bytes);
        using var arg = JsonDocument.Parse(upload.Arg!);
        var root = arg.RootElement;
        root.GetProperty("path").GetString().Should().Be("/a.txt");
        root.GetProperty("mode").GetProperty(".tag").GetString().Should().Be("update");
        root.GetProperty("mode").GetProperty("update").GetString().Should().Be(Rev);
        root.GetProperty("strict_conflict").GetBoolean().Should().BeTrue("a file changed since the check must be rejected, not overwritten");
        root.GetProperty("autorename").GetBoolean().Should().BeFalse();
        root.GetProperty("mute").GetBoolean().Should().BeTrue();
        root.GetProperty("client_modified").GetString().Should().Be("2019-05-06T07:08:09Z", "Dropbox keeps whole seconds");
        root.GetProperty("content_hash").GetString().Should().Be(hash);
    }

    [Fact]
    public async Task UploadVersion_RetriedAfterARateLimit_ResendsTheWholeFile()
    {
        var bytes = Encoding.UTF8.GetBytes("resend me whole");
        var hash = DropboxContentHasher.Compute(new MemoryStream(bytes));
        var handler = new StubHandler((_, attempt) => attempt == 1
            ? new HttpResponseMessage((HttpStatusCode)429)
            {
                Content = new StringContent(
                    "{\"error_summary\": \"too_many_requests/..\", \"error\": {\"reason\": {\".tag\": \"too_many_requests\"}, \"retry_after\": 1}}",
                    Encoding.UTF8, "application/json"),
                Headers = { { "Retry-After", "1" } },
            }
            : Json(HttpStatusCode.OK, UploadedMetadata(bytes.Length, hash)));
        var client = Client(handler);

        await client.UploadVersionAsync("/a.txt", new MemoryStream(bytes), Rev, DateTime.UtcNow, hash);

        var uploads = handler.Requests.Where(r => r.Path == "/2/files/upload").ToList();
        uploads.Should().HaveCount(2);
        uploads[1].Body.Should().Equal(bytes, "a retried attempt must send the file from the start");
    }

    [Fact]
    public async Task ListFolderContinueRawAsync_SamePathTwiceInOnePage_KeepsTheLastState()
    {
        const string File = "{{\".tag\": \"file\", \"name\": \"{0}\", \"id\": \"id:aaaaaaaaaa\", \"path_lower\": \"{1}\", " +
            "\"path_display\": \"{1}\", \"client_modified\": \"2026-01-01T00:00:00Z\", " +
            "\"server_modified\": \"2026-01-01T00:00:00Z\", \"rev\": \"a1c10ce0dd78\", \"size\": 1}}";
        const string Deleted = "{{\".tag\": \"deleted\", \"name\": \"{0}\", \"path_lower\": \"{1}\", \"path_display\": \"{1}\"}}";
        var entries = string.Join(",",
            string.Format(File, "old.txt", "/gone/old.txt"),
            string.Format(File, "keep.txt", "/gone2/keep.txt"),
            string.Format(Deleted, "gone", "/gone"),
            string.Format(Deleted, "back.txt", "/back.txt"),
            string.Format(File, "back.txt", "/back.txt"));
        var handler = new StubHandler((_, _) => Json(HttpStatusCode.OK,
            $"{{\"entries\": [{entries}], \"cursor\": \"next\", \"has_more\": false}}"));

        var delta = await Client(handler).ListFolderContinueRawAsync("start");

        delta.Removes.Should().Equal("/gone", "/back.txt");
        delta.AddsOrUpdates.Select(i => i.Path).Should().Equal("/gone2/keep.txt", "/back.txt");
        delta.NewCursor.Should().Be("next");
    }
}
