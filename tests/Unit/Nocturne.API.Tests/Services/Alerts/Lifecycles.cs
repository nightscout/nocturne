using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Tests.Services.BackgroundServices;
using Nocturne.Core.Alerts.Native;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>The engine's excursion lifecycle as the services under test hold it.</summary>
internal static class Lifecycles
{
    public static ExcursionLifecycle Engine(TimeProvider? time = null) =>
        new(new AlertEngineErrors(new TestMeterFactory(), time ?? TimeProvider.System));

    /// <summary>The snooze policy of a rule that configures none.</summary>
    public static RustSnoozePolicy DefaultPolicy => RustAlertEngine.SnoozePolicy(null);
}
