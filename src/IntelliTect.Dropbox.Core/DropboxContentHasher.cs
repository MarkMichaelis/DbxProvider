using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IntelliTect.Dropbox
{
    /// <summary>
    /// Computes the Dropbox <c>content_hash</c> of a byte stream locally, so a local
    /// file can be compared with Dropbox metadata without downloading anything.
    /// The algorithm (from the Dropbox API docs): split the content into 4 MiB
    /// blocks (the last may be shorter), SHA-256 each block, concatenate the
    /// binary digests, and SHA-256 that concatenation. The result is lowercase hex.
    /// </summary>
    public static class DropboxContentHasher
    {
        /// <summary>The Dropbox content-hash block size: 4 MiB.</summary>
        public const int BlockSize = 4 * 1024 * 1024;

        /// <summary>Hashes <paramref name="content"/> from its current position to the end.</summary>
        public static string Compute(Stream content)
        {
            if (content == null) throw new ArgumentNullException(nameof(content));
            var buffer = new byte[BlockSize];
            using var overall = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var block = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while (true)
            {
                int filled = Fill(content, buffer);
                if (filled == 0) break;
                block.AppendData(buffer, 0, filled);
                overall.AppendData(block.GetHashAndReset());
                if (filled < BlockSize) break;
            }
            return ToHex(overall.GetHashAndReset());
        }

        /// <summary>Asynchronously hashes <paramref name="content"/> from its current position to the end.</summary>
        public static async Task<string> ComputeAsync(Stream content, CancellationToken cancellationToken = default)
        {
            if (content == null) throw new ArgumentNullException(nameof(content));
            var buffer = new byte[BlockSize];
            using var overall = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var block = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while (true)
            {
                int filled = await FillAsync(content, buffer, cancellationToken).ConfigureAwait(false);
                if (filled == 0) break;
                block.AppendData(buffer, 0, filled);
                overall.AppendData(block.GetHashAndReset());
                if (filled < BlockSize) break;
            }
            return ToHex(overall.GetHashAndReset());
        }

        /// <summary>Hashes the file at <paramref name="path"/>.</summary>
        public static string ComputeFile(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 1, FileOptions.SequentialScan);
            return Compute(stream);
        }

        // Reads until the buffer is full or the stream ends, so short reads never
        // split one 4 MiB block into several.
        private static int Fill(Stream content, byte[] buffer)
        {
            int total = 0;
            while (total < buffer.Length)
            {
                int read = content.Read(buffer, total, buffer.Length - total);
                if (read <= 0) break;
                total += read;
            }
            return total;
        }

        private static async Task<int> FillAsync(Stream content, byte[] buffer, CancellationToken ct)
        {
            int total = 0;
            while (total < buffer.Length)
            {
                int read = await content.ReadAsync(buffer, total, buffer.Length - total, ct).ConfigureAwait(false);
                if (read <= 0) break;
                total += read;
            }
            return total;
        }

        private static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }
}
