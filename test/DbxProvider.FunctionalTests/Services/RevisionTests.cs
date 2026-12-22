using System.Text;
using DbxProvider.FunctionalTests.Infrastructure;
using IntelliTect.Dropbox;
using Xunit;

namespace DbxProvider.FunctionalTests.Services;

[Collection("Dropbox")]
public class RevisionTests
{
    private readonly DropboxFixture _fixture;
    public RevisionTests(DropboxFixture fixture) => _fixture = fixture;

    [SkippableFact]
    public async Task ListRevisions_Restore_RoundTrip()
    {
        TestSkip.IfUnavailable(_fixture);
        var svc = _fixture.Service!;
        var folder = await _fixture.NewTestFolderAsync(nameof(ListRevisions_Restore_RoundTrip));
        try
        {
            var path = $"{folder}/rev.txt";
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("v1")))
                await svc.UploadAsync(path, ms);
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("v2 modified")))
                await svc.UploadAsync(path, ms);

            var revisions = await svc.ListRevisionsAsync(path, limit: 10);
            Assert.True(revisions.Count >= 1);

            var oldest = revisions[^1];
            var restored = await svc.RestoreAsync(path, oldest.Rev);
            Assert.Equal("rev.txt", restored.Name);
        }
        finally
        {
            try { await svc.DeleteAsync(folder); } catch { }
        }
    }

    /// <summary>Id mode must return versions written before a move; path mode
    /// sees only the history at the new path. Also proves a rev: path downloads
    /// an exact older version without restoring it.</summary>
    [SkippableFact]
    public async Task ListRevisions_IdMode_FollowsMove_AndRevDownloadReadsOldVersion()
    {
        TestSkip.IfUnavailable(_fixture);
        var svc = _fixture.Service!;
        var folder = await _fixture.NewTestFolderAsync(nameof(ListRevisions_IdMode_FollowsMove_AndRevDownloadReadsOldVersion));
        try
        {
            var before = $"{folder}/before.txt";
            var after = $"{folder}/after.txt";
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("v1")))
                await svc.UploadAsync(before, ms);
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("v2")))
                await svc.UploadAsync(before, ms);
            var moved = await svc.MoveBatchAsync(new[] { (before, after) });
            Assert.Empty(moved.Failures);

            var byId = await svc.ListRevisionsAsync(after, 100, RevisionListMode.Id);
            Assert.True(byId.Count >= 2, $"id mode returned {byId.Count} revisions");

            // ServerModified has one-second precision, so both uploads can carry the same time.
            // Dropbox lists the newest first: reverse, so that a tie resolves to the older revision.
            var oldest = Enumerable.Reverse(byId).OrderBy(r => r.ServerModified).First();
            var bytes = await svc.DownloadBytesAsync("rev:" + oldest.Rev);
            Assert.Equal("v1", Encoding.UTF8.GetString(bytes));

            var afterDownload = await svc.ListRevisionsAsync(after, 100, RevisionListMode.Id);
            Assert.Equal(byId.Count, afterDownload.Count); // reading added no history entry
        }
        finally
        {
            try { await svc.DeleteAsync(folder); } catch { }
        }
    }

    /// <summary>A deleted file has no id; id mode falls back to path-mode history.</summary>
    [SkippableFact]
    public async Task ListRevisions_IdMode_DeletedFile_FallsBackToPathHistory()
    {
        TestSkip.IfUnavailable(_fixture);
        var svc = _fixture.Service!;
        var folder = await _fixture.NewTestFolderAsync(nameof(ListRevisions_IdMode_DeletedFile_FallsBackToPathHistory));
        try
        {
            var path = $"{folder}/gone.txt";
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("v1")))
                await svc.UploadAsync(path, ms);
            await svc.DeleteAsync(path);

            var revisions = await svc.ListRevisionsAsync(path, 10, RevisionListMode.Id);
            Assert.NotEmpty(revisions);
        }
        finally
        {
            try { await svc.DeleteAsync(folder); } catch { }
        }
    }
}
