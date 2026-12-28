using Nocturne.Core.Contracts.Repositories;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Rebuilds a tenant's pump suspensions (<see cref="PumpSuspensionRefoldJob"/>) from the first
/// <see cref="OverlappingPumpSuspension"/>, stored before the folds kept late data from overlapping a
/// suspension, on.
/// </summary>
[WriteBackEffect(WriteBackEffect.TouchesNoSentRow, "Rebuilds the pump suspensions from the first one that overlaps another, as new rows with new ids (PumpModeSpanRefold): only PumpMode spans, a category neither a treatment nor an activity is stored as (StateSpanCategories.TreatmentSpans, ActivityStateSpanMapper.ActivityCategories), so write-back sends none of them.")]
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
