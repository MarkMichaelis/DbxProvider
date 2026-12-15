using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management.Automation;
using System.Threading;
using System.Threading.Tasks;
using DbxProvider.Services.LocalCopy;
using IntelliTect.Dropbox;

namespace DbxProvider.Cmdlets
{
    /// <summary>
    /// Checks a local folder outside Dropbox against the Dropbox account, file by
    /// file, by content hash: the current file at the mapped path, the versions at
    /// that path, and (with -IncludeElsewhere) live files anywhere in the account.
    /// Report-only unless -AddDifferingAsVersion is given. Writes a CSV manifest that
    /// Remove-DropboxLocalCopy reads.
    /// </summary>
    [Cmdlet(VerbsData.Compare, "DropboxLocalCopy", SupportsShouldProcess = true, ConfirmImpact = ConfirmImpact.High)]
    [OutputType(typeof(LocalCopySummary))]
    public class CompareDropboxLocalCopyCommand : DropboxCmdletBase
    {
        private const int HashParallelism = 4;
        private const int ApiParallelism = 8;
        private const int ProgressId = 2100;

        /// <summary>The local folder to check. Must be outside the Dropbox sync folder. One folder per
        /// run (no pipeline input), because each run writes one manifest.</summary>
        [Parameter(Mandatory = true, Position = 0)]
        [Alias("LiteralPath")]
        public string Path { get; set; } = string.Empty;

        /// <summary>The Dropbox folder that corresponds to <see cref="Path"/>. Defaults to the account root.</summary>
        [Parameter(Position = 1)]
        public string DropboxRoot { get; set; } = "/";

        /// <summary>Where to write the CSV manifest. Must be outside <see cref="Path"/> and the sync folder.</summary>
        [Parameter(Mandatory = true)]
        public string ManifestPath { get; set; } = string.Empty;

        /// <summary>Also look for the same content anywhere in the account, using the metadata cache.</summary>
        [Parameter]
        public SwitchParameter IncludeElsewhere { get; set; }

        /// <summary>For each file that differs at the same path, add the local content as an older version.</summary>
        [Parameter]
        public SwitchParameter AddDifferingAsVersion { get; set; }

