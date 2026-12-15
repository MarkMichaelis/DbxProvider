using System.Diagnostics;
using DbxProvider.Services.LocalCopy;
using Xunit;

namespace DbxProvider.UnitTests;

/// <summary>
/// The same-file guard: a local folder inside, equal to, or containing the Dropbox
/// sync folder is refused, even when reached through a junction, because every
/// "match" there could be the Dropbox file itself.
/// </summary>
[Collection(SyncRootGuardCollection.Name)]
public sealed class SyncRootGuardTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "DbxGuard-" + Guid.NewGuid().ToString("N"));
    private readonly string _sync;
    private readonly IReadOnlyList<string> _previousInfoJson;

    public SyncRootGuardTests()
    {
        _sync = Path.Combine(_base, "Dropbox");
        Directory.CreateDirectory(Path.Combine(_sync, "Photos"));
        Directory.CreateDirectory(Path.Combine(_base, "Dropbox.old"));
        var info = Path.Combine(_base, "info.json");
        File.WriteAllText(info,
            "{\"personal\": {\"path\": " + System.Text.Json.JsonSerializer.Serialize(_sync) + ", \"is_team\": false}}");
        _previousInfoJson = SyncRootGuard.InfoJsonPaths;
        SyncRootGuard.InfoJsonPaths = new[] { Path.Combine(_base, "missing", "info.json"), info };
    }

    public void Dispose()
    {
        SyncRootGuard.InfoJsonPaths = _previousInfoJson;
        var link = Path.Combine(_base, "alias");
        if (Directory.Exists(link)) Directory.Delete(link); // removes the junction only
        try { Directory.Delete(_base, recursive: true); } catch { }
    }

    [Fact]
    public void ReadsEveryInfoJsonLocation_AndSkipsMissingOnes()
    {
        // The Dropbox client writes info.json under %LOCALAPPDATA% or %APPDATA%; both are read.
        var business = Path.Combine(_base, "Dropbox (Work)");
        Directory.CreateDirectory(business);
        var second = Path.Combine(_base, "info2.json");
        File.WriteAllText(second,
            "{\"business\": {\"path\": " + System.Text.Json.JsonSerializer.Serialize(business) + "}}");
        SyncRootGuard.InfoJsonPaths = new[] { SyncRootGuard.InfoJsonPaths[1], Path.Combine(_base, "nope.json"), second };

        Assert.Equal(new[] { _sync, business }, SyncRootGuard.GetSyncRoots());
        Assert.Throws<InvalidOperationException>(() => SyncRootGuard.EnsureOutsideSyncRoots(business));
    }

    [Fact]
    public void ReadsSyncRootsFromInfoJson()
    {
        Assert.Equal(new[] { _sync }, SyncRootGuard.GetSyncRoots());
    }

    [Fact]
    public void SiblingFolder_IsAllowed()
    {
        var roots = SyncRootGuard.EnsureOutsideSyncRoots(Path.Combine(_base, "Dropbox.old"));
        Assert.Single(roots);
    }

    [Theory]
    [InlineData("Dropbox")]
    [InlineData(@"Dropbox\Photos")]
    public void FolderInsideSyncRoot_IsRefused(string relative)
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => SyncRootGuard.EnsureOutsideSyncRoots(Path.Combine(_base, relative)));
        Assert.Contains("inside the Dropbox sync folder", ex.Message);
    }

    [Fact]
    public void FolderContainingSyncRoot_IsRefused()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => SyncRootGuard.EnsureOutsideSyncRoots(_base));
        Assert.Contains("contains the Dropbox sync folder", ex.Message);
    }

    [Fact]
    public void JunctionIntoSyncRoot_IsRefused()
    {
        var link = Path.Combine(_base, "alias");
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{Path.Combine(_sync, "Photos")}\"")
               { UseShellExecute = false, RedirectStandardOutput = true })!)
        {
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
        }

        Assert.Throws<InvalidOperationException>(() => SyncRootGuard.EnsureOutsideSyncRoots(link));
    }

    [Fact]
    public void SimilarlyNamedSibling_IsNotTreatedAsInside()
    {
        // "Dropbox.old" starts with "Dropbox" but is not inside it.
        Assert.False(LocalFileIdentity.IsSameOrUnder(Path.Combine(_base, "Dropbox.old"), _sync));
        Assert.True(LocalFileIdentity.IsSameOrUnder(Path.Combine(_sync, "Photos"), _sync));
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SyncRootGuardCollection
{
    public const string Name = "SyncRootGuard (static info.json path)";
}
