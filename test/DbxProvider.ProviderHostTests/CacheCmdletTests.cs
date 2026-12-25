using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using IntelliTect.Dropbox;
using Xunit;

namespace DbxProvider.ProviderHostTests;

/// <summary>The cache commands against a drive that has a metadata cache in a temporary folder.</summary>
[Collection("CredentialStore")] // It changes the shared cache options for a moment, so no other test may run beside it.
public sealed class CacheCmdletTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("dbx-cache-").FullName;
    private readonly FakeDropboxServiceClient _dropbox = new(new[]
    {
        ProviderHost.Folder("/A"), ProviderHost.File("/A/one.txt"), ProviderHost.File("/A/two.txt"),
        ProviderHost.Folder("/A/B"), ProviderHost.File("/A/B/three.txt"),
    });

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>Runs the command on a drive whose cache is filled first.</summary>
    private ProviderHost.Result Run(string command) => ProviderHost.Run(_dropbox, $$"""
        $drive = Get-PSDrive Dbx
        $options = [IntelliTect.Dropbox.CacheOptions]::new()
        $options.RootDirectoryOverride = '{{_folder}}'
        $drive.InitializeCache('fake-account', 'fake@example.com', $options)
        Build-DropboxCache -Path '/' | Out-Null
        try { {{command}} } finally { $drive.Cache.Dispose() }
        """);

    private ProviderHost.Result RunWithoutErrors(string command)
    {
        var result = Run(command);
        Assert.Empty(result.Errors);
        return result;
    }

    private const string CachedFolders = "Get-DropboxCacheInfo | Select-Object -Skip 1 | ForEach-Object Path";

    private static string[] Text(ProviderHost.Result result) => result.Output.Select(o => o.ToString()!).ToArray();

    [Fact]
    public void CacheInfo_ShowsTheAccountAndEveryCachedFolder()
    {
        var result = RunWithoutErrors("Get-DropboxCacheInfo");

        var summary = result.Output[0];
        Assert.Equal("fake-account", summary.Properties["AccountId"].Value);
        Assert.Equal("fake@example.com", summary.Properties["Email"].Value);
        Assert.StartsWith(_folder, (string)summary.Properties["DatabasePath"].Value);
        Assert.Equal(true, summary.Properties["Enabled"].Value);
        Assert.Equal(true, summary.Properties["SyncCursorCaptured"].Value);
        Assert.Matches("^[0-9]+s$", (string)summary.Properties["SyncCursorAge"].Value);
        var counts = result.Output.Skip(1).ToDictionary(r => (string)r.Properties["Path"].Value, r => r.Properties["ItemCount"].Value);
        Assert.Equal(new Dictionary<string, object> { [""] = 1, ["/A"] = 3, ["/A/B"] = 1 }, counts);
    }

    [Theory]
    [InlineData("Clear-DropboxCache", new string[0])]
    [InlineData("Clear-DropboxCache /A", new[] { "", "/A/B" })]
    [InlineData(@"Clear-DropboxCache Dbx:\a\", new[] { "", "/A/B" })]
    public void Clear_DropsTheFolderOrEverything(string command, string[] left) =>
        Assert.Equal(left, Text(RunWithoutErrors($"{command}; {CachedFolders}")));

    /// <summary>The first update after a build lists the folder again, and the next one asks for changes.</summary>
    [Fact]
    public void Update_ReadsTheChangesOfOneFolder()
    {
        _dropbox.EnqueueDelta(new DropboxServiceClient.ListFolderDelta
        {
            NewCursor = "next",
            AddsOrUpdates = { ProviderHost.File("/A/new.txt") },
        });

        var result = RunWithoutErrors("Update-DropboxCache /A; Update-DropboxCache /A; Search-Dropbox new.txt | ForEach-Object Name");

        Assert.Equal(new[] { "new.txt" }, Text(result));
    }

    [Fact]
    public void Rebuild_StartsAgain_AndRefresh_ReportsTheChanges()
    {
        var rebuilt = Assert.Single(RunWithoutErrors("Clear-DropboxCache; Build-DropboxCache -Rebuild").Output);
        Assert.Equal(3, rebuilt.Properties["FoldersCached"].Value);

        _dropbox.EnqueueSyncDelta(new DropboxServiceClient.ListFolderDelta { NewCursor = "next", AddsOrUpdates = { ProviderHost.File("/A/new.txt") } });
        var refreshed = Assert.Single(RunWithoutErrors("Build-DropboxCache -Refresh").Output);

        Assert.Equal("Refresh", refreshed.Properties["Mode"].Value);
        Assert.Equal(1, refreshed.Properties["ItemsAdded"].Value);
    }

    [Theory]
    [InlineData("Build-DropboxCache -Rebuild -WhatIf")]
    [InlineData("Build-DropboxCache -WhatIf")]
    [InlineData("Build-DropboxCache -Refresh -WhatIf")]
    public void Build_UnderWhatIf_ChangesNothing(string command) =>
        Assert.Equal(new[] { "/A/B" }, Text(RunWithoutErrors($"Clear-DropboxCache /; Clear-DropboxCache /A; {command}; {CachedFolders}")));

    [Fact]
    public void Build_RefreshAndRebuildTogether_IsRefused_AndKeepsTheCache()
    {
        var result = Run($"try {{ Build-DropboxCache -Refresh -Rebuild }} catch {{ 'refused' }}; {CachedFolders}");

        Assert.Equal(new[] { "refused", "", "/A", "/A/B" }, Text(result));
    }

    [Fact]
    public void Build_WithTheCacheTurnedOff_WarnsAndBuildsNothing()
    {
        var result = RunWithoutErrors($"(Get-PSDrive Dbx).Cache.Options.Enabled = $false; Clear-DropboxCache; Build-DropboxCache; {CachedFolders}");

        Assert.Empty(result.Output);
        Assert.Contains(result.Warnings, w => w.Contains("disabled", StringComparison.Ordinal));
    }

    [Fact]
    public void SetOption_ChangesOnlyWhatItWasGiven()
    {
        var shared = CacheOptions.Default;
        var (enabled, max, flush) = (shared.Enabled, shared.MaxInMemoryEntries, shared.FlushIntervalSeconds);
        try
        {
            var options = RunWithoutErrors(
                "Set-DropboxCacheOption -MaxInMemoryEntries 7 | Out-Null; Set-DropboxCacheOption -FlushIntervalSeconds 9").Output;

            var row = Assert.Single(options);
            Assert.Equal(7, row.Properties["MaxInMemoryEntries"].Value);
            Assert.Equal(9, row.Properties["FlushIntervalSeconds"].Value);
            Assert.Equal(true, row.Properties["Enabled"].Value);
            // The next connection starts from the shared options.
            Assert.Equal((7, 9), (shared.MaxInMemoryEntries, shared.FlushIntervalSeconds));
        }
        finally
        {
            (shared.Enabled, shared.MaxInMemoryEntries, shared.FlushIntervalSeconds) = (enabled, max, flush);
        }
    }

    [Theory]
    [InlineData("Get-DropboxCacheInfo Temp2", "Temp2")]
    [InlineData("Clear-DropboxCache -DriveName FileDrive", "is not a Dropbox drive")]
    public void AnotherDrive_IsRefused(string command, string expected)
    {
        var result = Run($"New-PSDrive FileDrive FileSystem '{_folder}' | Out-Null; {command}");

        Assert.Contains(expected, Assert.Single(result.Errors).ToString());
    }
}