        protected override void ProcessRecord()
        {
            var root = ResolveLocalFolder(Path);
            var syncRoots = SyncRootGuard.EnsureOutsideSyncRoots(root);
            if (syncRoots.Count == 0)
                WriteWarning("Could not read the Dropbox client's sync folder (info.json). The guard against " +
                             "scanning the sync folder itself could not run.");
            var rootFinal = LocalFileIdentity.GetFinalPathOf(root);
            var syncFinals = syncRoots.Where(Directory.Exists).Select(LocalFileIdentity.GetFinalPathOf).ToList();

            var manifest = SessionState.Path.GetUnresolvedProviderPathFromPSPath(ManifestPath);
            var manifestDir = System.IO.Path.GetDirectoryName(manifest) ?? manifest;
            var manifestDirFinal = Directory.Exists(manifestDir) ? LocalFileIdentity.GetFinalPathOf(manifestDir) : manifestDir;
            if (LocalFileIdentity.IsSameOrUnder(manifest, root) || syncRoots.Any(s => LocalFileIdentity.IsSameOrUnder(manifest, s))
                || LocalFileIdentity.IsSameOrUnder(manifestDirFinal, rootFinal)
                || syncFinals.Any(s => LocalFileIdentity.IsSameOrUnder(manifestDirFinal, s)))
                ThrowTerminatingError(new ErrorRecord(
                    new ArgumentException("Write the manifest outside the scanned folder and outside the Dropbox sync folder."),
                    "ManifestInsideScannedFolder", ErrorCategory.InvalidArgument, manifest));

            var service = GetService();
            var dropboxRoot = LocalCopyOperations.NormalizeDropboxRoot(DropboxRoot);

            // 1. Walk (never following links) and record every entry.
            var records = new List<LocalCopyRecord>();
            foreach (var entry in LocalTreeWalker.Walk(root))
            {
                var record = new LocalCopyRecord
                {
                    LocalRoot = root,
                    LocalPath = entry.FullPath,
                    RelativePath = entry.RelativePath,
                    Length = entry.Length,
                    LastWriteTimeUtc = entry.IsDirectory ? null : entry.LastWriteTimeUtc,
                    DropboxPath = LocalCopyOperations.MapToDropbox(dropboxRoot, entry.RelativePath),
                };
                if (!entry.IsCandidate)
                {
                    record.Status = LocalCopyStatus.Skipped;
                    record.Note = entry.SkipReason + (entry.IsDirectory ? " folder" : string.Empty)
                                  + (string.IsNullOrEmpty(entry.Detail) ? string.Empty : ": " + entry.Detail);
                }
                records.Add(record);
            }
            var candidates = records.Where(r => r.Status != LocalCopyStatus.Skipped).ToList();
            WriteVerbose($"Found {records.Count} entries; {candidates.Count} files to hash.");

            // 2. Hash locally, proving each file's identity.
            long totalBytes = candidates.Sum(r => r.Length);
            long hashedBytes = 0;
            int hashedFiles = 0;
            var throttle = Stopwatch.StartNew();
            Run(ct => Parallel.ForEachAsync(candidates,
                new ParallelOptions { MaxDegreeOfParallelism = HashParallelism, CancellationToken = ct },
                (record, _) =>
                {
                    long length = record.Length;
                    LocalCopyOperations.HashLocal(record, rootFinal, syncFinals);
                    var files = Interlocked.Increment(ref hashedFiles);
                    var bytes = Interlocked.Add(ref hashedBytes, length);
                    ReportProgress(throttle, "Hashing local files", files, candidates.Count, bytes, totalBytes);
                    return ValueTask.CompletedTask;
                }));
            CompleteProgress("Hashing local files");

            var hashed = candidates.Where(r => r.Status != LocalCopyStatus.Error).ToList();

            // 3. Index live files elsewhere in the account by content hash (cache-backed).
            Dictionary<string, List<string>>? elsewhere = null;
            if (IncludeElsewhere.IsPresent)
                elsewhere = BuildElsewhereIndex(hashed);

            // 4. Compare with Dropbox.
            int checkedFiles = 0;
            throttle.Restart();
            Run(ct => Parallel.ForEachAsync(hashed,
                new ParallelOptions { MaxDegreeOfParallelism = ApiParallelism, CancellationToken = ct },
                async (record, token) =>
                {
                    await LocalCopyOperations.CheckDropboxAsync(service, record, elsewhere, token).ConfigureAwait(false);
                    var files = Interlocked.Increment(ref checkedFiles);
                    ReportProgress(throttle, "Comparing with Dropbox", files, hashed.Count, null, null);
                }));
            CompleteProgress("Comparing with Dropbox");

            // 5. Write the manifest now, so it exists even if a version insert stops the run.
            LocalCopyManifest.Write(manifest, records);
            WriteVerbose($"Manifest written to '{manifest}'.");

            // 6. Optionally keep differing local content as an older version.
            if (AddDifferingAsVersion.IsPresent)
            {
                try
                {
                    foreach (var record in hashed.Where(r => r.Status == LocalCopyStatus.Differs).ToList())
                    {
                        if (!ShouldProcess(record.DropboxPath,
                                $"Add the local copy '{record.LocalPath}' as an older Dropbox version, keeping the current content on top"))
                            continue;
                        var failure = Run(ct => LocalCopyOperations.InsertVersionAsync(service, record, ct));
                        if (failure != null)
                        {
                            // Record the failure first: with -ErrorAction Stop, WriteError ends the run.
                            WriteManifestOrWarn(manifest, records);
                            WriteError(new ErrorRecord(new InvalidOperationException(failure), "AddVersionFailed",
                                ErrorCategory.WriteError, record.DropboxPath));
                        }
                        else
                        {
                            WriteVerbose($"Added version {record.MatchedRev} to {record.DropboxPath}.");
                        }
                    }
                }
                finally
                {
                    // Whatever stops the loop (Ctrl+C, -ErrorAction Stop, a failure), the manifest
                    // records every version that was added.
                    WriteManifestOrWarn(manifest, records);
                }
            }

            // 7. Summary.

            foreach (var row in Summarize(records, manifest)) WriteObject(row);

            if (LocalCopyRecord.EveryVerdictIsAMatch(records, out var verdicts))
                WriteWarning(
                    $"RED FLAG: all {verdicts} checked files matched Dropbox and nothing would be kept. That is " +
                    "how a folder looks when it is compared with itself. Check the manifest before removing anything; " +
                    "Remove-DropboxLocalCopy refuses this manifest.");
        }

