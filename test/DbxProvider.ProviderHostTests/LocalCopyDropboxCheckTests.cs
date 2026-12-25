using DbxProvider.Services.LocalCopy;
using IntelliTect.Dropbox;
using Xunit;

namespace DbxProvider.ProviderHostTests;

/// <summary>
/// The checks that ask Dropbox whether it holds a local file's content. The answer
/// decides whether the local file may be deleted, so "I could not check" must never
/// look like "Dropbox has it".
/// </summary>
public sealed class LocalCopyDropboxCheckTests
{
    private const string Mapped = "/Photos/a.jpg";
    private const string Hash = "aa11";
    private const string OtherHash = "bb22";

    private static DropboxItem Live(string path, string hash, string rev) =>
        new() { Name = path[(path.LastIndexOf('/') + 1)..], Path = path, ContentHash = hash, Rev = rev };

    private static DropboxRevision Version(string rev, string hash) => new() { Rev = rev, ContentHash = hash };

    private static LocalCopyRecord Record(LocalCopyStatus status = LocalCopyStatus.Unknown) =>
        new() { DropboxPath = Mapped, ContentHash = Hash, Status = status };

    private static async Task<LocalCopyRecord> Check(FakeDropboxServiceClient service,
        IReadOnlyDictionary<string, List<string>>? elsewhere = null)
    {
        var record = Record();
        await LocalCopyOperations.CheckDropboxAsync(service, record, elsewhere, CancellationToken.None);
        return record;
    }

    private static Dictionary<string, List<string>> SameContentAt(params string[] paths) =>
        new() { [Hash] = paths.ToList() };

    [Fact]
    public async Task TheSameContentAtTheMappedPath_IsACurrentMatch_AndNoVersionsAreListed()
    {
        var service = new FakeDropboxServiceClient(new[] { Live(Mapped, Hash, "r1") })
        {
            ListRevisionsException = new InvalidOperationException("must not be called"),
        };

        var record = await Check(service, SameContentAt("/Other/a.jpg"));

        Assert.Equal(LocalCopyStatus.MatchedCurrent, record.Status);
        Assert.Equal(("r1", "r1", Hash), (record.MatchedRev, record.CurrentRev, record.CurrentContentHash));
        Assert.False(record.RevisionsChecked);
        Assert.False(record.ElsewhereChecked);
        Assert.Empty(record.Note);
    }

    [Fact]
    public async Task AnOlderVersionWithTheContent_IsARevisionMatch()
    {
        var service = new FakeDropboxServiceClient(new[] { Live(Mapped, OtherHash, "r2") });
        service.RevisionsByPath[Mapped] = new() { Version("r2", OtherHash), Version("r1", Hash) };

        var record = await Check(service);

        Assert.Equal((LocalCopyStatus.MatchedRevision, "r1", "r2"),
            (record.Status, record.MatchedRev, record.CurrentRev));
        Assert.True(record.RevisionsChecked);
        Assert.False(record.RevisionsTruncated);
        Assert.False(record.ElsewhereChecked);
    }

    [Fact]
    public async Task ADeletedFileWithTheContentInItsHistory_HasItsOwnStatus_AndNoCurrentRev()
    {
        var service = new FakeDropboxServiceClient(new[] { Live(Mapped, Hash, "r1") });
        service.MarkDeleted(Mapped);
        service.RevisionsByPath[Mapped] = new() { Version("r1", Hash) };

        var record = await Check(service);

        Assert.Equal((LocalCopyStatus.MatchedDeletedRevision, "r1"), (record.Status, record.MatchedRev));
        Assert.Empty(record.CurrentRev);
        Assert.Empty(record.CurrentContentHash);
    }

    [Fact]
    public async Task NothingAtThePath_IsNotInDropbox_WithoutAskingForVersions()
    {
        var record = await Check(new FakeDropboxServiceClient(Array.Empty<DropboxItem>()));

        Assert.Equal(LocalCopyStatus.NotInDropbox, record.Status);
        Assert.False(record.RevisionsChecked);
    }

    [Fact]
    public async Task AFolderAtThePath_IsNotAMatch_AndIsNoted()
    {
        var service = new FakeDropboxServiceClient(new[]
            { new DropboxItem { Name = "a.jpg", Path = Mapped, IsFolder = true, ContentHash = Hash, Rev = "r1" } });

        var record = await Check(service);

        Assert.Equal(LocalCopyStatus.NotInDropbox, record.Status);
        Assert.Equal("A folder exists at the Dropbox path", record.Note);
        Assert.Empty(record.CurrentRev);
        Assert.False(record.RevisionsChecked);
    }

