using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DbxProvider.Services.LocalCopy
{
    /// <summary>Why the walker did not hash an entry.</summary>
    public enum LocalSkipReason
    {
        /// <summary>Not skipped: a regular, non-empty, local file.</summary>
        None,
        /// <summary>A junction, symlink or other reparse point. Never followed.</summary>
        ReparsePoint,
        /// <summary>A cloud placeholder (online-only). Not opened, so never hydrated.</summary>
        Placeholder,
        /// <summary>A zero-byte file.</summary>
        Empty,
        /// <summary>A folder that could not be listed.</summary>
        Inaccessible,
    }

    /// <summary>One file or skipped folder found by <see cref="LocalTreeWalker"/>.</summary>
    public sealed class LocalTreeEntry
    {
        public string FullPath { get; init; } = string.Empty;
        public string RelativePath { get; init; } = string.Empty;
        public bool IsDirectory { get; init; }
        public long Length { get; init; }
        public DateTime LastWriteTimeUtc { get; init; }
        public FileAttributes Attributes { get; init; }
        public LocalSkipReason SkipReason { get; init; }
        public string? Detail { get; init; }

        /// <summary>True for a regular, non-empty, local file that should be hashed.</summary>
        public bool IsCandidate => !IsDirectory && SkipReason == LocalSkipReason.None;
    }

    /// <summary>
    /// Walks a local folder tree for Compare-DropboxLocalCopy without ever following
    /// a reparse point. Recursion is manual: each folder is listed one level at a
    /// time and a child folder is entered only when it carries no
    /// <see cref="FileAttributes.ReparsePoint"/> attribute. (Letting .NET recurse with
    /// <c>AttributesToSkip = 0</c> follows junctions; that once walked into a live
    /// repository folder.) Attributes come from the folder listing, so a cloud
    /// placeholder is classified without being opened and is never hydrated.
    /// </summary>
    public static class LocalTreeWalker
    {
        private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
        private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;

        /// <summary>True when the attributes mark a cloud placeholder (online-only or
        /// offline) whose data is not on this disk.</summary>
        public static bool IsPlaceholder(FileAttributes attributes) =>
            (attributes & (RecallOnDataAccess | RecallOnOpen | FileAttributes.Offline)) != 0;

        /// <summary>
        /// Throws unless <paramref name="root"/> is an existing folder that is not a
        /// reparse point and is not reached through one: no folder above it may be a
        /// junction or symlink either, because then the folder really lives somewhere
        /// else (possibly inside the Dropbox sync folder). Returns its full path.
        /// </summary>
        public static string ValidateRoot(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("A folder path is required.", nameof(root));
            var full = Path.GetFullPath(root);
            if (Path.GetPathRoot(full) == full)
                throw new InvalidOperationException($"'{full}' is a filesystem root. Pass a specific subfolder instead.");
            var info = new DirectoryInfo(full);
            if (!info.Exists) throw new DirectoryNotFoundException($"Folder not found: '{full}'.");
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException(
                    $"'{full}' is a reparse point (junction or symlink). Refusing to walk it: pass the real folder instead.");
            for (var parent = info.Parent; parent != null; parent = parent.Parent)
            {
                if (parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidOperationException(
                        $"'{full}' is reached through the junction or symlink '{parent.FullName}'. " +
                        "Refusing to walk it: pass the real folder instead.");
            }
            return full.TrimEnd(Path.DirectorySeparatorChar);
        }

        /// <summary>
        /// Yields every file under <paramref name="root"/> (hashable or skipped, with the
        /// reason) and every folder that was skipped. Folders that are walked are not
        /// yielded. Output order is deterministic (ordinal by name, depth first).
        /// </summary>
        public static IEnumerable<LocalTreeEntry> Walk(string root)
        {
            var fullRoot = ValidateRoot(root);
            var pending = new Stack<string>();
            pending.Push(fullRoot);

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = false, // recursion is manual so links are never entered
                AttributesToSkip = 0,          // see hidden and system files too
                IgnoreInaccessible = false,
                ReturnSpecialDirectories = false,
            };

            while (pending.Count > 0)
            {
                var dir = pending.Pop();
                List<FileSystemInfo> children;
                string? error = null;
                try
                {
                    children = new DirectoryInfo(dir).EnumerateFileSystemInfos("*", options)
                        .OrderBy(c => c.Name, StringComparer.Ordinal)
                        .ToList();
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    children = new List<FileSystemInfo>();
                    error = ex.Message;
                }

                if (error != null)
                {
                    yield return new LocalTreeEntry
                    {
                        FullPath = dir,
                        RelativePath = Relative(fullRoot, dir),
                        IsDirectory = true,
                        SkipReason = LocalSkipReason.Inaccessible,
                        Detail = error,
                    };
                    continue;
                }

                var subdirs = new List<string>();
                foreach (var child in children)
                {
                    var attributes = child.Attributes;
                    bool isDir = child is DirectoryInfo;

                    if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        yield return Entry(fullRoot, child, isDir, LocalSkipReason.ReparsePoint, "not followed");
                        continue;
                    }

                    if (isDir)
                    {
                        subdirs.Add(child.FullName);
                        continue;
                    }

                    var file = (FileInfo)child;
                    var reason = IsPlaceholder(attributes) ? LocalSkipReason.Placeholder
                        : file.Length == 0 ? LocalSkipReason.Empty
                        : LocalSkipReason.None;
                    yield return Entry(fullRoot, child, isDir: false, reason, detail: null);
                }

                // Push in reverse so folders are visited in ordinal order.
                for (int i = subdirs.Count - 1; i >= 0; i--) pending.Push(subdirs[i]);
            }
        }

        private static LocalTreeEntry Entry(string root, FileSystemInfo info, bool isDir, LocalSkipReason reason, string? detail) =>
            new()
            {
                FullPath = info.FullName,
                RelativePath = Relative(root, info.FullName),
                IsDirectory = isDir,
                Length = info is FileInfo f ? f.Length : 0,
                LastWriteTimeUtc = info.LastWriteTimeUtc,
                Attributes = info.Attributes,
                SkipReason = reason,
                Detail = detail,
            };

        private static string Relative(string root, string path) =>
            path.Length <= root.Length ? string.Empty : path.Substring(root.Length + 1);
    }
}