        /// <summary>Groups records by status into summary rows (every status with at least one file).</summary>
        internal static IEnumerable<LocalCopySummary> Summarize(IEnumerable<LocalCopyRecord> records, string manifest) =>
            records.GroupBy(r => r.Status)
                .OrderBy(g => g.Key)
                .Select(g => new LocalCopySummary
                {
                    Status = g.Key,
                    Files = g.Count(),
                    Bytes = g.Sum(r => r.Length),
                    ManifestPath = manifest,
                });

        /// <summary>Rewrites the manifest after a version insert. A failure here (the file is
        /// open in another program, say) becomes a warning, so it never hides the error that
        /// is being reported.</summary>
        private void WriteManifestOrWarn(string manifest, List<LocalCopyRecord> records)
        {
            try
            {
                LocalCopyManifest.Write(manifest, records);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try
                {
                    WriteWarning($"Could not write the manifest '{manifest}': {ex.Message} It does not show the versions " +
                                 "added in this run; run Compare-DropboxLocalCopy again to refresh it.");
                }
                catch (PipelineStoppedException) { /* stopping: nothing more can be written */ }
            }
        }

        private Dictionary<string, List<string>> BuildElsewhereIndex(IReadOnlyCollection<LocalCopyRecord> hashed)
        {
            var cache = GetRefreshedCache();
            if (cache.PersistedCount() == 0)
                ThrowTerminatingError(new ErrorRecord(
                    new InvalidOperationException(
                        "-IncludeElsewhere needs the metadata cache, and it is empty. Build it first with " +
                        "Build-DropboxCacheAll.ps1 (or Build-DropboxCache -Path '/'), then run this again."),
                    "MetadataCacheEmpty", ErrorCategory.ResourceUnavailable, null));

            var wanted = new HashSet<string>(hashed.Select(r => r.ContentHash), StringComparer.OrdinalIgnoreCase);
            var index = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            int scanned = 0;
            foreach (var item in cache.FindItems(i =>
                     {
                         scanned++;
                         return !i.IsFolder && !i.IsDeleted && wanted.Contains(i.ContentHash);
                     }))
            {
                if (!index.TryGetValue(item.ContentHash, out var paths)) index[item.ContentHash] = paths = new List<string>();
                paths.Add(item.Path);
            }
            WriteVerbose($"Scanned {scanned} cached items; {index.Count} of {wanted.Count} local hashes occur in the cache.");
            return index;
        }

        private string ResolveLocalFolder(string path)
        {
            var resolved = SessionState.Path.GetUnresolvedProviderPathFromPSPath(path, out var provider, out _);
            if (!string.Equals(provider.Name, "FileSystem", StringComparison.OrdinalIgnoreCase))
                ThrowTerminatingError(new ErrorRecord(
                    new ArgumentException($"'{path}' is not a local file-system folder."),
                    "NotAFileSystemPath", ErrorCategory.InvalidArgument, path));
            try { return LocalTreeWalker.ValidateRoot(resolved); }
            catch (Exception ex) when (ex is InvalidOperationException or DirectoryNotFoundException)
            {
                ThrowTerminatingError(new ErrorRecord(ex, "InvalidLocalFolder", ErrorCategory.InvalidArgument, path));
                throw; // unreachable
            }
        }

