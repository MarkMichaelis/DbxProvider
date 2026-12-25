using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using IntelliTect.Dropbox;
using Xunit;

namespace Dbx.Core.UnitTests;

/// <summary>The content hash's edges, wildcard patterns with special characters, and an item's texts.</summary>
public sealed class ItemAndPatternRulesTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(DropboxContentHasher.BlockSize - 1)]
    [InlineData(DropboxContentHasher.BlockSize)]
    [InlineData(DropboxContentHasher.BlockSize + 1)]
    public async Task BothWaysToHash_Agree_AlsoWhenTheStreamGivesLittleAtATime(int length)
    {
        var content = new byte[length];
        new Random(length).NextBytes(content);
        var expected = DropboxContentHasher.Compute(new MemoryStream(content));

        Assert.Equal(expected, await DropboxContentHasher.ComputeAsync(new MemoryStream(content)));
        Assert.Equal(expected, await DropboxContentHasher.ComputeAsync(new SlowStream(content)));
        Assert.Equal(expected, DropboxContentHasher.Compute(new SlowStream(content)));
    }

    [Fact]
    public async Task HashingNothing_IsRefused()
    {
        Assert.Throws<ArgumentNullException>("content", () => DropboxContentHasher.Compute(null!));
        await Assert.ThrowsAsync<ArgumentNullException>("content", () => DropboxContentHasher.ComputeAsync(null!));
    }

    private sealed class SlowStream : MemoryStream
    {
        private const int Most = 1_000_003;
        public SlowStream(byte[] content) : base(content) { }

        public override int Read(byte[] buffer, int offset, int count) =>
            base.Read(buffer, offset, Math.Min(count, Most));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer, offset, count));
    }

    [Theory]
    [InlineData("a[", "a[", true)]
    [InlineData("a[b", "a[b", true)]
    [InlineData("a[b", "ab", false)]
    [InlineData("[^a]", "^", true)]
    [InlineData("[^a]", "a", true)]
    [InlineData("[^a]", "b", false)]
    [InlineData(@"[\d]", @"\", true)]
    [InlineData(@"[\d]", "d", true)]
    [InlineData(@"[\d]", "5", false)]
    [InlineData("[ab]c", "bc", true)]
    [InlineData("[ab]c", "b", false)]
    [InlineData("a*", "a\nb", true)]
    [InlineData("a|b", "a", false)]
    public void SpecialCharactersInAPattern_AreTakenLiterally(string pattern, string text, bool matches)
    {
        Assert.Equal(matches, new WildcardMatcher(pattern).IsMatch(text));
    }

    [Fact]
    public void APattern_CanTellUpperFromLowerCase()
    {
        Assert.False(new WildcardMatcher("a*", ignoreCase: false).IsMatch("Abc"));
        Assert.True(new WildcardMatcher("a*", ignoreCase: false).IsMatch("abc"));
        Assert.Throws<ArgumentNullException>("pattern", () => new WildcardMatcher(null!));
        Assert.Throws<ArgumentNullException>("input", () => new WildcardMatcher("a").IsMatch(null!));
    }

    [Theory]
    [InlineData("photo.JPG", false, ".JPG", "photo")]
    [InlineData("archive.tar.gz", false, ".gz", "archive.tar")]
    [InlineData(".gitignore", false, "", ".gitignore")]
    [InlineData("README", false, "", "README")]
    [InlineData("v1.0", true, "", "v1.0")]
    [InlineData("", false, "", "")]
    public void AName_IsSplitLikeTheFileSystemDoes(string name, bool folder, string extension, string baseName)
    {
        var item = new DropboxItem { Name = name, IsFolder = folder };

        Assert.Equal((extension, baseName, folder ? "Folder" : "File"), (item.Extension, item.BaseName, item.ItemType));
    }

    [Theory]
    [InlineData(0UL, "0 B")]
    [InlineData(1023UL, "1023 B")]
    [InlineData(1024UL, "1 KB")]
    [InlineData(1024UL * 1024, "1 MB")]
    [InlineData(1024UL * 1024 * 1024, "1 GB")]
    [InlineData(1024UL * 1024 * 1024 * 1024, "1 TB")]
    [InlineData(2048UL * 1024 * 1024 * 1024 * 1024, "2048 TB")]
    public void ASize_IsShownInTheLargestUnitThatFits(ulong bytes, string expected)
    {
        Assert.Equal(expected, new DropboxItem { Length = bytes }.DisplaySize);
        Assert.Equal(expected, new DropboxSpaceUsage { Used = bytes }.UsedDisplay);
        Assert.Equal(expected, new DropboxSpaceUsage { Allocated = bytes }.AllocatedDisplay);
        Assert.Equal("", new DropboxItem { Length = bytes, IsFolder = true }.DisplaySize);
    }

    [Theory]
    [InlineData(1UL, 3UL, 33.33)]
    [InlineData(3UL, 3UL, 100)]
    [InlineData(5UL, 0UL, 0)]
    public void TheUsedShare_IsAPercentage(ulong used, ulong allocated, double expected)
    {
        Assert.Equal(expected, new DropboxSpaceUsage { Used = used, Allocated = allocated }.PercentUsed);
    }
}
