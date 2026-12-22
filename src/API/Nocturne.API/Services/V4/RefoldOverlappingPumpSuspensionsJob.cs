using Nocturne.Core.Contracts.Repositories;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Rebuilds a tenant's pump suspensions (<see cref="PumpSuspensionRefoldJob"/>) from the first
/// <see cref="OverlappingPumpSuspension"/>, stored before the folds kept late data from overlapping a
/// suspension, on.
/// </summary>
[WriteBackEffect(WriteBackEffect.LosesSentIdentity, "Rebuilds the pump suspensions from the first one that overlaps another, as new rows with new ids under WriteOrigin.Backfill, so written_live is not carried and a span a person edited and write-back sent loses its upstream copy (PumpModeSpanRefold). The guard does not see this write. Tracked in #6165.")]
internal sealed class RefoldOverlappingPumpSuspensionsJob(
    ILogger<RefoldOverlappingPumpSuspensionsJob> logger, int inputsPerRun = PumpModeSpanRefold.InputsPerRun)
    : PumpSuspensionRefoldJob(logger, inputsPerRun)
{
    internal const string JobName = "refold-overlapping-pump-suspensions";

    public override string Name => JobName;

    protected override IReadOnlyList<string> WaitsFor { get; } =
        [RefoldCutShortPumpModeSpansJob.JobName, RefoldCareLinkPumpClockSpansJob.JobName];

    protected override async Task<(Guid Id, DateTime Start)?> FirstAsync(IStateSpanRepository store, CancellationToken ct) =>
        await store.GetFirstOverlappingPumpSuspensionAsync(ct) is { } span ? (span.Id, span.Start) : null;
}
