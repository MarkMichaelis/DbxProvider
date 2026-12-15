using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IntelliTect.Dropbox;

namespace DbxProvider.Services.LocalCopy
{
    /// <summary>Counts and bytes for one status, emitted by Compare-DropboxLocalCopy.</summary>
    public sealed class LocalCopySummary
    {
        public LocalCopyStatus Status { get; set; }
        public int Files { get; set; }
        public long Bytes { get; set; }
        public double GB => Math.Round(Bytes / (1024d * 1024 * 1024), 2);
        public string ManifestPath { get; set; } = string.Empty;
    }

    /// <summary>The outcome for one manifest row, emitted by Remove-DropboxLocalCopy.</summary>
    public sealed class LocalCopyRemoval
    {
        public string LocalPath { get; set; } = string.Empty;
        public LocalCopyStatus Status { get; set; }
        /// <summary>Deleted, WouldDelete (under -WhatIf or a declined -Confirm) or Kept.</summary>
        public string Action { get; set; } = string.Empty;
        public long Bytes { get; set; }
        /// <summary>For Deleted/WouldDelete: the Dropbox evidence. For Kept: why the file was kept.</summary>
        public string Reason { get; set; } = string.Empty;
    }

    /// <summary>
    /// The checks shared by Compare-DropboxLocalCopy and Remove-DropboxLocalCopy:
    /// path mapping, local hashing with identity proof, Dropbox lookups that tell
    /// "not found" apart from failure, the version insert, and the re-verification
    /// run just before a delete.
    /// </summary>
    public static class LocalCopyOperations
    {
        /// <summary>The Dropbox API maximum for list_revisions.</summary>
        public const int MaxRevisions = 100;

        /// <summary>Normalizes a Dropbox folder such as <c>Photos</c>, <c>/Photos/</c> or <c>Dbx:\Photos</c>
        /// to <c>/Photos</c>; the account root becomes an empty string.</summary>
        public static string NormalizeDropboxRoot(string? dropboxRoot)
        {
            var value = (dropboxRoot ?? string.Empty).Replace('\\', '/').Trim();
            int colon = value.IndexOf(':');
            int slash = value.IndexOf('/');
            if (colon >= 0 && (slash < 0 || slash > colon))
                value = value.Substring(colon + 1); // drop a leading drive qualifier such as "Dbx:"
            value = value.Trim('/');
            return value.Length == 0 ? string.Empty : "/" + value;
        }

        /// <summary>Maps a path relative to the local root to its Dropbox path under <paramref name="dropboxRoot"/>.</summary>
        public static string MapToDropbox(string dropboxRoot, string relativePath) =>
            NormalizeDropboxRoot(dropboxRoot) + "/" + relativePath.Replace('\\', '/').TrimStart('/');

        /// <summary>
        /// Hashes the local file named by <paramref name="record"/> and proves its identity:
        /// the opened file's final path must lie under <paramref name="rootFinal"/> and
        /// outside every sync folder, and its hard-link count is recorded. On any failure
        /// the record becomes <see cref="LocalCopyStatus.Error"/>.
        /// </summary>
        public static void HashLocal(LocalCopyRecord record, string rootFinal, IReadOnlyList<string> syncRootFinals)
        {
            try
            {
                using var stream = LocalFileIdentity.OpenRead(record.LocalPath);
                var final = LocalFileIdentity.GetFinalPath(stream.SafeFileHandle, record.LocalPath);
                if (!LocalFileIdentity.IsSameOrUnder(final, rootFinal))
                {
                    Fail(record, $"Opened file resolves to '{final}', outside the scanned folder; not followed.");
                    return;
                }
                if (syncRootFinals.Any(s => LocalFileIdentity.IsSameOrUnder(final, s)))
                {
                    Fail(record, $"Opened file resolves into the Dropbox sync folder ('{final}').");
                    return;
                }
                record.LinkCount = LocalFileIdentity.GetLinkCount(stream.SafeFileHandle);
                if (record.LinkCount > 1)
                    record.AppendNote($"HardLinked ({record.LinkCount} links): deleting it frees no space and Remove-DropboxLocalCopy keeps it");
                record.ContentHash = DropboxContentHasher.Compute(stream);
                if (stream.Length != record.Length)
                    record.AppendNote($"Size changed while scanning ({record.Length} -> {stream.Length})");
                record.Length = stream.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                Fail(record, "Could not read the local file: " + ex.Message);
            }
        }

