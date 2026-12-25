using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dropbox.Api.Files;
using IntelliTect.Dropbox;

namespace DbxProvider.ProviderHostTests;

/// <summary>
/// In-memory <see cref="DropboxServiceClient"/> used to drive the PowerShell
/// provider in-process without touching the Dropbox API. The read-path methods
/// exercised by <c>Get-ChildItem</c>/<c>Get-Item</c> are overridden, and
/// <see cref="UploadAsync"/> is overridden to record every upload (see
/// <see cref="Uploads"/>) so tests can assert how many server revisions a single
/// content cmdlet produces.
/// </summary>
public class FakeDropboxServiceClient : DropboxServiceClient
{
    private readonly List<DropboxItem> _items;
    private readonly Queue<ListFolderDelta> _scriptedDeltas = new();
    private int _fullListCalls;
    private int _continueCalls;
    private int _getLatestCursorCalls;
    private string _fullCursor = "cursor-full-0";

    /// <summary>Records every <see cref="UploadAsync"/> call in order, capturing
    /// the normalized path and the exact bytes uploaded. Tests use this to assert
    /// how many server revisions a single cmdlet produced and what they contained.</summary>
    public List<UploadRecord> Uploads { get; } = new();

    /// <summary>A single recorded upload: the normalized path, the exact payload
    /// bytes that were uploaded (captured from the stream's current position to its
    /// end, mirroring what the real client would send), and that payload's length.</summary>
    public sealed record UploadRecord(string Path, byte[] Content)
    {
        /// <summary>Number of bytes uploaded.</summary>
        public long Length => Content.Length;

        /// <summary>The Dropbox write mode tag the upload was issued with (e.g. "overwrite", "add"), when known.</summary>
        public string? Mode { get; init; }
    }

    /// <summary>In-memory file content keyed by normalized path, so the content
    /// reader/writer round-trips (download then upload) can be exercised offline.
    /// Seed an entry to simulate an existing file for append tests.</summary>
    public Dictionary<string, byte[]> FileBytes { get; } = new(System.StringComparer.Ordinal);

    public FakeDropboxServiceClient(IEnumerable<DropboxItem> items)
        : base((Dropbox.Api.DropboxClient)null!)
    {
        _items = items.ToList();
    }

    /// <summary>Number of times the full recursive listing path was invoked.</summary>
    public int FullListCalls => _fullListCalls;

    /// <summary>Number of times the /list_folder/continue delta path was invoked.</summary>
    public int ContinueCalls => _continueCalls;

    /// <summary>Number of times the get_latest_cursor path was invoked (sync-cursor capture).</summary>
    public int GetLatestCursorCalls => _getLatestCursorCalls;

    /// <summary>Scripted deltas returned, in order, by continue calls whose cursor
    /// is a sync cursor (one produced by <see cref="GetLatestCursorAsync"/>). Each
    /// dequeued delta simulates one page of account-wide changes; when the queue is
    /// empty a terminal empty delta is returned. Separate from <c>_scriptedDeltas</c>
    /// so account-sync drains and per-folder delta scripting never collide.</summary>
    public Queue<ListFolderDelta> SyncDeltas { get; } = new();

    /// <summary>Sets the cursor the next full recursive listing returns.</summary>
    public void SetFullCursor(string cursor) => _fullCursor = cursor;

    /// <summary>Queues a delta to be returned by the next continue call (FIFO).</summary>
    public void EnqueueDelta(ListFolderDelta delta) => _scriptedDeltas.Enqueue(delta);

    /// <summary>Queues a delta to be returned by the next account-sync drain (FIFO).</summary>
    public void EnqueueSyncDelta(ListFolderDelta delta) => SyncDeltas.Enqueue(delta);

    private static bool IsUnder(string itemPath, string normalizedRoot) =>
        normalizedRoot.Length == 0
        || itemPath == normalizedRoot
        || itemPath.StartsWith(normalizedRoot + "/", System.StringComparison.Ordinal);

    public override Task<(List<DropboxItem> Items, string Cursor)> ListFolderWithCursorAsync(
        string path, bool recursive = false, bool includeDeleted = false, CancellationToken cancellationToken = default)
    {
        System.Threading.Interlocked.Increment(ref _fullListCalls);
        var norm = NormalizePath(path);
        var items = _items
            .Where(i => recursive ? IsUnder(i.Path, norm) && i.Path != norm : Parent(i.Path) == norm)
            .ToList();
        return Task.FromResult((items, _fullCursor));
    }

