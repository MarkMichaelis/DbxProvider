using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dropbox.Api;
using FluentAssertions;
using IntelliTect.Dropbox;
using Xunit;

namespace Dbx.Core.UnitTests;

/// <summary>
/// Batch copy, move and delete through the real Dropbox SDK against a stand-in for
/// the server. A temporary error while the client waits for a job must not start the
/// job again, and each failure must carry the reason that Dropbox gave.
/// </summary>
public class DropboxServiceClientBatchTests
{
    private const string Job = """{".tag":"async_job_id","async_job_id":"job1"}""";
    private const string InProgress = """{".tag":"in_progress"}""";
    private const string Deleted = """{".tag":"success","metadata":{".tag":"file","name":"x","id":"id:x","client_modified":"2020-01-01T00:00:00Z","server_modified":"2020-01-01T00:00:00Z","rev":"0123456789abc","size":1}}""";
    private const string DeleteNotFound = """{".tag":"failure","failure":{".tag":"path_lookup","path_lookup":{".tag":"not_found"}}}""";

    /// <summary>Answers each request with the next reply queued for its path; the last one repeats.</summary>
    private sealed class FakeServer : HttpMessageHandler
    {
        private readonly Dictionary<string, Queue<(HttpStatusCode Status, string Body)>> _replies = new();
        public List<(string Path, string Body)> Requests { get; } = new();

        public FakeServer Reply(string path, params string[] bodies)
        {
            foreach (var body in bodies) Add(path, HttpStatusCode.OK, body);
            return this;
        }

        public FakeServer Busy(string path)
        {
            Add(path, HttpStatusCode.ServiceUnavailable, "");
            return this;
        }

        private void Add(string path, HttpStatusCode status, string body)
        {
            if (!_replies.TryGetValue(path, out var queue)) _replies[path] = queue = new();
            queue.Enqueue((status, body));
        }

