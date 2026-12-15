using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using IntelliTect.Dropbox.Auth;
using Xunit;

namespace Dbx.Auth.UnitTests;

/// <summary>
/// Tests for explaining why the loopback sign-in listener could not bind its
/// port: Windows excluded port ranges, another program listening, another
/// sign-in already registered, or no evidence either way.
/// </summary>
public class LoopbackPortDiagnosticsTests
{
    private const int SharingViolation = 32;

    private static readonly IReadOnlyList<PortRange> NoRanges = Array.Empty<PortRange>();
    private static readonly ICollection<int> NoListeners = Array.Empty<int>();

    [Fact]
    public void ParseExcludedPortRanges_ReadsEveryRangeFromNetshOutput()
    {
        const string netsh = """

            Protocol tcp Port Exclusion Ranges

            Start Port    End Port
            ----------    --------
                  5357        5357
                 50000       50059     *
                 52345       52444
                 52445       52544

            * - Administered port exclusions.

            """;

        var ranges = LoopbackPortDiagnostics.ParseExcludedPortRanges(netsh);

        Assert.Equal(
            new[] { new PortRange(5357, 5357), new PortRange(50000, 50059), new PortRange(52345, 52444), new PortRange(52445, 52544) },
            ranges);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("The requested operation requires elevation.")]
    public void ParseExcludedPortRanges_NoRangeLines_ReturnsEmpty(string? netsh)
    {
        Assert.Empty(LoopbackPortDiagnostics.ParseExcludedPortRanges(netsh));
    }

    [Fact]
    public void Describe_PortInsideExcludedRange_SaysWindowsReservedIt()
    {
        var report = LoopbackPortDiagnostics.Describe(
            52475, SharingViolation, "The process cannot access the file because it is being used by another process.",
            new[] { new PortRange(5357, 5357), new PortRange(52345, 52944) }, NoListeners);

        Assert.Equal(PortBindFailureCause.ReservedByWindows, report.Cause);
        Assert.Contains("52475", report.Message);
        Assert.Contains("52345-52944", report.Message);
        Assert.Contains("reserved", report.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("another program", report.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Describe_PortWithAListener_SaysAnotherProgramIsUsingIt()
    {
        var report = LoopbackPortDiagnostics.Describe(
            52475, SharingViolation, "in use", NoRanges, new[] { 445, 52475 });

        Assert.Equal(PortBindFailureCause.InUseByAnotherProgram, report.Cause);
        Assert.Contains("another program", report.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Get-NetTCPConnection -LocalPort 52475", report.Message);
        Assert.DoesNotContain("reserved", report.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Describe_AlreadyRegisteredError_SaysAnotherSignInIsWaiting()
    {
        var report = LoopbackPortDiagnostics.Describe(
            52475, LoopbackPortDiagnostics.ErrorAlreadyExists,
            "Failed to listen on prefix 'http://localhost:52475/' because it conflicts with an existing registration on the machine.",
            NoRanges, new[] { 52475 });

        Assert.Equal(PortBindFailureCause.AlreadyRegistered, report.Cause);
        Assert.Contains("already waiting", report.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("http://localhost:52475/", report.Message);
    }

    [Fact]
    public void Describe_NoEvidence_NamesBothLikelyCausesAndTheUnderlyingError()
    {
        var report = LoopbackPortDiagnostics.Describe(
            52475, SharingViolation, "Some underlying text.", NoRanges, NoListeners);

        Assert.Equal(PortBindFailureCause.Unknown, report.Cause);
        Assert.Contains("Some underlying text.", report.Message);
        Assert.Contains("another program", report.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("reserved", report.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("netsh interface ipv4 show excludedportrange protocol=tcp", report.Message);
    }

    [Fact]
    public void Describe_SuggestsTheFirstCandidatePortThatIsNeitherReservedNorInUse()
    {
        var report = LoopbackPortDiagnostics.Describe(
            52475, SharingViolation, "x",
            new[] { new PortRange(52345, 52944), new PortRange(8765, 8770) }, new[] { 8771 });

        Assert.Equal(8772, report.SuggestedPort);
        Assert.Contains("http://localhost:8772/", report.Message);
        Assert.Contains("-RedirectPort 8772", report.Message);
    }

    [Fact]
    public void Describe_NeverSuggestsThePortThatJustFailed()
    {
        var report = LoopbackPortDiagnostics.Describe(8765, SharingViolation, "x", NoRanges, NoListeners);

        Assert.NotNull(report.SuggestedPort);
        Assert.NotEqual(8765, report.SuggestedPort);
    }

    [Fact]
    public void Describe_EveryCandidateUnavailable_SuggestsNoPort()
    {
        var report = LoopbackPortDiagnostics.Describe(
            52475, SharingViolation, "x", new[] { new PortRange(1, 65535) }, NoListeners);

        Assert.Null(report.SuggestedPort);
        Assert.DoesNotContain("-RedirectPort", report.Message);
    }

    [Fact]
    public void StartLoopbackListener_PortHeldByAnotherSocket_ReportsItAsInUse()
    {
        // A real socket holds the port, so the real listener start must fail and
        // explain it -- not surface the raw "being used by another process" text.
        var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        try
        {
            var port = ((IPEndPoint)holder.LocalEndpoint).Port;

            var ex = Assert.Throws<LoopbackBindException>(
                () => LoopbackOAuthFlow.StartLoopbackListener($"http://localhost:{port}/").Close());

            Assert.Equal(port, ex.Port);
            Assert.Equal(PortBindFailureCause.InUseByAnotherProgram, ex.Report.Cause);
            Assert.Contains(port.ToString(System.Globalization.CultureInfo.InvariantCulture), ex.Message);
        }
        finally
        {
            holder.Stop();
        }
    }
}