    [Theory]
    [InlineData(99, false)]
    [InlineData(100, true)]
    public async Task AFullPageOfVersions_IsReportedAsIncomplete(int versions, bool truncated)
    {
        var service = new FakeDropboxServiceClient(new[] { Live(Mapped, OtherHash, "r0") });
        service.RevisionsByPath[Mapped] =
            Enumerable.Range(0, versions).Select(i => Version("r" + i, OtherHash)).ToList();

        var record = await Check(service);

        Assert.Equal(LocalCopyStatus.Differs, record.Status);
        Assert.Equal(truncated, record.RevisionsTruncated);
        Assert.Equal(truncated ? "Only the newest 100 versions were checked" : "", record.Note);
    }

    [Fact]
    public async Task AFailedLookup_IsAnError_NeverNotInDropbox()
    {
        var service = new FakeDropboxServiceClient(Array.Empty<DropboxItem>());
        service.MetadataFailures[Mapped] = new HttpRequestException("connection lost");

        var record = await Check(service);

        Assert.Equal((LocalCopyStatus.Error, "Dropbox check failed: connection lost"), (record.Status, record.Note));
    }

    [Fact]
    public async Task AFailedVersionList_IsAnError_NeverDiffers()
    {
        var service = new FakeDropboxServiceClient(new[] { Live(Mapped, OtherHash, "r2") })
        {
            ListRevisionsException = new HttpRequestException("connection lost"),
        };

        Assert.Equal(LocalCopyStatus.Error, (await Check(service)).Status);

        service.ListRevisionsException = new DropboxPathNotFoundException(Mapped);
        Assert.Equal(LocalCopyStatus.Differs, (await Check(service)).Status);
    }

    [Fact]
    public async Task ACancelledCheck_Stops_InsteadOfRecordingAnError()
    {
        var service = new FakeDropboxServiceClient(new[] { Live(Mapped, Hash, "r1") });
        var record = Record();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LocalCopyOperations.CheckDropboxAsync(
            service, record, null, new CancellationToken(canceled: true)));

