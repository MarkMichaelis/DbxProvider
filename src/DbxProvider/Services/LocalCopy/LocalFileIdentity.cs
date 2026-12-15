using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DbxProvider.Services.LocalCopy
{
    /// <summary>
    /// Identity facts about an opened local file or folder: its final path (with
    /// every junction and symlink resolved by Windows) and its hard-link count. These
    /// prove that a local file is not the Dropbox copy seen a second time through a
    /// link. On non-Windows platforms the final path falls back to the full path and
    /// the link count to 1.
    /// </summary>
    public static class LocalFileIdentity
    {
        private const uint FileFlagBackupSemantics = 0x02000000;
        private const uint FileShareAll = 0x00000007;
        private const uint OpenExisting = 3;
        private const uint FileReadAttributes = 0x80;

        /// <summary>Opens <paramref name="path"/> for sequential read and returns the stream.
        /// The caller owns the stream.</summary>
        public static FileStream OpenRead(string path) =>
            new(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.SequentialScan);

        /// <summary>Returns the final path of an open handle, without the <c>\\?\</c> prefix.</summary>
        public static string GetFinalPath(SafeFileHandle handle, string fallback)
        {
            if (!OperatingSystem.IsWindows()) return Path.GetFullPath(fallback);
            var buffer = new char[1024];
            while (true)
            {
                uint len = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
                if (len == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
                if (len < buffer.Length) return StripPrefix(new string(buffer, 0, (int)len));
                buffer = new char[len + 1];
            }
        }

        /// <summary>Returns the number of hard links to the open file.</summary>
        public static uint GetLinkCount(SafeFileHandle handle)
        {
            if (!OperatingSystem.IsWindows()) return 1;
            if (!GetFileInformationByHandle(handle, out var info))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return info.NumberOfLinks;
        }

        /// <summary>Returns the final path of an existing folder (or file), resolving
        /// every junction and symlink on the way, or the full path when it cannot be opened.</summary>
        public static string GetFinalPathOf(string path)
        {
            var full = Path.GetFullPath(path);
            if (!OperatingSystem.IsWindows()) return full;
            using var handle = CreateFileW(full, FileReadAttributes, FileShareAll, IntPtr.Zero, OpenExisting,
                FileFlagBackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid) return full.TrimEnd(Path.DirectorySeparatorChar);
            return GetFinalPath(handle, full).TrimEnd(Path.DirectorySeparatorChar);
        }

        /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> or lies inside it.
        /// Compares case-insensitively on whole path segments.</summary>
        public static bool IsSameOrUnder(string path, string folder)
        {
            var p = path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var f = folder.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return p.StartsWith(f, StringComparison.OrdinalIgnoreCase);
        }

        private static string StripPrefix(string path)
        {
            if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + path.Substring(8);
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path.Substring(4);
            return path;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandleFileInformation
        {
            public uint FileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, [Out] char[] lpszFilePath,
            uint cchFilePath, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out ByHandleFileInformation info);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);
    }
}
