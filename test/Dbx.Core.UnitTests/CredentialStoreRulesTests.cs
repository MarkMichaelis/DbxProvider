using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using IntelliTect.Dropbox;
using Xunit;

namespace Dbx.Core.UnitTests;

/// <summary>
/// The rules that decide which saved sign-in is used, what an update keeps, and
/// what happens to a file that cannot be read. LOCALAPPDATA points at a temporary
/// folder, so a real sign-in file is never touched.
/// </summary>
[Collection("CredentialStore")]
public sealed class CredentialStoreRulesTests : IDisposable
{
    private readonly string? _originalLocalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
    private readonly string _folder =
        Path.Combine(Path.GetTempPath(), "DbxCredentialRules-" + Guid.NewGuid().ToString("N"));

    public CredentialStoreRulesTests()
    {
        Directory.CreateDirectory(_folder);
        Environment.SetEnvironmentVariable("LOCALAPPDATA", _folder);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("LOCALAPPDATA", _originalLocalAppData);
        Directory.Delete(_folder, recursive: true);
    }

    private static string UnreadableCopy => CredentialStore.CredentialFilePath + ".unreadable";

    private static void Save(string id, string email, bool setDefault = false) =>
        CredentialStore.SaveAccount(new StoredAccount
        {
            AppKey = "key-" + id,
            AppSecret = "secret-" + id,
            RefreshToken = "token-" + id,
            AccountId = id,
            Email = email,
            DisplayName = "Name " + id,
        }, setDefault);

