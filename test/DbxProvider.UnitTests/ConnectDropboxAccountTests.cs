using DbxProvider.Cmdlets;
using IntelliTect.Dropbox;
using Xunit;

namespace DbxProvider.UnitTests;

/// <summary>
/// Which saved sign-in Connect-Dropbox reuses, and how it names the account it
/// connected to. Together these keep a test account and an everyday account on
/// one computer from being mistaken for each other.
/// </summary>
public class ConnectDropboxAccountTests
{
    private static StoredAccountEntry Saved(string? appKey) => new(
        "dbid:saved",
        new StoredAccount { AppKey = appKey, AppSecret = "saved-secret", RefreshToken = "saved-token" },
        isDefault: true);

    [Fact]
    public void SelectReusableSignIn_NoAppKeyGiven_ReusesTheSavedSignIn()
    {
        var saved = Saved("app-a");

        Assert.Same(saved, ConnectDropboxCommand.SelectReusableSignIn(saved, appKey: null));
    }

    [Fact]
    public void SelectReusableSignIn_SameAppKeyGiven_ReusesTheSavedSignIn()
    {
        var saved = Saved("app-a");

        Assert.Same(saved, ConnectDropboxCommand.SelectReusableSignIn(saved, "app-a"));
    }

    [Fact]
    public void SelectReusableSignIn_SavedEntryHasNoAppKey_ReusesTheSavedSignIn()
    {
        var saved = Saved(null);

        Assert.Same(saved, ConnectDropboxCommand.SelectReusableSignIn(saved, "app-a"));
    }

    [Fact]
    public void SelectReusableSignIn_DifferentAppKeyGiven_IgnoresTheSavedSignIn()
    {
        // A refresh token works only with the app that issued it, so another
        // app's key means a new sign-in, not the default account's token.
        Assert.Null(ConnectDropboxCommand.SelectReusableSignIn(Saved("app-a"), "app-b"));
    }

    [Fact]
    public void FormatConnectedMessage_NamesTheAccountEmail()
    {
        Assert.Equal(
            "Connected to Dropbox as Pat Doe (pat@example.com). Use 'Dbx:' to navigate.",
            ConnectDropboxCommand.FormatConnectedMessage("Pat Doe", "pat@example.com", "Dbx"));
    }
}
