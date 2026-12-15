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
        /// <summary>Where the Dropbox client may keep <c>info.json</c>: under
        /// %LOCALAPPDATA% and under %APPDATA%. Tests point it at temp files.</summary>
        internal static IReadOnlyList<string> InfoJsonPaths { get; set; } = DefaultInfoJsonPaths();

        private static IReadOnlyList<string> DefaultInfoJsonPaths() => new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dropbox", "info.json"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Dropbox", "info.json"),
        };

        /// <summary>Returns the sync folders (personal and business) listed in every
        /// <c>info.json</c> that exists, without duplicates; an empty list when none can be read.</summary>
        public static IReadOnlyList<string> GetSyncRoots()
        {
            var roots = new List<string>();
            foreach (var file in InfoJsonPaths)
            {
                foreach (var root in ReadSyncRoots(file))
                {
                    if (!roots.Contains(root, StringComparer.OrdinalIgnoreCase)) roots.Add(root);
                }
            }
            return roots;
        }

        private static IEnumerable<string> ReadSyncRoots(string infoJson)
        {
            try
            {
                if (!File.Exists(infoJson)) return Array.Empty<string>();
                using var doc = JsonDocument.Parse(File.ReadAllText(infoJson));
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
