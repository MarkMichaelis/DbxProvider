using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace IntelliTect.Dropbox.Auth;

/// <summary>Why the loopback sign-in listener could not bind its port.</summary>
internal enum PortBindFailureCause
{
    /// <summary>No evidence either way; the message names both likely causes.</summary>
    Unknown,

    /// <summary>The port lies inside a Windows excluded port range.</summary>
    ReservedByWindows,

    /// <summary>Another program is listening on the port.</summary>
    InUseByAnotherProgram,

    /// <summary>Another listener (often a waiting sign-in) registered the same address.</summary>
    AlreadyRegistered,
}

/// <summary>An inclusive range of TCP ports.</summary>
internal readonly record struct PortRange(int Start, int End)
{
    /// <summary>Whether <paramref name="port"/> lies inside the range.</summary>
    public bool Contains(int port) => port >= Start && port <= End;
}

/// <summary>The explanation of a failed bind, and a port that is free now, if any.</summary>
internal sealed record BindFailureReport(PortBindFailureCause Cause, string Message, int? SuggestedPort);

/// <summary>
/// The loopback listener could not bind its port. <see cref="Exception.Message"/>
/// is the plain explanation from <see cref="Report"/>.
/// </summary>
internal sealed class LoopbackBindException : InvalidOperationException
{
    public LoopbackBindException(int port, BindFailureReport report, Exception? innerException)
        : base(report.Message, innerException)
    {
        Port = port;
        Report = report;
    }

    /// <summary>The port that could not be bound.</summary>
    public int Port { get; }

    /// <summary>Why, in plain words.</summary>
    public BindFailureReport Report { get; }
}

/// <summary>
/// Works out why a loopback port could not be bound, from evidence rather than
/// guesswork: Windows' excluded port ranges and the active TCP listeners.
/// </summary>
internal static class LoopbackPortDiagnostics
{
    /// <summary>Win32 ERROR_ALREADY_EXISTS: another listener registered the same URL.</summary>
    internal const int ErrorAlreadyExists = 183;

    /// <summary>
    /// Ports offered as a replacement redirect port, in order. They sit below
    /// Windows' default dynamic range (49152-65535), where Hyper-V, WSL and
    /// Docker usually reserve their blocks.
    /// </summary>
    internal static readonly IReadOnlyList<int> CandidatePorts =
        Enumerable.Range(8765, 10).ToArray();

    // A netsh data line: "  52345       52944" with an optional trailing "*"
    // (administered exclusion). Header and footer lines are localized text and
    // never match, so parsing does not depend on the Windows display language.
    private static readonly Regex RangeLine =
        new(@"^\s*(\d{1,5})\s+(\d{1,5})\s*\*?\s*$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Reads the port ranges from the output of
    /// <c>netsh interface ipv4|ipv6 show excludedportrange protocol=tcp</c>.
    /// </summary>
    internal static IReadOnlyList<PortRange> ParseExcludedPortRanges(string? netshOutput)
    {
        var ranges = new List<PortRange>();
        if (string.IsNullOrEmpty(netshOutput)) return ranges;

        foreach (var rawLine in netshOutput!.Split('\n'))
        {
            var match = RangeLine.Match(rawLine.TrimEnd('\r'));
            if (match.Success
                && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var start)
                && int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var end)
                && start <= end && end <= 65535)
            {
                ranges.Add(new PortRange(start, end));
            }
        }

