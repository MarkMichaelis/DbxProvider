using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Dropbox.Api;
using IntelliTect.Dropbox;
using Xunit;

namespace Dbx.Core.UnitTests;

/// <summary>Which errors are retried, how long each wait is, and when retrying stops.</summary>
[Collection("RateLimitSimulator")]
public sealed class RetryRulesTests : IDisposable
{
    private static readonly string[] Variables =
    {
        EnvironmentRateLimitSimulator.EnvVarName,
        EnvironmentSoftRateLimitSimulator.EnvVarName,
        EnvironmentServerErrorSimulator.EnvVarName,
    };

    private readonly string?[] _original = Variables.Select(Environment.GetEnvironmentVariable).ToArray();

    public void Dispose()
    {
        for (int i = 0; i < Variables.Length; i++) Environment.SetEnvironmentVariable(Variables[i], _original[i]);
        EnvironmentRateLimitSimulator.ResetForTests(0, 2);
        EnvironmentSoftRateLimitSimulator.ResetForTests(0, "too_many_write_operations");
        EnvironmentServerErrorSimulator.ResetForTests(0, 503);
    }

    private sealed class RecordedWaits : IDelay, IRateLimitNotifier
    {
        public List<double> Seconds { get; } = new();
        public List<(int Attempt, double Total)> Notices { get; } = new();

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            Seconds.Add(delay.TotalSeconds);
            return Task.CompletedTask;
        }

