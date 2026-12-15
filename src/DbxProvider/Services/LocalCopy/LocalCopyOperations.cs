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

        /// <summary>How many same-content files elsewhere are confirmed live before giving up.</summary>
        public const int MaxElsewhereConfirmations = 3;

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
            catch (Exception ex) when (ex is not OperationCanceledException)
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
                        foreach (var candidate in others.Take(MaxElsewhereConfirmations))
                        {
                            var live = await TryGetMetadataAsync(service, candidate, includeDeleted: false, ct).ConfigureAwait(false);
                            if (live != null && !live.IsFolder && LocalCopyClassifier.SameHash(live.ContentHash, record.ContentHash))
                            {
                                confirmed = live.Path;
                                break;
                            }
                        }
                        if (confirmed == null && others.Count > MaxElsewhereConfirmations)
                            record.AppendNote($"Only {MaxElsewhereConfirmations} of {others.Count} same-content files elsewhere were checked live");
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
        /// <remarks>
        /// <paramref name="ct"/> is honoured only before the upload starts. From then on
        /// the sequence runs to the end: an abandoned upload can still land in Dropbox,
        /// and stopping before the restore would leave the local copy as the current file.
        /// A failed upload is never taken at its word either: Dropbox is re-read to learn
        /// whether the write landed (a lost response, or a retry that then hit the rev
        /// conflict).
        /// </remarks>
        public static async Task<string?> InsertVersionAsync(DropboxServiceClient service, LocalCopyRecord record,
            CancellationToken ct)
        {
            if (record.Status != LocalCopyStatus.Differs)
                throw new InvalidOperationException("Only a record whose status is Differs can be added as a version.");
            ct.ThrowIfCancellationRequested();

            var none = CancellationToken.None;
            var expectedRev = record.CurrentRev;
            var expectedHash = record.CurrentContentHash;
            var modified = record.LastWriteTimeUtc ?? DateTime.UtcNow;
            var path = record.DropboxPath;

            DropboxItem uploaded;
            try
            {
                using var stream = LocalFileIdentity.OpenRead(record.LocalPath);
                uploaded = await service.UploadVersionAsync(path, stream, expectedRev, modified, record.ContentHash, none)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var (landed, failure) = await FindLandedUploadAsync(service, record, expectedRev, ex).ConfigureAwait(false);
                if (landed == null) return Fail(record, failure!);
                uploaded = landed;
            }

            bool uploadedExpected = LocalCopyClassifier.SameHash(uploaded.ContentHash, record.ContentHash);

            DropboxItem restored;
            try
            {
                restored = await service.RestoreAsync(path, expectedRev, none).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return Fail(record,
                    $"ACTION NEEDED: the local copy is now the CURRENT Dropbox file (rev {uploaded.Rev}) because restoring " +
                    $"rev {expectedRev} failed: {ex.Message}. Run: Restore-DropboxRevision -Path '{path}' -Rev {expectedRev}");
            }

            if (!LocalCopyClassifier.SameHash(restored.ContentHash, expectedHash))
                return Fail(record,
                    $"ACTION NEEDED: after the restore the current content hash is {restored.ContentHash}, not the original " +
                    $"{expectedHash}. Check '{path}' with Get-DropboxRevision.");

            if (!uploadedExpected)
                return Fail(record,
                    $"The uploaded version (rev {uploaded.Rev}) has hash {uploaded.ContentHash}, not the scanned " +
                    $"{record.ContentHash}: the local file changed. The current content was restored (rev {restored.Rev}).");

            List<DropboxRevision> history;
            try
            {
                history = await ListRevisionsOrEmptyAsync(service, path, none).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return Fail(record,
                    $"The local copy was stored as rev {uploaded.Rev} and the current content restored (rev {restored.Rev}), " +
                    $"but the history could not be listed to confirm it: {ex.Message}. Run Compare-DropboxLocalCopy again to re-check.");
            }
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
        /// After a failed version upload, re-reads the Dropbox file to learn what happened.
        /// Returns the landed upload's metadata when the local content is now the current
        /// file (so the caller restores the previous revision), otherwise the failure message.
        /// </summary>
        private static async Task<(DropboxItem? Landed, string? Failure)> FindLandedUploadAsync(
            DropboxServiceClient service, LocalCopyRecord record, string expectedRev, Exception uploadError)
        {
            var none = CancellationToken.None;
            var path = record.DropboxPath;
            try
            {
                var now = await TryGetMetadataAsync(service, path, includeDeleted: false, none).ConfigureAwait(false);
                bool live = now != null && !now.IsFolder && !now.IsDeleted;
                if (live && now!.Rev == expectedRev)
                    return (null, "Version not added; Dropbox unchanged when re-checked: " + uploadError.Message);
                if (live && LocalCopyClassifier.SameHash(now!.ContentHash, record.ContentHash))
                    return (now, null); // the write landed although the call failed

                var history = await ListRevisionsOrEmptyAsync(service, path, none).ConfigureAwait(false);
                var stored = history.FirstOrDefault(r => LocalCopyClassifier.SameHash(r.ContentHash, record.ContentHash));
                var nowRev = live ? now!.Rev : "(no current file)";
                return stored == null
                    ? (null, $"Version not added; Dropbox unchanged by this run: the file changed since the check " +
                             $"(rev {expectedRev} -> {nowRev}), so the upload was refused ({uploadError.Message}). " +
                             "Run Compare-DropboxLocalCopy again.")
                    : (null, $"Check '{path}' with Get-DropboxRevision: the local copy was stored as rev {stored.Rev}, but the " +
                             $"file changed again afterwards (now {nowRev}). Nothing was restored.");
            }
            catch (Exception checkError)
            {
                return (null,
                    $"ACTION NEEDED: adding the version failed ({uploadError.Message}) and '{path}' could not be re-checked " +
                    $"({checkError.Message}). Check it with Get-DropboxRevision; if the local copy is the current file, run: " +
                    $"Restore-DropboxRevision -Path '{path}' -Rev {expectedRev}");
            }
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

            try
            {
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
            catch (Exception ex) when (ex is not OperationCanceledException)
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
