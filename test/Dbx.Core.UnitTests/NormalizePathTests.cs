using IntelliTect.Dropbox;
using FluentAssertions;
using Xunit;

namespace Dbx.Core.UnitTests;

/// <summary>
/// Verifies <see cref="DropboxServiceClient.NormalizePath"/> maps the various
/// PowerShell provider path forms the Dropbox provider receives into the
/// canonical Dropbox path (forward slashes, single leading slash, no trailing
/// slash). PowerShell strips the drive (<c>Dbx:</c>) and provider-qualified
/// (<c>DbxProvider\Dropbox::</c>) prefixes before calling the provider, so the
/// provider sees relative/leading-slash/backslash forms; all must round-trip to
/// the same Dropbox path so an item's <c>PSPath</c> resolves to the right place.
/// </summary>
public class NormalizePathTests
{
    [Theory]
    [InlineData("")]
    [InlineData("\\")]
    [InlineData("/")]
    [InlineData(".")]
    public void Root_Forms_NormalizeToEmpty(string input)
    {
        DropboxServiceClient.NormalizePath(input).Should().Be("");
    }

    [Theory]
    // Drive-relative (what PowerShell passes for a provider-qualified PSPath).
    [InlineData("Foo\\Bar")]
    // Leading separator (what PowerShell passes for a drive-rooted path).
    [InlineData("\\Foo\\Bar")]
    [InlineData("/Foo/Bar")]
    // Already-Dropbox form.
    [InlineData("/Foo/Bar/")]
    [InlineData("\\Foo\\Bar\\")]
    public void NestedForms_NormalizeToDropboxPath(string input)
    {
        DropboxServiceClient.NormalizePath(input).Should().Be("/Foo/Bar");
    }

    [Fact]
    public void SingleSegment_GetsLeadingSlash()
    {
        DropboxServiceClient.NormalizePath("Foo").Should().Be("/Foo");
        DropboxServiceClient.NormalizePath("\\Foo").Should().Be("/Foo");
    }

    [Fact]
    public void Backslashes_ConvertToForwardSlashes()
    {
        DropboxServiceClient.NormalizePath("A\\b.txt").Should().Be("/A/b.txt");
    }

    [Theory]
    // Drive-qualified provider paths produced by WriteDropboxItem / WriteItemObject
    // when an item is piped from a provider/cmdlet into a Dropbox API cmdlet. The
    // drive qualifier (e.g. "Dbx:") must be stripped so the API receives a real
    // Dropbox path -- without this the path became "/Dbx:/A/b.txt", which the API
    // rejects, so "Search-Dropbox 'x' | Get-DropboxRevision" returned nothing.
    [InlineData("Dbx:\\A\\b.txt")]
    [InlineData("Dbx:/A/b.txt")]
    [InlineData("Dbx:A\\b.txt")]
    public void DriveQualified_StripsDrivePrefix(string input)
    {
        DropboxServiceClient.NormalizePath(input).Should().Be("/A/b.txt");
    }

    [Theory]
    // Dropbox API path forms must reach the API untouched: "rev:" selects an
    // exact file version, "id:" a file by its id, "ns:" a namespace root.
    // Treating their prefix as a drive qualifier sent "/<rev>" and the API
    // answered path/not_found.
    [InlineData("rev:a1c10ce0dd78", "rev:a1c10ce0dd78")]
    [InlineData("id:a4ayc_80_OEAAAAAAAAAXw", "id:a4ayc_80_OEAAAAAAAAAXw")]
    [InlineData("id:a4ayc_80_OEAAAAAAAAAXw/sub/file.txt", "id:a4ayc_80_OEAAAAAAAAAXw/sub/file.txt")]
    [InlineData("ns:1234567/Folder/file.txt", "ns:1234567/Folder/file.txt")]
    [InlineData("ns:1234567\\Folder\\file.txt", "ns:1234567/Folder/file.txt")]
    public void ApiPathForms_ArePreserved(string input, string expected)
    {
        DropboxServiceClient.NormalizePath(input).Should().Be(expected);
    }

    [Theory]
    // API forms are lowercase; other casings stay drive qualifiers.
    [InlineData("Ns:foo", "/foo")]
    [InlineData("ID:foo", "/foo")]
    // A drive-qualified provider path on a drive named like an API prefix.
    [InlineData("id:\\foo", "/foo")]
    [InlineData("rev:/foo", "/foo")]
    public void ApiPrefixLookalikes_AreDriveQualifiers(string input, string expected)
    {
        DropboxServiceClient.NormalizePath(input).Should().Be(expected);
    }

    [Theory]
    [InlineData("id:a4ayc_80_OEAAAAAAAAAXw", true)]
    [InlineData("id:a4ayc_80_OEAAAAAAAAAXw/sub/file.txt", false)]
    [InlineData("id:", false)]
    [InlineData("/A/b.txt", false)]
    [InlineData("rev:a1c10ce0dd78", false)]
    public void IsBareFileId_OnlyForIdsWithoutSubPath(string input, bool expected)
    {
        DropboxServiceClient.IsBareFileId(input).Should().Be(expected);
    }

    [Theory]
    [InlineData("Dbx:")]
    [InlineData("Dbx:\\")]
    public void DriveQualifiedRoot_NormalizesToEmpty(string input)
    {
        DropboxServiceClient.NormalizePath(input).Should().Be("");
    }
}
