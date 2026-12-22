using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// Runs a tenant's live connector cursor resets, one at a time and oldest first
/// (<see cref="IConnectorCursorResetJobService.RunAsync"/>).
/// </summary>
/// <remarks>
/// A reset stores its own status and position, failure included, so the ledger row carries no cursor
/// and a failed reset ends rather than being retried. A run the host stops throws, which leaves the row
/// due for whichever process claims it next. A reset that waits for a busy connector ends its run and
/// comes due again, so it holds none of the <see cref="MaxConcurrency"/> slots while it waits.
/// </remarks>
internal sealed class ConnectorCursorResetJob(IConnectorCursorResetJobService resets) : IScheduledJob
{
    public string Name => ConnectorCursorResetJobService.RunJobName;

    public JobEnrolment Enrolment => JobEnrolment.OnRequest;

    public int MaxConcurrency => 2;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct) =>
        await resets.RunAsync(run.Services, run.RequiredTenant, ct) is { } due
            ? JobOutcome.Resume(cursor: null, due)
            : JobOutcome.Done;
}
