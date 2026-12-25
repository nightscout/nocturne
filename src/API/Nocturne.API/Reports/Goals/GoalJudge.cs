using System.Text.Json;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Goals;

namespace Nocturne.API.Reports.Goals;

/// <summary>Who a goal is judged for: the scopes they hold on the person's site, and whether they read only its last 24 hours.</summary>
internal sealed record GoalReader(IReadOnlySet<string> Granted, bool HistoryLimited);

/// <summary>One goal judged for one reader.</summary>
/// <param name="Condition">The goal's fact and terms as the reports engine checks them; null when they no longer check.</param>
/// <param name="Judgement">The judgement now; null when the goal was not judged.</param>
/// <param name="Previous">The judgement over the period before; null when the goal was not judged.</param>
/// <param name="Uncheckable">Why the reader cannot check the goal's fact; null when they can.</param>
/// <param name="MissingScope">The scope the reader lacks, when <paramref name="Uncheckable"/> is a missing scope.</param>
internal sealed record GoalJudging(
    FlagFactCondition? Condition,
    FlagJudgement? Judgement,
    FlagJudgement? Previous,
    GoalUncheckableReason? Uncheckable,
    string? MissingScope)
{
    public bool CanCheck => Uncheckable is null;

    /// <summary>
    /// Whether the reader sees what the judging of the fact over history recorded: the reached entries and date, and
    /// whether a replaced goal was reached. Hidden from a reader the scopes or the 24-hour limit keep from the fact; a
    /// fact the engine no longer has hides nothing from any other reader, since the record needs no new read.
    /// </summary>
    public bool ShowsRecord => Uncheckable is not (GoalUncheckableReason.HistoryLimited or GoalUncheckableReason.MissingScope);
}

/// <summary>Goals as a reader sees them, judged by the reports engine (<see cref="GoalJudge"/>).</summary>
public interface IGoalJudge
{
    /// <summary>
    /// <paramref name="goals"/> as a reader holding <paramref name="granted"/> on the person's site sees them, judged in
    /// <paramref name="services"/> (the request's scope of that site) at <paramref name="now"/>, in order.
    /// <paramref name="all"/> is every goal of the site, which the steps of each are found in. What the judging read is
    /// written to the site's read audit, when it audits reads, with <paramref name="status"/>, the status the views go out
    /// with.
    /// </summary>
    Task<IReadOnlyList<GoalView>> ViewAsync(
        IReadOnlyList<Goal> goals,
        IReadOnlyList<Goal> all,
        IReadOnlySet<string> granted,
        bool historyLimited,
        IServiceProvider services,
        DateTimeOffset now,
        int status,
        CancellationToken ct);

    /// <summary>
    /// <paramref name="goals"/> as a reader holding <paramref name="granted"/> sees their terms, with no progress: nothing
    /// is read and nothing is audited. Whether the reader can check each goal's fact is still stated, since it needs no
    /// read. <paramref name="today"/> is the date on the person's calendar (<see cref="GoalJudge.TodayAsync"/>), so the
    /// terms say a goal is overdue exactly as its judged view does.
    /// </summary>
    IReadOnlyList<GoalView> ViewTerms(
        IReadOnlyList<Goal> goals, IReadOnlyList<Goal> all, IReadOnlySet<string> granted, bool historyLimited, DateOnly today);

