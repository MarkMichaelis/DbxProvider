using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using IntelliTect.Dropbox.Auth;
using Xunit;

namespace Dbx.Auth.UnitTests;

/// <summary>
/// Unit tests for <see cref="LoopbackOAuthFlow"/> using injected fakes for the
/// loopback redirect listener and the code-for-token exchange, so the PKCE
/// orchestration (state validation, error handling, credential shaping) is
/// verified without a real browser, HttpListener, or Dropbox round-trip.
/// </summary>
public class LoopbackOAuthFlowTests
{
    private sealed class RecordingConsole : IConsole
    {
        private readonly Func<string, string> _answer;

        public RecordingConsole(Func<string, string>? answer = null)
            => _answer = answer ?? (_ => string.Empty);

        public System.Collections.Generic.List<string> Lines { get; } = new();
        public System.Collections.Generic.List<string> Prompts { get; } = new();
        public void Info(string message) => Lines.Add(message);

        public string Prompt(string message)
        {
            Prompts.Add(message);
            return _answer(message);
        }
    }

    private const string BindExplanation =
        "Can't listen for Dropbox's sign-in reply on port 52475: Windows has reserved ports 52345-52944 on this computer.";

    private static LoopbackBindException ReservedPortFailure() => new(
        52475,
        new BindFailureReport(PortBindFailureCause.ReservedByWindows, BindExplanation, null),
        new HttpListenerException(32));

    private static Task<OAuthCallback> PortCannotBeBound(Uri authorizeUri, string redirectUri, string state, CancellationToken ct)
        => throw ReservedPortFailure();

    private static Task<DropboxCredential> NeverExchange(
        string code, string appKey, string? appSecret, string? redirectUri, string verifier, CancellationToken ct)
        => throw new Xunit.Sdk.XunitException("The code must not be exchanged.");

    [Fact]
    public async Task RunAsync_HappyPath_ReturnsCredentialFromExchange()
    {
        string? capturedCode = null;
        var flow = new LoopbackOAuthFlow(
            new RecordingConsole(),
            listen: (authorizeUri, redirectUri, expectedState, ct) =>
                Task.FromResult(new OAuthCallback(Code: "auth-code-123", State: expectedState, Error: null)),
            exchange: (code, appKey, appSecret, redirectUri, verifier, ct) =>
            {
                capturedCode = code;
                return Task.FromResult(new DropboxCredential(appKey, appSecret, "refresh-xyz", "access-abc"));
            });

        var cred = await flow.RunAsync("my-app-key", "my-secret", 52475, CancellationToken.None);

        Assert.Equal("auth-code-123", capturedCode);
        Assert.Equal("my-app-key", cred.AppKey);
        Assert.Equal("my-secret", cred.AppSecret);
        Assert.Equal("refresh-xyz", cred.RefreshToken);
        Assert.Equal("access-abc", cred.AccessToken);
    }

    [Fact]
    public async Task RunAsync_BuildsAuthorizeUriWithPkceAndOfflineAccess()
    {
        Uri? seen = null;
        var flow = new LoopbackOAuthFlow(
            new RecordingConsole(),
            listen: (authorizeUri, redirectUri, expectedState, ct) =>
            {
                seen = authorizeUri;
                return Task.FromResult(new OAuthCallback("code", expectedState, null));
            },
            exchange: (code, appKey, appSecret, redirectUri, verifier, ct) =>
                Task.FromResult(new DropboxCredential(appKey, appSecret, "r", null)));

        await flow.RunAsync("the-key", null, 52475, CancellationToken.None);

        Assert.NotNull(seen);
        var q = seen!.ToString();
        Assert.Contains("client_id=the-key", q);
        Assert.Contains("code_challenge_method=S256", q);
        Assert.Contains("token_access_type=offline", q);
        Assert.Contains("redirect_uri=http%3A%2F%2Flocalhost%3A52475%2F", q);
    }

