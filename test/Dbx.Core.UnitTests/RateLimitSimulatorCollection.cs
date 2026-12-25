using Xunit;

namespace Dbx.Core.UnitTests;

/// <summary>
/// Groups tests that arm the process-wide simulators of rate limits and server
/// errors. Every <see cref="IntelliTect.Dropbox.DropboxServiceClient"/> uses the
/// same simulators by default, so a test class that runs at the same time could
/// take the simulated error first. Parallelization is disabled to prevent that.
/// </summary>
[CollectionDefinition("RateLimitSimulator", DisableParallelization = true)]
public sealed class RateLimitSimulatorCollection
{
}
