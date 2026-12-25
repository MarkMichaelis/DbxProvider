using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dropbox.Api;
using IntelliTect.Dropbox;

namespace Dbx.Core.UnitTests;

/// <summary>
/// A stubbed Dropbox HTTP endpoint behind the real Dropbox SDK. It records every
/// request, so a test can assert what Dropbox would have received.
/// </summary>
internal sealed class DropboxStub : HttpMessageHandler
{
    internal sealed record Request(string Path, string? Arg, byte[] Body)
    {
        /// <summary>The body as text, which is where the RPC endpoints carry their arguments.</summary>
        public string Text => Encoding.UTF8.GetString(Body);
    }

    private readonly Func<Request, int, HttpResponseMessage> _respond;

    /// <param name="respond">Receives the request, and how many requests its path has had, this one included.</param>
    public DropboxStub(Func<Request, int, HttpResponseMessage> respond)
    {
        _respond = respond;
        var config = new DropboxClientConfig("DbxProviderTests") { HttpClient = new HttpClient(this), MaxRetriesOnError = 0 };
        Client = new DropboxServiceClient(new DropboxClient("test-token", config));
        Client.SetDelay(new NoDelay());
    }

    public DropboxServiceClient Client { get; }

    public List<Request> Requests { get; } = new();

    public IEnumerable<Request> To(string pathEnd) =>
        Requests.Where(r => r.Path.EndsWith(pathEnd, StringComparison.Ordinal));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var arg = request.Headers.TryGetValues("Dropbox-API-Arg", out var values) ? values.First() : null;
        var body = request.Content == null ? Array.Empty<byte>() : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var recorded = new Request(request.RequestUri!.AbsolutePath, arg, body);
        Requests.Add(recorded);
        return _respond(recorded, Requests.Count(r => r.Path == recorded.Path));
    }

    public static HttpResponseMessage Ok(string json) => Json(HttpStatusCode.OK, json);

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>An endpoint error (HTTP 409) whose error value is <paramref name="errorJson"/>.</summary>
    public static HttpResponseMessage Error(string errorJson) =>
        Json(HttpStatusCode.Conflict, $"{{\"error_summary\": \"stub/..\", \"error\": {errorJson}}}");

    public static string PathError(string tag) => $"{{\".tag\": \"path\", \"path\": {{\".tag\": \"{tag}\"}}}}";

    /// <summary>File metadata as Dropbox returns it, with a <c>.tag</c> so it also fits a Metadata union.</summary>
    public static string File(string path, int size = 1) => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        [".tag"] = "file",
        ["name"] = path[(path.LastIndexOf('/') + 1)..],
        ["id"] = "id:aaaaaaaaaaaaaaaaaaaa",
        ["path_lower"] = path.ToLowerInvariant(),
        ["path_display"] = path,
        ["client_modified"] = "2024-01-02T03:04:05Z",
        ["server_modified"] = "2024-01-02T03:04:05Z",
        ["rev"] = "0123456789abc",
        ["size"] = size,
        ["is_downloadable"] = true,
    });

    private sealed class NoDelay : IDelay
    {
        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
