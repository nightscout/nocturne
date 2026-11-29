using Nocturne.Core.Models.Goals;

namespace Nocturne.API.Reports.Goals;

/// <summary>Who a goal is judged for: the scopes they hold on the person's site, and whether they read only its last 24 hours.</summary>
internal sealed record GoalReader(IReadOnlySet<string> Granted, bool HistoryLimited);

/// <summary>One goal judged for one reader.</summary>
/// <param name="Judgement">The judgement now; null when the goal was not judged.</param>
/// <param name="Previous">The judgement over the period before; null when the goal was not judged.</param>
/// <param name="Uncheckable">Why the reader cannot check the goal's fact; null when they can.</param>
internal sealed record GoalJudging(
    FlagFactCondition? Condition,
    FlagJudgement? Judgement,
    FlagJudgement? Previous,
    GoalUncheckableReason? Uncheckable,
    string? MissingScope)
{
    public bool CanCheck => Uncheckable is null;
}

/// <summary>Goals as a reader sees them, judged by the reports engine (<see cref="GoalJudge"/>).</summary>
public interface IGoalJudge
{
    /// <summary>
    /// <paramref name="goals"/> as a reader holding <paramref name="granted"/> on the person's site sees them, judged in
    /// <paramref name="services"/> (a scope of that site) at <paramref name="now"/>, in order. <paramref name="all"/> is
    /// every goal of the site, which the steps of each are found in.
    /// </summary>
    Task<IReadOnlyList<GoalView>> ViewAsync(
        IReadOnlyList<Goal> goals,
        IReadOnlyList<Goal> all,
        IReadOnlySet<string> granted,
        bool historyLimited,
        IServiceProvider services,
        DateTimeOffset now,
        CancellationToken ct);
}

/// <summary>
/// Judges goals by the reports engine, for one reader in one scope of the person's site: each fact is read by its
/// dataset over the goal's days to now, and again over the days before them, exactly as a flag fact is read
/// (<see cref="FlagFactEvaluator.ReadAsync"/>), so a goal and a flag rule on one fact, days and value agree. Goals whose
/// facts share a read share it. A reader who cannot check a fact (<see cref="FlagFactEvaluator.Uncheckable(IEnumerable{string}, bool, FlagFactCondition)"/>)
/// is not read for at all.
/// </summary>
internal sealed class GoalJudge(GoalCatalogue catalogue) : IGoalJudge
{
    public async Task<IReadOnlyList<GoalView>> ViewAsync(
        IReadOnlyList<Goal> goals,
        IReadOnlyList<Goal> all,
        IReadOnlySet<string> granted,
        bool historyLimited,
        IServiceProvider services,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var judgings = await JudgeAsync(goals, new GoalReader(granted, historyLimited), services, now, ct);
        var byId = all.ToDictionary(g => g.Id);
        return [.. goals.Select((goal, i) => GoalViews.Of(goal, judgings[i], byId))];
    }

    /// <summary>
    /// Each of <paramref name="goals"/> judged for <paramref name="reader"/>, read in <paramref name="services"/> (a scope of
    /// the person's tenant) at <paramref name="now"/>, in order. Only an active or proposed goal is read; an ended one
    /// says only whether the reader could check it.
    /// </summary>
    public async Task<IReadOnlyList<GoalJudging>> JudgeAsync(
        IReadOnlyList<Goal> goals, GoalReader reader, IServiceProvider services, DateTimeOffset now, CancellationToken ct)
    {
        var judgings = new GoalJudging[goals.Count];
        var open = new List<(int Index, FlagFactCondition Condition)>();
        for (var i = 0; i < goals.Count; i++)
        {
            var goal = goals[i];
            if (catalogue.CheckFact(goal.Dataset, goal.Field, goal.Days, goal.Comparison, goal.Value).Condition is not { } condition)
            {
                judgings[i] = new GoalJudging(null, null, null, GoalUncheckableReason.UnknownFact, null);
                continue;
            }

            if (FlagFactEvaluator.Uncheckable(reader.Granted, reader.HistoryLimited, condition) is { } uncheckable)
            {
                judgings[i] = new GoalJudging(
                    condition, null, null,
                    uncheckable.Uncheckable == FlagUncheckable.HistoryLimited ? GoalUncheckableReason.HistoryLimited : GoalUncheckableReason.MissingScope,
                    uncheckable.MissingScope);
                continue;
            }

            if (goal.State is GoalState.Active or GoalState.Proposed)
                open.Add((i, condition));
            else
                judgings[i] = new GoalJudging(condition, null, null, null, null);
        }

        foreach (var group in open.GroupBy(o => o.Condition.ReadKey))
        {
            var shared = group.Select(o => o.Condition).ToList();
            var shape = new ReportReadShape([.. shared.Select(c => c.Field.Name).Distinct(StringComparer.Ordinal)]);
            var granted = shared.SelectMany(c => FlagFacts.Scopes(c.Dataset, c.Field)).ToHashSet(StringComparer.Ordinal);
            var days = shared[0].Days!.Value;
            var current = await FlagFactEvaluator.ReadAsync(shared[0], shape, granted, services, now, ct);
            var previous = await FlagFactEvaluator.ReadAsync(shared[0], shape, granted, services, now.AddDays(-days), ct);
            foreach (var (index, condition) in group)
            {
                judgings[index] = new GoalJudging(
                    condition,
                    FlagFactEvaluator.JudgeOf(condition, current),
                    FlagFactEvaluator.JudgeOf(condition, previous),
                    null,
                    null);
            }
        }

        return judgings;
    }
}
