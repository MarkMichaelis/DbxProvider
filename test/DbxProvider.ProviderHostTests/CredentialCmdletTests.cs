using System;
using System.IO;
using System.Linq;
using System.Management.Automation;
using IntelliTect.Dropbox;
using Xunit;

namespace DbxProvider.ProviderHostTests;

/// <summary>Tests that point <c>LOCALAPPDATA</c>, which the whole process shares, at a temporary folder.</summary>
[CollectionDefinition("CredentialStore", DisableParallelization = true)]
public sealed class CredentialStoreCollection
{
}

/// <summary>Get-, Set- and Remove-DropboxCredential against a credential file in a temporary folder.</summary>
[Collection("CredentialStore")]
public sealed class CredentialCmdletTests : IDisposable
{
    private const string Work = "dbid:AAWORK";
    private const string Home = "dbid:AAHOME";

    private readonly string _folder = Directory.CreateTempSubdirectory("dbx-credentials-").FullName;
    private readonly string? _localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");

    public CredentialCmdletTests()
    {
        Environment.SetEnvironmentVariable("LOCALAPPDATA", _folder);
        // Never touch the credentials of the person who runs the tests.
        Assert.StartsWith(_folder, CredentialStore.CredentialFilePath);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("LOCALAPPDATA", _localAppData);
        Directory.Delete(_folder, recursive: true);
    }

    private static void SaveWorkAndHome()
    {
        CredentialStore.SaveAccount(new StoredAccount
        {
            AccountId = Work, Email = "me@work.example", DisplayName = "Me at work",
            AppKey = "work-key", AppSecret = "work-secret", RefreshToken = "work-token",
        });
        CredentialStore.SaveAccount(new StoredAccount
        {
            AccountId = Home, Email = "me@home.example", AppKey = "home-key", RefreshToken = "home-token",
        });
    }

    private static ProviderHost.Result Run(string command) => ProviderHost.Run(ProviderHost.FolderWithAFile(), command);

    private static ProviderHost.Result RunWithoutErrors(string command)
    {
        var result = Run(command);
        Assert.Empty(result.Errors);
        return result;
    }

    private static string? Value(PSObject row, string name) => row.Properties[name].Value?.ToString();

    [Fact]
    public void Get_ReturnsTheDefaultAccount_WithItsSecretsHidden()
    {
        SaveWorkAndHome();

        var row = Assert.Single(RunWithoutErrors("Get-DropboxCredential").Output);

        Assert.Equal(Work, Value(row, "AccountId"));
        Assert.Equal("True", Value(row, "IsDefault"));
        Assert.Equal("work-key", Value(row, "AppKey"));
        Assert.Equal("*******cret", Value(row, "AppSecret"));
        Assert.Equal("******oken", Value(row, "RefreshToken"));
    }

    [Fact]
    public void Get_NeverShowsAShortSecret()
    {
        CredentialStore.SaveAccount(new StoredAccount { AccountId = Work, AppSecret = "abcd" });

        Assert.Equal("****", Value(Assert.Single(RunWithoutErrors("Get-DropboxCredential").Output), "AppSecret"));
    }

    [Fact]
    public void Get_AsPlainText_ShowsTheSecretsOfTheChosenAccount()
    {
        SaveWorkAndHome();

        var row = Assert.Single(RunWithoutErrors("Get-DropboxCredential me@home.example -AsPlainText").Output);

        Assert.Equal(Home, Value(row, "AccountId"));
        Assert.Equal("False", Value(row, "IsDefault"));
        Assert.Equal("home-token", Value(row, "RefreshToken"));
        Assert.Null(row.Properties["AppSecret"].Value);
    }

