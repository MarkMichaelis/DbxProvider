using System.Diagnostics;
using DbxProvider.Services.LocalCopy;
using Xunit;

namespace DbxProvider.UnitTests;

/// <summary>
/// Behavior tests for the local walker that feeds Compare-DropboxLocalCopy. The
/// walker must never follow a junction or symlink (following one once deleted live
/// repositories), must skip cloud placeholders without opening them, and must skip
/// empty files -- recording every skip so totals reconcile.
/// </summary>
public sealed class LocalTreeWalkerTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "DbxWalker-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly string _outside;

    public LocalTreeWalkerTests()
    {
        _root = Path.Combine(_base, "root");
        _outside = Path.Combine(_base, "outside");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        // Remove junctions first (as links, never their targets), then the tree.
        foreach (var dir in Directory.Exists(_base)
                     ? Directory.EnumerateDirectories(_base, "*", SearchOption.TopDirectoryOnly) : [])
            RemoveLinksUnder(dir);
        try { Directory.Delete(_base, recursive: true); } catch { /* best effort */ }
    }

    private static void RemoveLinksUnder(string dir)
    {
        foreach (var info in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) { info.Delete(); continue; }
            if (info is DirectoryInfo d) RemoveLinksUnder(d.FullName);
        }
    }

    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static void Junction(string link, string target)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, "mklink /J failed: " + p.StandardError.ReadToEnd());
    }

    private List<LocalTreeEntry> Walk() => LocalTreeWalker.Walk(_root).ToList();

    [Fact]
    public void ListsNestedAndHiddenFiles_WithRelativePaths()
    {
        Write(Path.Combine(_root, "a.txt"), "a");
        Write(Path.Combine(_root, "sub", "b.txt"), "bb");
        var hidden = Path.Combine(_root, "sub", "deep", ".hidden");
        Write(hidden, "h");
        File.SetAttributes(hidden, FileAttributes.Hidden);

        var candidates = Walk().Where(e => e.IsCandidate).Select(e => e.RelativePath).OrderBy(p => p).ToList();

        Assert.Equal(new[] { "a.txt", @"sub\b.txt", @"sub\deep\.hidden" }, candidates);
    }

    [Fact]
    public void JunctionToOutsideFolder_IsRecordedButNeverFollowed()
    {
        Write(Path.Combine(_root, "keep.txt"), "k");
        Write(Path.Combine(_outside, "live-repo-file.cs"), "must never be listed");
        Junction(Path.Combine(_root, "Git"), _outside);

        var entries = Walk();

        Assert.DoesNotContain(entries, e => e.FullPath.Contains("live-repo-file.cs"));
        var link = Assert.Single(entries, e => e.RelativePath == "Git");
        Assert.Equal(LocalSkipReason.ReparsePoint, link.SkipReason);
        Assert.False(link.IsCandidate);
        Assert.Single(entries, e => e.IsCandidate);
    }

    [Fact]
    public void JunctionToFolderInsideRoot_ListsEachFileOnlyOnce()
    {
        Write(Path.Combine(_root, "real", "photo.jpg"), "p");
        Junction(Path.Combine(_root, "alias"), Path.Combine(_root, "real"));

        var candidates = Walk().Where(e => e.IsCandidate).ToList();

        var only = Assert.Single(candidates);
        Assert.Equal(@"real\photo.jpg", only.RelativePath);
    }

    [Fact]
    public void RootThatIsAJunction_IsRefused()
    {
        var linkRoot = Path.Combine(_base, "linkroot");
        Junction(linkRoot, _outside);

        var ex = Assert.Throws<InvalidOperationException>(() => LocalTreeWalker.Walk(linkRoot).ToList());
        Assert.Contains("reparse point", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RootReachedThroughAJunctionHigherUp_IsRefused()
    {
        // C:\link\sub, where C:\link is a junction: "sub" is a plain folder, but it really
        // lives somewhere else -- possibly inside the Dropbox sync folder.
        Directory.CreateDirectory(Path.Combine(_outside, "sub"));
        var link = Path.Combine(_base, "link");
        Junction(link, _outside);
        try
        {
            var ex = Assert.Throws<InvalidOperationException>(() => LocalTreeWalker.ValidateRoot(Path.Combine(link, "sub")));
            Assert.Contains(link, ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("junction or symlink", ex.Message);
        }
        finally
        {
            Directory.Delete(link); // the junction only
        }
    }

    [Fact]
    public void VolumeRoot_IsRefusedBeforeWalking()
    {
        var volumeRoot = Path.GetPathRoot(_root)!;
        var ex = Assert.Throws<InvalidOperationException>(() => LocalTreeWalker.ValidateRoot(volumeRoot));
        Assert.Contains("specific subfolder", ex.Message);
    }

    [Fact]
    public void RootWithoutLinksOnItsPath_IsAccepted()
    {
        Assert.Equal(Path.GetFullPath(_root), LocalTreeWalker.ValidateRoot(_root));
    }

    [Fact]
    public void EmptyFile_IsSkippedAsEmpty()
    {
        File.WriteAllBytes(Path.Combine(_root, "zero.bin"), Array.Empty<byte>());

        var entry = Assert.Single(Walk());

        Assert.Equal(LocalSkipReason.Empty, entry.SkipReason);
        Assert.False(entry.IsCandidate);
    }

    [Fact]
    public void OfflineFile_IsSkippedAsPlaceholder()
    {
        var path = Path.Combine(_root, "online-only.jpg");
        Write(path, "not really here");
        File.SetAttributes(path, FileAttributes.Offline);

        var entry = Assert.Single(Walk());

        Assert.Equal(LocalSkipReason.Placeholder, entry.SkipReason);
    }

    [Theory]
    [InlineData(0x00400000, true)]  // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS
    [InlineData(0x00040000, true)]  // FILE_ATTRIBUTE_RECALL_ON_OPEN
    [InlineData(0x00001000, true)]  // FILE_ATTRIBUTE_OFFLINE
    [InlineData(0x00000020, false)] // FILE_ATTRIBUTE_ARCHIVE
    [InlineData(0x00000002, false)] // FILE_ATTRIBUTE_HIDDEN
    public void IsPlaceholder_RecognizesCloudFileAttributes(int attributes, bool expected)
    {
        Assert.Equal(expected, LocalTreeWalker.IsPlaceholder((FileAttributes)attributes));
    }

    [Fact]
    public void SymlinkedFile_IsSkippedAsReparsePoint_WhenSymlinksCanBeCreated()
    {
        var target = Path.Combine(_outside, "target.txt");
        Write(target, "t");
        try { File.CreateSymbolicLink(Path.Combine(_root, "link.txt"), target); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return; // symlink creation needs developer mode or admin; junction tests cover the rule
        }

        var entry = Assert.Single(Walk());
        Assert.Equal(LocalSkipReason.ReparsePoint, entry.SkipReason);
    }
}
