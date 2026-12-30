using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management.Automation;
using System.Text;
using IntelliTect.Dropbox;
using Xunit;

namespace DbxProvider.ProviderHostTests;

/// <summary>
/// Behavior-first tests for reading a file's older versions without restoring
/// them: <c>Invoke-DropboxDownload -Rev</c> fetches one exact version, and
/// <c>Get-DropboxRevision -Mode Id</c> lists versions from before a move or
/// rename. Hosts PowerShell in-process against the fake service (no credentials).
/// </summary>
public class RevisionCmdletHostTests
{
    private static (FakeDropboxServiceClient Fake, List<PSObject> Output) Run(
        Action<FakeDropboxServiceClient> arrange, string command)
    {
        var items = new List<DropboxItem>
        {
            new() { Name = "A", Path = "/A", IsFolder = true, Id = "id:A" },
            new() { Name = "b.jpg", Path = "/A/b.jpg", IsFolder = false, Id = "id:b", Length = 3 },
        };
        var fake = new FakeDropboxServiceClient(items);
        arrange(fake);
        var dllPath = Path.Combine(AppContext.BaseDirectory, "DbxProvider.dll");

        var script = string.Join("\n", new[]
        {
            "$ErrorActionPreference = 'Stop'",
            "Import-Module $dllPath",
            "$prov = Get-PSProvider Dropbox",
            "$psdrive = [System.Management.Automation.PSDriveInfo]::new('Dbx', $prov, '\\', 'fake', $null)",
            "$dbx = [DbxProvider.Provider.DropboxDriveInfo]::new($psdrive, $fake)",
            "$ExecutionContext.SessionState.Drive.New($dbx, 'global') | Out-Null",
            command,
        });

        using var ps = PowerShell.Create();
        ps.Runspace.SessionStateProxy.SetVariable("fake", fake);
        ps.Runspace.SessionStateProxy.SetVariable("dllPath", dllPath);
        ps.AddScript(script);
        var output = ps.Invoke().ToList();

        if (ps.Streams.Error.Count > 0)
        {
            var sb = new StringBuilder("PowerShell errors:\n");
            foreach (var e in ps.Streams.Error) sb.AppendLine(e.ToString());
            Assert.Fail(sb.ToString());
        }
        return (fake, output);
    }

    [Fact]
    public void Download_WithRev_WritesThatVersionsBytes()
    {
        var dest = Path.Combine(Path.GetTempPath(), "dbx-rev-" + Guid.NewGuid().ToString("N") + ".jpg");
        try
        {
            var (fake, _) = Run(
                f =>
                {
                    f.FileBytes["/A/b.jpg"] = new byte[] { 9, 9, 9 };          // current version
                    f.FileBytes["rev:0123456789abc"] = new byte[] { 1, 2, 3, 4 }; // older version
                },
                $"Invoke-DropboxDownload -Path '/A/b.jpg' -Rev '0123456789abc' -Destination '{dest}' | Out-Null");

            Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(dest));
            Assert.Empty(fake.Uploads); // reading an old version must not write anything
        }
        finally
        {
            if (File.Exists(dest)) File.Delete(dest);
        }
    }

    [Fact]
    public void Download_WithRevPath_WritesThatVersionsBytes()
    {
        var dest = Path.Combine(Path.GetTempPath(), "dbx-rev-" + Guid.NewGuid().ToString("N") + ".jpg");
        try
        {
            Run(
                f => f.FileBytes["rev:0123456789abc"] = new byte[] { 5, 6 },
                $"Invoke-DropboxDownload -Path 'rev:0123456789abc' -Destination '{dest}' | Out-Null");

            Assert.Equal(new byte[] { 5, 6 }, File.ReadAllBytes(dest));
        }
        finally
        {
            if (File.Exists(dest)) File.Delete(dest);
        }
    }

    [Theory]
    [InlineData("rev:")]
    [InlineData("REV:")]
    public void Download_WithRevAlreadyPrefixed_IsNotDoublePrefixed(string prefix)
    {
        var dest = Path.Combine(Path.GetTempPath(), "dbx-rev-" + Guid.NewGuid().ToString("N") + ".jpg");
        try
        {
            Run(
                f => f.FileBytes["rev:0123456789abc"] = new byte[] { 7 },
                $"Invoke-DropboxDownload -Path '/A/b.jpg' -Rev '{prefix}0123456789abc' -Destination '{dest}' | Out-Null");

            Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(dest));
        }
        finally
        {
            if (File.Exists(dest)) File.Delete(dest);
        }
    }

    [Theory]
    [InlineData("not a rev")]
    [InlineData("/A/b.jpg")]
    public void Download_WithMalformedRev_IsRejected(string rev)
    {
        var ex = Record.Exception(() => Run(_ => { },
            $"Invoke-DropboxDownload -Path '/A/b.jpg' -Rev '{rev}' -Destination 'x.jpg'"));

        Assert.NotNull(ex);
        Assert.Contains("Rev", ex!.ToString());
    }

    [Fact]
    public void Download_WithoutRev_StillWritesCurrentVersion()
    {
        var dest = Path.Combine(Path.GetTempPath(), "dbx-rev-" + Guid.NewGuid().ToString("N") + ".jpg");
        try
        {
            Run(
                f => f.FileBytes["/A/b.jpg"] = new byte[] { 9, 9, 9 },
                $"Invoke-DropboxDownload -Path '/A/b.jpg' -Destination '{dest}' | Out-Null");

            Assert.Equal(new byte[] { 9, 9, 9 }, File.ReadAllBytes(dest));
        }
        finally
        {
            if (File.Exists(dest)) File.Delete(dest);
        }
    }

    private static void SeedHistory(FakeDropboxServiceClient f)
    {
        // Path mode only sees the version written since the file was moved here.
        f.RevisionsByPath["/A/b.jpg"] = new List<DropboxRevision>
        {
            new() { Rev = "r3", Path = "/A/b.jpg" },
        };
        // Id mode follows the file across the move and sees its whole history.
        f.RevisionsById["id:b"] = new List<DropboxRevision>
        {
            new() { Rev = "r3", Path = "/A/b.jpg" },
            new() { Rev = "r2", Path = "/Old/b.jpg" },
            new() { Rev = "r1", Path = "/Old/b.jpg" },
        };
    }

    [Fact]
    public void GetRevision_ModeId_ReturnsVersionsFromBeforeAMove()
    {
        var (_, output) = Run(SeedHistory,
            "Get-DropboxRevision -Path '/A/b.jpg' -Mode Id -Limit 100");

        Assert.Equal(new[] { "r3", "r2", "r1" }, output.Select(o => ((DropboxRevision)o.BaseObject).Rev));
    }

    [Fact]
    public void GetRevision_DefaultMode_IsPathMode()
    {
        var (_, output) = Run(SeedHistory, "Get-DropboxRevision -Path '/A/b.jpg'");

        Assert.Equal(new[] { "r3" }, output.Select(o => ((DropboxRevision)o.BaseObject).Rev));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public void GetRevision_LimitOutsideApiRange_IsRejected(int limit)
    {
        var ex = Record.Exception(() => Run(SeedHistory, $"Get-DropboxRevision -Path '/A/b.jpg' -Limit {limit}"));

        Assert.NotNull(ex);
        Assert.Contains("Limit", ex!.ToString());
    }
}
