using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management.Automation;
using System.Text;
using DbxProvider.Services.LocalCopy;
using IntelliTect.Dropbox;
using Xunit;

namespace DbxProvider.ProviderHostTests;

/// <summary>
/// End-to-end tests that run Compare-DropboxLocalCopy and Remove-DropboxLocalCopy
/// in-process against the in-memory Dropbox fake and a real temp folder: the
/// classification of every status, the junction rule, the version insert (and its
/// failure paths), and the re-verification that guards every delete.
/// </summary>
public sealed class LocalCopyCmdletHostTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "DbxLocalCopy-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly string _outside;
    private readonly string _manifest;
    private readonly string _cacheDir;

    public LocalCopyCmdletHostTests()
    {
        _root = Path.Combine(_base, "old");
        _outside = Path.Combine(_base, "outside");
        _manifest = Path.Combine(_base, "manifest.csv");
        _cacheDir = Path.Combine(_base, "cache");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        foreach (var link in Directory.Exists(_root)
                     ? new DirectoryInfo(_root).EnumerateDirectories("*", SearchOption.TopDirectoryOnly)
                         .Where(d => d.Attributes.HasFlag(FileAttributes.ReparsePoint)).ToList()
                     : new List<DirectoryInfo>())
            link.Delete(); // the junction only, never its target
        try { Directory.Delete(_base, recursive: true); } catch { /* best effort */ }
    }

    private static readonly byte[] Same = Encoding.UTF8.GetBytes("same content");
    private static readonly byte[] Moved = Encoding.UTF8.GetBytes("content that moved elsewhere");
    private static readonly byte[] OldVersion = Encoding.UTF8.GetBytes("an older edit");
    private static readonly byte[] NewerVersion = Encoding.UTF8.GetBytes("the newest edit in Dropbox");
    private static readonly byte[] LocalEdit = Encoding.UTF8.GetBytes("a local edit Dropbox never saw");
    private static readonly byte[] DropboxEdit = Encoding.UTF8.GetBytes("the Dropbox edit");
    private static readonly byte[] NewOnly = Encoding.UTF8.GetBytes("only on this disk");

    private static string Hash(byte[] b) => DropboxContentHasher.Compute(new MemoryStream(b));

    private void Local(string relative, byte[] content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    /// <summary>A local tree with one file per status, plus an empty file and a junction.</summary>
    private FakeDropboxServiceClient SeedStandardTree()
    {
        var fake = new FakeDropboxServiceClient(new List<DropboxItem>());
        Local("same.txt", Same);
        fake.SeedFile("/Old/same.txt", Same);

        Local("moved.txt", Moved);
        fake.SeedFile("/Elsewhere/renamed.txt", Moved);

        Local(@"sub\oldver.txt", OldVersion);
        fake.SeedFile("/Old/sub/oldver.txt", OldVersion);
        fake.SeedFile("/Old/sub/oldver.txt", NewerVersion);

        Local("changed.txt", LocalEdit);
        fake.SeedFile("/Old/changed.txt", DropboxEdit);

        Local("new.txt", NewOnly);
        File.WriteAllBytes(Path.Combine(_root, "empty.txt"), Array.Empty<byte>());

        File.WriteAllText(Path.Combine(_outside, "live-repo.cs"), "never listed");
        Junction(Path.Combine(_root, "Git"), _outside);
        return fake;
    }

    private static void Junction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    private const string Setup = @"
$ErrorActionPreference = 'Stop'
Import-Module $dllPath
$prov = Get-PSProvider Dropbox
$psdrive = [System.Management.Automation.PSDriveInfo]::new('Dbx', $prov, '\', 'fake', $null)
$dbx = [DbxProvider.Provider.DropboxDriveInfo]::new($psdrive, $fake)
$opts = [IntelliTect.Dropbox.CacheOptions]::new()
$opts.RootDirectoryOverride = $cacheDir
$dbx.InitializeCache('fake-account', 'fake@example.com', $opts)
$ExecutionContext.SessionState.Drive.New($dbx, 'global') | Out-Null
";

    private PowerShell NewHost(FakeDropboxServiceClient fake)
    {
        var ps = PowerShell.Create();
        ps.Runspace.SessionStateProxy.SetVariable("fake", fake);
        ps.Runspace.SessionStateProxy.SetVariable("dllPath", Path.Combine(AppContext.BaseDirectory, "DbxProvider.dll"));
        ps.Runspace.SessionStateProxy.SetVariable("cacheDir", _cacheDir);
        ps.Runspace.SessionStateProxy.SetVariable("root", _root);
        ps.Runspace.SessionStateProxy.SetVariable("manifest", _manifest);
        return ps;
    }

    private static string Errors(PowerShell ps) =>
        string.Join(Environment.NewLine, ps.Streams.Error.Select(e => e.ToString()));

    private Collection Run(FakeDropboxServiceClient fake, string script, bool expectErrors = false)
    {
        var ps = NewHost(fake);
        ps.AddScript(Setup + script);
        Collection result;
        try
        {
            result = new Collection(ps, ps.Invoke().ToList(), null);
        }
        catch (RuntimeException ex)
        {
            result = new Collection(ps, new List<PSObject>(), ex);
        }
        if (!expectErrors)
        {
            Assert.True(result.Exception == null, result.Exception?.Message);
            Assert.False(ps.HadErrors, Errors(ps));
        }
        return result;
    }

    private sealed record Collection(PowerShell Ps, List<PSObject> Output, RuntimeException? Exception);

    private Dictionary<string, LocalCopyRecord> ReadManifest() =>
        LocalCopyManifest.Read(_manifest).ToDictionary(r => r.RelativePath, StringComparer.OrdinalIgnoreCase);

    private const string CompareAll =
        "Build-DropboxCache -Path '/' | Out-Null\n" +
        "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath $manifest -IncludeElsewhere\n";

    [Fact]
    public void Compare_ClassifiesEveryFile_AndNeverFollowsTheJunction()
    {
        var fake = SeedStandardTree();

        var run = Run(fake, CompareAll);

        var rows = ReadManifest();
        Assert.Equal(LocalCopyStatus.MatchedCurrent, rows["same.txt"].Status);
        Assert.Equal(LocalCopyStatus.MatchedElsewhere, rows["moved.txt"].Status);
        Assert.Equal("/Elsewhere/renamed.txt", rows["moved.txt"].MatchedPath);
        Assert.Equal(LocalCopyStatus.MatchedRevision, rows[@"sub\oldver.txt"].Status);
        Assert.Equal(fake.RevisionsByPath["/Old/sub/oldver.txt"].Last().Rev, rows[@"sub\oldver.txt"].MatchedRev);
        Assert.Equal(LocalCopyStatus.Differs, rows["changed.txt"].Status);
        Assert.Equal(LocalCopyStatus.NotInDropbox, rows["new.txt"].Status);
        Assert.Equal(LocalCopyStatus.Skipped, rows["empty.txt"].Status);
        Assert.Equal(LocalCopyStatus.Skipped, rows["Git"].Status);
        Assert.StartsWith("ReparsePoint", rows["Git"].Note);
        Assert.DoesNotContain(rows.Values, r => r.LocalPath.Contains("live-repo.cs"));
        Assert.Equal(Hash(Same), rows["same.txt"].ContentHash);
        Assert.Equal("/Old/same.txt", rows["same.txt"].DropboxPath);

        // One summary row per status present, with byte totals.
        var summary = run.Output.ToDictionary(o => o.Properties["Status"].Value.ToString()!, o => o);
        Assert.Equal(1, (int)summary["MatchedCurrent"].Properties["Files"].Value);
        Assert.Equal((long)Same.Length, (long)summary["MatchedCurrent"].Properties["Bytes"].Value);
        Assert.Equal(2, (int)summary["Skipped"].Properties["Files"].Value);

        // Report-only: nothing was written to Dropbox.
        Assert.Empty(fake.VersionUploads);
        Assert.Empty(fake.Uploads);
    }

    [Fact]
    public void Compare_WithoutIncludeElsewhere_DoesNotLookElsewhere()
    {
        var fake = SeedStandardTree();

        Run(fake, "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath $manifest | Out-Null");

        var moved = ReadManifest()["moved.txt"];
        Assert.Equal(LocalCopyStatus.NotInDropbox, moved.Status);
        Assert.False(moved.ElsewhereChecked);
    }

    [Fact]
    public void Compare_DeletedFileWithMatchingVersion_HasItsOwnStatus()
    {
        var fake = new FakeDropboxServiceClient(new List<DropboxItem>());
        Local("gone.txt", Same);
        fake.SeedFile("/Old/gone.txt", Same);
        fake.MarkDeleted("/Old/gone.txt");
        Local("keep.txt", NewOnly);

        Run(fake, "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath $manifest | Out-Null");

        Assert.Equal(LocalCopyStatus.MatchedDeletedRevision, ReadManifest()["gone.txt"].Status);
    }

    [Fact]
    public void Compare_ApiFailure_IsAnError_NeverNotInDropbox()
    {
        var fake = SeedStandardTree();
        fake.MetadataFailures["/Old/new.txt"] = new InvalidOperationException("simulated network failure");

        Run(fake, "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath $manifest | Out-Null");

        var row = ReadManifest()["new.txt"];
        Assert.Equal(LocalCopyStatus.Error, row.Status);
        Assert.Contains("simulated network failure", row.Note);
    }

    [Fact]
    public void Compare_IncludeElsewhere_WithEmptyCache_FailsInsteadOfReportingNotInDropbox()
    {
        var fake = SeedStandardTree();

        var run = Run(fake,
            "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath $manifest -IncludeElsewhere",
            expectErrors: true);

        Assert.NotNull(run.Exception);
        Assert.Contains("metadata cache", run.Exception!.Message);
        Assert.False(File.Exists(_manifest));
    }

    [Fact]
    public void Compare_ManifestInsideScannedFolder_IsRefused()
    {
        var fake = SeedStandardTree();

        var run = Run(fake,
            "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath (Join-Path $root 'm.csv')",
            expectErrors: true);

        Assert.NotNull(run.Exception);
        Assert.Contains("outside the scanned folder", run.Exception!.Message);
    }

    [Fact]
    public void Compare_EveryFileMatched_RaisesTheRedFlag()
    {
        var fake = new FakeDropboxServiceClient(new List<DropboxItem>());
        Local("a.txt", Same);
        fake.SeedFile("/Old/a.txt", Same);

        var run = Run(fake, "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath $manifest | Out-Null");

        Assert.Contains(run.Ps.Streams.Warning, w => w.Message.Contains("RED FLAG"));
    }

    [Fact]
    public void AddDifferingAsVersion_StoresLocalContentAsAnOlderVersion_AndKeepsCurrentOnTop()
    {
        var fake = SeedStandardTree();
        var before = fake.RevisionsByPath["/Old/changed.txt"].Single();

        Run(fake,
            "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath $manifest -AddDifferingAsVersion -Confirm:$false | Out-Null");

        // Exactly one version upload, for the differing file, guarded by its current rev.
        var upload = Assert.Single(fake.VersionUploads);
        Assert.Equal("/Old/changed.txt", upload.Path);
        Assert.Equal(before.Rev, upload.ExpectedRev);
        Assert.Equal(LocalEdit, upload.Content);

        // The previous current rev was restored, so Dropbox's content is still on top.
        var restore = Assert.Single(fake.Restores);
        Assert.Equal(before.Rev, restore.Rev);
        Assert.Equal(DropboxEdit, fake.FileBytes["/Old/changed.txt"]);
        var history = fake.RevisionsByPath["/Old/changed.txt"];
        Assert.Equal(Hash(DropboxEdit), history[0].ContentHash);
        Assert.Contains(history, r => r.ContentHash == Hash(LocalEdit));

        var row = ReadManifest()["changed.txt"];
        Assert.Equal(LocalCopyStatus.MatchedRevision, row.Status);
        Assert.Equal(history[1].Rev, row.MatchedRev);
        Assert.Contains("VersionAdded", row.Note);
    }

    [Fact]
    public void AddDifferingAsVersion_UnderWhatIf_WritesNothing()
    {
        var fake = SeedStandardTree();

        Run(fake,
            "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath $manifest -AddDifferingAsVersion -WhatIf | Out-Null");

        Assert.Empty(fake.VersionUploads);
        Assert.Empty(fake.Restores);
        Assert.Equal(LocalCopyStatus.Differs, ReadManifest()["changed.txt"].Status);
    }

    [Fact]
    public void AddDifferingAsVersion_WhenRestoreFails_ReportsLoudlyWithTheFix()
    {
        var fake = SeedStandardTree();
        var before = fake.RevisionsByPath["/Old/changed.txt"].Single();
        fake.RestoreException = new InvalidOperationException("simulated restore failure");

        var run = Run(fake,
            "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath $manifest -AddDifferingAsVersion -Confirm:$false | Out-Null",
            expectErrors: true);

        // With -ErrorAction Stop the error ends the run; either way it carries the fix.
        var message = run.Exception?.Message + Errors(run.Ps);
        Assert.Contains("ACTION NEEDED", message);
        Assert.Contains($"Restore-DropboxRevision -Path '/Old/changed.txt' -Rev {before.Rev}", message);
        // The manifest was written before the error stopped the run.
        var row = ReadManifest()["changed.txt"];
        Assert.Equal(LocalCopyStatus.Error, row.Status);
        Assert.Contains("ACTION NEEDED", row.Note);
    }

    [Fact]
    public void AddDifferingAsVersion_WhenDropboxFileChangedSinceTheCheck_WritesNothing()
    {
        var fake = SeedStandardTree();
        Run(fake, "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath $manifest | Out-Null");
        // Another device edits the file between the check and the upload.
        fake.SeedFile("/Old/changed.txt", Encoding.UTF8.GetBytes("edited on another device"));

        var records = LocalCopyManifest.Read(_manifest);
        var row = records.Single(r => r.RelativePath == "changed.txt");
        var failure = LocalCopyOperations.InsertVersionAsync(fake, row, default).GetAwaiter().GetResult();

        Assert.NotNull(failure);
        Assert.Contains("Dropbox unchanged", failure);
        Assert.Empty(fake.VersionUploads);
        Assert.Empty(fake.Restores);
        Assert.Equal("edited on another device", Encoding.UTF8.GetString(fake.FileBytes["/Old/changed.txt"]));
    }

    [Fact]
    public void AddDifferingAsVersion_WhenTheUploadLandedButItsResponseWasLost_StillRestoresTheCurrentContent()
    {
        var fake = SeedStandardTree();
        var before = fake.RevisionsByPath["/Old/changed.txt"].Single();
        fake.UploadVersionFailsAfterCommit = new System.Net.Http.HttpRequestException("connection reset after commit");

        Run(fake,
            "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath $manifest -AddDifferingAsVersion -Confirm:$false | Out-Null");

        // The failed call is not taken at its word: Dropbox is re-read, the landed upload
        // is found, and the original content is put back on top.
        Assert.Equal(before.Rev, Assert.Single(fake.Restores).Rev);
        Assert.Equal(DropboxEdit, fake.FileBytes["/Old/changed.txt"]);
        var row = ReadManifest()["changed.txt"];
        Assert.Equal(LocalCopyStatus.MatchedRevision, row.Status);
        Assert.Contains("VersionAdded", row.Note);
    }

    [Fact]
    public void AddDifferingAsVersion_WhenTheManifestIsLocked_StillReportsTheRealFailure()
    {
        var fake = SeedStandardTree();
        FileStream? lockHandle = null;
        // Something (a spreadsheet, say) opens the manifest exclusively during the upload.
        fake.OnUploadVersion = _ => lockHandle = new FileStream(_manifest, FileMode.Open, FileAccess.Read, FileShare.None);
        fake.RestoreException = new InvalidOperationException("simulated restore failure");
        try
        {
            var run = Run(fake,
                "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath $manifest -AddDifferingAsVersion -Confirm:$false | Out-Null",
                expectErrors: true);

            Assert.Contains("ACTION NEEDED", run.Exception?.Message + Errors(run.Ps));
            Assert.Contains(run.Ps.Streams.Warning, w => w.Message.Contains("Could not write the manifest"));
        }
        finally
        {
            lockHandle?.Dispose();
        }
    }

    [Fact]
    public void AddDifferingAsVersion_WhenTheUploadNeverReachedDropbox_ReportsDropboxUnchanged()
    {
        var fake = SeedStandardTree();
        fake.UploadVersionFailsBeforeCommit = new System.Net.Http.HttpRequestException("timed out");

        var run = Run(fake,
            "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath $manifest -AddDifferingAsVersion -Confirm:$false -ErrorAction Continue | Out-Null",
            expectErrors: true);

        Assert.Contains("Dropbox unchanged", Errors(run.Ps));
        Assert.Empty(fake.Restores);
        Assert.Equal(DropboxEdit, fake.FileBytes["/Old/changed.txt"]);
        Assert.Equal(LocalCopyStatus.Error, ReadManifest()["changed.txt"].Status);
    }

    [Fact]
    public void AddDifferingAsVersion_WhenAnotherDeviceEditsDuringAFailedUpload_RestoresNothing()
    {
        var fake = SeedStandardTree();
        var otherDevice = Encoding.UTF8.GetBytes("edited on a phone meanwhile");
        fake.OnUploadVersion = path => fake.SeedFile(path, otherDevice);
        fake.UploadVersionFailsBeforeCommit = new System.Net.Http.HttpRequestException("timed out");

        var run = Run(fake,
            "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath $manifest -AddDifferingAsVersion -Confirm:$false -ErrorAction Continue | Out-Null",
            expectErrors: true);

        // The newer edit is not the local copy, so nothing is restored over it.
        Assert.Empty(fake.Restores);
        Assert.Equal(otherDevice, fake.FileBytes["/Old/changed.txt"]);
        Assert.Contains("changed since the check", Errors(run.Ps));
    }

    [Fact]
    public void InsertVersion_WhenCancelledAfterTheUploadStarts_StillRestoresTheCurrentContent()
    {
        var fake = SeedStandardTree();
        Run(fake, "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath $manifest | Out-Null");
        var row = LocalCopyManifest.Read(_manifest).Single(r => r.RelativePath == "changed.txt");
        using var cts = new System.Threading.CancellationTokenSource();
        fake.OnUploadVersion = _ => cts.Cancel(); // Ctrl+C while the upload is in flight

        var failure = LocalCopyOperations.InsertVersionAsync(fake, row, cts.Token).GetAwaiter().GetResult();

        Assert.Null(failure);
        Assert.Single(fake.Restores);
        Assert.Equal(DropboxEdit, fake.FileBytes["/Old/changed.txt"]);
    }

    [Fact]
    public void InsertVersion_WhenAlreadyCancelled_UploadsNothing()
    {
        var fake = SeedStandardTree();
        Run(fake, "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath $manifest | Out-Null");
        var row = LocalCopyManifest.Read(_manifest).Single(r => r.RelativePath == "changed.txt");

        Assert.ThrowsAny<OperationCanceledException>(() =>
            LocalCopyOperations.InsertVersionAsync(fake, row, new System.Threading.CancellationToken(true)).GetAwaiter().GetResult());
        Assert.Empty(fake.VersionUploads);
    }

    [Fact]
    public void AddDifferingAsVersion_WhenTheHistoryCannotBeListed_RecordsTheResult_AndWritesTheManifest()
    {
        var fake = SeedStandardTree();
        fake.OnUploadVersion = _ => fake.ListRevisionsException = new System.Net.Http.HttpRequestException("history unavailable");

        var run = Run(fake,
            "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath $manifest -AddDifferingAsVersion -Confirm:$false | Out-Null",
            expectErrors: true);

        Assert.Equal(DropboxEdit, fake.FileBytes["/Old/changed.txt"]);
        var row = ReadManifest()["changed.txt"];
        Assert.Equal(LocalCopyStatus.Error, row.Status);
        Assert.Contains("could not be listed", row.Note);
        Assert.Contains("could not be listed", run.Exception?.Message + Errors(run.Ps));
    }

    [Fact]
    public void EveryDefiniteResultMatched_IsARedFlag_EvenWhenAnotherFileHadAnError()
    {
        var fake = new FakeDropboxServiceClient(new List<DropboxItem>());
        Local("a.txt", Same);
        fake.SeedFile("/Old/a.txt", Same);
        Local("b.txt", NewOnly);
        fake.MetadataFailures["/Old/b.txt"] = new InvalidOperationException("simulated network failure");

        var compare = Run(fake, "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath $manifest | Out-Null");
        var remove = Run(fake, "Remove-DropboxLocalCopy -ManifestPath $manifest -Confirm:$false", expectErrors: true);

        // An error is not a file that was kept on purpose: it proves nothing about the folder.
        Assert.Contains(compare.Ps.Streams.Warning, w => w.Message.Contains("RED FLAG"));
        Assert.NotNull(remove.Exception);
        Assert.Contains("none would be kept", remove.Exception!.Message);
        Assert.True(File.Exists(Path.Combine(_root, "a.txt")));
    }

    [Fact]
    public void Compare_DoesNotTakeFoldersFromThePipeline_SoOneManifestIsNeverOverwrittenByTheNext()
    {
        var fake = SeedStandardTree();

        var run = Run(fake, "Get-Item -LiteralPath $root | Compare-DropboxLocalCopy -DropboxRoot '/Old' -ManifestPath $manifest",
            expectErrors: true);

        Assert.True(run.Exception != null || run.Ps.HadErrors);
        Assert.False(File.Exists(_manifest));
    }

    [Fact]
    public void Compare_RefusesAFolderInsideTheDropboxSyncFolder()
    {
        var fake = new FakeDropboxServiceClient(new List<DropboxItem>());
        var sync = Path.Combine(_base, "Dropbox");
        var inside = Path.Combine(sync, "Photos");
        Directory.CreateDirectory(inside);
        File.WriteAllText(Path.Combine(inside, "a.jpg"), "photo");
        var info = Path.Combine(_base, "info.json");
        File.WriteAllText(info, "{\"personal\": {\"path\": " + System.Text.Json.JsonSerializer.Serialize(sync) + "}}");
        var previous = SyncRootGuard.InfoJsonPaths;
        SyncRootGuard.InfoJsonPaths = new[] { info };
        try
        {
            var run = Run(fake, $"Compare-DropboxLocalCopy -Path '{inside}' -ManifestPath $manifest", expectErrors: true);

            Assert.NotNull(run.Exception);
            Assert.Contains("inside the Dropbox sync folder", run.Exception!.Message);
            Assert.False(File.Exists(_manifest));
        }
        finally
        {
            SyncRootGuard.InfoJsonPaths = previous;
        }
    }

    [Fact]
    public void Compare_RefusesAFolderReachedThroughAJunctionHigherUp()
    {
        var fake = SeedStandardTree();
        var link = Path.Combine(_base, "link");
        Junction(link, _base);
        try
        {
            var run = Run(fake, $"Compare-DropboxLocalCopy -Path '{Path.Combine(link, "old")}' -DropboxRoot '/Old' -ManifestPath $manifest",
                expectErrors: true);

            Assert.NotNull(run.Exception);
            Assert.Contains("junction or symlink", run.Exception!.Message);
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Fact]
    public void Compare_RefusesAManifestThatAJunctionPutsInsideTheScannedFolder()
    {
        var fake = SeedStandardTree();
        var link = Path.Combine(_base, "alias");
        Junction(link, _root);
        try
        {
            var run = Run(fake, $"Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath '{Path.Combine(link, "m.csv")}'",
                expectErrors: true);

            Assert.NotNull(run.Exception);
            Assert.Contains("outside the scanned folder", run.Exception!.Message);
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Fact]
    public void Remove_KeepsAHardLinkedFile()
    {
        var fake = SeedStandardTree();
        var otherName = Path.Combine(_outside, "same-hardlink.txt");
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe",
                   $"/c mklink /H \"{otherName}\" \"{Path.Combine(_root, "same.txt")}\"")
               { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!)
        {
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
        }
        Run(fake, CompareAll + " | Out-Null");

        var run = Run(fake, "Remove-DropboxLocalCopy -ManifestPath $manifest -Confirm:$false");

        Assert.True(File.Exists(Path.Combine(_root, "same.txt")));
        var kept = run.Output.Single(o => ((string)o.Properties["LocalPath"].Value).EndsWith("same.txt"));
        Assert.Equal("Kept", kept.Properties["Action"].Value);
        Assert.Contains("hard links", (string)kept.Properties["Reason"].Value);
    }

    [Fact]
    public void Remove_KeepsAFileThatBecameAPlaceholder()
    {
        var fake = SeedStandardTree();
        Run(fake, CompareAll + " | Out-Null");
        var path = Path.Combine(_root, "same.txt");
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Offline);

        var run = Run(fake, "Remove-DropboxLocalCopy -ManifestPath $manifest -Confirm:$false");

        Assert.True(File.Exists(path));
        var kept = run.Output.Single(o => ((string)o.Properties["LocalPath"].Value).EndsWith("same.txt"));
        Assert.Equal("Kept", kept.Properties["Action"].Value);
        Assert.Contains("placeholder", (string)kept.Properties["Reason"].Value);
    }

    [Fact]
    public void Remove_WhenTheDeletionLogCannotBeWritten_StillReportsTheDeleteAndWarns()
    {
        var fake = SeedStandardTree();
        Run(fake, CompareAll + " | Out-Null");
        Directory.CreateDirectory(_manifest + ".deleted.log"); // a folder where the log file should go

        var run = Run(fake, "Remove-DropboxLocalCopy -ManifestPath $manifest -Confirm:$false");

        Assert.False(File.Exists(Path.Combine(_root, "same.txt")));
        var deleted = run.Output.Single(o => ((string)o.Properties["LocalPath"].Value).EndsWith("same.txt"));
        Assert.Equal("Deleted", deleted.Properties["Action"].Value);
        Assert.Contains(run.Ps.Streams.Warning, w => w.Message.Contains("deletion log"));
    }

    [Fact]
    public void Remove_DeletesOnlyVerifiedCurrentAndElsewhereMatches_ByDefault()
    {
        var fake = SeedStandardTree();
        Run(fake, CompareAll + " | Out-Null");

        var run = Run(fake, "Remove-DropboxLocalCopy -ManifestPath $manifest -Confirm:$false");

        Assert.False(File.Exists(Path.Combine(_root, "same.txt")));
        Assert.False(File.Exists(Path.Combine(_root, "moved.txt")));
        Assert.True(File.Exists(Path.Combine(_root, "sub", "oldver.txt")), "version-only matches are opt-in");
        Assert.True(File.Exists(Path.Combine(_root, "changed.txt")));
        Assert.True(File.Exists(Path.Combine(_root, "new.txt")));
        Assert.True(File.Exists(Path.Combine(_outside, "live-repo.cs")));
        Assert.Equal(2, run.Output.Count(o => (string)o.Properties["Action"].Value == "Deleted"));
        Assert.Equal(2, File.ReadAllLines(_manifest + ".deleted.log").Length);
        Assert.Empty(fake.Deletes); // nothing in Dropbox was touched
    }

    [Fact]
    public void Remove_WithRevisionStatus_DeletesVersionOnlyMatchToo()
    {
        var fake = SeedStandardTree();
        Run(fake, CompareAll + " | Out-Null");

        Run(fake, "Remove-DropboxLocalCopy -ManifestPath $manifest -Status MatchedRevision -Confirm:$false | Out-Null");

        Assert.False(File.Exists(Path.Combine(_root, "sub", "oldver.txt")));
        Assert.True(File.Exists(Path.Combine(_root, "same.txt")));
    }

    [Fact]
    public void Remove_UnderWhatIf_DeletesNothing_AndReportsWhatItWouldDelete()
    {
        var fake = SeedStandardTree();
        Run(fake, CompareAll + " | Out-Null");

        var run = Run(fake, "Remove-DropboxLocalCopy -ManifestPath $manifest -WhatIf");

        Assert.True(File.Exists(Path.Combine(_root, "same.txt")));
        Assert.True(File.Exists(Path.Combine(_root, "moved.txt")));
        Assert.Equal(2, run.Output.Count(o => (string)o.Properties["Action"].Value == "WouldDelete"));
        Assert.False(File.Exists(_manifest + ".deleted.log"));
    }

    [Fact]
    public void Remove_KeepsAFileWhoseContentChangedSinceTheManifest()
    {
        var fake = SeedStandardTree();
        Run(fake, CompareAll + " | Out-Null");
        var tampered = (byte[])Same.Clone();
        tampered[0] ^= 0xFF; // same length, different content
        File.WriteAllBytes(Path.Combine(_root, "same.txt"), tampered);

        var run = Run(fake, "Remove-DropboxLocalCopy -ManifestPath $manifest -Confirm:$false");

        Assert.True(File.Exists(Path.Combine(_root, "same.txt")));
        var kept = run.Output.Single(o => ((string)o.Properties["LocalPath"].Value).EndsWith("same.txt"));
        Assert.Equal("Kept", kept.Properties["Action"].Value);
        Assert.Contains("content changed", (string)kept.Properties["Reason"].Value);
    }

    [Fact]
    public void Remove_KeepsAFileWhenDropboxNoLongerHasTheContent()
    {
        var fake = SeedStandardTree();
        Run(fake, CompareAll + " | Out-Null");
        fake.SeedFile("/Old/same.txt", Encoding.UTF8.GetBytes("edited in Dropbox after the scan"));

        var run = Run(fake, "Remove-DropboxLocalCopy -ManifestPath $manifest -Confirm:$false");

        Assert.True(File.Exists(Path.Combine(_root, "same.txt")));
        var kept = run.Output.Single(o => ((string)o.Properties["LocalPath"].Value).EndsWith("same.txt"));
        Assert.Equal("Kept", kept.Properties["Action"].Value);
        Assert.Contains("no longer has", (string)kept.Properties["Reason"].Value);
    }

    [Fact]
    public void Remove_KeepsAFileReachedThroughAJunction_EvenIfTheManifestListsIt()
    {
        var fake = new FakeDropboxServiceClient(new List<DropboxItem>());
        Local(@"real\photo.jpg", Same);
        fake.SeedFile("/Old/real/photo.jpg", Same);
        Local("unique.txt", NewOnly);
        Junction(Path.Combine(_root, "alias"), Path.Combine(_root, "real"));
        // A hand-edited (or stale) manifest row that points through the junction.
        LocalCopyManifest.Write(_manifest, new[]
        {
            new LocalCopyRecord
            {
                LocalRoot = _root, LocalPath = Path.Combine(_root, "alias", "photo.jpg"), RelativePath = @"alias\photo.jpg",
                Length = Same.Length, ContentHash = Hash(Same), LinkCount = 1, Status = LocalCopyStatus.MatchedCurrent,
                DropboxPath = "/Old/real/photo.jpg",
            },
            new LocalCopyRecord
            {
                LocalRoot = _root, LocalPath = Path.Combine(_root, "unique.txt"), RelativePath = "unique.txt",
                Length = NewOnly.Length, ContentHash = Hash(NewOnly), LinkCount = 1, Status = LocalCopyStatus.NotInDropbox,
            },
        });

        var run = Run(fake, "Remove-DropboxLocalCopy -ManifestPath $manifest -Confirm:$false");

        Assert.True(File.Exists(Path.Combine(_root, "real", "photo.jpg")));
        var kept = Assert.Single(run.Output);
        Assert.Equal("Kept", kept.Properties["Action"].Value);
        Assert.Contains("reparse point", (string)kept.Properties["Reason"].Value);
    }

    [Fact]
    public void Remove_RefusesAManifestWhereEveryFileMatched()
    {
        var fake = new FakeDropboxServiceClient(new List<DropboxItem>());
        Local("a.txt", Same);
        fake.SeedFile("/Old/a.txt", Same);
        Run(fake, "Compare-DropboxLocalCopy -Path $root -DropboxRoot '/Old' -ManifestPath $manifest | Out-Null");

        var run = Run(fake, "Remove-DropboxLocalCopy -ManifestPath $manifest -Confirm:$false", expectErrors: true);

        Assert.NotNull(run.Exception);
        Assert.Contains("none would be kept", run.Exception!.Message);
        Assert.True(File.Exists(Path.Combine(_root, "a.txt")));
    }

    [Fact]
    public void Remove_RejectsNonMatchedStatuses()
    {
        var fake = SeedStandardTree();
        Run(fake, CompareAll + " | Out-Null");

        var run = Run(fake, "Remove-DropboxLocalCopy -ManifestPath $manifest -Status Differs -Confirm:$false", expectErrors: true);

        Assert.NotNull(run.Exception);
        Assert.True(File.Exists(Path.Combine(_root, "changed.txt")));
    }
}
