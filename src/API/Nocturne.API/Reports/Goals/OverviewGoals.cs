using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Models.Goals;

namespace Nocturne.API.Reports.Goals;

/// <summary>
/// A person's goals in force as the People overview states them for one reader: gated as the person's own goals read
/// gates them (<see cref="GoalJudge.Gate"/>), judged by the overview's judging on its kept reads
/// (<see cref="FlagFactEvaluator.FlagJudging"/>), and stated as that read states them (<see cref="GoalViews.Of"/>). Who
/// set a goal decides nothing here.
/// </summary>
internal sealed class OverviewGoals
{
    private readonly IReadOnlyList<(Goal Goal, GoalJudging Gate)> _goals;
    private readonly IReadOnlyDictionary<Guid, Goal> _all;

    private OverviewGoals(IReadOnlyList<(Goal Goal, GoalJudging Gate)> goals, IReadOnlyDictionary<Guid, Goal> all)
    {
        _goals = goals;
        _all = all;
        Open = [.. goals.Where(g => g.Gate is { CanCheck: true, Condition: not null }).Select(g => g.Gate.Condition!)];
    }

    /// <summary>The goals in force of <paramref name="all"/> (every goal of the site), gated for <paramref name="reader"/>. Reads nothing.</summary>
    public static OverviewGoals Gate(GoalJudge judge, IReadOnlyList<Goal> all, GoalReader reader) =>
        new(
            [.. all.Where(g => g.State == GoalState.Active).Select(g => (g, judge.Gate(g, reader)))],
            all.ToDictionary(g => g.Id));

    /// <summary>The facts of the goals the reader can check, in the goals' order: the person's own conditions of the judging.</summary>
    public IReadOnlyList<FlagFactCondition> Open { get; }

    /// <summary>
    /// The goals as <paramref name="judging"/>, the judging of <see cref="Open"/> as the person's own conditions, found
    /// them (<see cref="FlagPersonJudging.OwnState"/>). <paramref name="today"/> is the date on the person's calendar, as
    /// <see cref="GoalViews.Of"/> takes it.
    /// </summary>
    public TenantOverviewGoals Of(FlagPersonJudging judging, DateOnly? today)
    {
        var judged = judging.OwnState == FlagPersonState.Judged;
        var now = judged ? judging.Own.ToList() : null;
        var before = judged ? judging.OwnPrevious.ToList() : null;
        var views = new List<GoalView>(_goals.Count);
        var next = 0;
        foreach (var (goal, gate) in _goals)
        {
            var open = gate is { CanCheck: true, Condition: not null };
            views.Add(GoalViews.Of(
                goal,
                open && now is not null && before is not null ? gate with { Judgement = now[next], Previous = before[next] } : gate,
                _all,
                today));
            if (open)
                next++;
        }

        var met = views.Count(v => v.Progress?.Outcome == GoalOutcome.Met);
        var settled = views.Count(v => v.Progress?.Outcome is GoalOutcome.Met or GoalOutcome.NotMet);
        return new TenantOverviewGoals(
            judging.OwnState switch
            {
                FlagPersonState.Pending => TenantOverviewGoalsState.Pending,
                FlagPersonState.Failed => TenantOverviewGoalsState.Failed,
                _ => TenantOverviewGoalsState.Judged,
            },
            views,
            met,
            settled,
            views.Count - settled);
    }
}