    public override Task<ListFolderDelta> ListFolderContinueRawAsync(string cursor, CancellationToken cancellationToken = default)
    {
        System.Threading.Interlocked.Increment(ref _continueCalls);

        // Account-wide sync drain: cursors minted by GetLatestCursorAsync.
        if (cursor.StartsWith("sync::", System.StringComparison.Ordinal))
        {
            return Task.FromResult(SyncDeltas.Count > 0
                ? SyncDeltas.Dequeue()
                : new ListFolderDelta { NewCursor = cursor, HasMore = false });
        }

        if (_scriptedDeltas.Count == 0)
            return Task.FromResult(new ListFolderDelta { NewCursor = cursor, HasMore = false });
        return Task.FromResult(_scriptedDeltas.Dequeue());
    }

    /// <summary>Mints a fresh account-wide sync cursor (<c>sync::N</c>) and counts
    /// the call so tests can prove a baseline cursor was captured exactly once.</summary>
    public override Task<string> GetLatestCursorAsync(string path, bool recursive = false, CancellationToken cancellationToken = default)
    {
        System.Threading.Interlocked.Increment(ref _getLatestCursorCalls);
        return Task.FromResult($"sync::{_getLatestCursorCalls}");
    }

    /// <summary>Revision history returned by <see cref="ListRevisionsAsync"/>, keyed
    /// by normalized path. Paths not present return an empty list.</summary>
    public Dictionary<string, List<DropboxRevision>> RevisionsByPath { get; } =
        new(System.StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns the entire matching subtree as a single page so
    /// <c>Build-DropboxCache</c> can be driven without the real API.</summary>
    public override Task<ListFolderPage> ListFolderFirstPageAsync(
        string path, bool recursive = false, bool includeDeleted = false,
        bool includeMediaInfo = false, bool includeHasExplicitSharedMembers = false,
        CancellationToken cancellationToken = default)
    {
        System.Threading.Interlocked.Increment(ref _fullListCalls);
        var norm = NormalizePath(path);
        var page = new ListFolderPage { Cursor = _fullCursor, HasMore = false };
        foreach (var item in _items.Where(i =>
                     recursive ? IsUnder(i.Path, norm) && i.Path != norm : Parent(i.Path) == norm))
        {
            page.Items.Add(item);
        }
        return Task.FromResult(page);
    }

    /// <summary>Returns the scripted revision history for a file, or an empty list.</summary>
    public override Task<List<DropboxRevision>> ListRevisionsAsync(
        string path, int limit = 10, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ListRevisionsException != null) throw ListRevisionsException;
        var norm = NormalizePath(path);
        return Task.FromResult(
            RevisionsByPath.TryGetValue(norm, out var revisions)
                ? revisions
                : new List<DropboxRevision>());
    }

    /// <summary>Revision history keyed by file id, returned by id-mode listing so
    /// tests can model versions written before a file was moved.</summary>
    public Dictionary<string, List<DropboxRevision>> RevisionsById { get; } =
        new(System.StringComparer.Ordinal);

    /// <summary>Path mode delegates to <see cref="RevisionsByPath"/>; id mode
    /// resolves the path to the item's id and returns <see cref="RevisionsById"/>.</summary>
    public override Task<List<DropboxRevision>> ListRevisionsAsync(
        string path, int limit, RevisionListMode mode, CancellationToken cancellationToken = default)
    {
        if (mode == RevisionListMode.Path)
            return ListRevisionsAsync(path, limit, cancellationToken);
        var norm = NormalizePath(path);
        var id = norm.StartsWith("id:", System.StringComparison.Ordinal)
            ? norm
            : _items.FirstOrDefault(i => i.Path == norm)?.Id ?? "";
        return Task.FromResult(
            RevisionsById.TryGetValue(id, out var revisions)
                ? revisions
                : new List<DropboxRevision>());
    }

    /// <summary>Returns the in-memory bytes for a path, including <c>rev:</c>
    /// version paths seeded into <see cref="FileBytes"/>.</summary>
    public override Task<byte[]> DownloadBytesAsync(string path, CancellationToken cancellationToken = default)
    {
        var norm = NormalizePath(path);
        if (!FileBytes.TryGetValue(norm, out var bytes))
            throw new System.IO.FileNotFoundException("Not found: " + norm);
        return Task.FromResult(bytes);
    }

