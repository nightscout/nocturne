using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Stores, for each tenant, the hash of the legacy id of each treatment row written before the hash was kept
/// (<see cref="IWireHashBackfill"/>). Until a row has one, a pull finds it by the hash only near its own time. The blocks
/// of erased treatments get theirs too.
/// </summary>
[WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Writes legacy_id_hash and split_carbs_hash alone, which are derived from the legacy id and never sent.")]
internal sealed class WireHashBackfillJob(ILogger<WireHashBackfillJob> logger, int stepsPerRun = WireHashBackfillJob.StepsPerRun)
    : StandingBackfillJob<TableWalkStep>(stepsPerRun)
{
    internal const string JobName = IWireHashBackfill.JobName;

    internal const int StepsPerRun = 20;

    public override string Name => JobName;

    protected override Task<TableWalkStep> StepAsync(JobRun run, TableWalkPosition position, CancellationToken ct) =>
        run.Services.GetRequiredService<IWireHashBackfill>().RunAsync(position, ct);

    protected override void Report(JobRun run, IReadOnlyList<TableWalkStep> steps) =>
        logger.LogInformation(
            "Stored {Hashed} hashes of treatment ids for tenant {TenantId}", steps.Sum(s => s.Changed), run.RequiredTenant.TenantId);
}
