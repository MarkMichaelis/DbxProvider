using System;
using System.IO;
using System.Linq;
using DbxProvider.Services.LocalCopy;
using Xunit;

namespace DbxProvider.UnitTests;

/// <summary>
/// The manifest file that Remove-DropboxLocalCopy works from, the mapping of local
/// paths to Dropbox, and the walk over the local folder.
/// </summary>
public sealed class LocalCopyManifestRulesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "DbxManifest-" + Guid.NewGuid().ToString("N"));

    public LocalCopyManifestRulesTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string ManifestPath => Path.Combine(_folder, "manifest.csv");

    [Fact]
    public void Write_CreatesTheFolder_ReplacesTheFile_AndLeavesNoTemporaryFile()
    {
        var path = Path.Combine(_folder, "new", "deeper", "manifest.csv");

        LocalCopyManifest.Write(path, new[] { new LocalCopyRecord(), new LocalCopyRecord() });
        LocalCopyManifest.Write(path, new[] { new LocalCopyRecord { LocalPath = "second" } });

        Assert.Equal("second", LocalCopyManifest.Read(path).Single().LocalPath);
        Assert.Equal(new[] { path }, Directory.GetFiles(Path.GetDirectoryName(path)!));
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, File.ReadAllBytes(path).Take(3));
    }

    [Theory]
    [InlineData(" starts with a space")]
    [InlineData("ends with a space ")]
    [InlineData("\"quoted\" at both \"ends\"")]
    [InlineData("comma, only")]
    [InlineData("return\ronly")]
    [InlineData("newline\nonly")]
    public void AValueInTheLastColumn_ComesBackUnchanged(string note)
    {
        LocalCopyManifest.Write(ManifestPath, new[] { new LocalCopyRecord { Note = note }, new LocalCopyRecord { Note = "next" } });

        Assert.Equal(new[] { note, "next" }, LocalCopyManifest.Read(ManifestPath).Select(r => r.Note));
    }

    [Fact]
    public void AValueWithAnOuterSpace_IsQuoted_SoThatOtherProgramsKeepIt()
    {
        LocalCopyManifest.Write(ManifestPath, new[] { new LocalCopyRecord { LocalPath = " a", Note = "b " } });

        var row = File.ReadAllLines(ManifestPath)[1];
        Assert.Contains(",\" a\",", row);
        Assert.EndsWith(",\"b \"", row);
    }

    [Fact]
    public void AMissingTime_StaysMissing()
    {
        LocalCopyManifest.Write(ManifestPath, new[] { new LocalCopyRecord { LastWriteTimeUtc = null } });

        Assert.Null(LocalCopyManifest.Read(ManifestPath).Single().LastWriteTimeUtc);
    }

    [Fact]
    public void AFileEditedByHand_StillReads_WithBlankLinesAndNoFinalNewline()
    {
        LocalCopyManifest.Write(ManifestPath, new[]
            { new LocalCopyRecord { LocalPath = "one", Note = "x" }, new LocalCopyRecord { LocalPath = "two", Note = "y" } });
        var lines = File.ReadAllLines(ManifestPath);
        File.WriteAllText(ManifestPath, lines[0] + "\n" + lines[1] + "\n\n" + lines[2]);

        var records = LocalCopyManifest.Read(ManifestPath);

        Assert.Equal(new[] { ("one", "x"), ("two", "y") }, records.Select(r => (r.LocalPath, r.Note)));
    }

    [Fact]
    public void AnEmptyFile_IsRefused()
    {
        File.WriteAllText(ManifestPath, "");

        var error = Assert.Throws<InvalidDataException>(() => LocalCopyManifest.Read(ManifestPath));

        Assert.Contains("is empty", error.Message);
    }

    [Fact]
    public void EveryColumnIsRequired_AndTheMessageNamesTheMissingOne()
    {
        foreach (var missing in LocalCopyManifest.Columns)
        {
            File.WriteAllText(ManifestPath, string.Join(",", LocalCopyManifest.Columns.Where(c => c != missing)));

            var error = Assert.Throws<InvalidDataException>(() => LocalCopyManifest.Read(ManifestPath));

            Assert.Contains($"column '{missing}' is missing", error.Message);
        }
    }

    [Fact]
    public void ARowThatWasCutOff_IsRefused_InsteadOfReadAsAMatch()
    {
        LocalCopyManifest.Write(ManifestPath, new[]
            { new LocalCopyRecord { LocalPath = "one", Status = LocalCopyStatus.MatchedCurrent } });
        var lines = File.ReadAllLines(ManifestPath);
        var throughStatus = string.Join(",", lines[1].Split(',').Take(8));
        File.WriteAllText(ManifestPath, lines[0] + "\n" + throughStatus);

        Assert.ThrowsAny<Exception>(() => LocalCopyManifest.Read(ManifestPath));
    }

    [Fact]
    public void Notes_AreJoined_InOrder()
    {
        var record = new LocalCopyRecord();
        record.AppendNote("first");
        record.AppendNote("second");

        Assert.Equal("first; second", record.Note);
    }

    [Theory]
    [InlineData("Photos", "/Photos")]
    [InlineData("/Photos/", "/Photos")]
    [InlineData(" /Photos ", "/Photos")]
    [InlineData(@"Dbx:\Photos\2020", "/Photos/2020")]
    [InlineData("Dbx:Photos", "/Photos")]
    [InlineData("/Photos/a:b", "/Photos/a:b")]
    [InlineData("Dbx:", "")]
    [InlineData("/", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void ADropboxFolder_IsNormalized(string? folder, string expected)
    {
        Assert.Equal(expected, LocalCopyOperations.NormalizeDropboxRoot(folder));
    }

    [Theory]
    [InlineData("Photos", @"2020\a.jpg", "/Photos/2020/a.jpg")]
    [InlineData("/", "a.jpg", "/a.jpg")]
    [InlineData("Photos", "/a.jpg", "/Photos/a.jpg")]
    public void ALocalPath_IsMappedUnderTheDropboxFolder(string root, string relative, string expected)
    {
        Assert.Equal(expected, LocalCopyOperations.MapToDropbox(root, relative));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AFileWithoutAHash_IsNeverClassified(string? hash)
    {
        Assert.Throws<ArgumentException>(() => LocalCopyClassifier.Classify(hash!, null, null, "/a"));
    }

    [Fact]
    public void TheWalk_ListsFilesBeforeSubfolders_InNameOrder()
    {
        foreach (var file in new[] { "b.txt", "a.txt", "z/1.txt", "c/2.txt", "c/deep/3.txt" })
        {
            var path = Path.Combine(_folder, file.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }

        var found = LocalTreeWalker.Walk(_folder).Select(e => e.RelativePath.Replace('\\', '/'));

        Assert.Equal(new[] { "a.txt", "b.txt", "c/2.txt", "c/deep/3.txt", "z/1.txt" }, found);
    }

    [Fact]
    public void TheWalk_RefusesAMissingOrUnnamedFolder()
    {
        Assert.Throws<ArgumentException>(() => LocalTreeWalker.ValidateRoot(" "));
        var error = Assert.Throws<DirectoryNotFoundException>(
            () => LocalTreeWalker.ValidateRoot(Path.Combine(_folder, "missing")));
        Assert.Contains("missing", error.Message);
    }

    [Fact]
    public void TheWalk_AcceptsAFolderWithATrailingSeparator()
    {
        Assert.Equal(LocalTreeWalker.ValidateRoot(_folder),
            LocalTreeWalker.ValidateRoot(_folder + Path.DirectorySeparatorChar));
    }
}