        private void ReportProgress(Stopwatch throttle, string activity, int files, int totalFiles, long? bytes, long? totalBytes)
        {
            lock (throttle)
            {
                if (throttle.ElapsedMilliseconds < 250 && files < totalFiles) return;
                throttle.Restart();
            }
            int percent = totalBytes is > 0 ? (int)(100 * bytes!.Value / totalBytes.Value)
                : totalFiles > 0 ? 100 * files / totalFiles : 100;
            var status = bytes.HasValue
                ? $"{files:N0} of {totalFiles:N0} files, {bytes.Value / (1024d * 1024 * 1024):N1} of {totalBytes!.Value / (1024d * 1024 * 1024):N1} GB"
                : $"{files:N0} of {totalFiles:N0} files";
            var progress = new ProgressRecord(ProgressId, activity, status) { PercentComplete = Math.Min(100, percent) };
            EnqueueWrite(() => WriteProgress(progress));
        }

        private void CompleteProgress(string activity) =>
            WriteProgress(new ProgressRecord(ProgressId, activity, "Done") { RecordType = ProgressRecordType.Completed });
    }

    /// <summary>
    /// Deletes local files listed in a Compare-DropboxLocalCopy manifest, but only
    /// after re-checking each one just before the delete: the local file is unchanged
    /// (same size and content hash, no junction or symlink on its path, one hard link)
    /// and Dropbox still holds the same content where the manifest says.
    /// </summary>
    [Cmdlet(VerbsCommon.Remove, "DropboxLocalCopy", SupportsShouldProcess = true, ConfirmImpact = ConfirmImpact.High)]
    [OutputType(typeof(LocalCopyRemoval))]
    public class RemoveDropboxLocalCopyCommand : DropboxCmdletBase
    {
        private static readonly LocalCopyStatus[] Deletable =
        {
            LocalCopyStatus.MatchedCurrent, LocalCopyStatus.MatchedElsewhere,
            LocalCopyStatus.MatchedRevision, LocalCopyStatus.MatchedDeletedRevision,
        };

        /// <summary>The manifest written by Compare-DropboxLocalCopy.</summary>
        [Parameter(Mandatory = true, Position = 0)]
        public string ManifestPath { get; set; } = string.Empty;

        /// <summary>Which matched statuses to delete. Version-only matches are opt-in because versions expire.</summary>
        [Parameter]
        public LocalCopyStatus[] Status { get; set; } = { LocalCopyStatus.MatchedCurrent, LocalCopyStatus.MatchedElsewhere };

        protected override void ProcessRecord()
        {
            var bad = Status.Where(s => !Deletable.Contains(s)).ToList();
            if (bad.Count > 0)
                ThrowTerminatingError(new ErrorRecord(
                    new ArgumentException($"Only matched statuses can be deleted; not: {string.Join(", ", bad)}."),
                    "StatusNotDeletable", ErrorCategory.InvalidArgument, bad));

            var manifest = SessionState.Path.GetUnresolvedProviderPathFromPSPath(ManifestPath);
            var records = LocalCopyManifest.Read(manifest);

            if (LocalCopyRecord.EveryVerdictIsAMatch(records, out var verdicts))
                ThrowTerminatingError(new ErrorRecord(
                    new InvalidOperationException(
                        $"Refusing: all {verdicts} checked files in the manifest matched Dropbox and none would be kept " +
                        "(files that were skipped or had errors do not count). " +
                        "That is how a folder looks when it is compared with itself (for example through a junction). " +
                        "Inspect the manifest, then remove the files by hand if it is really correct."),
                    "EveryFileMatched", ErrorCategory.InvalidData, manifest));

            // Re-validate every local root: still a real folder, still outside the sync folder.
            var rootFinals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in records.Select(r => r.LocalRoot).Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    LocalTreeWalker.ValidateRoot(root);
                    if (SyncRootGuard.EnsureOutsideSyncRoots(root).Count == 0)
                        WriteWarning("Could not read the Dropbox client's sync folder (info.json); the sync-folder guard could not run.");
                }
                catch (Exception ex) when (ex is InvalidOperationException or DirectoryNotFoundException)
                {
                    ThrowTerminatingError(new ErrorRecord(ex, "InvalidLocalFolder", ErrorCategory.InvalidData, root));
                }
                rootFinals[root] = LocalFileIdentity.GetFinalPathOf(root);
            }

