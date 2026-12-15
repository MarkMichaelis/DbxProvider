using System.Security.Cryptography;
using FluentAssertions;
using IntelliTect.Dropbox;
using Xunit;

namespace Dbx.Core.UnitTests;

/// <summary>
/// Behavior tests for the Dropbox content hash: SHA-256 of each 4 MiB block,
/// then SHA-256 of the concatenated block digests, as lowercase hex.
/// </summary>
public class DropboxContentHasherTests
{
    private const int Block = 4 * 1024 * 1024;

    /// <summary>Independent reference implementation written straight from the
    /// Dropbox spec, used to cross-check the production hasher.</summary>
    private static string Reference(byte[] data)
    {
        using var sha = SHA256.Create();
        var concat = new List<byte>();
        for (int offset = 0; offset < data.Length; offset += Block)
        {
            int len = Math.Min(Block, data.Length - offset);
            concat.AddRange(sha.ComputeHash(data, offset, len));
        }
        return Convert.ToHexString(sha.ComputeHash(concat.ToArray())).ToLowerInvariant();
    }

    private static byte[] Bytes(int length)
    {
        var data = new byte[length];
        new Random(length).NextBytes(data);
        return data;
    }

    [Fact]
    public void EmptyContent_IsHashOfNoBlockDigests()
    {
        // No blocks -> SHA-256 of the empty concatenation.
        DropboxContentHasher.Compute(new MemoryStream())
            .Should().Be("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
    }

    [Fact]
    public void SmallContent_IsSha256OfTheSingleBlockDigest()
    {
        var data = "abc"u8.ToArray();
        using var sha = SHA256.Create();
        var expected = Convert.ToHexString(sha.ComputeHash(sha.ComputeHash(data))).ToLowerInvariant();

        DropboxContentHasher.Compute(new MemoryStream(data)).Should().Be(expected);
    }

    [Theory]
    [InlineData(Block - 1)]
    [InlineData(Block)]
    [InlineData(Block + 1)]
    [InlineData(2 * Block + 17)]
    public void BlockBoundaries_MatchTheReferenceImplementation(int length)
    {
        var data = Bytes(length);
        DropboxContentHasher.Compute(new MemoryStream(data)).Should().Be(Reference(data));
    }

    [Fact]
    public void ExactlyOneBlock_DiffersFromNaiveWholeFileSha256()
    {
        // Guards against an implementation that just SHA-256s the whole stream.
        var data = Bytes(Block);
        using var sha = SHA256.Create();
        var naive = Convert.ToHexString(sha.ComputeHash(data)).ToLowerInvariant();

        DropboxContentHasher.Compute(new MemoryStream(data)).Should().NotBe(naive);
    }

    [Fact]
    public void ShortReads_ProduceTheSameHashAsFullReads()
    {
        // A stream that returns at most 1000 bytes per read must still be split
        // into exact 4 MiB blocks, not into one block per read call.
        var data = Bytes(Block + 5000);
        DropboxContentHasher.Compute(new TrickleStream(data)).Should().Be(Reference(data));
    }

    [Fact]
    public async Task ComputeAsync_MatchesCompute()
    {
        var data = Bytes(Block + 3);
        (await DropboxContentHasher.ComputeAsync(new MemoryStream(data)))
            .Should().Be(DropboxContentHasher.Compute(new MemoryStream(data)));
    }

    private sealed class TrickleStream : MemoryStream
    {
        public TrickleStream(byte[] data) : base(data) { }
        public override int Read(byte[] buffer, int offset, int count) =>
            base.Read(buffer, offset, Math.Min(count, 1000));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            base.ReadAsync(buffer, offset, Math.Min(count, 1000), ct);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 1000)], ct);
    }
}