    [Fact]
    public async Task RunAsync_StateMismatch_ThrowsCsrf()
    {
        var flow = new LoopbackOAuthFlow(
            new RecordingConsole(),
            listen: (authorizeUri, redirectUri, expectedState, ct) =>
                Task.FromResult(new OAuthCallback("code", "tampered-state", null)),
            exchange: (code, appKey, appSecret, redirectUri, verifier, ct) =>
                Task.FromResult(new DropboxCredential(appKey, appSecret, "r", null)));

        var ex = await Assert.ThrowsAnyAsync<Exception>(
            () => flow.RunAsync("k", null, 52475, CancellationToken.None));
        Assert.Contains("state", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunAsync_ErrorParam_Throws()
    {
        var flow = new LoopbackOAuthFlow(
            new RecordingConsole(),
            listen: (authorizeUri, redirectUri, expectedState, ct) =>
                Task.FromResult(new OAuthCallback(null, expectedState, "access_denied")),
            exchange: (code, appKey, appSecret, redirectUri, verifier, ct) =>
                Task.FromResult(new DropboxCredential(appKey, appSecret, "r", null)));

        var ex = await Assert.ThrowsAnyAsync<Exception>(
            () => flow.RunAsync("k", null, 52475, CancellationToken.None));
        Assert.Contains("access_denied", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WaitForOAuthRedirectAsync_CancelledToken_ThrowsPromptly()
    {
        // The real loopback listener must unblock when the OAuth flow is cancelled
        // (Ctrl+C). HttpListener.GetContextAsync() ignores the token, so the method
        // must Stop() the listener on cancellation. Reverting that wiring makes this
        // test hang past the 3s budget (a behavioral failure), proving the bug.
        var port = GetFreeTcpPort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();

        using var cts = new CancellationTokenSource();
        var waitTask = LoopbackOAuthFlow.WaitForOAuthRedirectAsync(listener, cts.Token);

        cts.CancelAfter(TimeSpan.FromMilliseconds(200));

        var winner = await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.True(ReferenceEquals(winner, waitTask),
            "Listener wait did not unblock within 3s after cancellation (it hung).");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitTask);
    }

    [Fact]
    public async Task RunAsync_CancelledToken_PropagatesCancellationThroughListenSeam()
    {
        // RunAsync must forward its token to the listen seam so a blocked listener
        // surfaces cancellation instead of hanging.
        var flow = new LoopbackOAuthFlow(
            new RecordingConsole(),
            listen: async (authorizeUri, redirectUri, expectedState, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return new OAuthCallback("code", expectedState, null);
            },
            exchange: (code, appKey, appSecret, redirectUri, verifier, ct) =>
                Task.FromResult(new DropboxCredential(appKey, appSecret, "r", null)));

        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(200));

        var runTask = flow.RunAsync("k", null, 52475, cts.Token);
        var winner = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.True(ReferenceEquals(winner, runTask),
            "RunAsync did not unblock within 3s after cancellation (it hung).");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);
    }

    [Fact]
    public async Task RunAsync_WhenPortCannotBeBound_ExplainsWhyAndSignsInWithAPastedCode()
    {
        string? exchangedCode = null;
        string? exchangedRedirect = "not-called";
        var console = new RecordingConsole(_ => "  pasted-code-123 \r\n");
        var flow = new LoopbackOAuthFlow(
            console,
            listen: PortCannotBeBound,
            exchange: (code, appKey, appSecret, redirectUri, verifier, ct) =>
            {
                exchangedCode = code;
                exchangedRedirect = redirectUri;
                return Task.FromResult(new DropboxCredential(appKey, appSecret, "refresh-xyz", "access-abc"));
            },
            openBrowser: _ => { });

        var cred = await flow.RunAsync("my-app-key", "my-secret", 52475, CancellationToken.None);

        Assert.Contains(BindExplanation, console.Lines);
        Assert.Single(console.Prompts);
        Assert.Equal("pasted-code-123", exchangedCode);
        Assert.Null(exchangedRedirect);
        Assert.Equal("refresh-xyz", cred.RefreshToken);
        Assert.Equal("access-abc", cred.AccessToken);
    }

    [Theory]
    [InlineData("abc-DEF_123")]
    [InlineData("abc-DEF\r\n_123")]
    [InlineData(" abc- DEF_1\t23 ")]
    public async Task RunPasteCodeAsync_CodeWrappedOrSpacedByTheTerminal_ExchangesItWithoutTheWhitespace(string pasted)
    {
        string? exchangedCode = null;
        var flow = new LoopbackOAuthFlow(
            new RecordingConsole(_ => pasted),
            listen: null,
            exchange: (code, appKey, appSecret, redirectUri, verifier, ct) =>
            {
                exchangedCode = code;
                return Task.FromResult(new DropboxCredential(appKey, appSecret, "r", "a"));
            },
            openBrowser: _ => { });

        await flow.RunPasteCodeAsync("k", null, CancellationToken.None);

        Assert.Equal("abc-DEF_123", exchangedCode);
    }

    [Fact]
    public async Task RunAsync_PasteFallback_OpensAnAuthorizeUriWithoutARedirectButWithPkceAndOfflineAccess()
    {
        var opened = new System.Collections.Generic.List<Uri>();
        string? exchangedVerifier = null;
        var flow = new LoopbackOAuthFlow(
            new RecordingConsole(_ => "code"),
            listen: PortCannotBeBound,
            exchange: (code, appKey, appSecret, redirectUri, verifier, ct) =>
            {
                exchangedVerifier = verifier;
                return Task.FromResult(new DropboxCredential(appKey, appSecret, "r", null));
            },
            openBrowser: opened.Add);

        await flow.RunAsync("the-key", null, 52475, CancellationToken.None);

        var uri = Assert.Single(opened).ToString();
        Assert.DoesNotContain("redirect_uri", uri);
        Assert.DoesNotContain("state=", uri);
        Assert.Contains("client_id=the-key", uri);
        Assert.Contains("response_type=code", uri);
        Assert.Contains("code_challenge_method=S256", uri);
        Assert.Contains("token_access_type=offline", uri);

        // The verifier sent with the code must be the one the challenge was made from.
        Assert.NotNull(exchangedVerifier);
        Assert.Contains($"code_challenge={LoopbackOAuthFlow.ComputeS256Challenge(exchangedVerifier!)}&", uri);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task RunAsync_WhenPortCannotBeBoundAndNoCodeIsEntered_FailsWithTheExplanation(string answer)
    {
        var flow = new LoopbackOAuthFlow(
            new RecordingConsole(_ => answer),
            listen: PortCannotBeBound,
            exchange: NeverExchange,
            openBrowser: _ => { });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => flow.RunAsync("k", null, 52475, CancellationToken.None));

        Assert.Contains(BindExplanation, ex.Message);
        Assert.Contains("No code was entered", ex.Message);
    }

    [Fact]
    public async Task RunAsync_WhenPortCannotBeBoundAndTheHostCannotPrompt_FailsWithTheExplanation()
    {
        var flow = new LoopbackOAuthFlow(
            new RecordingConsole(_ => throw new InvalidOperationException("PowerShell is in NonInteractive mode.")),
            listen: PortCannotBeBound,
            exchange: NeverExchange,
            openBrowser: _ => { });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => flow.RunAsync("k", null, 52475, CancellationToken.None));

        Assert.Contains(BindExplanation, ex.Message);
        Assert.Contains("NonInteractive", ex.Message);
    }