        return ranges;
    }

    /// <summary>
    /// Windows' excluded TCP port ranges for IPv4 and IPv6. Empty when they
    /// cannot be read (not Windows, netsh missing or slow).
    /// </summary>
    internal static IReadOnlyList<PortRange> ReadExcludedPortRanges()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return Array.Empty<PortRange>();

        var ranges = new List<PortRange>();
        foreach (var family in new[] { "ipv4", "ipv6" })
        {
            ranges.AddRange(ParseExcludedPortRanges(
                RunNetsh($"interface {family} show excludedportrange protocol=tcp")));
        }
        return ranges;
    }

    /// <summary>The ports that some program is listening on now. Empty when unreadable.</summary>
    internal static ICollection<int> ReadListeningPorts()
    {
        try
        {
            return new HashSet<int>(
                IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(e => e.Port));
        }
        catch (Exception ex) when (ex is NetworkInformationException || ex is PlatformNotSupportedException)
        {
            return new HashSet<int>();
        }
    }

    /// <summary>
    /// Explains in plain words why <paramref name="port"/> could not be bound,
    /// claiming a cause only when the evidence shows it, and suggests a
    /// replacement port that is neither reserved nor in use now.
    /// </summary>
    internal static BindFailureReport Describe(
        int port, int nativeErrorCode, string underlyingMessage,
        IReadOnlyList<PortRange> excludedRanges, ICollection<int> listeningPorts)
    {
        var portText = port.ToString(CultureInfo.InvariantCulture);
        PortRange? reservedBy = excludedRanges.Where(r => r.Contains(port)).Select(r => (PortRange?)r).FirstOrDefault();

        PortBindFailureCause cause;
        string why;
        if (nativeErrorCode == ErrorAlreadyExists)
        {
            cause = PortBindFailureCause.AlreadyRegistered;
            why = $"another sign-in on this computer (perhaps Connect-Dropbox in another window) is already waiting on " +
                  $"http://localhost:{portText}/. Finish or cancel it to free the port.";
        }
        else if (reservedBy is { } range)
        {
            cause = PortBindFailureCause.ReservedByWindows;
            why = $"Windows has reserved {FormatRange(range)} on this computer. Hyper-V, WSL and Docker reserve " +
                  "blocks like this, and the blocks can change when Windows restarts.";
        }
        else if (listeningPorts.Contains(port))
        {
            cause = PortBindFailureCause.InUseByAnotherProgram;
            why = "another program on this computer is already listening on it. To see which: " +
                  $"Get-Process -Id (Get-NetTCPConnection -LocalPort {portText} -State Listen).OwningProcess";
        }
        else
        {
            cause = PortBindFailureCause.Unknown;
            why = $"{underlyingMessage.Trim()} Either another program is using the port or Windows has reserved it. " +
                  "To check for a reservation: netsh interface ipv4 show excludedportrange protocol=tcp";
        }

        var message = $"Can't listen for Dropbox's sign-in reply on port {portText}: {why}";

        int? suggested = CandidatePorts
            .Where(c => c != port && !listeningPorts.Contains(c) && !excludedRanges.Any(r => r.Contains(c)))
            .Select(c => (int?)c)
            .FirstOrDefault();
        if (suggested is int free)
        {
            var freeText = free.ToString(CultureInfo.InvariantCulture);
            message += Environment.NewLine +
                $"To keep using the browser sign-in, add http://localhost:{freeText}/ to your Dropbox app's " +
                $"redirect URIs (App Console > Settings > OAuth 2), then run: Connect-Dropbox -RedirectPort {freeText}";
        }

        return new BindFailureReport(cause, message, suggested);
    }

    private static string FormatRange(PortRange range) => range.Start == range.End
        ? "port " + range.Start.ToString(CultureInfo.InvariantCulture)
        : "ports " + range.Start.ToString(CultureInfo.InvariantCulture) + "-" + range.End.ToString(CultureInfo.InvariantCulture);

    private static string? RunNetsh(string arguments)
    {
        try
        {
            var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), arguments)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var process = Process.Start(startInfo);
            if (process is null) return null;

            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(5000))
            {
                try { process.Kill(); } catch (InvalidOperationException) { /* already exited */ }
                return null;
            }
            return output.Wait(1000) ? output.Result : null;
        }
        // AggregateException: a faulted stream read surfaces through Wait/Result.
        // Reading the ranges is best-effort; it must never replace the bind error.
        catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException
                                   || ex is IOException || ex is AggregateException)
        {
            return null;
        }
    }
}
