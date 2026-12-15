using System;
using System.Collections.Generic;
using System.Linq;
using IntelliTect.Dropbox;

namespace DbxProvider.Services.LocalCopy
{
    /// <summary>
    /// Decides one local file's status from what Dropbox has. Order of preference,
    /// strongest evidence first:
    /// <list type="number">
    /// <item>the current file at the mapped path (<see cref="LocalCopyStatus.MatchedCurrent"/>);</item>
    /// <item>a current file at another path (<see cref="LocalCopyStatus.MatchedElsewhere"/>) -- a
    ///   live file does not expire, so it outranks a version;</item>
    /// <item>a version at the mapped path (<see cref="LocalCopyStatus.MatchedRevision"/>, or
    ///   <see cref="LocalCopyStatus.MatchedDeletedRevision"/> when that file is deleted);</item>
    /// <item>otherwise <see cref="LocalCopyStatus.Differs"/> when a live file sits at the mapped
    ///   path, else <see cref="LocalCopyStatus.NotInDropbox"/>.</item>
    /// </list>
    /// </summary>
    public static class LocalCopyClassifier
    {
        /// <param name="localHash">The local file's Dropbox content hash.</param>
        /// <param name="current">Metadata at the mapped path (may be deleted or a folder), or null when nothing is there.</param>
        /// <param name="revisions">Versions at the mapped path, or null when they were not listed.</param>
        /// <param name="confirmedElsewherePath">A live file at another path whose hash was confirmed, or null.</param>
        public static (LocalCopyStatus Status, string MatchedRev) Classify(string localHash, DropboxItem? current,
            IReadOnlyList<DropboxRevision>? revisions, string? confirmedElsewherePath)
        {
            if (string.IsNullOrEmpty(localHash)) throw new ArgumentException("A content hash is required.", nameof(localHash));

            bool liveFile = current != null && !current.IsFolder && !current.IsDeleted;
            if (liveFile && SameHash(current!.ContentHash, localHash))
                return (LocalCopyStatus.MatchedCurrent, current.Rev);

            if (!string.IsNullOrEmpty(confirmedElsewherePath))
                return (LocalCopyStatus.MatchedElsewhere, string.Empty);

            var rev = revisions?.FirstOrDefault(r => SameHash(r.ContentHash, localHash));
            if (rev != null)
                return (liveFile ? LocalCopyStatus.MatchedRevision : LocalCopyStatus.MatchedDeletedRevision, rev.Rev);

            return (liveFile ? LocalCopyStatus.Differs : LocalCopyStatus.NotInDropbox, string.Empty);
        }

        /// <summary>Compares two content hashes (hex, case-insensitive). Empty never matches.</summary>
        public static bool SameHash(string? a, string? b) =>
            !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