        public int Count(string path) => Requests.Count(r => r.Path == path);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.Replace("/2/files/", "");
            Requests.Add((path, await request.Content!.ReadAsStringAsync(cancellationToken)));
            var queue = _replies[path];
            var (status, body) = queue.Count > 1 ? queue.Dequeue() : queue.Peek();
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class NoDelay : IDelay
    {
        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static DropboxServiceClient Client(FakeServer server)
    {
        var config = new DropboxClientConfig("DbxProviderTests") { HttpClient = new HttpClient(server), MaxRetriesOnError = 0 };
        var client = new DropboxServiceClient(new DropboxClient("test-token", config));
        client.SetDelay(new NoDelay());
        return client;
    }

    private static string Complete(params string[] entries) =>
        """{".tag":"complete","entries":[""" + string.Join(",", entries) + "]}";

    private static string RelocatedFile(string path) =>
        """{".tag":"success","success":{".tag":"file","name":"n","id":"id:1","client_modified":"2020-01-02T00:00:00Z","server_modified":"2020-01-03T00:00:00Z","rev":"0123456789abc","size":3,"path_display":" """.TrimEnd() + path + "\"}}";

    private static string RelocationFailure(string error) => """{".tag":"failure","failure":""" + error + "}";

    private static Task<DropboxBatchRelocationResult> Relocate(DropboxServiceClient client, string kind, params (string, string)[] entries) =>
        kind == "copy" ? client.CopyBatchAsync(entries) : client.MoveBatchAsync(entries);

    [Theory]
    [InlineData("copy")]
    [InlineData("move")]
    public async Task Relocation_TemporaryErrorWhileWaiting_AsksAgainButSubmitsOnce(string kind)
    {
        var server = new FakeServer().Reply($"{kind}_batch_v2", Job)
            .Reply($"{kind}_batch/check_v2", InProgress).Busy($"{kind}_batch/check_v2")
            .Reply($"{kind}_batch/check_v2", Complete(RelocatedFile("/b")));

        var result = await Relocate(Client(server), kind, (@"\a", @"\b"));

        result.Failures.Should().BeEmpty();
        result.Items.Should().ContainSingle().Which.Path.Should().Be("/b");
        server.Count($"{kind}_batch_v2").Should().Be(1, "a second job would fail for the files that the first one moved");
        server.Count($"{kind}_batch/check_v2").Should().Be(3);
        server.Requests[0].Body.Should().Contain("\"from_path\":\"/a\"").And.Contain("\"to_path\":\"/b\"");
        server.Requests.Skip(1).Should().OnlyContain(r => r.Body.Contains("job1"));
    }

    [Theory]
    [InlineData("copy")]
    [InlineData("move")]
    public async Task Relocation_FinishedAtOnce_ReportsEachFileWithDropboxsReason(string kind)
    {
        var server = new FakeServer().Reply($"{kind}_batch_v2", Complete(
            RelocationFailure("""{".tag":"relocation_error","relocation_error":{".tag":"to","to":{".tag":"conflict","conflict":{".tag":"file"}}}}"""),
            RelocatedFile("/d"),
            RelocationFailure("""{".tag":"relocation_error","relocation_error":{".tag":"from_lookup","from_lookup":{".tag":"not_found"}}}"""),
            RelocationFailure("""{".tag":"relocation_error","relocation_error":{".tag":"too_many_files"}}"""),
            RelocationFailure("""{".tag":"internal_error"}"""),
            RelocationFailure("""{".tag":"too_many_write_operations"}""")));

        var result = await Relocate(Client(server), kind,
            ("/a", "/b"), ("/c", "/d"), ("/e", "/f"), ("/g", "/h"), ("/i", "/j"), ("/k", "/l"));

        result.Items.Select(i => i.Path).Should().Equal("/d");
        result.Failures.Select(f => (f.FromPath, f.ToPath, f.Reason)).Should().Equal(
            ("/a", "/b", "to/conflict/file"),
            ("/e", "/f", "from_lookup/not_found"),
            ("/g", "/h", "too_many_files"),
            ("/i", "/j", "internal error"),
            ("/k", "/l", "too many write operations"));
    }

    [Fact]
    public async Task Delete_SubmittedAgain_CountsFilesThatAreGoneAsDeleted()
    {
        var server = new FakeServer().Reply("delete_batch", Job, Complete(DeleteNotFound, Deleted))
            .Busy("delete_batch/check");
        var processed = 0;

        var failures = await Client(server).DeleteBatchAsync(new[] { "/a", "/b" }, n => processed += n);

        failures.Should().BeEmpty("the first attempt deleted /a");
        processed.Should().Be(2);
    }

    [Fact]
    public async Task Delete_FileThatNeverExisted_IsAFailure()
    {
        var server = new FakeServer().Reply("delete_batch", Complete(DeleteNotFound, Deleted));

        var failures = await Client(server).DeleteBatchAsync(new[] { "/a", "/b" });

        failures.Select(f => (f.Path, f.Reason)).Should().Equal(("/a", "path not found"));
        server.Count("delete_batch").Should().Be(1);
    }

    [Fact]
    public async Task Delete_BusyFileAndForbiddenFile_RepeatsOnlyTheBusyOne()
    {
        var server = new FakeServer().Reply("delete_batch", Job, Complete(Deleted))
            .Reply("delete_batch/check", InProgress, Complete(
                Deleted,
                """{".tag":"failure","failure":{".tag":"path_write","path_write":{".tag":"too_many_write_operations"}}}""",
                """{".tag":"failure","failure":{".tag":"path_write","path_write":{".tag":"no_write_permission"}}}"""));

        var failures = await Client(server).DeleteBatchAsync(new[] { "/a", "/b", "/c" });

        failures.Select(f => (f.Path, f.Reason)).Should().Equal(("/c", "path_write/no_write_permission"));
        var submissions = server.Requests.Where(r => r.Path == "delete_batch").Select(r => r.Body).ToList();
        submissions.Should().HaveCount(2);
        submissions[1].Should().Contain("\"/b\"").And.NotContain("\"/a\"").And.NotContain("\"/c\"");
    }

    [Fact]
    public async Task Delete_JobFails_IsSubmittedAgain()
    {
        var server = new FakeServer().Reply("delete_batch", Job, Complete(Deleted))
            .Reply("delete_batch/check", """{".tag":"failed","failed":{".tag":"too_many_write_operations"}}""");

        (await Client(server).DeleteBatchAsync(new[] { "/a" })).Should().BeEmpty();

        server.Count("delete_batch").Should().Be(2);
    }
}
