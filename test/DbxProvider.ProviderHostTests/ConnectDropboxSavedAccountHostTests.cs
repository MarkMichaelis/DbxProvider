using System;
using System.IO;
using System.Management.Automation;
using IntelliTect.Dropbox;
using Xunit;

namespace DbxProvider.ProviderHostTests;

/// <summary>Runs alone because its tests redirect process-wide LOCALAPPDATA.</summary>
[CollectionDefinition("SandboxedCredentialStore", DisableParallelization = true)]
public class SandboxedCredentialStoreCollection
{
}

/// <summary>
/// Connect-Dropbox against a sandboxed credential store, in a host that cannot
/// prompt. A new sign-in therefore stops at a known error before any network call.
/// </summary>
[Collection("SandboxedCredentialStore")]
public sealed class ConnectDropboxSavedAccountHostTests : IDisposable
{
    private readonly string? _originalLocalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
    private readonly string _sandbox = Path.Combine(
        Path.GetTempPath(), "dbx-connect-" + Guid.NewGuid().ToString("N"));

    public ConnectDropboxSavedAccountHostTests()
    {
        Directory.CreateDirectory(_sandbox);
        Environment.SetEnvironmentVariable("LOCALAPPDATA", _sandbox);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("LOCALAPPDATA", _originalLocalAppData);
        Directory.Delete(_sandbox, recursive: true);
    }

    [Fact]
    public void Connect_WithAnotherAppsKey_StartsANewSignInInsteadOfReusingTheDefaultAccount()
    {
        Assert.StartsWith(_sandbox, CredentialStore.CredentialFilePath);
        CredentialStore.SaveAccount(new StoredAccount
        {
            AccountId = "dbid:everyday", AppKey = "app-a", RefreshToken = "token-a"
        });

        using var ps = PowerShell.Create();
        ps.AddCommand("Import-Module")
            .AddParameter("Name", Path.Combine(AppContext.BaseDirectory, "DbxProvider.dll"))
            .AddStatement()
            .AddCommand("Connect-Dropbox")
            .AddParameter("AppKey", "app-b")
            .AddParameter("PasteCode")
            .AddParameter("NoSave");

        ps.Invoke();

        var error = Assert.Single(ps.Streams.Error);
        Assert.Contains("needs an interactive window", error.Exception.Message);
    }
}
