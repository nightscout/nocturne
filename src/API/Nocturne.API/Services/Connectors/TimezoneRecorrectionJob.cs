using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// Runs a tenant's live re-import (<see cref="ITimezoneRecorrectionService.RunAsync"/>), as
/// <see cref="ConnectorCursorResetJob"/> runs a reset. It is a job of its own so that an older version, which knows
/// only the resets, never claims its row and finishes it unrun.
/// </summary>
internal sealed class TimezoneRecorrectionJob : IScheduledJob
{
    public string Name => TimezoneRecorrectionService.RunJobName;

    public JobEnrolment Enrolment => JobEnrolment.OnRequest;

    public int MaxConcurrency => 2;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct) =>
        await run.Services.GetRequiredService<ITimezoneRecorrectionService>().RunAsync(ct) is { } due
            ? JobOutcome.Resume(cursor: null, due)
            : JobOutcome.Done;
}
