using Nocturne.Core.Contracts.Repositories;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Rebuilds a tenant's pump suspensions (<see cref="PumpSuspensionRefoldJob"/>) from the first
/// <see cref="OverlappingPumpSuspension"/>, stored before the folds kept late data from overlapping a
/// suspension, on.
/// </summary>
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