    private static void WriteCredentialFile(string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CredentialStore.CredentialFilePath)!);
        File.WriteAllText(CredentialStore.CredentialFilePath, text);
    }

    [Fact]
    public void AnUnreadableFile_IsKeptBesideTheNewOne_WhenAnAccountIsSaved()
    {
        const string interrupted = "{ \"version\": 2, \"accounts\": { \"dbid:other\": { \"refresh";
        WriteCredentialFile(interrupted);

        Save("dbid:new", "new@example.com");

        Assert.Equal(interrupted, File.ReadAllText(UnreadableCopy));
        Assert.Equal("dbid:new", CredentialStore.LoadAccount()!.AccountId);
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(UnreadableCopy));
    }

    [Fact]
    public void TheWarning_SaysWhereTheUnreadableFileWent_OnlyForTheSaveThatCopiedIt()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CredentialStore.CredentialFilePath)!);
        File.WriteAllText(CredentialStore.CredentialFilePath, "{ not json");

        Save("dbid:a", "a@example.com");
        Assert.Contains(UnreadableCopy, CredentialStore.LastSaveWarning);
        if (!OperatingSystem.IsWindows())
            Assert.Contains("without OS-level encryption", CredentialStore.LastSaveWarning);

        Save("dbid:b", "b@example.com");
        Assert.DoesNotContain(UnreadableCopy, CredentialStore.LastSaveWarning ?? "");
    }

    [Fact]
    public void AnUnreadableFile_StaysAsItIs_WhenItCannotBeCopied()
    {
        const string interrupted = "{ \"version\": 2, \"acc";
        WriteCredentialFile(interrupted);
        Directory.CreateDirectory(UnreadableCopy); // a folder in the way of the copy

        var error = Record.Exception(() => Save("dbid:new", "new@example.com"));

        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString() ?? "nothing was thrown");
        Assert.Equal(interrupted, File.ReadAllText(CredentialStore.CredentialFilePath));
    }

    [Fact]
    public void AReadableFile_IsNotCopied()
    {
        Save("dbid:a", "a@example.com");
        Save("dbid:b", "b@example.com");

        Assert.False(File.Exists(UnreadableCopy));
        Assert.Equal(2, CredentialStore.ListAccounts().Count);
    }

    [Fact]
    public void RemoveAllAccounts_AlsoRemovesTheUnreadableCopy()
    {
        WriteCredentialFile("not json");
        Save("dbid:new", "new@example.com");
        Assert.True(File.Exists(UnreadableCopy));

        Assert.True(CredentialStore.RemoveAllAccounts());

        Assert.False(File.Exists(UnreadableCopy));
        Assert.False(CredentialStore.Exists);
        Assert.False(CredentialStore.RemoveAllAccounts());
    }

    [Fact]
    public void AnEmailSavedForTwoAccounts_IsRefused_AndTheMessageNamesBoth()
    {
        Save("dbid:a", "same@example.com");
        Save("dbid:b", "same@example.com");

        var error = Assert.Throws<InvalidOperationException>(() => CredentialStore.LoadAccount("SAME@example.com"));

        Assert.Contains("'SAME@example.com' matches multiple stored accounts: dbid:a, dbid:b", error.Message);
        Assert.Null(CredentialStore.ResolveEntry("same@example.com", throwOnAmbiguous: false));
    }

    [Fact]
    public void ANameBeforeTheAtSignOfTwoAccounts_IsRefused_AndTheMessageNamesBoth()
    {
        Save("dbid:a", "pat@one.example");
        Save("dbid:b", "pat@two.example");

        var error = Assert.Throws<InvalidOperationException>(() => CredentialStore.LoadAccount("pat"));

        Assert.Contains("'pat' is ambiguous; matches accounts: pat@one.example, pat@two.example", error.Message);
        Assert.Null(CredentialStore.ResolveEntry("pat", throwOnAmbiguous: false));
    }

    [Fact]
    public void ASelectorThatMatchesNothing_ReturnsNoAccount()
    {
        Save("dbid:a", "pat@one.example");

        Assert.Null(CredentialStore.LoadAccount("someone-else"));
        Assert.False(CredentialStore.RemoveAccount("someone-else"));
        Assert.Single(CredentialStore.ListAccounts());
    }

    [Fact]
    public void RemovingAnAmbiguousAccount_RemovesNothing()
    {
        Save("dbid:a", "pat@one.example");
        Save("dbid:b", "pat@two.example");

        Assert.Throws<InvalidOperationException>(() => CredentialStore.RemoveAccount("pat"));

        Assert.Equal(2, CredentialStore.ListAccounts().Count);
    }

    [Fact]
    public void RemoveAccount_WithNothingSaved_ReturnsFalse()
    {
        Assert.False(CredentialStore.RemoveAccount("anyone"));
    }

    [Fact]
    public void RemovingTheDefault_MakesARemainingAccountTheDefault()
    {
        Save("dbid:a", "a@example.com");
        Save("dbid:b", "b@example.com", setDefault: true);

        Assert.True(CredentialStore.RemoveAccount("dbid:b"));

        Assert.Equal("dbid:a", CredentialStore.GetDefaultAccountKey());
        Assert.True(CredentialStore.ListAccounts().Single().IsDefault);
    }

    [Fact]
    public void RemovingAnotherAccount_KeepsTheDefault()
    {
        Save("dbid:a", "a@example.com");
        Save("dbid:b", "b@example.com", setDefault: true);
        Save("dbid:c", "c@example.com");

        Assert.True(CredentialStore.RemoveAccount("dbid:a"));

        Assert.Equal("dbid:b", CredentialStore.GetDefaultAccountKey());
    }

    [Fact]
    public void ASecondAccount_DoesNotBecomeTheDefault_UnlessAsked()
    {
        Save("dbid:a", "a@example.com");
        Save("dbid:b", "b@example.com");
        Assert.Equal("dbid:a", CredentialStore.GetDefaultAccountKey());

        Save("dbid:b", "b@example.com", setDefault: true);

        Assert.Equal("dbid:b", CredentialStore.GetDefaultAccountKey());
        Assert.True(CredentialStore.ResolveEntry(null)!.IsDefault);
        Assert.False(CredentialStore.ResolveEntry("dbid:a")!.IsDefault);
    }

    [Fact]
    public void GetDefaultAccountKey_WithNothingSaved_IsNull()
    {
        Assert.Null(CredentialStore.GetDefaultAccountKey());
    }

    [Fact]
    public void SetDefaultAccount_RefusesAnUnknownOrMissingSelector()
    {
        Assert.Throws<ArgumentException>(() => CredentialStore.SetDefaultAccount(""));
        var nothingSaved = Assert.Throws<InvalidOperationException>(() => CredentialStore.SetDefaultAccount("x"));
        Assert.Contains("No credentials are stored", nothingSaved.Message);

        Save("dbid:a", "pat@one.example");
        Save("dbid:b", "pat@two.example");

        var unknown = Assert.Throws<InvalidOperationException>(() => CredentialStore.SetDefaultAccount("nobody"));
        Assert.Contains("'nobody'", unknown.Message);
        Assert.Throws<InvalidOperationException>(() => CredentialStore.SetDefaultAccount("pat"));
        Assert.Equal("dbid:a", CredentialStore.GetDefaultAccountKey());
    }

    [Fact]
    public void AnUpdate_KeepsTheFieldsItLeavesOut_AndReplacesTheOnesItGives()
    {
        Save("dbid:a", "old@example.com");

        CredentialStore.SaveAccount(new StoredAccount { AccountId = "dbid:a", RefreshToken = "token-2" });
        var kept = CredentialStore.LoadAccount()!;
        Assert.Equal(("key-dbid:a", "secret-dbid:a", "token-2", "old@example.com", "Name dbid:a"),
            (kept.AppKey, kept.AppSecret, kept.RefreshToken, kept.Email, kept.DisplayName));

        CredentialStore.SaveAccount(new StoredAccount
        {
            AccountId = "dbid:a",
            Email = "new@example.com",
            DisplayName = "New name",
        });
        var replaced = CredentialStore.LoadAccount()!;
        Assert.Equal(("token-2", "new@example.com", "New name"),
            (replaced.RefreshToken, replaced.Email, replaced.DisplayName));
    }

    [Fact]
    public void TheFile_HoldsNoPlainSecret_AndOnlyTheUserCanReadIt()
    {
        Save("dbid:a", "a@example.com");

        var text = File.ReadAllText(CredentialStore.CredentialFilePath);
        Assert.DoesNotContain("secret-dbid:a", text);
        Assert.DoesNotContain("token-dbid:a", text);

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Assert.Null(CredentialStore.LastSaveWarning);
            Assert.Contains("dpapi:", text);
        }
        else
        {
            Assert.Contains("without OS-level encryption", CredentialStore.LastSaveWarning);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(CredentialStore.CredentialFilePath));
        }
    }

#pragma warning disable CS0618 // the older single-account calls are still public
    [Fact]
    public void TheOlderCalls_WorkOnTheDefaultAccount_AndKeepItsIdentity()
    {
        Assert.Null(CredentialStore.Load());
        Save("dbid:a", "a@example.com");
        Save("dbid:b", "b@example.com", setDefault: true);

        CredentialStore.Save("key-dbid:b", "secret-2", "token-2");

        var older = CredentialStore.Load()!;
        Assert.Equal(("key-dbid:b", "secret-2", "token-2"), (older.AppKey, older.AppSecret, older.RefreshToken));
        Assert.Equal("b@example.com", CredentialStore.LoadAccount("dbid:b")!.Email);
        Assert.Equal("token-dbid:a", CredentialStore.LoadAccount("dbid:a")!.RefreshToken);
        Assert.True(CredentialStore.Clear());
        Assert.False(CredentialStore.Exists);
    }
#pragma warning restore CS0618
}