        public void OnRateLimited(int attempt, TimeSpan retryAfter, TimeSpan totalWaited, string reason) =>
            Notices.Add((attempt, totalWaited.TotalSeconds));
    }

    /// <summary>Calls the simulator until it stops throwing, and returns what it threw.</summary>
    private static List<Exception> Simulate(IRateLimitSimulator simulator, string variable, string value)
    {
        Environment.SetEnvironmentVariable(variable, null);
        simulator.ThrowIfShouldSimulate(); // forgets an earlier value
        Environment.SetEnvironmentVariable(variable, value);
        var thrown = new List<Exception>();
        while (Record.Exception(simulator.ThrowIfShouldSimulate) is { } error && thrown.Count < 10) thrown.Add(error);
        return thrown;
    }

    [Theory]
    [InlineData("1", 1, 2)]
    [InlineData("3:7", 3, 7)]
    [InlineData("2:0", 2, 2)]
    [InlineData("2:x", 2, 2)]
    [InlineData("2:4#again", 2, 4)]
    [InlineData("0:4", 0, 0)]
    [InlineData("-1", 0, 0)]
    [InlineData("x", 0, 0)]
    [InlineData(" ", 0, 0)]
    public void TheRateLimitSimulator_ThrowsAsOftenAsAsked(string value, int count, int seconds)
    {
        var thrown = Simulate(new EnvironmentRateLimitSimulator(), Variables[0], value);

        Assert.Equal(Enumerable.Repeat(TimeSpan.FromSeconds(seconds), count),
            thrown.Cast<SimulatedRateLimitException>().Select(e => e.RetryAfter));
    }

    [Theory]
    [InlineData("1", 1, "too_many_write_operations")]
    [InlineData("2:too_many_files", 2, "too_many_files")]
    [InlineData("2: ", 2, "too_many_write_operations")]
    [InlineData("1:a#b", 1, "a")]
    [InlineData("0:a", 0, "")]
    [InlineData("", 0, "")]
    public void TheThrottleSimulator_ThrowsAsOftenAsAsked(string value, int count, string tag)
    {
        var thrown = Simulate(new EnvironmentSoftRateLimitSimulator(), Variables[1], value);

        Assert.Equal(Enumerable.Repeat(tag, count),
            thrown.Cast<SimulatedSoftRateLimitException>().Select(e => e.Tag));
    }

    [Theory]
    [InlineData("1", 1, 503)]
    [InlineData("2:500", 2, 500)]
    [InlineData("1:400", 1, 400)]
    [InlineData("1:399", 1, 503)]
    [InlineData("1:502#b", 1, 502)]
    [InlineData("0:500", 0, 0)]
    [InlineData("", 0, 0)]
    public void TheServerErrorSimulator_ThrowsAsOftenAsAsked(string value, int count, int status)
    {
        var thrown = Simulate(new EnvironmentServerErrorSimulator(), Variables[2], value);

        Assert.Equal(Enumerable.Repeat(status, count),
            thrown.Cast<SimulatedServerErrorException>().Select(e => e.StatusCode));
    }

    [Fact]
    public void TheSameSimulatorValue_WithANewSuffix_StartsAgain()
    {
        var simulator = new EnvironmentRateLimitSimulator();
        Assert.Single(Simulate(simulator, Variables[0], "1#first"));

        Environment.SetEnvironmentVariable(Variables[0], "1#second");

        Assert.Throws<SimulatedRateLimitException>(simulator.ThrowIfShouldSimulate);
        simulator.ThrowIfShouldSimulate();
    }

    [Fact]
    public void TheDefaultSimulator_CoversAllThreeKinds()
    {
        Assert.IsType<SimulatedRateLimitException>(
            Assert.Single(Simulate(CompositeRateLimitSimulator.Default, Variables[0], "1")));
        Assert.IsType<SimulatedSoftRateLimitException>(
            Assert.Single(Simulate(CompositeRateLimitSimulator.Default, Variables[1], "1")));
        Assert.IsType<SimulatedServerErrorException>(
            Assert.Single(Simulate(CompositeRateLimitSimulator.Default, Variables[2], "1")));
    }

    /// <summary>The library's own error; its constructor is not public.</summary>
    private static HttpException HttpError(int status) =>
        (HttpException)Activator.CreateInstance(typeof(HttpException), BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null, new object?[] { "request-id", status, "body", null, null }, culture: null)!;

    [Theory]
    [InlineData(408, true)]
    [InlineData(500, true)]
    [InlineData(502, true)]
    [InlineData(503, true)]
    [InlineData(504, true)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(404, false)]
    [InlineData(409, false)]
    [InlineData(501, false)]
    [InlineData(505, false)]
    public void OnlyPassingServerErrors_AreRetried(int status, bool retried)
    {
        var (kind, reason) = RetryClassifier.Classify(HttpError(status));

        Assert.Equal(retried ? RetryClassification.TransientServer : RetryClassification.None, kind);
        Assert.Equal(retried ? $"HTTP {status} (transient server error)" : "", reason);
    }

    [Fact]
    public void SimulatedErrors_SayThatTheyAreSimulated()
    {
        Assert.Equal((RetryClassification.HardRateLimit, "HTTP 429 (gateway rate limit, simulated)"),
            RetryClassifier.Classify(new SimulatedRateLimitException(1)));
        Assert.Equal((RetryClassification.SoftThrottle, "too_many_files (simulated)"),
            RetryClassifier.Classify(new SimulatedSoftRateLimitException("too_many_files")));
        Assert.Equal((RetryClassification.TransientServer, "HTTP 502 (transient server error, simulated)"),
            RetryClassifier.Classify(new SimulatedServerErrorException(502)));
        Assert.Equal((RetryClassification.None, ""), RetryClassifier.Classify(new InvalidOperationException()));
    }

    [Fact]
    public void TheTimeLimit_AllowsAWaitThatEndsAtTheLimit_ButNotALongerOne()
    {
        var budget = RetryBudget.ForTesting(TimeSpan.FromSeconds(10));

        Assert.True(budget.TryConsumeWait(TimeSpan.FromSeconds(10), out var reason));
        Assert.Null(reason);
        Assert.False(budget.TryConsumeWait(TimeSpan.FromSeconds(10.1), out reason));
        Assert.StartsWith("retry budget exhausted (cap 10s, elapsed 0", reason);
        Assert.Contains("next wait 10", reason);
    }

    [Fact]
    public void ALimitOfZero_AllowsNoWait_AlsoNotAnEmptyOne()
    {
        Assert.False(RetryBudget.ForTesting(TimeSpan.Zero).TryConsumeWait(TimeSpan.Zero, out _));
    }

    [Fact]
    public void WithoutATimeLimit_EachKindOfErrorHasItsOwnCount()
    {
        var budget = RetryBudget.ForTesting(null);
        Assert.Equal(0, budget.AttemptCount(RetryClassification.SoftThrottle));
        for (int i = 0; i < RetryBudget.PerClassAttemptCap; i++)
        {
            budget.RecordAttempt(RetryClassification.SoftThrottle);
            budget.RecordAttempt(RetryClassification.HardRateLimit);
        }

        Assert.True(budget.TryConsumeWait(TimeSpan.FromHours(1), out _));

        budget.RecordAttempt(RetryClassification.SoftThrottle);
        Assert.Equal(RetryBudget.PerClassAttemptCap + 1, budget.AttemptCount(RetryClassification.SoftThrottle));
        Assert.False(budget.TryConsumeWait(TimeSpan.Zero, out var reason));
        Assert.Contains("SoftThrottle = 1001 attempts", reason);
    }

    [Fact]
    public async Task ARateLimitWithoutATime_WaitsTheDefault_AndTheNoticeAddsUpTheWaits()
    {
        var waits = new RecordedWaits();
        int calls = 0;

        await RateLimitRetry.ExecuteAsync(_ => ++calls switch
        {
            1 => throw new SimulatedRateLimitException(0),
            2 => throw new SimulatedRateLimitException(TimeSpan.FromSeconds(1.2)),
            _ => Task.FromResult(true),
        }, waits, waits, null, CancellationToken.None, RetryBudget.ForTesting(null));

        Assert.Equal(new[] { 5.0, 2.0 }, waits.Seconds);
        Assert.Equal(new[] { (1, 5.0), (2, 7.0) }, waits.Notices);
    }

    [Fact]
    public async Task EachKindOfError_GrowsItsOwnWait()
    {
        var waits = new RecordedWaits();
        int calls = 0;

        await RateLimitRetry.ExecuteAsync(_ => ++calls switch
        {
            1 or 2 => throw new SimulatedServerErrorException(),
            3 => throw new SimulatedSoftRateLimitException(),
            4 => throw new SimulatedServerErrorException(),
            _ => Task.FromResult(true),
        }, null, waits, null, CancellationToken.None, RetryBudget.ForTesting(null));

        Assert.Equal(new[] { 1.0, 2.0, 1.0, 4.0 }, waits.Seconds);
    }

    [Fact]
    public async Task WhenTheLimitIsReached_TheLastErrorIsKept()
    {
        var last = new SimulatedServerErrorException(502);

        var error = await Assert.ThrowsAsync<RetryBudgetExhaustedException>(() => RateLimitRetry.ExecuteAsync<bool>(
            _ => throw last, null, new RecordedWaits(), null, CancellationToken.None,
            RetryBudget.ForTesting(TimeSpan.Zero)));

        Assert.Same(last, error.InnerException);
        Assert.StartsWith("Dropbox retry budget exhausted: retry budget exhausted (cap 0s", error.Message);
        Assert.EndsWith("Last error: SimulatedServerErrorException: Simulated Dropbox HTTP 502 response.", error.Message);
    }

    [Fact]
    public async Task ACallThatIgnoresTheCancellation_IsNotWaitedFor()
    {
        using var cancel = new CancellationTokenSource();
        var never = new TaskCompletionSource<bool>();

        var call = RateLimitRetry.ExecuteAsync(_ => never.Task, null, new RecordedWaits(), null, cancel.Token,
            RetryBudget.ForTesting(null));
        Assert.False(call.IsCompleted);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(30)));
    }
}
