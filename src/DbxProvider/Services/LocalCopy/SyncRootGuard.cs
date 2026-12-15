using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace DbxProvider.Services.LocalCopy
{
    /// <summary>
    /// Keeps Compare-DropboxLocalCopy and Remove-DropboxLocalCopy away from the
    /// Dropbox desktop client's own sync folder. If the local folder were inside (or
    /// contained) the sync folder, a "match" could be the Dropbox copy seen a second
    /// time, and deleting it would delete the Dropbox file. The sync folders are read
    /// from the client's <c>info.json</c>, and every comparison uses final paths, so
    /// a junction cannot disguise the sync folder.
    /// </summary>
    public static class SyncRootGuard
    {
        /// <summary>Location of the Dropbox client's <c>info.json</c>. Tests point it at a temp file.</summary>
        internal static string InfoJsonPath { get; set; } = DefaultInfoJsonPath();

        private static string DefaultInfoJsonPath()
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(local, "Dropbox", "info.json");
        }

        /// <summary>Returns the sync folders listed in <c>info.json</c> (personal and
        /// business), or an empty list when the file is missing or unreadable.</summary>
        public static IReadOnlyList<string> GetSyncRoots()
        {
            try
            {
                if (!File.Exists(InfoJsonPath)) return Array.Empty<string>();
                using var doc = JsonDocument.Parse(File.ReadAllText(InfoJsonPath));
                var roots = new List<string>();
                foreach (var account in doc.RootElement.EnumerateObject())
                {
                    if (account.Value.ValueKind == JsonValueKind.Object
                        && account.Value.TryGetProperty("path", out var p)
                        && p.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(p.GetString()))
                    {
                        roots.Add(p.GetString()!);
                    }
                }
                return roots;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return Array.Empty<string>();
            }
        }

        /// <summary>
        /// Throws <see cref="InvalidOperationException"/> when <paramref name="localRoot"/>
        /// is a Dropbox sync folder, lies inside one, or contains one. Returns the sync
        /// folders that were checked (empty when none were found).
        /// </summary>
        public static IReadOnlyList<string> EnsureOutsideSyncRoots(string localRoot)
        {
            var localFinal = LocalFileIdentity.GetFinalPathOf(localRoot);
            var roots = GetSyncRoots();
            foreach (var root in roots)
            {
                var rootFinal = Directory.Exists(root) ? LocalFileIdentity.GetFinalPathOf(root) : Path.GetFullPath(root);
                if (LocalFileIdentity.IsSameOrUnder(localFinal, rootFinal))
                    throw new InvalidOperationException(
                        $"'{localRoot}' is inside the Dropbox sync folder '{root}'. Every file there would match " +
                        "itself. Point at a folder outside Dropbox.");
                if (LocalFileIdentity.IsSameOrUnder(rootFinal, localFinal))
                    throw new InvalidOperationException(
                        $"'{localRoot}' contains the Dropbox sync folder '{root}'. Point at a folder that does " +
                        "not include it.");
            }
            return roots.ToList();
        }
    }
}
