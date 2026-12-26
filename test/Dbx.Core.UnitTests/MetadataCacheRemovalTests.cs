using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using IntelliTect.Dropbox;
using Xunit;

namespace Dbx.Core.UnitTests;

/// <summary>
/// Checks that nothing which is gone from Dropbox stays in <see cref="MetadataCache"/>:
/// a removed folder takes its whole subtree with it, a local change reaches the cache
/// in the path form the PowerShell drive uses, and a cleared cache can be built again.
/// </summary>
public sealed class MetadataCacheRemovalTests : IDisposable
{
    private readonly string _tempRoot =
        Path.Combine(Path.GetTempPath(), "DbxCacheRemovalTests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try { Directory.Delete(_tempRoot, recursive: true); } catch { /* best effort */ }
        }
    }

    private MetadataCache OpenCache(FakeListServiceClient service, int budget = 100) =>
        new(service, "acct", "user@example.com", new CacheOptions
        {
            Enabled = true,
            MaxInMemoryEntries = budget,
            RootDirectoryOverride = _tempRoot,
            FlushIntervalSeconds = 0
        });

    private static DropboxItem Folder(string path) =>
        new() { Path = path, Name = path.Split('/').Last(), IsFolder = true, Id = "id:" + path };

    private static DropboxItem File(string path) =>
        new() { Path = path, Name = path.Split('/').Last(), IsFolder = false, Id = "id:" + path };

    /// <summary>A tree in which "/A_" has siblings whose names would match it as a
    /// text prefix ("/A_x", "/A_ x") or as a database wildcard ("/ABC").</summary>
    private static FakeListServiceClient SampleService() => new(new[]
    {
        Folder("/A_"), File("/A_/file.txt"), Folder("/A_/Sub"), File("/A_/Sub/deep.txt"),
        Folder("/A_x"), File("/A_x/keep1.txt"),
        Folder("/A_ x"), File("/A_ x/keep3.txt"),
        Folder("/ABC"), File("/ABC/keep2.txt")
    });

    private static readonly string[] SiblingPaths =
        { "/A_x", "/A_x/keep1.txt", "/A_ x", "/A_ x/keep3.txt", "/ABC", "/ABC/keep2.txt" };

    private static List<string> CachedPaths(MetadataCache cache) =>
        cache.FindItems(_ => true).Select(i => i.Path).ToList();

    private static DropboxServiceClient.ListFolderDelta Delta(
        IEnumerable<DropboxItem>? adds = null, IEnumerable<string>? removes = null)
    {
        var delta = new DropboxServiceClient.ListFolderDelta { NewCursor = "sync::next", HasMore = false };
        delta.AddsOrUpdates.AddRange(adds ?? Array.Empty<DropboxItem>());
        delta.Removes.AddRange(removes ?? Array.Empty<string>());
        return delta;
    }

    /// <summary>Builds the whole account, then runs <paramref name="change"/> either
    /// with every folder in memory or after a restart, when they are only on disk.</summary>
    private async Task<List<string>> PathsAfter(bool restart, FakeListServiceClient service,
        Func<MetadataCache, Task> change)
    {
        var cache = OpenCache(service);
        try
        {
            await cache.EnsureSyncCursorAsync();
            await cache.BuildAsync("/");
            if (restart)
            {
                cache.Dispose();
                cache = OpenCache(service);
            }

            await change(cache);
            return CachedPaths(cache);
        }
        finally
        {
            cache.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyncAsync_FolderRemoved_DropsItsWholeSubtreeOnly(bool restart)
    {
        var service = SampleService();
        service.SyncDeltas.Enqueue(Delta(removes: new[] { "/a_" }));

        var paths = await PathsAfter(restart, service, cache => cache.SyncAsync());

        paths.Should().BeEquivalentTo(SiblingPaths);
    }

    [Fact]
    public async Task SyncAsync_FolderReplacedInOnePage_KeepsOnlyTheNewContents()
    {
        var service = SampleService();
        service.SyncDeltas.Enqueue(Delta(
            adds: new[] { Folder("/A_"), File("/A_/new.txt") }, removes: new[] { "/a_" }));

        var paths = await PathsAfter(restart: false, service, cache => cache.SyncAsync());

        paths.Should().BeEquivalentTo(SiblingPaths.Concat(new[] { "/A_", "/A_/new.txt" }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetChildrenAsync_SubfolderGone_DropsItsWholeSubtreeOnly(bool cursorRejected)
    {
        var service = SampleService();
        using var cache = OpenCache(service);
        await cache.BuildAsync("/");
        await cache.GetChildrenAsync("/"); // The build stores no folder cursor; this read does.
        service.Items.RemoveAll(i => i.Path == "/A_" || i.Path.StartsWith("/A_/", StringComparison.Ordinal));
        service.SyncDeltas.Enqueue(cursorRejected
            ? new DropboxServiceClient.ListFolderDelta { ResetRequired = true }
            : Delta(removes: new[] { "/a_" }));

        await cache.GetChildrenAsync("/");

        CachedPaths(cache).Should().BeEquivalentTo(SiblingPaths);
    }

    [Fact]
    public async Task GetChildrenAsync_FolderReplacedByFile_DropsItsOldSubtree()
    {
        var service = SampleService();
        using var cache = OpenCache(service);
        await cache.BuildAsync("/");
        await cache.GetChildrenAsync("/");
        service.Items.RemoveAll(i => i.Path == "/A_" || i.Path.StartsWith("/A_/", StringComparison.Ordinal));
        service.Items.Add(File("/A_"));
        service.SyncDeltas.Enqueue(new DropboxServiceClient.ListFolderDelta { ResetRequired = true });

        await cache.GetChildrenAsync("/");

        CachedPaths(cache).Should().BeEquivalentTo(SiblingPaths.Concat(new[] { "/A_" }));
    }

    [Fact]
    public async Task GetChildrenAsync_ItemReplacedInOnePage_KeepsTheNewItem()
    {
        var service = SampleService();
        using var cache = OpenCache(service);
        await cache.GetChildrenAsync("/A_");
        var replacement = File("/A_/file.txt");
        replacement.Id = "id:new";
        service.SyncDeltas.Enqueue(Delta(adds: new[] { replacement }, removes: new[] { "/a_/file.txt" }));

        var children = await cache.GetChildrenAsync("/A_");

        children.Single(i => i.Path == "/A_/file.txt").Id.Should().Be("id:new");
    }

    [Theory]
    [InlineData("/A_/file.txt", false)]
    [InlineData(@"\A_\file.txt", false)]
    [InlineData(@"a_\FILE.txt", false)]
    [InlineData(@"\A_\file.txt", true)]
    public async Task ApplyLocalRemove_File_LeavesTheCache(string path, bool restart)
    {
        var paths = await PathsAfter(restart, SampleService(), cache =>
        {
            cache.ApplyLocalRemove(path);
            return Task.CompletedTask;
        });

        paths.Should().BeEquivalentTo(
            SiblingPaths.Concat(new[] { "/A_", "/A_/Sub", "/A_/Sub/deep.txt" }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyLocalRemove_Folder_DropsItsWholeSubtreeOnly(bool restart)
    {
        var paths = await PathsAfter(restart, SampleService(), cache =>
        {
            cache.ApplyLocalRemove(@"\A_");
            return Task.CompletedTask;
        });

        paths.Should().BeEquivalentTo(SiblingPaths);
    }

    [Fact]
    public async Task ApplyLocalRemove_SeveralPaths_DropsThemAll()
    {
        var paths = await PathsAfter(restart: false, SampleService(), cache =>
        {
            cache.ApplyLocalRemove(new[] { @"\A_", @"\ABC\keep2.txt" });
            return Task.CompletedTask;
        });

        paths.Should().BeEquivalentTo("/A_x", "/A_x/keep1.txt", "/A_ x", "/A_ x/keep3.txt", "/ABC");
    }

    [Fact]
    public async Task LocalChanges_MemoryFull_ReachFoldersThatAreOnlyOnDisk()
    {
        var service = SampleService();
        using (var first = OpenCache(service))
        {
            await first.BuildAsync("/");
        }

        using var cache = OpenCache(service, budget: 1);
        cache.ApplyLocalAdd(File("/ABC/new.txt"));
        cache.ApplyLocalRemove("/A_x/keep1.txt");
        cache.ApplyLocalRemove("/A_/Sub");

        CachedPaths(cache).Should().BeEquivalentTo("/A_", "/A_/file.txt", "/A_x",
            "/A_ x", "/A_ x/keep3.txt", "/ABC", "/ABC/keep2.txt", "/ABC/new.txt");
    }

    [Fact]
    public async Task PersistedCount_FolderOnlyJustListed_CountsIt()
    {
        using var cache = OpenCache(SampleService());
        await cache.GetChildrenAsync("/A_", CancellationToken.None);

        cache.PersistedCount().Should().Be(1, "a search must not report an empty cache");
    }

    [Fact]
    public async Task ApplyLocalRemove_FolderMissingFromItsParent_StillDropsTheSubtree()
    {
        using var cache = OpenCache(SampleService());
        await cache.BuildAsync("/");
        cache.TryGet("/", out var root).Should().BeTrue();
        root!.Items.RemoveAll(i => i.Path == "/A_");
        root.Dirty = true;

        cache.ApplyLocalRemove(@"\A_");

        CachedPaths(cache).Should().BeEquivalentTo(SiblingPaths);
    }

    [Fact]
    public async Task ApplyLocalRemove_ParentNotCached_StillDropsTheSubtree()
    {
        using var cache = OpenCache(SampleService());
        await cache.BuildAsync("/A_");

        cache.ApplyLocalRemove(@"\A_");

        cache.SnapshotInfo().Should().BeEmpty();
    }

    [Fact]
    public async Task ApplyLocalRemove_Folder_KeepsUnsavedChangesOfASimilarName()
    {
        using var cache = OpenCache(SampleService());
        await cache.BuildAsync("/");
        cache.ApplyLocalAdd(File("/A_x/unsaved.txt"));

        cache.ApplyLocalRemove(@"\A_");

        CachedPaths(cache).Should().Contain("/A_x/unsaved.txt");
    }

    [Fact]
    public async Task ApplyLocalRemove_Folder_LetsItBeBuiltAgainWhenItReturns()
    {
        var service = SampleService();
        using var cache = OpenCache(service);
        await cache.BuildAsync("/A_");
        await cache.BuildAsync("/A_/Sub");
        await cache.BuildAsync("/A_x");

        cache.ApplyLocalRemove(@"\A_");

        cache.IsBuildComplete("/A_").Should().BeFalse();
        cache.IsBuildComplete("/A_/Sub").Should().BeFalse();
        cache.IsBuildComplete("/A_x").Should().BeTrue();
    }

    [Fact]
    public async Task ApplyLocalMove_ToAnotherName_DropsTheOldSubtree()
    {
        var paths = await PathsAfter(restart: false, SampleService(), cache =>
        {
            cache.ApplyLocalMove(@"\A_", Folder("/Moved"));
            return Task.CompletedTask;
        });

        paths.Should().BeEquivalentTo(SiblingPaths.Append("/Moved"));
    }

    [Fact]
    public async Task ApplyLocalMove_OnlyUpperAndLowerCaseChanges_KeepsTheContents()
    {
        var paths = await PathsAfter(restart: false, SampleService(), cache =>
        {
            cache.ApplyLocalMove(@"\ABC", Folder("/Abc"));
            return Task.CompletedTask;
        });

        paths.Should().Contain(new[] { "/Abc", "/ABC/keep2.txt" }).And.NotContain("/ABC");
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    public async Task ApplyLocalRemove_AccountRoot_ChangesNothing(string root)
    {
        var service = SampleService();

        var paths = await PathsAfter(restart: false, service, cache =>
        {
            cache.ApplyLocalRemove(root);
            return Task.CompletedTask;
        });

        paths.Should().BeEquivalentTo(service.Items.Select(i => i.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyLocalAdd_NewFile_JoinsItsCachedFolder(bool restart)
    {
        var service = SampleService();

        var paths = await PathsAfter(restart, service, cache =>
        {
            cache.ApplyLocalAdd(File("/ABC/new.txt"));
            return Task.CompletedTask;
        });

        paths.Should().BeEquivalentTo(service.Items.Select(i => i.Path).Append("/ABC/new.txt"));
    }

    [Fact]
    public void ApplyLocalChange_FolderNotCached_StoresNothing()
    {
        using var cache = OpenCache(SampleService());

        cache.ApplyLocalAdd(File("/ABC/new.txt"));
        cache.ApplyLocalRemove("/ABC/keep2.txt");

        cache.SnapshotInfo().Should().BeEmpty();
    }

    [Fact]
    public async Task InvalidateParent_DropsOnlyTheParentFolder()
    {
        using var cache = OpenCache(SampleService());
        await cache.BuildAsync("/");

        cache.InvalidateParent(@"\A_\file.txt");

        cache.TryGet("/A_", out _).Should().BeFalse();
        cache.TryGet("/A_/Sub", out _).Should().BeTrue();
        cache.TryGet("/ABC", out _).Should().BeTrue();
    }

    [Fact]
    public async Task Clear_Everything_LetsTheNextBuildFillTheCacheAgain()
    {
        var service = SampleService();
        using var cache = OpenCache(service);
        await cache.BuildAsync("/");

        cache.Clear();
        cache.Count.Should().Be(0);
        cache.PersistedCount().Should().Be(0);
        await cache.BuildAsync("/");

        CachedPaths(cache).Should().BeEquivalentTo(service.Items.Select(i => i.Path));
    }

    [Fact]
    public async Task Clear_OnePath_LetsOnlyThatPathBeBuiltAgain()
    {
        var service = SampleService();
        using var cache = OpenCache(service);
        await cache.BuildAsync("/A_");
        await cache.BuildAsync("/ABC");

        cache.Clear(@"\A_");

        cache.TryGet("/A_", out _).Should().BeFalse();
        cache.TryGet("/ABC", out _).Should().BeTrue();
        cache.IsBuildComplete("/A_").Should().BeFalse();
        cache.IsBuildComplete("/ABC").Should().BeTrue();
        await cache.BuildAsync("/A_");
        cache.TryGet("/A_", out var entry).Should().BeTrue();
        entry!.Items.Select(i => i.Path).Should().BeEquivalentTo("/A_/file.txt", "/A_/Sub");
    }

    [Fact]
    public async Task ClearBuildProgress_OnePathOrAll_ForgetsJustThose()
    {
        using var cache = OpenCache(SampleService());
        await cache.BuildAsync("/A_");
        await cache.BuildAsync("/A_x");
        await cache.BuildAsync("/ABC");

        cache.ClearBuildProgress("/A_");
        cache.IsBuildComplete("/A_").Should().BeFalse();
        cache.IsBuildComplete("/A_x").Should().BeTrue();

        cache.ClearBuildProgress();
        cache.IsBuildComplete("/A_x").Should().BeFalse();
        cache.IsBuildComplete("/ABC").Should().BeFalse();
        cache.PersistedCount().Should().BeGreaterThan(0);
    }
}
