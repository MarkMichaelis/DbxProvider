using DbxProvider.Services.LocalCopy;
using IntelliTect.Dropbox;
using Xunit;

namespace DbxProvider.UnitTests;

/// <summary>Classification precedence and manifest round-trip.</summary>
public class LocalCopyClassifierAndManifestTests
{
    private const string H = "aaaa";
    private static DropboxItem Live(string hash, string rev = "r-cur") =>
        new() { Path = "/p/f.jpg", Name = "f.jpg", ContentHash = hash, Rev = rev };
    private static List<DropboxRevision> Revs(params (string rev, string hash)[] r) =>
        r.Select(x => new DropboxRevision { Rev = x.rev, ContentHash = x.hash }).ToList();

    [Fact]
    public void ANewRecord_IsUnknown_AndNeverCountsAsMatched()
    {
        var record = new LocalCopyRecord();

        Assert.Equal(LocalCopyStatus.Unknown, record.Status);
        Assert.False(record.IsMatched);
        Assert.False(record.HasDefiniteResult);
    }

    [Fact]
    public void EveryVerdictIsAMatch_IgnoresErrorsAndSkips_ButNeedsAtLeastOneVerdict()
    {
        LocalCopyRecord R(LocalCopyStatus s) => new() { Status = s };

        Assert.True(LocalCopyRecord.EveryVerdictIsAMatch(
            new[] { R(LocalCopyStatus.MatchedCurrent), R(LocalCopyStatus.Error), R(LocalCopyStatus.Skipped) }, out var n));
        Assert.Equal(1, n);
        Assert.False(LocalCopyRecord.EveryVerdictIsAMatch(
            new[] { R(LocalCopyStatus.MatchedCurrent), R(LocalCopyStatus.NotInDropbox) }, out _));
        Assert.False(LocalCopyRecord.EveryVerdictIsAMatch(
            new[] { R(LocalCopyStatus.Error), R(LocalCopyStatus.Skipped) }, out _));
    }

    [Fact]
    public void CurrentMatch_WinsOverEverything()
    {
        var (status, rev) = LocalCopyClassifier.Classify(H, Live(H), Revs(("r1", H)), "/elsewhere/f.jpg");
        Assert.Equal(LocalCopyStatus.MatchedCurrent, status);
        Assert.Equal("r-cur", rev);
    }

    [Fact]
    public void HashComparison_IgnoresCase()
    {
        Assert.Equal(LocalCopyStatus.MatchedCurrent, LocalCopyClassifier.Classify("AAAA", Live(H), null, null).Status);
    }

    [Fact]
    public void ElsewhereMatch_OutranksRevisionMatch_BecauseVersionsExpire()
    {
        var (status, _) = LocalCopyClassifier.Classify(H, Live("bbbb"), Revs(("r1", H)), "/elsewhere/f.jpg");
        Assert.Equal(LocalCopyStatus.MatchedElsewhere, status);
    }

    [Fact]
    public void RevisionMatch_ReportsTheRev()
    {
        var (status, rev) = LocalCopyClassifier.Classify(H, Live("bbbb"), Revs(("r0", "cccc"), ("r1", H)), null);
        Assert.Equal(LocalCopyStatus.MatchedRevision, status);
        Assert.Equal("r1", rev);
    }

    [Fact]
    public void RevisionMatchOnDeletedFile_HasItsOwnStatus()
    {
        var deleted = new DropboxItem { Path = "/p/f.jpg", IsDeleted = true };
        var (status, rev) = LocalCopyClassifier.Classify(H, deleted, Revs(("r1", H)), null);
        Assert.Equal(LocalCopyStatus.MatchedDeletedRevision, status);
        Assert.Equal("r1", rev);
    }

    [Fact]
    public void DifferentLiveFile_AndNoMatch_IsDiffers()
    {
        Assert.Equal(LocalCopyStatus.Differs, LocalCopyClassifier.Classify(H, Live("bbbb"), Revs(("r1", "cccc")), null).Status);
    }

    [Fact]
    public void NothingAtPath_AndNoMatch_IsNotInDropbox()
    {
        Assert.Equal(LocalCopyStatus.NotInDropbox, LocalCopyClassifier.Classify(H, null, null, null).Status);
    }

    [Fact]
    public void FolderAtPath_IsNotTreatedAsALiveFile()
    {
        var folder = new DropboxItem { Path = "/p/f.jpg", IsFolder = true };
        Assert.Equal(LocalCopyStatus.NotInDropbox, LocalCopyClassifier.Classify(H, folder, null, null).Status);
    }

    [Fact]
    public void EmptyHashes_NeverMatch()
    {
        Assert.False(LocalCopyClassifier.SameHash("", ""));
        Assert.Equal(LocalCopyStatus.Differs, LocalCopyClassifier.Classify(H, Live(""), null, null).Status);
    }

    [Fact]
    public void Manifest_RoundTripsEveryColumn_IncludingCommasQuotesAndNewlines()
    {
        var path = Path.Combine(Path.GetTempPath(), "DbxManifest-" + Guid.NewGuid().ToString("N") + ".csv");
        try
        {
            var original = new LocalCopyRecord
            {
                LocalRoot = @"C:\old", LocalPath = @"C:\old\a, b ""c"".jpg", RelativePath = @"a, b ""c"".jpg",
                Length = 123456789012, LastWriteTimeUtc = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc),
                ContentHash = H, LinkCount = 1, Status = LocalCopyStatus.MatchedRevision, DropboxPath = "/a, b \"c\".jpg",
                CurrentRev = "r-cur", CurrentContentHash = "bbbb", MatchedRev = "r1", MatchedPath = "/x",
                ElsewhereCount = 2, ElsewhereChecked = true, RevisionsChecked = true, RevisionsTruncated = true,
                Note = "line1\nline2",
            };
            LocalCopyManifest.Write(path, new[] { original, new LocalCopyRecord { Status = LocalCopyStatus.Skipped } });

            var read = LocalCopyManifest.Read(path);

            Assert.Equal(2, read.Count);
            var r = read[0];
            foreach (var prop in typeof(LocalCopyRecord).GetProperties().Where(p => p.CanWrite))
                Assert.Equal(prop.GetValue(original), prop.GetValue(r));
            Assert.Equal(LocalCopyStatus.Skipped, read[1].Status);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Manifest_RejectsAFileWithoutTheExpectedColumns()
    {
        var path = Path.Combine(Path.GetTempPath(), "DbxManifest-" + Guid.NewGuid().ToString("N") + ".csv");
        try
        {
            File.WriteAllText(path, "Path,Hash\nC:\\x,abc\n");
            Assert.Throws<InvalidDataException>(() => LocalCopyManifest.Read(path));
        }
        finally { File.Delete(path); }
    }
}
