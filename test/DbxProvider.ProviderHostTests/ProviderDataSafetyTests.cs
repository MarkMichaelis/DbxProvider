using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Dropbox.Api;
using Dropbox.Api.Files;
using IntelliTect.Dropbox;
using Xunit;

namespace DbxProvider.ProviderHostTests;

/// <summary>
/// A command on a Dropbox drive must not replace or delete something the user did
/// not mean, also when Dropbox gives no answer.
/// </summary>
public class ProviderDataSafetyTests
{
    private static readonly Exception NoAnswer = new IOException("network is down");

    // ---- Remove-Item ----

    [Fact]
    public void RemoveItem_WhenTheFolderCannotBeListed_DeletesNothing()
    {
        var fake = ProviderHost.FolderWithAFile();
        fake.ListFolderException = NoAnswer;

        var result = ProviderHost.Run(fake, "Remove-Item 'Dbx:\\A' -Confirm:$false");

        Assert.Empty(fake.Deletes);
        Assert.Contains("network is down", result.ErrorText);
    }

    [Fact]
    public void RemoveItem_OfAFolderWithItems_AsksFirst()
    {
        // This PowerShell cannot show the question, so the command fails and deletes nothing.
        var fake = ProviderHost.FolderWithAFile();

        var result = ProviderHost.Run(fake, "Remove-Item 'Dbx:\\A' -Confirm:$false");

        Assert.Empty(fake.Deletes);
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void RemoveItem_Recurse_DeletesTheFolder()
    {
        var fake = ProviderHost.FolderWithAFile();

        var result = ProviderHost.Run(fake, "Remove-Item 'Dbx:\\A' -Recurse -Confirm:$false");

        Assert.Empty(result.Errors);
        Assert.Equal(new[] { "/A" }, fake.Deletes);
    }

    [Theory]
    [InlineData("not_folder")]
    [InlineData("not_found")]
    public void RemoveItem_WhenDropboxSaysThatItIsNoFolder_DeletesTheFile(string error)
    {
        var fake = ProviderHost.FolderWithAFile();
        fake.ListFolderException = ListFolderFailure(error);

        var result = ProviderHost.Run(fake, "Remove-Item 'Dbx:\\A\\b.txt' -Confirm:$false");

        Assert.Empty(result.Errors);
        Assert.Equal(new[] { "/A/b.txt" }, fake.Deletes);
    }

    // ---- Test-Path ----

    [Fact]
    public void TestPath_WhenDropboxGivesNoAnswer_ReportsTheError()
    {
        var fake = ProviderHost.FolderWithAFile();
        fake.ItemExistsException = NoAnswer;

        var result = ProviderHost.Run(fake, "Test-Path 'Dbx:\\A\\b.txt'");

        Assert.Equal(false, Assert.Single(result.Output).BaseObject);
        Assert.Contains("network is down", result.ErrorText);
    }

    [Theory]
    [InlineData("Dbx:\\A\\b.txt", true)]
    [InlineData("Dbx:\\A\\missing.txt", false)]
    public void TestPath_SaysWhetherTheItemIsThere_WithoutAnError(string path, bool expected)
    {
        var result = ProviderHost.Run(ProviderHost.FolderWithAFile(), $"Test-Path '{path}'");

        Assert.Empty(result.Errors);
        Assert.Equal(expected, Assert.Single(result.Output).BaseObject);
    }

    // ---- New-Item ----

    [Fact]
    public void NewItem_OnAnExistingFile_KeepsIt()
    {
        var fake = ProviderHost.FolderWithAFile();

        var result = ProviderHost.Run(fake, "New-Item 'Dbx:\\A\\b.txt' -ItemType File -Value new");

        Assert.Equal("old", Encoding.UTF8.GetString(fake.FileBytes["/A/b.txt"]));
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void NewItem_Force_ReplacesAnExistingFile()
    {
        var fake = ProviderHost.FolderWithAFile();

        var result = ProviderHost.Run(fake, "New-Item 'Dbx:\\A\\b.txt' -ItemType File -Value new -Force");

        Assert.Empty(result.Errors);
        Assert.Equal("new", Encoding.UTF8.GetString(fake.FileBytes["/A/b.txt"]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("-ItemType File")]
    [InlineData("-ItemType file")]
    [InlineData("-ItemType Leaf")]
    public void NewItem_OnANewPath_CreatesAFile(string type)
    {
        var fake = ProviderHost.FolderWithAFile();

        var result = ProviderHost.Run(fake, $"New-Item 'Dbx:\\A\\c.txt' {type} -Value new");

        Assert.Empty(result.Errors);
        Assert.Equal("new", Encoding.UTF8.GetString(fake.FileBytes["/A/c.txt"]));
    }

    [Theory]
    [InlineData("SymbolicLink")]
    [InlineData("Directry")]
    public void NewItem_OfATypeThatDropboxDoesNotHave_CreatesNothing(string type)
    {
        var fake = ProviderHost.FolderWithAFile();

        var result = ProviderHost.Run(fake, $"New-Item 'Dbx:\\A\\c' -ItemType {type} -Value 'Dbx:\\A\\b.txt'");

        Assert.Empty(fake.Uploads);
        Assert.Contains(type, result.ErrorText);
    }

    // ---- Get-Content ----

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void GetContent_ReturnsEveryLine_WhateverTheReadCount(int readCount)
    {
        var fake = ProviderHost.FolderWithAFile();
        fake.FileBytes["/A/b.txt"] = Encoding.UTF8.GetBytes("1\n2\n3");

        var result = ProviderHost.Run(fake, $"Get-Content 'Dbx:\\A\\b.txt' -ReadCount {readCount} | ForEach-Object {{ $_ }}");

        Assert.Empty(result.Errors);
        Assert.Equal(new[] { "1", "2", "3" }, result.Output.Select(o => o.ToString()));
    }

    /// <summary>PowerShell then still hands the provider the disconnected drive.</summary>
    [Fact]
    public void RemoveItem_AfterReconnectingTheDriveOfTheCurrentLocation_AsksTheConnectedDrive()
    {
        var result = ProviderHost.Run(ProviderHost.FolderWithAFile(), AddDrive + """
            Add-Drive One $fake
            (Get-PSDrive One).InitializeCache('dbid:one', $null, $null)
            Set-Location One:\A
            Disconnect-Dropbox One
            Add-Drive One $fake
            Remove-Item One:\A -Recurse -WhatIf
            """);

        Assert.Empty(result.Errors);
    }

    [Fact]
    public void RemoveItem_AfterConnectingAnotherAccountUnderTheSameName_LeavesTheFirstAccountAlone()
    {
        var first = ProviderHost.FolderWithAFile();

        var result = ProviderHost.Run(first, AddDrive + SecondAccount + """
            Add-Drive One $fake
            Set-Location One:\A
            Disconnect-Dropbox One
            Add-Drive One $second
            Remove-Item One:\A\b.txt
            $second.Deletes
            """);

        Assert.Empty(result.Errors);
        Assert.Empty(first.Deletes);
        Assert.Equal(["/A/b.txt"], result.Output.Select(o => o.ToString()));
    }

    private const string AddDrive = """
        function Add-Drive($name, $service) {
            $info = [System.Management.Automation.PSDriveInfo]::new($name, (Get-PSProvider Dropbox), '\', 'fake', $null)
            $ExecutionContext.SessionState.Drive.New([DbxProvider.Provider.DropboxDriveInfo]::new($info, $service), 'global') | Out-Null
        }

        """;

    private const string SecondAccount = """
        $folder = [IntelliTect.Dropbox.DropboxItem]@{ Name = 'A'; Path = '/A'; IsFolder = $true }
        $second = [DbxProvider.ProviderHostTests.FakeDropboxServiceClient]::new([IntelliTect.Dropbox.DropboxItem[]]@($folder))
        $second.SeedFile('/A/b.txt', [byte[]](1), $null) | Out-Null

        """;

    [Theory]
    [InlineData("")]
    [InlineData("Set-Location One:\\A; Disconnect-Dropbox One")]
    [InlineData("Set-Location One:\\A; Disconnect-Dropbox One; Add-Drive One $fake")]
    public void RemoveItem_OnADriveThatAModuleFunctionMade_LeavesTheGlobalDriveOfTheSameNameAlone(string before)
    {
        var global = ProviderHost.FolderWithAFile();

        var result = ProviderHost.Run(global, AddDrive + SecondAccount + $$"""
            Add-Drive One $fake
            {{before}}
            New-Module { function Remove-InLocalDrive($info, $service) {
                $ExecutionContext.SessionState.Drive.New([DbxProvider.Provider.DropboxDriveInfo]::new($info, $service), 'local') | Out-Null
                Remove-Item One:\A\b.txt
            } } | Import-Module
            Remove-InLocalDrive ([System.Management.Automation.PSDriveInfo]::new('One', (Get-PSProvider Dropbox), '\', 'fake', $null)) $second
            $second.Deletes
            """);

        Assert.Empty(result.Errors);
        Assert.Empty(global.Deletes);
        Assert.Equal(["/A/b.txt"], result.Output.Select(o => o.ToString()));
    }

    private static Exception ListFolderFailure(string error)
    {
        LookupError lookup = error == "not_folder" ? LookupError.NotFolder.Instance : LookupError.NotFound.Instance;
        var failure = (ApiException<ListFolderError>)RuntimeHelpers.GetUninitializedObject(typeof(ApiException<ListFolderError>));
        // Only the SDK can build this exception, so set its error the way the SDK does.
        typeof(StructuredException<ListFolderError>).GetProperty(nameof(failure.ErrorResponse))!
            .SetValue(failure, new ListFolderError.Path(lookup));
        return failure;
    }
}