    [Fact]
    public async Task RunAsync_WhenPasteFallbackIsOff_FailsWithTheExplanationWithoutOpeningABrowserOrPrompting()
    {
        var opened = new System.Collections.Generic.List<Uri>();
        var console = new RecordingConsole(_ => "code");
        var flow = new LoopbackOAuthFlow(console, listen: PortCannotBeBound, exchange: NeverExchange, openBrowser: opened.Add)
        {
            PasteCodeFallback = false,
        };

        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => flow.RunAsync("k", null, 52475, CancellationToken.None));

        Assert.Contains(BindExplanation, ex.Message);
        Assert.Empty(opened);
        Assert.Empty(console.Prompts);
    }

    [Fact]
    public async Task RunPasteCodeAsync_SignsInWithoutEverListeningOnAPort()
    {
        string? exchangedRedirect = "not-called";
        var flow = new LoopbackOAuthFlow(
            new RecordingConsole(_ => "pasted"),
            listen: (authorizeUri, redirectUri, state, ct) =>
                throw new Xunit.Sdk.XunitException("The paste sign-in must not listen on a port."),
            exchange: (code, appKey, appSecret, redirectUri, verifier, ct) =>
            {
                exchangedRedirect = redirectUri;
                return Task.FromResult(new DropboxCredential(appKey, appSecret, "r", "a"));
            },
            openBrowser: _ => { });

        var cred = await flow.RunPasteCodeAsync("k", null, CancellationToken.None);

        Assert.Null(exchangedRedirect);
        Assert.Equal("r", cred.RefreshToken);
    }

    [Fact]
    public async Task RunAsync_RealListenerOnAPortInUse_NeverOpensTheRedirectSignInAndFallsBack()
    {
        // End to end through the real listener: the port is held by another socket,
        // so the flow must find that out before opening any browser tab, and the only
        // tab it opens is the paste sign-in (no redirect_uri).
        var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        try
        {
            var port = ((IPEndPoint)holder.LocalEndpoint).Port;
            var opened = new System.Collections.Generic.List<Uri>();
            var console = new RecordingConsole(_ => "pasted");
            var flow = new LoopbackOAuthFlow(
                console,
                listen: null,
                exchange: (code, appKey, appSecret, redirectUri, verifier, ct) =>
                    Task.FromResult(new DropboxCredential(appKey, appSecret, "r", "a")),
                openBrowser: opened.Add);

            // If the bind ever succeeded, the real listener would wait for a redirect
            // that never comes; the timeout turns that into a failure, not a hang.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await flow.RunAsync("k", null, port, timeout.Token);

            var uri = Assert.Single(opened).ToString();
            Assert.DoesNotContain("redirect_uri", uri);
            Assert.Contains(console.Lines, l => l.Contains("another program", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            holder.Stop();
        }
    }

    [Fact]
    public void BuildAuthorizeUri_WithoutRedirectOrState_LeavesBothOut()
    {
        var uri = LoopbackOAuthFlow.BuildAuthorizeUri("k", redirectUri: null, state: null, codeChallenge: "abc").ToString();

        Assert.DoesNotContain("redirect_uri", uri);
        Assert.DoesNotContain("state=", uri);
        Assert.Contains("code_challenge=abc", uri);
    }

    private static int GetFreeTcpPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try
        {
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally
        {
            probe.Stop();
        }
    }
}
