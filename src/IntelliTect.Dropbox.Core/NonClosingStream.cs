using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace IntelliTect.Dropbox
{
    /// <summary>
    /// Passes every call through to an inner stream except disposal. The Dropbox SDK
    /// disposes a request body when the request finishes, so a retried upload would
    /// otherwise find the caller's stream already closed.
    /// </summary>
    internal sealed class NonClosingStream : Stream
    {
        private readonly Stream _inner;

        public NonClosingStream(Stream inner) => _inner = inner ?? throw new ArgumentNullException(nameof(inner));

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        /// <summary>Leaves the inner stream open; its owner disposes it.</summary>
        protected override void Dispose(bool disposing)
        {
        }
    }
}
