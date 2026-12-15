using System;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dropbox.Api;

namespace IntelliTect.Dropbox.Auth;

/// <summary>
/// The result of the loopback OAuth redirect: the authorization
/// <paramref name="Code"/>, the echoed <paramref name="State"/>, and any
/// <paramref name="Error"/> reported by the authorization server.
/// </summary>
/// <param name="Code">The authorization code, when the flow succeeded.</param>
/// <param name="State">The CSRF state value echoed back by Dropbox.</param>
/// <param name="Error">The error code, when authorization failed or was denied.</param>
public sealed record OAuthCallback(string? Code, string? State, string? Error);

/// <summary>
/// Runs Dropbox's OAuth 2 authorization-code flow with PKCE (S256) over a
/// localhost loopback redirect, requesting <c>token_access_type=offline</c> so a
/// long-lived refresh token is issued. Opens the system browser, listens on the
/// loopback <see cref="HttpListener"/> for the redirect, validates the CSRF
/// <c>state</c>, and exchanges the code for tokens  returning a
/// <see cref="DropboxCredential"/>.
///
/// The browser-listen and code-exchange steps are injectable seams used by unit
/// tests; production uses an <see cref="HttpListener"/> and
/// <see cref="DropboxOAuth2Helper"/> respectively.
/// </summary>
public sealed class LoopbackOAuthFlow
{
    private readonly IConsole _console;
    private readonly Func<Uri, string, string, CancellationToken, Task<OAuthCallback>> _listen;
    private readonly Func<string, string, string?, string?, string, CancellationToken, Task<DropboxCredential>> _exchange;
    private readonly Action<Uri> _openBrowser;

    /// <summary>
    /// Whether <see cref="RunAsync"/> falls back to the paste-the-code sign-in
    /// when the loopback port cannot be bound. Turn it off for hosts that cannot
    /// read input; the bind failure is then thrown with its explanation.
    /// </summary>
    public bool PasteCodeFallback { get; set; } = true;

    /// <summary>
    /// Creates a flow that surfaces progress through <paramref name="console"/>
    /// and uses the real loopback listener + Dropbox token exchange.
    /// </summary>
    public LoopbackOAuthFlow(IConsole console)
        : this(console, null, null)
    {
    }

    internal LoopbackOAuthFlow(
        IConsole console,
        Func<Uri, string, string, CancellationToken, Task<OAuthCallback>>? listen,
        Func<string, string, string?, string?, string, CancellationToken, Task<DropboxCredential>>? exchange,
        Action<Uri>? openBrowser = null)
    {
        _console = console ?? throw new ArgumentNullException(nameof(console));
        _listen = listen ?? ListenForCallbackAsync;
        _exchange = exchange ?? ExchangeCodeAsync;
        _openBrowser = openBrowser ?? OpenSystemBrowser;
    }

    /// <summary>
    /// Executes the full flow and returns the resulting credential.
    /// </summary>
    /// <param name="appKey">The Dropbox app key (client id).</param>
    /// <param name="appSecret">The optional app secret (confidential apps only).</param>
    /// <param name="port">The loopback TCP port to bind for the redirect.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">On OAuth error or CSRF state mismatch.</exception>
    public async Task<DropboxCredential> RunAsync(
        string appKey, string? appSecret, int port, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(appKey)) throw new ArgumentNullException(nameof(appKey));

        var redirectUri = $"http://localhost:{port.ToString(CultureInfo.InvariantCulture)}/";
        var state = Guid.NewGuid().ToString("N");

        var codeVerifier = NewCodeVerifier();
        var codeChallenge = ComputeS256Challenge(codeVerifier);
        var authorizeUri = BuildAuthorizeUri(appKey, redirectUri, state, codeChallenge);

