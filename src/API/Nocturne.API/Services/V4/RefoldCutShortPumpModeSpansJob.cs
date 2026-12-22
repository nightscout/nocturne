using Nocturne.API.Services.Alerts;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Rebuilds a tenant's pump suspensions (<see cref="PumpSuspensionRefoldJob"/>) from the first
/// <see cref="CutShortPumpModeSpan"/>, stored before the store let a span ending at its own start end
/// nothing, on.
/// </summary>
[WriteBackEffect(WriteBackEffect.LosesSentIdentity, "Rebuilds the pump suspensions from the first one stored cut short, as new rows with new ids under WriteOrigin.Backfill, so written_live is not carried and a span a person edited and write-back sent loses its upstream copy (PumpModeSpanRefold). The guard does not see this write. Tracked in #6165.")]
internal sealed class RefoldCutShortPumpModeSpansJob(
    ILogger<RefoldCutShortPumpModeSpansJob> logger, int inputsPerRun = PumpModeSpanRefold.InputsPerRun)
    : PumpSuspensionRefoldJob(logger, inputsPerRun)
{
    internal const string JobName = "refold-cut-short-pump-mode-spans";

    /// <inheritdoc cref="PumpModeSpanRefold.ResetDone"/>
    internal static readonly DateTimeOffset ResetDone = PumpModeSpanRefold.ResetDone;

    /// <summary>
    /// How far past its arrival a span starts to be dated ahead, as <see cref="AlertReadings.AheadOfArrival"/>
    /// judges it; the store's query states that rule in SQL.
    /// </summary>
    private static TimeSpan AheadBy => RustAlertEngine.ClockTolerance();

    public override string Name => JobName;

    protected override async Task<(Guid Id, DateTime Start)?> FirstAsync(IStateSpanRepository store, CancellationToken ct) =>
        await store.GetFirstCutShortPumpSuspensionAsync(AheadBy, ct) is { } span ? (span.Id, span.Start) : null;
}
