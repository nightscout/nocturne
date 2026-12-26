using Nocturne.API.Services.Platform;
using Nocturne.API.Services.Platform.Releases;

namespace Nocturne.API.Services.Telemetry;

/// <summary>
/// Where usage reports go, or null for a server that sends none.
/// </summary>
/// <remarks>
/// The address is a constant and no setting reads or empties it: the switch on the platform admin page
/// is the only control. A server sends only as a release build in the Production environment with demo
/// mode off, so development, tests and CI stacks, whose builds carry no release version, send nothing.
/// A test registers a receiver of its own.
/// </remarks>
public sealed record UsageReportReceiver(Uri? Address)
{
    internal static readonly Uri Project = new("https://reports.nocturne.run/v1/reports");

    public static UsageReportReceiver For(
        IHostEnvironment environment, RunningRelease running, IDemoModeService demoMode) =>
        new(environment.IsProduction() && running.IsRelease && !demoMode.IsEnabled ? Project : null);
}
