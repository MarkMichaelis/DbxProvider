using System;
using System.Collections.Generic;
using DbxProvider.Cmdlets;
using DbxProvider.Services;
using IntelliTect.Dropbox.Auth;
using Xunit;

namespace DbxProvider.UnitTests;

/// <summary>
/// Connect-Dropbox's choice between the browser-return sign-in and the
/// paste-the-code sign-in, and the key gate that stops the Esc-to-cancel
/// monitor from swallowing characters typed or pasted at the code prompt.
/// </summary>
public class ConnectDropboxPasteCodeTests
{
    private static Func<string, string?> Env(params (string Name, string Value)[] vars)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in vars) map[name] = value;
        return name => map.TryGetValue(name, out var v) ? v : null;
    }

    [Fact]
    public void ShouldUsePasteCode_LocalSessionWithoutTheSwitch_UsesTheBrowserReturn()
    {
        Assert.False(ConnectDropboxCommand.ShouldUsePasteCode(
            pasteCodeSwitch: false, redirectPortGiven: false, Env()));
    }

    [Fact]
    public void ShouldUsePasteCode_SwitchGiven_UsesPasteCode()
    {
        Assert.True(ConnectDropboxCommand.ShouldUsePasteCode(
            pasteCodeSwitch: true, redirectPortGiven: true, Env()));
    }

    [Theory]
    [InlineData("SSH_CONNECTION", "10.0.0.5 50122 10.0.0.9 22")]
    [InlineData("SSH_CLIENT", "10.0.0.5 50122 22")]
    public void ShouldUsePasteCode_SshSession_UsesPasteCode(string name, string value)
    {
        Assert.True(ConnectDropboxCommand.ShouldUsePasteCode(
            pasteCodeSwitch: false, redirectPortGiven: false, Env((name, value))));
    }

    [Fact]
    public void ShouldUsePasteCode_SshSessionWithAnExplicitRedirectPort_KeepsTheBrowserReturn()
    {
        // An explicit -RedirectPort over SSH signals an `ssh -L` port forward.
        Assert.False(ConnectDropboxCommand.ShouldUsePasteCode(
            pasteCodeSwitch: false, redirectPortGiven: true, Env(("SSH_CONNECTION", "a b c d"))));
    }

    [Fact]
    public void KeyGate_WhileAPromptIsOpen_TheMonitorReadsNoKeys()
    {
        var gate = new ConsoleKeyGate();
        var monitorRuns = 0;
        bool Monitor() { monitorRuns++; return false; }

        Assert.False(gate.TryWhileOpen(Monitor));
        Assert.Equal(1, monitorRuns);

        using (gate.Pause())
        {
            Assert.False(gate.TryWhileOpen(Monitor));
            Assert.Equal(1, monitorRuns);
        }

        gate.TryWhileOpen(Monitor);
        Assert.Equal(2, monitorRuns);
    }

    [Fact]
    public void KeyGate_PauseWaitsForAKeyReadAlreadyInFlight()
    {
        // The monitor thread is mid-read when the prompt opens. Pause must not
        // return (and the prompt must not start reading) until that read is done,
        // or the monitor could take the first characters typed at the prompt.
        var gate = new ConsoleKeyGate();
        using var readStarted = new System.Threading.ManualResetEventSlim();
        using var releaseRead = new System.Threading.ManualResetEventSlim();
        var readFinished = false;

        var monitor = System.Threading.Tasks.Task.Run(() => gate.TryWhileOpen(() =>
        {
            readStarted.Set();
            releaseRead.Wait(TimeSpan.FromSeconds(5));
            readFinished = true;
            return false;
        }));
        Assert.True(readStarted.Wait(TimeSpan.FromSeconds(5)), "Monitor read never started.");

        var pause = System.Threading.Tasks.Task.Run(() => gate.Pause());
        Assert.False(pause.Wait(TimeSpan.FromMilliseconds(200)), "Pause returned while a key read was in flight.");

        releaseRead.Set();
        Assert.True(pause.Wait(TimeSpan.FromSeconds(5)), "Pause never returned after the read finished.");
        Assert.True(readFinished);
        monitor.Wait(TimeSpan.FromSeconds(5));
        pause.Result.Dispose();
    }

    [Fact]
    public void KeyGate_ReturnsWhatTheMonitorReturnsWhenOpen()
    {
        Assert.True(new ConsoleKeyGate().TryWhileOpen(() => true));
    }

    [Fact]
    public void GatedConsole_Prompt_PausesTheMonitorForExactlyTheLengthOfThePrompt()
    {
        var gate = new ConsoleKeyGate();
        var monitorRanDuringPrompt = false;
        var inner = new ScriptedConsole(_ =>
        {
            gate.TryWhileOpen(() => { monitorRanDuringPrompt = true; return false; });
            return "typed";
        });
        var console = new GatedConsole(inner, gate);

        var answer = console.Prompt("Paste: ");

        Assert.Equal("typed", answer);
        Assert.False(monitorRanDuringPrompt);
        Assert.True(gate.TryWhileOpen(() => true));
    }

    [Fact]
    public void GatedConsole_PromptThatThrows_StillReopensTheGate()
    {
        var gate = new ConsoleKeyGate();
        var console = new GatedConsole(new ScriptedConsole(_ => throw new InvalidOperationException("no input")), gate);

        Assert.Throws<InvalidOperationException>(() => console.Prompt("Paste: "));

        Assert.True(gate.TryWhileOpen(() => true));
    }

    [Fact]
    public void GatedConsole_Info_PassesThrough()
    {
        var inner = new ScriptedConsole(_ => string.Empty);
        new GatedConsole(inner, new ConsoleKeyGate()).Info("hello");
        Assert.Equal(new[] { "hello" }, inner.Lines);
    }

    private sealed class ScriptedConsole : IConsole
    {
        private readonly Func<string, string> _answer;
        public ScriptedConsole(Func<string, string> answer) => _answer = answer;
        public List<string> Lines { get; } = new();
        public void Info(string message) => Lines.Add(message);
        public string Prompt(string message) => _answer(message);
    }
}
