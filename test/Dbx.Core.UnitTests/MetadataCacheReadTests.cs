using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using IntelliTect.Dropbox;
using Xunit;

namespace Dbx.Core.UnitTests;

/// <summary>
/// Behavior tests for reading one folder through <see cref="MetadataCache"/>: list it
/// once, then ask Dropbox only for the changes, and keep memory within its budget
/// without losing anything.
/// </summary>
public sealed class MetadataCacheReadTests : IDisposable
{
    private readonly string _tempRoot =
        Path.Combine(Path.GetTempPath(), "DbxCacheReadTests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try { Directory.Delete(_tempRoot, recursive: true); } catch { /* best effort */ }
        }
    }

    private MetadataCache OpenCache(FakeListServiceClient service, bool enabled = true, int budget = 100) =>
        new(service, "acct", "user@example.com", new CacheOptions
        {
            Enabled = enabled,
            MaxInMemoryEntries = budget,
            RootDirectoryOverride = _tempRoot,
            FlushIntervalSeconds = 0
        });

    private static DropboxItem File(string path, string id = "id:1") =>
        new() { Path = path, Name = path.Split('/').Last(), IsFolder = false, Id = id };

    private static FakeListServiceClient SampleService() => new(new[]
    {
        File("/A/a.txt"), File("/A/b.txt"), File("/B/c.txt"), File("/C/d.txt")
    });

    private static DropboxServiceClient.ListFolderDelta Delta(string cursor, bool hasMore = false,
        DropboxItem[]? adds = null, string[]? removes = null)
    {
        var delta = new DropboxServiceClient.ListFolderDelta { NewCursor = cursor, HasMore = hasMore };
        delta.AddsOrUpdates.AddRange(adds ?? Array.Empty<DropboxItem>());
        delta.Removes.AddRange(removes ?? Array.Empty<string>());
        return delta;
    }

    private static IEnumerable<string> Paths(IEnumerable<DropboxItem> items) => items.Select(i => i.Path);

    [Fact]
    public void GetChildren_SecondRead_AsksOnlyForChanges()
    {
        var service = SampleService();
        using var cache = OpenCache(service);

        Paths(cache.GetChildren("/A")).Should().BeEquivalentTo("/A/a.txt", "/A/b.txt");
        Paths(cache.GetChildren("/a")).Should().BeEquivalentTo("/A/a.txt", "/A/b.txt");

        service.NonRecursiveListCalls.Should().Be(1);
        service.ContinueCursors.Should().Equal("cursor::/A");
    }

    [Fact]
    public async Task GetChildrenAsync_SeveralPagesOfChanges_AppliesThemAll()
    {
        var service = SampleService();
        using var cache = OpenCache(service);
        await cache.GetChildrenAsync("/A");
        service.SyncDeltas.Enqueue(Delta("cursor::page1", hasMore: true,
            adds: new[] { File("/A/A.TXT", "id:changed"), File("/A/new.txt") }));
        service.SyncDeltas.Enqueue(Delta("cursor::page2", removes: new[] { "/a/b.txt" }));

        var children = await cache.GetChildrenAsync("/A");
        await cache.GetChildrenAsync("/A");

        Paths(children).Should().BeEquivalentTo("/A/A.TXT", "/A/new.txt");
        children.Single(i => i.Path == "/A/A.TXT").Id.Should().Be("id:changed");
        service.ContinueCursors.Should().Equal("cursor::/A", "cursor::page1", "cursor::page2");
        service.NonRecursiveListCalls.Should().Be(1);
    }

    [Fact]
    public async Task GetChildrenAsync_CursorRejected_ListsTheFolderAgain()
    {
        var service = SampleService();
        using var cache = OpenCache(service);
        await cache.GetChildrenAsync("/A");
        service.Items.RemoveAll(i => i.Path == "/A/a.txt");
        service.SyncDeltas.Enqueue(new DropboxServiceClient.ListFolderDelta { ResetRequired = true });

        var children = await cache.GetChildrenAsync("/A");

        Paths(children).Should().Equal("/A/b.txt");
        service.NonRecursiveListCalls.Should().Be(2);
    }

    [Fact]
    public async Task GetChildrenAsync_AfterRestart_UsesTheStoredFolderAndItsChanges()
    {
        var service = SampleService();
        using (var first = OpenCache(service))
        {
            await first.GetChildrenAsync("/A");
        }

        service.SyncDeltas.Enqueue(Delta("cursor::later", adds: new[] { File("/A/new.txt") }));
        using (var second = OpenCache(service))
        {
            Paths(await second.GetChildrenAsync("/A"))
                .Should().BeEquivalentTo("/A/a.txt", "/A/b.txt", "/A/new.txt");
        }

        service.NonRecursiveListCalls.Should().Be(1);
        using var third = OpenCache(service);
        Paths(third.FindItems(_ => true)).Should().Contain("/A/new.txt");
    }

    [Fact]
    public async Task GetChildrenAsync_CallerChangesTheResult_CacheIsUntouched()
    {
        using var cache = OpenCache(SampleService());

        (await cache.GetChildrenAsync("/A")).Clear();
        (await cache.GetChildrenAsync("/A")).Clear();

        (await cache.GetChildrenAsync("/A")).Should().HaveCount(2);
    }

    [Fact]
    public async Task DisabledCache_AlwaysAsksDropboxAndStoresNothing()
    {
        var service = SampleService();
        using var cache = OpenCache(service, enabled: false);

        await cache.GetChildrenAsync("/A");
        Paths(await cache.GetChildrenAsync("/A")).Should().BeEquivalentTo("/A/a.txt", "/A/b.txt");

        service.NonRecursiveListCalls.Should().Be(2);
        cache.TryGet("/A", out _).Should().BeFalse();
        (await cache.EnsureSyncCursorAsync()).Should().BeFalse();
        await cache.ResetSyncCursorAsync();
        cache.GetSyncState().Should().BeNull();
        service.GetLatestCursorCalls.Should().Be(0);
        cache.SnapshotInfo().Should().BeEmpty();
    }

    [Fact]
    public async Task ResetSyncCursorAsync_ReplacesTheStoredCursor()
    {
        using var cache = OpenCache(SampleService());
        await cache.EnsureSyncCursorAsync();

        await cache.ResetSyncCursorAsync();

        cache.GetSyncState()!.Cursor.Should().Be("sync::2");
    }

    [Fact]
    public async Task UpdateAsync_OnePathOrAll_ChecksJustThose()
    {
        var service = SampleService();
        using var cache = OpenCache(service);
        await cache.GetChildrenAsync("/A");
        await cache.GetChildrenAsync("/B");

        await cache.UpdateAsync("/B");
        service.ContinueCursors.Should().Equal("cursor::/B");
        await cache.UpdateAsync("/not-cached");
        service.ContinueCursors.Should().Equal("cursor::/B");

        service.ContinueCursors.Clear();
        await cache.UpdateAsync();
        service.ContinueCursors.Should().BeEquivalentTo("cursor::/A", "cursor::/B");
    }

    [Fact]
    public async Task OverBudget_DropsTheLeastRecentlyUsedFolderFromMemoryOnly()
    {
        var service = SampleService();
        using var cache = OpenCache(service, budget: 2);
        await cache.GetChildrenAsync("/A");
        await Task.Delay(20);
        await cache.GetChildrenAsync("/B");
        await Task.Delay(20);
        await cache.GetChildrenAsync("/A");
        await Task.Delay(20);

        await cache.GetChildrenAsync("/C");

        cache.Snapshot().Select(e => e.Path).Should().BeEquivalentTo("/A", "/C");
        cache.TryGet("/B", out var stored).Should().BeTrue();
        Paths(stored!.Items).Should().Equal("/B/c.txt");
        cache.Count.Should().Be(2);
    }

    [Fact]
    public async Task SnapshotInfo_ShowsStoredAndLoadedFolders()
    {
        var service = SampleService();
        var before = DateTime.UtcNow;
        using (var first = OpenCache(service))
        {
            await first.GetChildrenAsync("/A");
        }

        using var cache = OpenCache(service);
        await cache.GetChildrenAsync("/B");

        var info = cache.SnapshotInfo().OrderBy(i => i.Path).ToList();

        info.Select(i => (i.Path, i.Cursor, i.ItemCount, i.InMemory, i.Dirty)).Should().Equal(
            ("/A", "cursor::/A", 2, false, false),
            ("/B", "cursor::/B", 1, true, true));
        info.Should().OnlyContain(i =>
            i.LastUsedUtc >= before && i.LastValidatedUtc >= before && i.LastUsedUtc <= DateTime.UtcNow);
    }

    [Fact]
    public async Task CancelledToken_StopsBuildSyncAndRead()
    {
        var service = SampleService();
        using var cache = OpenCache(service);
        await cache.EnsureSyncCursorAsync();
        await cache.GetChildrenAsync("/A");
        var cancelled = new CancellationToken(canceled: true);

        await FluentActions.Awaiting(() => cache.BuildAsync("/", cancelled))
            .Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => cache.SyncAsync(cancelled))
            .Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => cache.GetChildrenAsync("/A", cancelled))
            .Should().ThrowAsync<OperationCanceledException>();

        service.FirstPageCalls.Should().Be(0);
        service.ContinueCalls.Should().Be(0);
    }

    [Fact]
    public void FindItems_WithoutAPredicate_IsRefused()
    {
        using var cache = OpenCache(SampleService());

        FluentActions.Invoking(() => cache.FindItems(null!))
            .Should().Throw<ArgumentNullException>().WithParameterName("predicate");
    }
}
