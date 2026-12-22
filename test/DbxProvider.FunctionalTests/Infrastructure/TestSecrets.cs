using Microsoft.Extensions.Configuration;

namespace DbxProvider.FunctionalTests.Infrastructure;

/// <summary>
/// Resolves Dropbox test credentials from (in order):
///   1. Environment variables (DBX_APP_KEY, DBX_APP_SECRET, DBX_REFRESH_TOKEN, ...)
///   2. dotnet user-secrets keyed under the same names
/// The sign-in saved by Connect-Dropbox is deliberately not used: the suite
/// creates and purges /DbxProviderTests in whatever account it is given.
/// </summary>
public static class TestSecrets
{
    private static readonly Lazy<IConfiguration> _config = new(BuildConfiguration);

    private static IConfiguration BuildConfiguration()
    {
        var builder = new ConfigurationBuilder()
            .AddUserSecrets<DropboxFixture>(optional: true)
            .AddEnvironmentVariables();
        return builder.Build();
    }

    private static string? Get(string envName, string configKey)
    {
        var v = Environment.GetEnvironmentVariable(envName);
        if (!string.IsNullOrWhiteSpace(v)) return v;
        v = _config.Value[configKey];
        return string.IsNullOrWhiteSpace(v) ? null : v;
    }

    public static string? AppKey => Get("DBX_APP_KEY", "DBX_APP_KEY");
    public static string? AppSecret => Get("DBX_APP_SECRET", "DBX_APP_SECRET");
    public static string? RefreshToken => Get("DBX_REFRESH_TOKEN", "DBX_REFRESH_TOKEN");
    public static string? TestMemberEmail => Get("DBX_TEST_MEMBER_EMAIL", "DBX_TEST_MEMBER_EMAIL");

    public static bool HasCoreCredentials =>
        !string.IsNullOrWhiteSpace(AppKey) &&
        !string.IsNullOrWhiteSpace(AppSecret) &&
        !string.IsNullOrWhiteSpace(RefreshToken);
}