    public override Task<DropboxItem> UploadAsync(string path, System.IO.Stream content, WriteMode? mode = null, CancellationToken cancellationToken = default)
    {
        var norm = NormalizePath(path);
        if (mode?.IsAdd == true && _items.Any(i => i.Path == norm))
            throw new InvalidOperationException("path/conflict/file/..");
        using var captured = new System.IO.MemoryStream();
        content.CopyTo(captured); // copies from the stream's current position, as the real upload would
        var bytes = captured.ToArray();
        Uploads.Add(new UploadRecord(norm, bytes) { Mode = DescribeMode(mode) });
        FileBytes[norm] = bytes;

        var item = new DropboxItem
        {
            Name = norm.Contains('/') ? norm[(norm.LastIndexOf('/') + 1)..] : norm.TrimStart('/'),
            Path = norm,
            IsFolder = false,
            Id = "id:" + norm,
            Length = (ulong)bytes.Length,
        };
        _items.RemoveAll(i => i.Path == norm);
        _items.Add(item);
        return Task.FromResult(item);
    }

    private static string? DescribeMode(WriteMode? mode)
    {
        if (mode == null) return null;
        if (mode.IsOverwrite) return "overwrite";
        if (mode.IsAdd) return "add";
        if (mode.IsUpdate) return "update";
        return mode.ToString();
    }

    /// <summary>When set, <see cref="DownloadAsync"/> throws this instead of
    /// returning content -- used to simulate a transient read failure during an
    /// append so a test can prove the writer does not overwrite the file.</summary>
    public Exception? DownloadException { get; set; }

    /// <summary>Returns the in-memory content for a path (or throws if absent),
    /// mirroring a real download so the content reader and append-writer work offline.</summary>
    public override Task<(System.IO.Stream Content, DropboxItem Metadata)> DownloadAsync(string path, CancellationToken cancellationToken = default)
    {
        if (DownloadException != null) throw DownloadException;
        var norm = NormalizePath(path);
        if (!FileBytes.TryGetValue(norm, out var bytes))
            throw new DropboxPathNotFoundException(norm);
        var item = _items.FirstOrDefault(i => i.Path == norm)
            ?? new DropboxItem { Name = norm.TrimStart('/'), Path = norm, IsFolder = false, Id = "id:" + norm, Length = (ulong)bytes.Length };
        return Task.FromResult(((System.IO.Stream)new System.IO.MemoryStream(bytes, writable: false), item));
    }

    /// <summary>Scripted batch copy/move results keyed by nothing -- returns
    /// <see cref="NextRelocationResult"/> so tests can inject successes and
    /// failures and assert how the cmdlet surfaces them.</summary>
    public DropboxBatchRelocationResult? NextRelocationResult { get; set; }

    public override Task<DropboxBatchRelocationResult> CopyBatchAsync(IEnumerable<(string from, string to)> entries, CancellationToken cancellationToken = default) =>
        Task.FromResult(NextRelocationResult ?? new DropboxBatchRelocationResult(new List<DropboxItem>(), new List<DropboxBatchRelocationError>()));

    public override Task<DropboxBatchRelocationResult> MoveBatchAsync(IEnumerable<(string from, string to)> entries, CancellationToken cancellationToken = default) =>
        Task.FromResult(NextRelocationResult ?? new DropboxBatchRelocationResult(new List<DropboxItem>(), new List<DropboxBatchRelocationError>()));

    private static string Parent(string normalizedPath)
    {
        int i = normalizedPath.LastIndexOf('/');
        return i <= 0 ? "" : normalizedPath.Substring(0, i);
    }

