using System;
using IntelliTect.Dropbox.Auth;

namespace DbxProvider.Services;

/// <summary>
/// Lets a background key monitor (Esc to cancel) and a console prompt share the
/// keyboard. While a prompt is open the monitor reads no keys, so it can't
/// swallow characters the user types or pastes into the prompt.
/// </summary>
/// <remarks>
/// The monitor reads keys while holding the gate's lock, and <see cref="Pause"/>
/// takes the same lock. So once <see cref="Pause"/> returns, no monitor read is
/// in flight and none starts until the handle is disposed.
/// </remarks>
internal sealed class ConsoleKeyGate
{
    private readonly object _sync = new();
    private bool _paused;

    /// <summary>Runs <paramref name="readKeys"/> unless a prompt is open; false when skipped.</summary>
    public bool TryWhileOpen(Func<bool> readKeys)
    {
        if (readKeys is null) throw new ArgumentNullException(nameof(readKeys));
        lock (_sync)
        {
            return !_paused && readKeys();
        }
    }

    /// <summary>Closes the gate until the returned handle is disposed.</summary>
    public IDisposable Pause()
    {
        lock (_sync)
        {
            _paused = true;
        }
        return new Reopen(this);
    }

    private sealed class Reopen : IDisposable
    {
        private ConsoleKeyGate? _gate;

        public Reopen(ConsoleKeyGate gate) => _gate = gate;

        public void Dispose()
        {
            var gate = _gate;
            if (gate is null) return;
            _gate = null;
            lock (gate._sync)
            {
                gate._paused = false;
            }
        }
    }
}

/// <summary>An <see cref="IConsole"/> whose prompts close a <see cref="ConsoleKeyGate"/> while open.</summary>
internal sealed class GatedConsole : IConsole
{
    private readonly IConsole _inner;
    private readonly ConsoleKeyGate _gate;

    public GatedConsole(IConsole inner, ConsoleKeyGate gate)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
    }

    /// <inheritdoc />
    public void Info(string message) => _inner.Info(message);

    /// <inheritdoc />
    public string Prompt(string message)
    {
        using (_gate.Pause())
        {
            return _inner.Prompt(message);
        }
    }
}
