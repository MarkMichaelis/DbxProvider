using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace DbxProvider.Services.LocalCopy
{
    /// <summary>What Dropbox has for one local file.</summary>
    public enum LocalCopyStatus
    {
        /// <summary>Not classified yet. The default, so a record that was never checked is never deletable.</summary>
        Unknown,
        /// <summary>The current Dropbox file at the mapped path has the same content.</summary>
        MatchedCurrent,
        /// <summary>A current Dropbox file at another path has the same content.</summary>
        MatchedElsewhere,
        /// <summary>An older version at the mapped path has the same content. Versions expire.</summary>
        MatchedRevision,
        /// <summary>The file at the mapped path is deleted; a version in its history has the same content. Versions expire.</summary>
        MatchedDeletedRevision,
        /// <summary>A file exists at the mapped path with different content, and no match was found anywhere checked.</summary>
        Differs,
        /// <summary>Nothing at the mapped path, and no match was found anywhere checked.</summary>
        NotInDropbox,
        /// <summary>Not hashed: reparse point, placeholder, empty file or unlistable folder (see Note).</summary>
        Skipped,
        /// <summary>The check failed (unreadable file, API error). Nothing is known; keep the file.</summary>
        Error,
    }

    /// <summary>One manifest row: a local file and what Dropbox has for it.</summary>
    public sealed class LocalCopyRecord
    {
        public string LocalRoot { get; set; } = string.Empty;
        public string LocalPath { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public long Length { get; set; }
        public DateTime? LastWriteTimeUtc { get; set; }
        public string ContentHash { get; set; } = string.Empty;
        public uint LinkCount { get; set; }
        public LocalCopyStatus Status { get; set; }
        public string DropboxPath { get; set; } = string.Empty;
        public string CurrentRev { get; set; } = string.Empty;
        public string CurrentContentHash { get; set; } = string.Empty;
        public string MatchedRev { get; set; } = string.Empty;
        public string MatchedPath { get; set; } = string.Empty;
        public int ElsewhereCount { get; set; }
        public bool ElsewhereChecked { get; set; }
        public bool RevisionsChecked { get; set; }
        public bool RevisionsTruncated { get; set; }
        public string Note { get; set; } = string.Empty;

        /// <summary>True for every status that means Dropbox holds this content.</summary>
        public bool IsMatched => Status is LocalCopyStatus.MatchedCurrent or LocalCopyStatus.MatchedElsewhere
            or LocalCopyStatus.MatchedRevision or LocalCopyStatus.MatchedDeletedRevision;

        /// <summary>True when the check reached a verdict: matched, differs, or not in Dropbox.
        /// Skipped files and errors are not verdicts.</summary>
        public bool HasDefiniteResult => IsMatched
            || Status is LocalCopyStatus.Differs or LocalCopyStatus.NotInDropbox;

        /// <summary>
        /// The "same folder seen twice" red flag: true when at least one file reached a
        /// verdict and every verdict is a match, so nothing would be kept. Errors and
        /// skipped files do not count either way. <paramref name="verdicts"/> is the
        /// number of files with a verdict.
        /// </summary>
        public static bool EveryVerdictIsAMatch(IEnumerable<LocalCopyRecord> records, out int verdicts)
        {
            var definite = records.Where(r => r.HasDefiniteResult).ToList();
            verdicts = definite.Count;
            return definite.Count > 0 && definite.All(r => r.IsMatched);
        }

        internal void AppendNote(string note) =>
            Note = string.IsNullOrEmpty(Note) ? note : Note + "; " + note;
    }

    /// <summary>
    /// Reads and writes the per-file manifest as CSV (RFC 4180 quoting, UTF-8). The
    /// column order is fixed and the header names match the property names, so the
    /// file also opens cleanly in Excel or with <c>Import-Csv</c>.
    /// </summary>
    public static class LocalCopyManifest
    {
        internal static readonly string[] Columns =
        {
            nameof(LocalCopyRecord.LocalRoot), nameof(LocalCopyRecord.LocalPath), nameof(LocalCopyRecord.RelativePath),
            nameof(LocalCopyRecord.Length), nameof(LocalCopyRecord.LastWriteTimeUtc), nameof(LocalCopyRecord.ContentHash),
            nameof(LocalCopyRecord.LinkCount), nameof(LocalCopyRecord.Status), nameof(LocalCopyRecord.DropboxPath),
            nameof(LocalCopyRecord.CurrentRev), nameof(LocalCopyRecord.CurrentContentHash), nameof(LocalCopyRecord.MatchedRev),
            nameof(LocalCopyRecord.MatchedPath), nameof(LocalCopyRecord.ElsewhereCount), nameof(LocalCopyRecord.ElsewhereChecked),
            nameof(LocalCopyRecord.RevisionsChecked), nameof(LocalCopyRecord.RevisionsTruncated), nameof(LocalCopyRecord.Note),
        };

        /// <summary>Writes <paramref name="records"/> to <paramref name="path"/>, replacing the file.</summary>
        public static void Write(string path, IEnumerable<LocalCopyRecord> records)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var temp = path + ".tmp";
            using (var writer = new StreamWriter(temp, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)))
            {
                writer.WriteLine(string.Join(",", Columns));
                foreach (var r in records)
                {
                    var values = new[]
                    {
                        r.LocalRoot, r.LocalPath, r.RelativePath,
                        r.Length.ToString(CultureInfo.InvariantCulture),
                        r.LastWriteTimeUtc?.ToString("o", CultureInfo.InvariantCulture) ?? string.Empty,
                        r.ContentHash, r.LinkCount.ToString(CultureInfo.InvariantCulture), r.Status.ToString(),
                        r.DropboxPath, r.CurrentRev, r.CurrentContentHash, r.MatchedRev, r.MatchedPath,
                        r.ElsewhereCount.ToString(CultureInfo.InvariantCulture), r.ElsewhereChecked.ToString(),
                        r.RevisionsChecked.ToString(), r.RevisionsTruncated.ToString(), r.Note,
                    };
                    writer.WriteLine(string.Join(",", values.Select(Quote)));
                }
            }
            File.Move(temp, path, overwrite: true);
        }

        /// <summary>Reads a manifest written by <see cref="Write"/>.</summary>
        public static List<LocalCopyRecord> Read(string path)
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            var rows = ParseCsv(text);
            if (rows.Count == 0) throw new InvalidDataException($"'{path}' is empty.");
            var header = rows[0];
            var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < header.Count; i++) index[header[i].Trim('﻿')] = i;
            foreach (var col in Columns)
                if (!index.ContainsKey(col))
                    throw new InvalidDataException($"'{path}' is not a Compare-DropboxLocalCopy manifest: column '{col}' is missing.");

            var result = new List<LocalCopyRecord>();
            for (int r = 1; r < rows.Count; r++)
            {
                var row = rows[r];
                if (row.Count == 1 && row[0].Length == 0) continue; // trailing blank line
                string Get(string col) => index[col] < row.Count ? row[index[col]] : string.Empty;
                result.Add(new LocalCopyRecord
                {
                    LocalRoot = Get(nameof(LocalCopyRecord.LocalRoot)),
                    LocalPath = Get(nameof(LocalCopyRecord.LocalPath)),
                    RelativePath = Get(nameof(LocalCopyRecord.RelativePath)),
                    Length = long.Parse(Get(nameof(LocalCopyRecord.Length)), CultureInfo.InvariantCulture),
                    LastWriteTimeUtc = string.IsNullOrEmpty(Get(nameof(LocalCopyRecord.LastWriteTimeUtc))) ? null
                        : DateTime.Parse(Get(nameof(LocalCopyRecord.LastWriteTimeUtc)), CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind),
                    ContentHash = Get(nameof(LocalCopyRecord.ContentHash)),
                    LinkCount = uint.Parse(Get(nameof(LocalCopyRecord.LinkCount)), CultureInfo.InvariantCulture),
                    Status = Enum.Parse<LocalCopyStatus>(Get(nameof(LocalCopyRecord.Status))),
                    DropboxPath = Get(nameof(LocalCopyRecord.DropboxPath)),
                    CurrentRev = Get(nameof(LocalCopyRecord.CurrentRev)),
                    CurrentContentHash = Get(nameof(LocalCopyRecord.CurrentContentHash)),
                    MatchedRev = Get(nameof(LocalCopyRecord.MatchedRev)),
                    MatchedPath = Get(nameof(LocalCopyRecord.MatchedPath)),
                    ElsewhereCount = int.Parse(Get(nameof(LocalCopyRecord.ElsewhereCount)), CultureInfo.InvariantCulture),
                    ElsewhereChecked = bool.Parse(Get(nameof(LocalCopyRecord.ElsewhereChecked))),
                    RevisionsChecked = bool.Parse(Get(nameof(LocalCopyRecord.RevisionsChecked))),
                    RevisionsTruncated = bool.Parse(Get(nameof(LocalCopyRecord.RevisionsTruncated))),
                    Note = Get(nameof(LocalCopyRecord.Note)),
                });
            }
            return result;
        }

        private static string Quote(string? value)
        {
            value ??= string.Empty;
            bool needs = value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 || value.StartsWith(" ") || value.EndsWith(" ");
            return needs ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
        }

        private static List<List<string>> ParseCsv(string text)
        {
            var rows = new List<List<string>>();
            var row = new List<string>();
            var field = new StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (inQuotes)
                {
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                        else inQuotes = false;
                    }
                    else field.Append(c);
                    continue;
                }
                switch (c)
                {
                    case '"': inQuotes = true; break;
                    case ',': row.Add(field.ToString()); field.Clear(); break;
                    case '\r': break;
                    case '\n': row.Add(field.ToString()); field.Clear(); rows.Add(row); row = new List<string>(); break;
                    default: field.Append(c); break;
                }
            }
            if (field.Length > 0 || row.Count > 0) { row.Add(field.ToString()); rows.Add(row); }
            return rows;
        }
    }
}