        Assert.Equal(LocalCopyStatus.Unknown, record.Status);
    }

    [Fact]
    public async Task AFileElsewhereWithTheContent_IsConfirmedLive_BeforeItCounts()
    {
        // The cache names three files. One is gone and one has changed since.
        var service = new FakeDropboxServiceClient(new[]
        {
            Live("/Changed/a.jpg", OtherHash, "c1"),
            Live("/Real/a.jpg", Hash.ToUpperInvariant(), "e1"),
        });

        var record = await Check(service, SameContentAt("/Gone/a.jpg", "/Changed/a.jpg", "/Real/a.jpg"));

        Assert.Equal((LocalCopyStatus.MatchedElsewhere, "/Real/a.jpg"), (record.Status, record.MatchedPath));
        Assert.Equal(3, record.ElsewhereCount);
        Assert.True(record.ElsewhereChecked);
        Assert.Empty(record.Note);
    }

    [Fact]
    public async Task OnlyThreeFilesElsewhereAreConfirmed_AndTheRestIsNoted()
    {
        var service = new FakeDropboxServiceClient(new[] { Live("/Four/a.jpg", Hash, "e1") });

        var record = await Check(service, SameContentAt("/One/a.jpg", "/Two/a.jpg", "/Three/a.jpg", "/Four/a.jpg"));

        Assert.Equal(LocalCopyStatus.NotInDropbox, record.Status);
        Assert.Empty(record.MatchedPath);
        Assert.Equal("Only 3 of 4 same-content files elsewhere were checked live", record.Note);
    }

    [Fact]
    public async Task TheMappedPathItself_IsNotAFileElsewhere()
    {
        // The cache still says that the mapped file has the content, but it changed.
        var service = new FakeDropboxServiceClient(new[] { Live(Mapped, OtherHash, "r2") });

        var record = await Check(service, SameContentAt(Mapped.ToUpperInvariant()));

        Assert.Equal((LocalCopyStatus.Differs, 0, true),
            (record.Status, record.ElsewhereCount, record.ElsewhereChecked));
    }

    [Theory]
    [InlineData(LocalCopyStatus.MatchedCurrent)]
    [InlineData(LocalCopyStatus.MatchedElsewhere)]
    public async Task BeforeADelete_ALiveFileCounts_OnlyWithTheSameContent(LocalCopyStatus status)
    {
        var path = status == LocalCopyStatus.MatchedCurrent ? Mapped : "/Real/a.jpg";
        var record = Record(status);
        record.MatchedPath = status == LocalCopyStatus.MatchedElsewhere ? path : "";

        var holds = new FakeDropboxServiceClient(new[] { Live(path, Hash, "r7") });
        Assert.Equal($"current file {path} (rev r7)", await Verify(holds, record));

        var changed = new FakeDropboxServiceClient(new[] { Live(path, OtherHash, "r8") });
        Assert.Null(await Verify(changed, record));

        var folder = new FakeDropboxServiceClient(new[]
            { new DropboxItem { Name = "a.jpg", Path = path, IsFolder = true, ContentHash = Hash } });
        Assert.Null(await Verify(folder, record));

        var deleted = new FakeDropboxServiceClient(new[]
            { new DropboxItem { Name = "a.jpg", Path = path, IsDeleted = true, ContentHash = Hash } });
        Assert.Null(await Verify(deleted, record));

        Assert.Null(await Verify(new FakeDropboxServiceClient(Array.Empty<DropboxItem>()), record));
    }

    [Fact]
    public async Task BeforeADelete_AMatchElsewhereWithoutAPath_DoesNotCount()
    {
        var service = new FakeDropboxServiceClient(new[] { Live(Mapped, Hash, "r1") });

        Assert.Null(await Verify(service, Record(LocalCopyStatus.MatchedElsewhere)));
    }

    [Theory]
    [InlineData(LocalCopyStatus.MatchedRevision)]
    [InlineData(LocalCopyStatus.MatchedDeletedRevision)]
    public async Task BeforeADelete_AVersionCounts_OnlyWithTheSameRevAndContent(LocalCopyStatus status)
    {
        var service = new FakeDropboxServiceClient(Array.Empty<DropboxItem>());
        service.RevisionsByPath[Mapped] = new() { Version("r1", Hash), Version("r2", OtherHash) };
        var record = Record(status);

        record.MatchedRev = "r1";
        Assert.Equal($"version r1 of {Mapped} (versions expire)", await Verify(service, record));
        record.MatchedRev = "r2"; // that version holds other content
        Assert.Null(await Verify(service, record));
        record.MatchedRev = "r3"; // expired
        Assert.Null(await Verify(service, record));
        record.MatchedRev = "";
        Assert.Null(await Verify(service, record));
    }

    [Theory]
    [InlineData(LocalCopyStatus.Unknown)]
    [InlineData(LocalCopyStatus.Differs)]
    [InlineData(LocalCopyStatus.NotInDropbox)]
    [InlineData(LocalCopyStatus.Error)]
    public async Task BeforeADelete_AFileThatWasNotMatched_NeverCounts(LocalCopyStatus status)
    {
        var service = new FakeDropboxServiceClient(new[] { Live(Mapped, Hash, "r1") });
        service.RevisionsByPath[Mapped] = new() { Version("r1", Hash) };
        var record = Record(status);
        record.MatchedRev = "r1";
        record.MatchedPath = Mapped;

        Assert.Null(await Verify(service, record));
    }

    [Fact]
    public async Task BeforeADelete_AFailedLookup_IsNotSwallowed()
    {
        var service = new FakeDropboxServiceClient(Array.Empty<DropboxItem>());
        service.MetadataFailures[Mapped] = new HttpRequestException("connection lost");

        await Assert.ThrowsAsync<HttpRequestException>(() => Verify(service, Record(LocalCopyStatus.MatchedCurrent)));
    }

    [Fact]
    public async Task OnlyADifferingFile_CanBeAddedAsAVersion()
    {
        var service = new FakeDropboxServiceClient(new[] { Live(Mapped, Hash, "r1") });

        await Assert.ThrowsAsync<InvalidOperationException>(() => LocalCopyOperations.InsertVersionAsync(
            service, Record(LocalCopyStatus.MatchedCurrent), CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LocalCopyOperations.InsertVersionAsync(
            service, Record(LocalCopyStatus.Differs), new CancellationToken(canceled: true)));

        Assert.Empty(service.VersionUploads);
    }

    private static Task<string?> Verify(FakeDropboxServiceClient service, LocalCopyRecord record) =>
        LocalCopyOperations.VerifyDropboxStillHasAsync(service, record, CancellationToken.None);
}