        OAuthCallback callback;
        try
        {
            callback = await _listen(authorizeUri, redirectUri, state, ct).ConfigureAwait(false);
        }
        catch (LoopbackBindException ex) when (PasteCodeFallback)
        {
            _console.Info(ex.Message);
            _console.Info("Signing in by pasting a code instead.");
            return await RunPasteCodeCoreAsync(appKey, appSecret, ex.Message, ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrEmpty(callback.Error))
            throw new InvalidOperationException($"OAuth flow returned error: {callback.Error}");

        if (callback.State != state)
            throw new InvalidOperationException("OAuth state mismatch. Possible CSRF attack.");

        if (string.IsNullOrEmpty(callback.Code))
            throw new InvalidOperationException("No authorization code received.");

        return await _exchange(callback.Code!, appKey, appSecret, redirectUri, codeVerifier, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the sign-in without a loopback listener: Dropbox shows the
    /// authorization code on its own page and the user pastes it back. Still
    /// PKCE (S256) with offline access, and it needs no redirect URI registered
    /// on the app -- so it works over SSH and when no local port can be bound.
    /// </summary>
    /// <param name="appKey">The Dropbox app key (client id).</param>
    /// <param name="appSecret">The optional app secret (confidential apps only).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">When no code is entered or input cannot be read.</exception>
    public Task<DropboxCredential> RunPasteCodeAsync(string appKey, string? appSecret, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(appKey)) throw new ArgumentNullException(nameof(appKey));
        return RunPasteCodeCoreAsync(appKey, appSecret, whyPasting: null, ct);
    }

    private async Task<DropboxCredential> RunPasteCodeCoreAsync(
        string appKey, string? appSecret, string? whyPasting, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // No redirect_uri (so Dropbox displays the code) and no state: nothing
        // comes back through a redirect to echo it. PKCE binds the code to this run.
        var codeVerifier = NewCodeVerifier();
        var authorizeUri = BuildAuthorizeUri(appKey, redirectUri: null, state: null, ComputeS256Challenge(codeVerifier));

        _console.Info("Sign in to Dropbox in the browser and click Allow. Dropbox then shows a code to copy.");
        _console.Info($"If the browser doesn't open, visit: {authorizeUri}");
        _openBrowser(authorizeUri);

        string? pasted;
        try
        {
            pasted = _console.Prompt("Paste the code here (press Enter with no code to cancel): ");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && IsNoInputException(ex))
        {
            throw new InvalidOperationException(
                WithReason(whyPasting, $"Couldn't ask for the code: {ex.Message}"), ex);
        }

        // Dropbox codes contain no whitespace; drop any a terminal adds when it
        // wraps or pastes the code, rather than send Dropbox a code it rejects.
        var code = pasted is null ? null : new string(pasted.Where(c => !char.IsWhiteSpace(c)).ToArray());
        if (string.IsNullOrEmpty(code))
        {
            throw new InvalidOperationException(
                WithReason(whyPasting, "No code was entered, so sign-in was cancelled."));
        }

        ct.ThrowIfCancellationRequested();
        return await _exchange(code!, appKey, appSecret, null, codeVerifier, ct).ConfigureAwait(false);
    }

    // What hosts throw when they cannot read a line (non-interactive PowerShell
    // throws an InvalidOperationException subtype). Anything else -- notably a
    // pipeline stop -- propagates unchanged.
    private static bool IsNoInputException(Exception ex)
        => ex is InvalidOperationException || ex is NotSupportedException
           || ex is NotImplementedException || ex is System.IO.IOException;

    private static string WithReason(string? reason, string message)
        => string.IsNullOrEmpty(reason) ? message : reason + Environment.NewLine + message;

    private static string NewCodeVerifier()
        => Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

    /// <summary>
    /// Starts an <see cref="HttpListener"/> on <paramref name="redirectUri"/>.
    /// When the port cannot be bound, throws a <see cref="LoopbackBindException"/>
    /// whose message says why, from Windows' excluded port ranges and the active
    /// TCP listeners.
    /// </summary>
    internal static HttpListener StartLoopbackListener(string redirectUri)
    {
        var listener = new HttpListener();
        try
        {
            listener.Prefixes.Add(redirectUri);
            listener.Start();
            return listener;
        }
        catch (HttpListenerException ex)
        {
            listener.Close();
            var port = new Uri(redirectUri).Port;
            var report = LoopbackPortDiagnostics.Describe(
                port, ex.NativeErrorCode, ex.Message,
                LoopbackPortDiagnostics.ReadExcludedPortRanges(),
                LoopbackPortDiagnostics.ReadListeningPorts());
            throw new LoopbackBindException(port, report, ex);
        }
    }

    private static void OpenSystemBrowser(Uri uri)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(uri.ToString()) { UseShellExecute = true };
            System.Diagnostics.Process.Start(psi);
        }
        catch
        {
            // Browser may not open in some environments; user can copy the URL.
        }
    }

    /// <summary>
    /// Builds the Dropbox authorize URI with PKCE (S256) and offline access.
    /// </summary>
    /// <remarks>
    /// With a null <paramref name="redirectUri"/>, Dropbox shows the code on its
    /// own page for the user to paste; <paramref name="state"/> is then pointless
    /// and should be null too. Null values are left out of the URI.
    /// </remarks>
    public static Uri BuildAuthorizeUri(string appKey, string? redirectUri, string? state, string codeChallenge)
        => new Uri(
            "https://www.dropbox.com/oauth2/authorize" +
            $"?client_id={Uri.EscapeDataString(appKey)}" +
            "&response_type=code" +
            (redirectUri is null ? string.Empty : $"&redirect_uri={Uri.EscapeDataString(redirectUri)}") +
            (state is null ? string.Empty : $"&state={Uri.EscapeDataString(state)}") +
            $"&code_challenge={codeChallenge}" +
            "&code_challenge_method=S256" +
            "&token_access_type=offline");

    /// <summary>Computes the base64url-encoded SHA-256 PKCE challenge.</summary>
    public static string ComputeS256Challenge(string codeVerifier)
    {
        using var sha256 = SHA256.Create();
        var challengeBytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(codeVerifier));
        return Convert.ToBase64String(challengeBytes)
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private async Task<OAuthCallback> ListenForCallbackAsync(
        Uri authorizeUri, string redirectUri, string state, CancellationToken ct)
    {
        // Bind before opening the browser: if the port can't be used, the caller
        // falls back without leaving a sign-in tab that could never finish.
        using var listener = StartLoopbackListener(redirectUri);

        _console.Info("Opening browser for Dropbox authorization...");
        _console.Info($"If browser doesn't open, visit: {authorizeUri}");
        _openBrowser(authorizeUri);

        _console.Info($"Waiting for authorization on {redirectUri} ...");
        _console.Info("(Press Ctrl+C to cancel.)");

        return await WaitForOAuthRedirectAsync(listener, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits on a started <see cref="HttpListener"/> for the OAuth redirect,
    /// skipping browser probe requests (favicon, preconnect) until one carries a
    /// <c>?code=</c> or <c>?error=</c> payload.
    ///
    /// <para>
    /// <see cref="HttpListener.GetContextAsync"/> does not observe a
    /// <see cref="CancellationToken"/>, so this method registers a callback that
    /// <see cref="HttpListener.Stop"/>s the listener when
    /// <paramref name="ct"/> fires. The pending <c>GetContextAsync()</c> then
    /// completes with a listener exception that is translated into an
    /// <see cref="OperationCanceledException"/>, ensuring Ctrl+C cancels promptly
    /// instead of hanging until an HTTP request arrives.
    /// </para>
    /// </summary>
    /// <param name="listener">A listener that has already been started.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="OperationCanceledException">When <paramref name="ct"/> is cancelled.</exception>
    internal static async Task<OAuthCallback> WaitForOAuthRedirectAsync(
        HttpListener listener, CancellationToken ct)
    {
        if (listener is null) throw new ArgumentNullException(nameof(listener));
        ct.ThrowIfCancellationRequested();

        using var registration = ct.Register(() =>
        {
            try { listener.Stop(); }
            catch { /* listener already stopped or disposed */ }
        });

        string? code = null;
        string? returnedState = null;
        string? errorParam = null;

        // Browsers may probe the listener (favicon, preconnect, HSTS) before delivering the
        // OAuth redirect. Skip such requests until we see one carrying ?code= or ?error=.
        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ct.IsCancellationRequested &&
                (ex is HttpListenerException || ex is ObjectDisposedException || ex is InvalidOperationException))
            {
                throw new OperationCanceledException(
                    "OAuth authorization wait was cancelled.", ex, ct);
            }

            ct.ThrowIfCancellationRequested();

            code = context.Request.QueryString["code"];
            returnedState = context.Request.QueryString["state"];
            errorParam = context.Request.QueryString["error"];

            var hasOAuthPayload = !string.IsNullOrEmpty(code) || !string.IsNullOrEmpty(errorParam);

            string responseHtml;
            if (!hasOAuthPayload)
            {
                // 404 the probe so the browser doesn't cache it as our success page.
                context.Response.StatusCode = 404;
                responseHtml = "<html><body>Waiting for OAuth callback...</body></html>";
            }
            else if (!string.IsNullOrEmpty(errorParam))
            {
                responseHtml = $"<html><body><h2>Authorization failed</h2><p>{WebUtility.HtmlEncode(errorParam)}</p></body></html>";
            }
            else
            {
                responseHtml = "<html><body><h2>Authorization successful!</h2><p>You can close this window.</p></body></html>";
            }

            var buffer = Encoding.UTF8.GetBytes(responseHtml);
            context.Response.ContentLength64 = buffer.Length;
            context.Response.OutputStream.Write(buffer, 0, buffer.Length);
            context.Response.Close();

            if (hasOAuthPayload) break;
        }

        return new OAuthCallback(code, returnedState, errorParam);
    }

    private static async Task<DropboxCredential> ExchangeCodeAsync(
        string code, string appKey, string? appSecret, string? redirectUri, string codeVerifier, CancellationToken ct)
    {
        var tokenResult = await DropboxOAuth2Helper.ProcessCodeFlowAsync(
            code, appKey, appSecret, redirectUri, null, codeVerifier).ConfigureAwait(false);

        return new DropboxCredential(
            appKey, appSecret, tokenResult.RefreshToken, tokenResult.AccessToken);
    }
}