    /// <summary>
    /// The figure of the fact <paramref name="field"/> of <paramref name="dataset"/> over the last
    /// <paramref name="days"/> days, as a goal on it would be judged for the reader now: the same gate, read and audit row
    /// as <see cref="ViewAsync"/>, with no goal and nothing stored. The fact and days must check
    /// (<see cref="IGoalCatalogue.CheckFigure"/>).
    /// </summary>
    Task<GoalFigure> FigureAsync(
        string dataset,
        string field,
        int days,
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
    /// <summary>The endpoint a goal read's audit row names: a goal's progress goes out on its GET and on every write.</summary>
    internal const string AuditEndpoint = "service:goals";

    public async Task<IReadOnlyList<GoalView>> ViewAsync(
        IReadOnlyList<Goal> goals,
        IReadOnlyList<Goal> all,
        IReadOnlySet<string> granted,
        bool historyLimited,
        IServiceProvider services,
        DateTimeOffset now,
        int status,
        CancellationToken ct)
    {
        var reads = new List<ReportReadLog>();
        var judgings = await JudgeAsync(goals, new GoalReader(granted, historyLimited), services, now, ct, all, reads);
        await AuditAsync(services, goals, judgings, ReportReadLog.Of(reads), now, status, ct);
        var byId = all.ToDictionary(g => g.Id);
        var today = await TodayAsync(services, now, ct);
        return [.. goals.Select((goal, i) => GoalViews.Of(goal, judgings[i], byId, today))];
    }

    /// <summary>
    /// The date at <paramref name="now"/> on the person's calendar: in the site's time zone, as the goals dataset places
    /// a due date (<see cref="Datasets.GoalsDataset"/>), and in UTC for a site with none.
    /// </summary>
    internal static async Task<DateOnly> TodayAsync(
        IServiceProvider services, DateTimeOffset now, CancellationToken ct, TimeZoneInfo? known = null)
    {
        return TodayIn(known ?? await ZoneAsync(services, ct), now);
    }

    public IReadOnlyList<GoalView> ViewTerms(
        IReadOnlyList<Goal> goals, IReadOnlyList<Goal> all, IReadOnlySet<string> granted, bool historyLimited, DateOnly today)
    {
        var reader = new GoalReader(granted, historyLimited);
        var byId = all.ToDictionary(g => g.Id);
        return [.. goals.Select(goal => GoalViews.Of(goal, Gate(goal, reader), byId, today))];
    }

    public async Task<GoalFigure> FigureAsync(
        string dataset,
        string field,
        int days,
        IReadOnlySet<string> granted,
        bool historyLimited,
        IServiceProvider services,
        DateTimeOffset now,
        CancellationToken ct)
    {
        // A goal that is never stored, with terms every fact takes: the figure does not depend on them.
        IReadOnlyList<Goal> unsaved =
        [
            new(Guid.Empty, dataset, field, days, GoalComparison.AtLeast, 0, null, GoalState.Proposed, null, null, null, null, null,
                now.UtcDateTime, []),
        ];
        var reads = new List<ReportReadLog>();
        var judgings = await JudgeAsync(
            unsaved, new GoalReader(granted, historyLimited), services, now, ct, reads: reads, previousPeriod: false);
        await AuditAsync(services, unsaved, judgings, ReportReadLog.Of(reads), now, StatusCodes.Status200OK, ct);
        return GoalViews.FigureOf(unsaved[0], judgings[0]);
    }

    /// <summary>The site's time zone as <see cref="TodayAsync"/> reads it; null for a site with none.</summary>
    internal static async Task<TimeZoneInfo?> ZoneAsync(IServiceProvider services, CancellationToken ct) =>
        services.GetService<TenantClockResolver>() is { } clock ? (await clock.ResolveAsync(ct)).Zone : null;

    /// <summary>The date at <paramref name="now"/> in <paramref name="zone"/>, and in UTC with none.</summary>
    internal static DateOnly TodayIn(TimeZoneInfo? zone, DateTimeOffset now) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone ?? TimeZoneInfo.Utc).DateTime);

    /// <summary>
    /// The goal's fact as the reports engine checks it, and why <paramref name="reader"/> cannot check it, if they cannot:
    /// the fact is gone, the reader is limited to 24 hours, or lacks a scope the fact needs. Reads nothing, and judges
    /// nothing. A reader who cannot check the fact is shown neither progress nor a reached date (<see cref="GoalViews.Of"/>).
    /// </summary>
    public GoalJudging Gate(Goal goal, GoalReader reader)
    {
        if (catalogue.CheckFact(goal.Dataset, goal.Field, goal.Days, goal.Comparison, goal.Value).Condition is not { } condition)
        {
            // The engine no longer checks the goal, but the record is still a judgement of the fact: the 24-hour limit
            // holds whatever the fact, and a fact the engine still names keeps out a reader without its scopes.
            if (reader.HistoryLimited)
                return new GoalJudging(null, null, null, GoalUncheckableReason.HistoryLimited, null);
            return catalogue.ScopesOf(goal.Dataset, goal.Field)?.FirstOrDefault(s => !Scope.Satisfies(reader.Granted, s)) is { } missing
                ? new GoalJudging(null, null, null, GoalUncheckableReason.MissingScope, missing)
                : new GoalJudging(null, null, null, GoalUncheckableReason.UnknownFact, null);
        }

        return FlagFactEvaluator.Uncheckable(reader.Granted, reader.HistoryLimited, condition) is { } uncheckable
            ? new GoalJudging(
                condition, null, null,
                uncheckable.Uncheckable == FlagUncheckable.HistoryLimited ? GoalUncheckableReason.HistoryLimited : GoalUncheckableReason.MissingScope,
                uncheckable.MissingScope)
            : new GoalJudging(condition, null, null, null, null);
    }

    /// <summary>
    /// Each of <paramref name="goals"/> judged for <paramref name="reader"/>, read in <paramref name="services"/> (a scope of
    /// the person's tenant) at <paramref name="now"/>, in order. Only an active or proposed goal is read; an ended one
    /// says only whether the reader could check it. Given <paramref name="all"/> (every goal of the site), a proposal an
    /// owner can no longer accept (<see cref="GoalViews.CanAccept"/>) is not read either. Each read's log is added to
    /// <paramref name="reads"/>. Without <paramref name="previousPeriod"/> the days before are not read, and no judging
    /// has a previous judgement.
    /// </summary>
    public async Task<IReadOnlyList<GoalJudging>> JudgeAsync(
        IReadOnlyList<Goal> goals,
        GoalReader reader,
        IServiceProvider services,
        DateTimeOffset now,
        CancellationToken ct,
        IReadOnlyList<Goal>? all = null,
        List<ReportReadLog>? reads = null,
        bool previousPeriod = true)
    {
        var byId = all?.ToDictionary(g => g.Id);
        var judgings = new GoalJudging[goals.Count];
        var open = new List<(int Index, FlagFactCondition Condition)>();
        for (var i = 0; i < goals.Count; i++)
        {
            var goal = goals[i];
            var gate = Gate(goal, reader);
            if (gate.Condition is { } condition && gate.CanCheck
                && (goal.State == GoalState.Active || (goal.State == GoalState.Proposed && (byId is null || GoalViews.CanAccept(goal, byId)))))
                open.Add((i, condition));
            else
                judgings[i] = gate;
        }

        foreach (var group in open.GroupBy(o => o.Condition.ReadKey))
        {
            var shared = group.Select(o => o.Condition).ToList();
            var shape = new ReportReadShape([.. shared.Select(c => c.Field.Name).Distinct(StringComparer.Ordinal)]);
            var granted = shared.SelectMany(c => FlagFacts.Scopes(c.Dataset, c.Field)).ToHashSet(StringComparer.Ordinal);
            var days = shared[0].Days!.Value;
            var current = await FlagFactEvaluator.ReadAsync(shared[0], shape, granted, services, now, ct);
            var previous = previousPeriod
                ? await FlagFactEvaluator.ReadAsync(shared[0], shape, granted, services, now.AddDays(-days), ct)
                : null;
            reads?.Add(current.ReadLog);
            if (previous is not null)
                reads?.Add(previous.ReadLog);
            foreach (var (index, condition) in group)
            {
                judgings[index] = new GoalJudging(
                    condition,
                    FlagFactEvaluator.JudgeOf(condition, current),
                    previous is null ? null : FlagFactEvaluator.JudgeOf(condition, previous),
                    null,
                    null);
            }
        }

        return judgings;
    }

    /// <summary>
    /// The reader's read-audit row for <paramref name="readLog"/>, naming the facts of the goals that were judged; none
    /// when nothing was read.
    /// </summary>
    private static async Task AuditAsync(
        IServiceProvider services,
        IReadOnlyList<Goal> goals,
        IReadOnlyList<GoalJudging> judgings,
        ReportReadLog readLog,
        DateTimeOffset now,
        int status,
        CancellationToken ct)
    {
        if (readLog.Datasets.Count == 0)
            return;

        var facts = goals.Where((_, i) => judgings[i].Judgement is not null)
            .Select(g => $"{g.Dataset}.{g.Field} over {g.Days} days")
            .Distinct().ToList();
        var json = JsonSerializer.Serialize(new Dictionary<string, object> { ["facts"] = facts });
        var arguments = json.Length <= ReportReadAudit.MaxArgumentsLength
            ? json
            : JsonSerializer.Serialize(new Dictionary<string, object> { ["facts"] = ReportReadAudit.Filtered });
        var audit = services.GetRequiredService<IAuditContext>();
        var http = services.GetService<IHttpContextAccessor>()?.HttpContext;
        await ReportReadAudit.WriteAsync(services, services.GetRequiredService<ITenantAccessor>().TenantId, AuditEndpoint, id =>
            ReportReadAudit.BuildEntry(id, AuditEndpoint, arguments, status, readLog, audit, http, now.UtcDateTime), ct);
    }
}