    [Fact]
    public void Get_All_ListsEveryAccount()
    {
        SaveWorkAndHome();

        var rows = RunWithoutErrors("Get-DropboxCredential -All").Output;

        Assert.Equal(new[] { Home, Work }, rows.Select(r => Value(r, "AccountId")).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("Get-DropboxCredential")]
    [InlineData("Get-DropboxCredential -All")]
    [InlineData("Remove-DropboxCredential")]
    [InlineData("Remove-DropboxCredential -All")]
    public void WithoutSavedCredentials_ThereIsNothingToReturnOrRemove(string command) =>
        Assert.Empty(RunWithoutErrors(command).Output);

    [Theory]
    [InlineData("Get-DropboxCredential me")]
    [InlineData("Set-DropboxCredential -Account me -AppKey other")]
    [InlineData("Remove-DropboxCredential me")]
    public void ANameThatFitsTwoAccounts_IsRefused_AndChangesNothing(string command)
    {
        SaveWorkAndHome();

        var error = Assert.Single(Run(command).Errors);

        Assert.StartsWith("AmbiguousAccount", error.FullyQualifiedErrorId);
        Assert.Equal("work-key", CredentialStore.LoadAccount(Work)!.AppKey);
        Assert.Equal("home-key", CredentialStore.LoadAccount(Home)!.AppKey);
    }

    [Fact]
    public void Set_ChangesOnlyWhatItWasGiven()
    {
        SaveWorkAndHome();

        RunWithoutErrors("Set-DropboxCredential -Account me@home.example -RefreshToken new-token");

        var home = CredentialStore.LoadAccount(Home)!;
        Assert.Equal("new-token", home.RefreshToken);
        Assert.Equal("home-key", home.AppKey);
        Assert.Equal("me@home.example", home.Email);
        Assert.Equal("work-token", CredentialStore.LoadAccount(Work)!.RefreshToken);
        Assert.Equal(Work, CredentialStore.LoadAccount("")!.AccountId);
    }

    [Fact]
    public void Set_WithoutAnAccount_ChangesTheDefaultOne()
    {
        SaveWorkAndHome();

        RunWithoutErrors("Set-DropboxCredential -AppKey new-key");

        Assert.Equal("new-key", CredentialStore.LoadAccount(Work)!.AppKey);
        Assert.Equal("home-key", CredentialStore.LoadAccount(Home)!.AppKey);
    }

    [Fact]
    public void Set_SetDefault_MakesTheAccountTheDefault()
    {
        SaveWorkAndHome();

        RunWithoutErrors($"Set-DropboxCredential -Account {Home} -SetDefault");

        Assert.Equal(Home, CredentialStore.LoadAccount("")!.AccountId);
        Assert.Equal("home-token", CredentialStore.LoadAccount("")!.RefreshToken);
    }

    [Theory]
    [InlineData("dbid:AANEW")]
    [InlineData("new@example.com")]
    public void Set_ANewAccountWithCredentials_IsSaved(string account)
    {
        SaveWorkAndHome();

        RunWithoutErrors($"Set-DropboxCredential -Account {account} -AppKey new-key");

        Assert.Equal("new-key", CredentialStore.LoadAccount(account)!.AppKey);
        Assert.Equal(3, CredentialStore.ListAccounts().Count);
    }

    /// <summary>A mistyped account must not become an empty account, least of all the default one.</summary>
    [Theory]
    [InlineData("nobody")]
    [InlineData("dbid:MISTYPED")]
    [InlineData("mistyped@home.example")]
    public void Set_AnUnknownAccountWithoutCredentials_IsRefused(string account)
    {
        SaveWorkAndHome();

        var error = Assert.Single(Run($"Set-DropboxCredential -Account {account} -SetDefault").Errors);

        Assert.StartsWith("AccountNotFound", error.FullyQualifiedErrorId);
        Assert.Equal(2, CredentialStore.ListAccounts().Count);
        Assert.Equal(Work, CredentialStore.LoadAccount("")!.AccountId);
    }

    /// <summary>Only one account can wait for its first sign-in, so a second one must not take over the first one's token.</summary>
    [Fact]
    public void Set_ASecondNewEmail_DoesNotTakeOverTheFirstOnesCredentials()
    {
        RunWithoutErrors("Set-DropboxCredential -Account first@example.com -AppKey first-key -RefreshToken first-token");

        var error = Assert.Single(Run("Set-DropboxCredential -Account second@example.com -AppKey second-key").Errors);

        Assert.StartsWith("AnotherAccountIsPending", error.FullyQualifiedErrorId);
        var saved = Assert.Single(CredentialStore.ListAccounts()).Account;
        Assert.Equal("first@example.com", saved.Email);
        Assert.Equal("first-key", saved.AppKey);
        Assert.Equal("first-token", saved.RefreshToken);
    }

    [Theory]
    [InlineData("-AppKey first-key", "-AppKey second-key")]
    [InlineData("-AppKey first-key", "-RefreshToken second-token")]
    [InlineData("-AppKey first-key", "-AppKey first-key -RefreshToken second-token")] // Two accounts of one app.
    [InlineData("", "-AppKey second-key -RefreshToken second-token")]
    public void Set_ANewEmailForAnotherAccount_DoesNotTakeOverAnAccountWithoutAnEmail(string first, string second)
    {
        RunWithoutErrors($"Set-DropboxCredential {first} -RefreshToken first-token");

        var error = Assert.Single(Run($"Set-DropboxCredential -Account second@example.com {second}").Errors);

        Assert.StartsWith("AnotherAccountIsPending", error.FullyQualifiedErrorId);
        var saved = Assert.Single(CredentialStore.ListAccounts()).Account;
        Assert.Null(saved.Email);
        Assert.NotEqual("second-key", saved.AppKey);
        Assert.Equal("first-token", saved.RefreshToken);
    }

    [Theory]
    [InlineData("-AppKey first-key", "-AppKey first-key")]
    [InlineData("", "")]
    [InlineData("-Account first@example.com -AppKey first-key", "-AppKey first-key")]
    public void Set_ANewAccountIdWithAnotherToken_DoesNotTakeOverAWaitingAccount(string first, string second)
    {
        RunWithoutErrors($"Set-DropboxCredential {first} -RefreshToken first-token");

        var error = Assert.Single(Run($"Set-DropboxCredential -Account dbid:second {second} -RefreshToken second-token").Errors);

        Assert.StartsWith("AnotherAccountIsPending", error.FullyQualifiedErrorId);
        var saved = Assert.Single(CredentialStore.ListAccounts()).Account;
        Assert.Null(saved.AccountId);
        Assert.Equal("first-token", saved.RefreshToken);
    }

    [Fact]
    public void Set_ANewAccountIdOfAnotherApp_IsSavedBesideAWaitingAccount()
    {
        RunWithoutErrors("Set-DropboxCredential -AppKey first-key -RefreshToken first-token");

        RunWithoutErrors("Set-DropboxCredential -Account dbid:second -AppKey second-key -RefreshToken second-token");

        Assert.Equal(new[] { "first-token", "second-token" },
            CredentialStore.ListAccounts().Select(e => e.Account.RefreshToken).Order());
    }

    [Fact]
    public void Set_AnAccountIdWithoutAnotherToken_CompletesAWaitingAccount()
    {
        RunWithoutErrors("Set-DropboxCredential -AppKey first-key -RefreshToken first-token");

        RunWithoutErrors("Set-DropboxCredential -Account dbid:first -AppSecret first-secret");

        var saved = Assert.Single(CredentialStore.ListAccounts()).Account;
        Assert.Equal("dbid:first", saved.AccountId);
        Assert.Equal("first-token", saved.RefreshToken);
    }

    [Fact]
    public void Set_AnEmailForTheSameApp_CompletesAnAccountWithoutAnEmail()
    {
        RunWithoutErrors("Set-DropboxCredential -AppKey first-key -RefreshToken first-token");

        RunWithoutErrors("Set-DropboxCredential -Account first@example.com -AppKey first-key -AppSecret first-secret");

        var saved = Assert.Single(CredentialStore.ListAccounts()).Account;
        Assert.Equal("first@example.com", saved.Email);
        Assert.Equal("first-token", saved.RefreshToken);
        Assert.Equal("first-secret", saved.AppSecret);
    }

    [Fact]
    public void Remove_RemovesOnlyTheChosenAccount()
    {
        SaveWorkAndHome();

        RunWithoutErrors("Remove-DropboxCredential me@home.example");

        Assert.Equal(Work, Assert.Single(CredentialStore.ListAccounts()).Account.AccountId);
    }

    [Fact]
    public void Remove_WithoutAnAccount_RemovesTheDefaultOne()
    {
        SaveWorkAndHome();

        RunWithoutErrors("Remove-DropboxCredential");

        Assert.Equal(Home, Assert.Single(CredentialStore.ListAccounts()).Account.AccountId);
    }

    [Fact]
    public void Remove_All_DeletesTheFile()
    {
        SaveWorkAndHome();

        RunWithoutErrors("Remove-DropboxCredential -All");

        Assert.False(File.Exists(CredentialStore.CredentialFilePath));
    }

    [Fact]
    public void Remove_All_DeletesTheCopyOfAnUnreadableFile_AfterTheLastAccountIsGone()
    {
        var copy = CredentialStore.CredentialFilePath + ".unreadable";
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.WriteAllText(CredentialStore.CredentialFilePath, "{ not json");
        CredentialStore.SaveAccount(new StoredAccount { AccountId = Work, RefreshToken = "work-token" });
        RunWithoutErrors($"Remove-DropboxCredential {Work}");
        Assert.True(File.Exists(copy));

        RunWithoutErrors("Remove-DropboxCredential -All -WhatIf");
        Assert.True(File.Exists(copy));

        RunWithoutErrors("Remove-DropboxCredential -All");
        Assert.False(File.Exists(copy));
    }

    [Theory]
    [InlineData("Remove-DropboxCredential -WhatIf")]
    [InlineData("Remove-DropboxCredential -All -WhatIf")]
    [InlineData("Remove-DropboxCredential nobody@example.com")]
    public void Remove_UnderWhatIfOrWithoutAMatch_RemovesNothing(string command)
    {
        SaveWorkAndHome();

        RunWithoutErrors(command);

        Assert.Equal(2, CredentialStore.ListAccounts().Count);
    }

    [Theory]
    [InlineData("Get-DropboxCredential -Account ", new[] { "dbid:AAHOME", "dbid:AAWORK", "me@home.example", "me@work.example" })]
    [InlineData("Get-DropboxCredential -Account ME@", new[] { "me@home.example", "me@work.example" })]
    [InlineData("Remove-DropboxCredential dbid:AAW", new[] { "dbid:AAWORK" })]
    public void TabCompletion_OffersTheSavedAccounts(string line, string[] expected)
    {
        SaveWorkAndHome();

        var result = RunWithoutErrors($"(TabExpansion2 '{line}' {line.Length}).CompletionMatches.CompletionText");

        Assert.Equal(expected, result.Output.Select(o => o.ToString()).Order(StringComparer.Ordinal));
    }
}
