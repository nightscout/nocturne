using Nocturne.API.Services.Caching;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Goals;

namespace Nocturne.API.Reports.Goals;

/// <summary>
/// Judges every active goal of a tenant once a day, in the run's scope (the tenant's, reading as no one,
/// system-attributed), and records a goal's reached event the first time its judgement is met. Too little data is not
/// met. A reached goal stays active; only a next step moves it on.
/// </summary>
/// <remarks>
/// A goal already reached is not read again. An inactive tenant's row is not claimed (<see cref="SkipsInactiveTenants"/>),
/// so its goals are judged on the first run after it is active again.
/// </remarks>
internal sealed class GoalJudgingJob(GoalJudge judge) : IScheduledJob
{
    internal const string JobName = "goal-judging";

    internal static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    /// <summary>Reads every fact a goal can name, over full history.</summary>
    internal static readonly GoalReader SystemReader = new(new HashSet<string>(StringComparer.Ordinal) { Scope.FullAccess }, false);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public TimeSpan Spread => Interval;

    public bool SkipsInactiveTenants => true;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var goals = run.Services.GetRequiredService<IGoalRepository>();
        var open = (await goals.GetAllAsync(ct)).Where(g => g is { State: GoalState.Active, ReachedAt: null }).ToList();
        if (open.Count > 0)
        {
            var judgings = await judge.JudgeAsync(open, SystemReader, run.Services, run.StartedAt, ct);
            var recorded = false;
            for (var i = 0; i < open.Count; i++)
            {
                if (judgings[i].Judgement is { Outcome: FlagOutcome.Matched })
                    recorded |= await goals.RecordReachedAsync(open[i].Id, run.StartedAt.UtcDateTime, ct);
            }

            if (recorded)
                await run.Services.GetRequiredService<ITenantCache>().RemoveFamilyAsync(TenantCacheFamily.Goals, ct);
        }

        return JobOutcome.Resume(null, run.StartedAt + Interval);
    }
}