    public override Task<DropboxAccount> GetCurrentAccountAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new DropboxAccount { AccountId = "fake-account", Email = "fake@example.com", DisplayName = "Fake" });

    /// <summary>Number of times the recursive overload of <see cref="ListFolderAsync"/>
    /// was invoked, so tests can prove recursive enumeration is served from the cache
    /// (streaming) rather than the recursive list API.</summary>
    public int RecursiveListFolderCalls => _recursiveListFolderCalls;
    private int _recursiveListFolderCalls;

    /// <summary>When set, <see cref="ListFolderAsync"/> throws this.</summary>
    public Exception? ListFolderException { get; set; }

    public override Task<List<DropboxItem>> ListFolderAsync(string path, bool recursive = false, bool includeDeleted = false, CancellationToken cancellationToken = default)
    {
        if (ListFolderException != null) throw ListFolderException;
        if (recursive) Interlocked.Increment(ref _recursiveListFolderCalls);
        var norm = NormalizePath(path); // "" for root, "/A" otherwise
        var children = recursive
            ? _items.Where(i => IsUnder(i.Path, norm) && i.Path != norm).ToList()
            : _items.Where(i => Parent(i.Path) == norm).ToList();
        return Task.FromResult(children);
    }

    public override Task<DropboxItem> GetMetadataAsync(string path, bool includeDeleted = false, CancellationToken cancellationToken = default)
    {
        var norm = NormalizePath(path);
        if (MetadataFailures.TryGetValue(norm, out var failure)) throw failure;
        if (string.IsNullOrEmpty(norm))
            return Task.FromResult(new DropboxItem { Name = "", Path = "/", IsFolder = true, Id = "root" });
        cancellationToken.ThrowIfCancellationRequested();
        var item = _items.FirstOrDefault(i => i.Path == norm)
            ?? throw new DropboxPathNotFoundException(norm);
        return Task.FromResult(item);
    }

    /// <summary>When set, <see cref="ItemExistsAsync"/> throws this, like Dropbox when it gives no answer.</summary>
    public Exception? ItemExistsException { get; set; }

    public override Task<bool> ItemExistsAsync(string path, CancellationToken cancellationToken = default)
    {
        if (ItemExistsException != null) throw ItemExistsException;
        var norm = NormalizePath(path);
        return Task.FromResult(string.IsNullOrEmpty(norm) || _items.Any(i => i.Path == norm));
    }

    /// <summary>Records every single-item delete (normalized path) and removes the
    /// item from the in-memory store so tests can assert what <c>Remove-Item</c>
    /// routed to Dropbox.</summary>
    public List<string> Deletes { get; } = new();

    public override Task DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        var norm = NormalizePath(path);
        Deletes.Add(norm);
        _items.RemoveAll(i => i.Path == norm);
        return Task.CompletedTask;
    }

    /// <summary>Records every batch delete as the normalized paths it received so
    /// tests can assert that drive-qualified inputs were stripped before the API
    /// call.</summary>
    public List<string> BatchDeletes { get; } = new();

    /// <summary>Counts how many times a batch delete was issued, so tests can prove
    /// piped inputs are accumulated into a single batch rather than one call each.</summary>
    public int BatchInvocations { get; private set; }

    public override Task<IReadOnlyList<DropboxBatchDeleteError>> DeleteBatchAsync(
        IEnumerable<string> paths, Action<int>? onItemsProcessed = null,
        CancellationToken cancellationToken = default)
    {
        BatchInvocations++;
        var failures = new List<DropboxBatchDeleteError>();
        int processed = 0;
        foreach (var p in paths)
        {
            var norm = NormalizePath(p);
            BatchDeletes.Add(norm);
            if (_items.RemoveAll(i => i.Path == norm) == 0)
            {
                // Already gone: a permanent "not found" that still counts as resolved/processed.
                failures.Add(new DropboxBatchDeleteError(norm, "path not found"));
            }
            processed++;
        }
        if (processed > 0) onItemsProcessed?.Invoke(processed);
        return Task.FromResult<IReadOnlyList<DropboxBatchDeleteError>>(failures);
    }

    // ---- Version history model (Compare-DropboxLocalCopy / Remove-DropboxLocalCopy) ----

    private int _revCounter;
    private readonly Dictionary<string, byte[]> _revisionBytes = new(System.StringComparer.Ordinal);

    /// <summary>Metadata lookups that fail with the given exception (keyed by normalized
    /// path), to prove an API failure is reported as an error and never as "not found".</summary>
    public Dictionary<string, Exception> MetadataFailures { get; } = new(System.StringComparer.OrdinalIgnoreCase);

    /// <summary>When set, <see cref="RestoreAsync"/> throws this, to simulate a restore that fails after an upload.</summary>
    public Exception? RestoreException { get; set; }

    /// <summary>When set, <see cref="ListRevisionsAsync"/> throws this.</summary>
    public Exception? ListRevisionsException { get; set; }

    /// <summary>Runs at the start of every version upload, with the normalized path --
    /// for example to cancel a token, or to edit the file "from another device".</summary>
    public Action<string>? OnUploadVersion { get; set; }

    /// <summary>When set, a version upload throws this before anything reaches the store.</summary>
    public Exception? UploadVersionFailsBeforeCommit { get; set; }

    /// <summary>When set, a version upload stores the new revision and then throws this,
    /// like a response lost after Dropbox committed the write.</summary>
    public Exception? UploadVersionFailsAfterCommit { get; set; }

    /// <summary>Every version upload, in order: (path, expected rev, content).</summary>
    public List<(string Path, string ExpectedRev, byte[] Content)> VersionUploads { get; } = new();

    /// <summary>Every restore, in order: (path, rev).</summary>
    public List<(string Path, string Rev)> Restores { get; } = new();

    /// <summary>Creates (or replaces) a live file with <paramref name="content"/> as a new
    /// revision, computing its real Dropbox content hash. Returns the new metadata.</summary>
    public DropboxItem SeedFile(string path, byte[] content, DateTime? clientModified = null)
    {
        var norm = NormalizePath(path);
        var rev = $"rev{++_revCounter:D4}";
        var hash = DropboxContentHasher.Compute(new System.IO.MemoryStream(content));
        var item = new DropboxItem
        {
            Name = norm[(norm.LastIndexOf('/') + 1)..],
            Path = norm,
            Id = "id:" + norm,
            IsFolder = false,
            Length = (ulong)content.Length,
            Rev = rev,
            ContentHash = hash,
            ClientModified = clientModified,
            ServerModified = DateTime.UtcNow,
        };
        _items.RemoveAll(i => i.Path == norm);
        _items.Add(item);
        EnsureParents(norm);
        FileBytes[norm] = content;
        _revisionBytes[rev] = content;
        if (!RevisionsByPath.TryGetValue(norm, out var list)) RevisionsByPath[norm] = list = new List<DropboxRevision>();
        list.Insert(0, new DropboxRevision
        {
            Name = item.Name, Path = norm, Rev = rev, Length = item.Length, ContentHash = hash,
            ClientModified = clientModified, ServerModified = item.ServerModified,
        });
        return item;
    }

    /// <summary>Marks a seeded file as deleted, keeping its revision history.</summary>
    public void MarkDeleted(string path)
    {
        var norm = NormalizePath(path);
        var item = _items.Single(i => i.Path == norm);
        item.IsDeleted = true;
        item.Rev = string.Empty;
        item.ContentHash = string.Empty;
    }

    private void EnsureParents(string norm)
    {
        for (int i = norm.LastIndexOf('/'); i > 0; i = norm.LastIndexOf('/', i - 1))
        {
            var parent = norm[..i];
            if (!_items.Any(x => x.Path == parent))
                _items.Add(new DropboxItem { Name = parent[(parent.LastIndexOf('/') + 1)..], Path = parent, IsFolder = true });
        }
    }

    public override Task<DropboxItem> UploadVersionAsync(string path, System.IO.Stream content, string expectedRev,
        DateTime clientModifiedUtc, string? contentHash = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var norm = NormalizePath(path);
        OnUploadVersion?.Invoke(norm);
        if (UploadVersionFailsBeforeCommit != null) throw UploadVersionFailsBeforeCommit;
        var current = _items.FirstOrDefault(i => i.Path == norm && !i.IsFolder && !i.IsDeleted);
        if (current == null || current.Rev != expectedRev)
            throw new InvalidOperationException($"path/conflict/file: current rev is {current?.Rev ?? "(none)"}, not {expectedRev}");
        using var captured = new System.IO.MemoryStream();
        content.CopyTo(captured);
        var bytes = captured.ToArray();
        if (!string.IsNullOrEmpty(contentHash)
            && contentHash != DropboxContentHasher.Compute(new System.IO.MemoryStream(bytes)))
            throw new InvalidOperationException("content_hash_mismatch");
        VersionUploads.Add((norm, expectedRev, bytes));
        var stored = SeedFile(norm, bytes, clientModifiedUtc);
        if (UploadVersionFailsAfterCommit != null) throw UploadVersionFailsAfterCommit;
        return Task.FromResult(stored);
    }

    public override Task<DropboxItem> RestoreAsync(string path, string rev, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (RestoreException != null) throw RestoreException;
        var norm = NormalizePath(path);
        Restores.Add((norm, rev));
        if (!_revisionBytes.TryGetValue(rev, out var bytes))
            throw new InvalidOperationException("invalid_revision: " + rev);
        return Task.FromResult(SeedFile(norm, bytes));
    }
}