            var service = GetService();
            var log = manifest + ".deleted.log";
            var selected = records.Where(r => Status.Contains(r.Status)).ToList();
            WriteVerbose($"{selected.Count} of {records.Count} manifest rows have a selected status.");

            int done = 0;
            foreach (var record in selected)
            {
                done++;
                WriteProgress(new ProgressRecord(2101, "Removing local copies Dropbox already has",
                    $"{done:N0} of {selected.Count:N0}") { PercentComplete = 100 * done / Math.Max(1, selected.Count) });

                var result = new LocalCopyRemoval { LocalPath = record.LocalPath, Status = record.Status, Bytes = record.Length };

                var keep = rootFinals.TryGetValue(record.LocalRoot, out var rootFinal)
                    ? LocalCopyOperations.VerifyLocalUnchanged(record, rootFinal)
                    : "The manifest row has no local folder";
                string? evidence = null;
                if (keep == null)
                {
                    try
                    {
                        evidence = Run(ct => LocalCopyOperations.VerifyDropboxStillHasAsync(service, record, ct));
                        if (evidence == null) keep = "Dropbox no longer has a matching copy where the manifest says";
                    }
                    catch (PipelineStoppedException) { throw; }
                    catch (Exception ex) { keep = "Dropbox re-check failed: " + ex.Message; }
                }

                if (keep != null)
                {
                    result.Action = "Kept";
                    result.Reason = keep;
                }
                else if (ShouldProcess(record.LocalPath, $"Delete local file (Dropbox has it: {evidence})"))
                {
                    // Check the file again right before the delete: a confirmation prompt can wait
                    // a long time, and the file (or a folder above it) may have changed meanwhile.
                    var changed = LocalCopyOperations.VerifyLocalUnchanged(record, rootFinal!);
                    if (changed != null)
                    {
                        result.Action = "Kept";
                        result.Reason = changed;
                    }
                    else
                    {
                        try
                        {
                            var info = new FileInfo(record.LocalPath);
                            if (info.IsReadOnly) info.IsReadOnly = false;
                            info.Delete();
                            result.Action = "Deleted";
                            result.Reason = evidence!;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            result.Action = "Kept";
                            result.Reason = "Delete failed: " + ex.Message;
                        }
                        if (result.Action == "Deleted")
                        {
                            try
                            {
                                File.AppendAllText(log,
                                    $"{DateTime.UtcNow:o}\t{record.LocalPath}\t{record.Length}\t{record.ContentHash}\t{record.Status}\t{evidence}{Environment.NewLine}");
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                WriteWarning($"Deleted '{record.LocalPath}', but could not write the deletion log '{log}': {ex.Message}");
                            }
                        }
                    }
                }
                else
                {
                    result.Action = "WouldDelete";
                    result.Reason = evidence!;
                }
                WriteObject(result);
            }
            WriteProgress(new ProgressRecord(2101, "Removing local copies Dropbox already has", "Done")
                { RecordType = ProgressRecordType.Completed });
        }
    }
}