        /// <summary>Returns metadata at <paramref name="path"/> (including a deleted file's
        /// tombstone), or null when nothing was ever there. Other failures throw.</summary>
        public static async Task<DropboxItem?> TryGetMetadataAsync(DropboxServiceClient service, string path,
            bool includeDeleted, CancellationToken ct)
        {
            try { return await service.GetMetadataAsync(path, includeDeleted, ct).ConfigureAwait(false); }
            catch (Exception ex) when (DropboxServiceClient.IsPathNotFound(ex)) { return null; }
        }

        /// <summary>Lists up to <see cref="MaxRevisions"/> versions at <paramref name="path"/>;
        /// an empty list when the path never existed. Other failures throw.</summary>
        public static async Task<List<DropboxRevision>> ListRevisionsOrEmptyAsync(DropboxServiceClient service,
            string path, CancellationToken ct)
        {
            try { return await service.ListRevisionsAsync(path, MaxRevisions, ct).ConfigureAwait(false); }
            catch (Exception ex) when (DropboxServiceClient.IsPathNotFound(ex)) { return new List<DropboxRevision>(); }
        }

        /// <summary>
        /// Compares one hashed record with Dropbox and sets its status: the current file
        /// at the mapped path, then (when <paramref name="elsewhere"/> is given) live files
        /// elsewhere with the same hash -- each confirmed with a live metadata call -- then
        /// the versions at the mapped path. API failures make the record an
        /// <see cref="LocalCopyStatus.Error"/>, never a "not in Dropbox".
        /// </summary>
        public static async Task CheckDropboxAsync(DropboxServiceClient service, LocalCopyRecord record,
            IReadOnlyDictionary<string, List<string>>? elsewhere, CancellationToken ct)
        {
            try
            {
                var current = await TryGetMetadataAsync(service, record.DropboxPath, includeDeleted: true, ct).ConfigureAwait(false);
                if (current != null && current.IsFolder)
                    record.AppendNote("A folder exists at the Dropbox path");
                if (current != null && !current.IsFolder && !current.IsDeleted)
                {
                    record.CurrentRev = current.Rev;
                    record.CurrentContentHash = current.ContentHash;
                }

                bool liveMatch = current != null && !current.IsFolder && !current.IsDeleted
                                 && LocalCopyClassifier.SameHash(current.ContentHash, record.ContentHash);

                string? confirmed = null;
                if (!liveMatch && elsewhere != null)
                {
                    record.ElsewhereChecked = true;
                    if (elsewhere.TryGetValue(record.ContentHash, out var candidates))
                    {
                        var others = candidates
                            .Where(c => !string.Equals(c, record.DropboxPath, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        record.ElsewhereCount = others.Count;
                        // The cache may be stale: confirm a hit against Dropbox before trusting it.
                        foreach (var candidate in others.Take(3))
                        {
                            var live = await TryGetMetadataAsync(service, candidate, includeDeleted: false, ct).ConfigureAwait(false);
                            if (live != null && !live.IsFolder && LocalCopyClassifier.SameHash(live.ContentHash, record.ContentHash))
                            {
                                confirmed = live.Path;
                                break;
                            }
                        }
                    }
                }

                List<DropboxRevision>? revisions = null;
                if (!liveMatch && current != null && !current.IsFolder)
                {
                    revisions = await ListRevisionsOrEmptyAsync(service, record.DropboxPath, ct).ConfigureAwait(false);
                    record.RevisionsChecked = true;
                    record.RevisionsTruncated = revisions.Count >= MaxRevisions;
                    if (record.RevisionsTruncated)
                        record.AppendNote($"Only the newest {MaxRevisions} versions were checked");
                }

                var (status, rev) = LocalCopyClassifier.Classify(record.ContentHash, current, revisions, confirmed);
                record.Status = status;
                record.MatchedRev = rev;
                record.MatchedPath = status == LocalCopyStatus.MatchedElsewhere ? confirmed ?? string.Empty : string.Empty;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Fail(record, "Dropbox check failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Adds the local content of a <see cref="LocalCopyStatus.Differs"/> record as an
        /// older version of its Dropbox file while keeping the current content on top:
        /// upload in update-if-rev mode (so a file that changed since the check is never
        /// overwritten), then restore the captured current revision, then verify by
        /// content hash that the original content is current and the local content is in
        /// the history. Returns null on success, or the failure message (the record is
        /// updated either way).
        /// </summary>
        public static async Task<string?> InsertVersionAsync(DropboxServiceClient service, LocalCopyRecord record,
            CancellationToken ct)
        {
            if (record.Status != LocalCopyStatus.Differs)
                throw new InvalidOperationException("Only a record whose status is Differs can be added as a version.");

            var expectedRev = record.CurrentRev;
            var expectedHash = record.CurrentContentHash;
            var modified = record.LastWriteTimeUtc ?? DateTime.UtcNow;

            DropboxItem uploaded;
            try
            {
                using var stream = LocalFileIdentity.OpenRead(record.LocalPath);
                uploaded = await service.UploadVersionAsync(record.DropboxPath, stream, expectedRev, modified,
                    record.ContentHash, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // Nothing reached Dropbox (or Dropbox refused it); the current file is untouched.
                return Fail(record, "Version not added; Dropbox unchanged: " + ex.Message);
            }

            bool uploadedExpected = LocalCopyClassifier.SameHash(uploaded.ContentHash, record.ContentHash);

            DropboxItem restored;
            try
            {
                restored = await service.RestoreAsync(record.DropboxPath, expectedRev, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return Fail(record,
                    $"ACTION NEEDED: the local copy is now the CURRENT Dropbox file (rev {uploaded.Rev}) because restoring " +
                    $"rev {expectedRev} failed: {ex.Message}. Run: Restore-DropboxRevision -Path '{record.DropboxPath}' -Rev {expectedRev}");
            }

            if (!LocalCopyClassifier.SameHash(restored.ContentHash, expectedHash))
                return Fail(record,
                    $"ACTION NEEDED: after the restore the current content hash is {restored.ContentHash}, not the original " +
                    $"{expectedHash}. Check '{record.DropboxPath}' with Get-DropboxRevision.");

            if (!uploadedExpected)
                return Fail(record,
                    $"The uploaded version (rev {uploaded.Rev}) has hash {uploaded.ContentHash}, not the scanned " +
                    $"{record.ContentHash}: the local file changed. The current content was restored (rev {restored.Rev}).");

            var history = await ListRevisionsOrEmptyAsync(service, record.DropboxPath, ct).ConfigureAwait(false);
            if (!history.Any(r => r.Rev == uploaded.Rev && LocalCopyClassifier.SameHash(r.ContentHash, record.ContentHash)))
                return Fail(record,
                    $"The added version (rev {uploaded.Rev}) is not in the file's history. The current content is intact (rev {restored.Rev}).");

            record.Status = LocalCopyStatus.MatchedRevision;
            record.MatchedRev = uploaded.Rev;
            record.CurrentRev = restored.Rev;
            record.RevisionsChecked = true;
            record.AppendNote($"VersionAdded: local copy stored as rev {uploaded.Rev}; current content restored as rev {restored.Rev}");
            return null;
        }

        /// <summary>
        /// Re-checks a local file just before deletion. Returns null when the file is
        /// unchanged and safe to consider, otherwise the reason to keep it.
        /// </summary>
        public static string? VerifyLocalUnchanged(LocalCopyRecord record, string rootFinal)
        {
            var path = record.LocalPath;
            if (!LocalFileIdentity.IsSameOrUnder(path, record.LocalRoot) || string.Equals(path.TrimEnd('\\'), record.LocalRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return "The path is not inside the manifest's local folder";
            if (!File.Exists(path)) return "The file no longer exists";

            // No component between the file and the root may be a junction or symlink.
            var root = record.LocalRoot.TrimEnd('\\');
            for (var p = path; p != null && p.Length >= root.Length; p = Path.GetDirectoryName(p))
            {
                if (File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))
                    return $"'{p}' is a reparse point (junction or symlink)";
                if (string.Equals(p.TrimEnd('\\'), root, StringComparison.OrdinalIgnoreCase)) break;
            }

            var info = new FileInfo(path);
            if (LocalTreeWalker.IsPlaceholder(info.Attributes)) return "The file is now a cloud placeholder";
            if (info.Length != record.Length) return $"The size changed ({record.Length} -> {info.Length})";

            try
            {
                using var stream = LocalFileIdentity.OpenRead(path);
                var final = LocalFileIdentity.GetFinalPath(stream.SafeFileHandle, path);
                if (!LocalFileIdentity.IsSameOrUnder(final, rootFinal))
                    return $"The file resolves to '{final}', outside the scanned folder";
                var links = LocalFileIdentity.GetLinkCount(stream.SafeFileHandle);
                if (links != 1) return $"The file has {links} hard links; deleting one frees no space";
                var hash = DropboxContentHasher.Compute(stream);
                if (!LocalCopyClassifier.SameHash(hash, record.ContentHash))
                    return "The content changed since the manifest was written";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                return "Could not read the file: " + ex.Message;
            }
            return null;
        }

        /// <summary>
        /// Confirms, live, that Dropbox still holds the record's content where the
        /// manifest says. Returns the evidence on success, or null.
        /// </summary>
        public static async Task<string?> VerifyDropboxStillHasAsync(DropboxServiceClient service, LocalCopyRecord record,
            CancellationToken ct)
        {
            switch (record.Status)
            {
                case LocalCopyStatus.MatchedCurrent:
                case LocalCopyStatus.MatchedElsewhere:
                {
                    var target = record.Status == LocalCopyStatus.MatchedCurrent ? record.DropboxPath : record.MatchedPath;
                    if (string.IsNullOrEmpty(target)) return null;
                    var live = await TryGetMetadataAsync(service, target, includeDeleted: false, ct).ConfigureAwait(false);
                    return live != null && !live.IsFolder && !live.IsDeleted
                           && LocalCopyClassifier.SameHash(live.ContentHash, record.ContentHash)
                        ? $"current file {live.Path} (rev {live.Rev})"
                        : null;
                }
                case LocalCopyStatus.MatchedRevision:
                case LocalCopyStatus.MatchedDeletedRevision:
                {
                    if (string.IsNullOrEmpty(record.MatchedRev)) return null;
                    var revisions = await ListRevisionsOrEmptyAsync(service, record.DropboxPath, ct).ConfigureAwait(false);
                    var rev = revisions.FirstOrDefault(r => r.Rev == record.MatchedRev
                                                            && LocalCopyClassifier.SameHash(r.ContentHash, record.ContentHash));
                    return rev == null ? null : $"version {rev.Rev} of {record.DropboxPath} (versions expire)";
                }
                default:
                    return null;
            }
        }

        private static string Fail(LocalCopyRecord record, string message)
        {
            record.Status = LocalCopyStatus.Error;
            record.AppendNote(message);
            return message;
        }
    }
}
