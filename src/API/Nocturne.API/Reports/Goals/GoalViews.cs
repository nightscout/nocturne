using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Goals;
using Nocturne.Core.Models.Identity;

namespace Nocturne.API.Reports.Goals;

/// <summary>The person's goals for the reader, oldest first, and the writes the reader may make.</summary>
/// <param name="Goals">The goals, each with the progress and record this reader may see.</param>
/// <param name="CanSet">
/// The reader is an owner holding <c>goals.write</c>, on a sign-in session or a credential that holds full access: they
/// set, accept, decline and retire goals.
/// </param>
/// <param name="CanPropose">The reader holds <c>goals.write</c> but is not an owner: a goal they write waits for an owner.</param>
/// <param name="CannotSet">Why <see cref="CanSet"/> is false; null when it is true.</param>
public sealed record GoalsResponse(
    [property: Required] IReadOnlyList<GoalView> Goals,
    [property: Required] bool CanSet,
    [property: Required] bool CanPropose,
    GoalSetRefusal? CannotSet = null);

/// <summary>How much data a fact's figure stands on.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GoalFigureData>))]
public enum GoalFigureData
{
    /// <summary>The data covers enough of the period to judge a goal on.</summary>
    Enough,

    /// <summary>The fact has no value over the period.</summary>
    NoData,

    /// <summary>The data covers too little of the period to judge a goal on; the figure is of the data there is.</summary>
    TooLittleData,
}

/// <summary>
/// A fact's figure over the last days, for a reader who is writing a goal on it: what the goal would be compared with
/// now, and how its pin draws. It states nothing about any goal.
/// </summary>
/// <param name="Dataset">The dataset of the reports engine that holds the fact.</param>
/// <param name="Field">The field of <see cref="Dataset"/> that is the fact.</param>
/// <param name="Days">How many of the last days the fact is read over.</param>
/// <param name="Label">The fact's label; the field name for a fact the engine does not have.</param>
/// <param name="Unit">The unit of <see cref="Value"/>: the fact's own, mg/dL for glucose; null for a fact without one.</param>
/// <param name="Glucose">What <see cref="Value"/> measures in glucose, so a reader sees it in their own unit.</param>
/// <param name="Color">The fact's color; null for a fact with none.</param>
/// <param name="ScaleMax">The top of the pin's bar, in <see cref="Unit"/>.</param>
/// <param name="Range">The glucose the fact counts, as <see cref="GoalView.Range"/> gives it.</param>
/// <param name="Value">The figure over <see cref="Period"/>; null when there is none, or the reader cannot check the fact.</param>
/// <param name="Period">The range the figure was read over; null when nothing was read.</param>
/// <param name="Data">How much data the figure stands on; null when nothing was read.</param>
/// <param name="Coverage">For a fact with a coverage field, the percent of the period the data covers.</param>
/// <param name="Uncheckable">Why the reader cannot check the fact, and so gets no figure.</param>
/// <param name="MissingScope">The scope the reader lacks, when <see cref="Uncheckable"/> is a missing scope.</param>
public sealed record GoalFigure(
    [property: Required] string Dataset,
    [property: Required] string Field,
    [property: Required] int Days,
    [property: Required] string Label,
    string? Unit,
    [property: Required] FlagFactGlucose Glucose,
    ChartColor? Color,
    double? ScaleMax,
    GoalRange? Range,
    double? Value,
    GoalPeriod? Period,
    GoalFigureData? Data,
    double? Coverage,
    GoalUncheckableReason? Uncheckable,
    string? MissingScope);

/// <summary>Goals and their judgings as the API returns them.</summary>
internal static class GoalViews
{
    /// <summary>
    /// <paramref name="goal"/> as <paramref name="all"/> (every goal of the site) and <paramref name="judging"/> (its
    /// judging for the reader) show it. A reader who cannot check the fact gets no progress. One the scopes or the 24-hour
    /// limit keep from it (<see cref="GoalJudging.ShowsRecord"/>) also gets neither the reached entries nor any reached
    /// date, and a goal or step reached or retired by a next step as <see cref="GoalState.Replaced"/>: each is a
    /// judgement of the fact over history. Its record is then the same either way, since a replacement records one
    /// replaced event whether or not the goal was reached. <paramref name="today"/> is the date on the person's calendar,
    /// which says whether a due date has passed (<see cref="IsOverdue"/>); without it no goal is overdue.
    /// </summary>
    public static GoalView Of(Goal goal, GoalJudging judging, IReadOnlyDictionary<Guid, Goal> all, DateOnly? today = null)
    {
        var events = judging.ShowsRecord ? goal.Events : [.. goal.Events.Where(e => e.Kind != GoalEventKind.Reached)];
        return new GoalView(
            goal.Id,
            goal.Dataset,
            goal.Field,
            goal.Days,
            goal.Comparison,
            goal.Value,
            judging.Condition?.Field.Unit,
            judging.Condition?.Glucose ?? FlagFactGlucose.None,
            goal.DueOn,
            StateOf(goal, judging.ShowsRecord),
            goal.PreviousGoalId,
            PersonOf(goal.ProposedBy, goal.Events),
            PersonOf(goal.AgreedBy, goal.Events),
            goal.AgreedAt,
            goal.EndedAt,
            goal.CreatedAt,
            judging.ShowsRecord ? goal.ReachedAt : null,
            [.. events.Reverse().Select(e => new GoalRecordEntry(e.Kind, e.SubjectId, e.SubjectName, e.At))],
            StepsOf(goal, all, judging.ShowsRecord),
            ProgressOf(goal, judging),
            judging.Uncheckable,
            judging.MissingScope,
            CanAccept(goal, all),
            judging.Condition?.Field.Label ?? goal.Field,
            judging.Condition?.Field.Color,
            judging.Condition is { } condition ? GoalCatalogue.ScaleMaxOf(condition) : null,
            RangeOf(judging),
            today is { } date && IsOverdue(goal, date),
            AcceptRefusalOf(goal, all));
    }

    /// <summary>
    /// <paramref name="views"/> as a reader who acts as an owner of the site, or does not, gets them: one who does not
    /// can accept nothing, and a goal an owner could accept says so (<see cref="GoalAcceptRefusal.NotOwner"/>).
    /// </summary>
    public static IReadOnlyList<GoalView> ForReader(IReadOnlyList<GoalView> views, bool actsAsOwner) =>
        actsAsOwner
            ? views
            : [.. views.Select(v => v with { CanAccept = false, CannotAccept = v.CannotAccept ?? GoalAcceptRefusal.NotOwner })];

    /// <summary>Why the reader cannot set a goal; null when they can.</summary>
    public static GoalSetRefusal? SetRefusalOf(bool holdsGoalsWrite, bool hasOwnerMembership, bool credentialActsAsOwner) =>
        !holdsGoalsWrite ? GoalSetRefusal.NoWriteAccess
        : !hasOwnerMembership ? GoalSetRefusal.NotOwner
        : !credentialActsAsOwner ? GoalSetRefusal.OwnerNeedsOwnSession
        : null;

    /// <summary>The figure <paramref name="judging"/> read for <paramref name="unsaved"/>, a goal that is not stored, without its judgement.</summary>
    public static GoalFigure FigureOf(Goal unsaved, GoalJudging judging)
    {
        var read = judging.Judgement;
        return new GoalFigure(
            unsaved.Dataset,
            unsaved.Field,
            unsaved.Days,
            judging.Condition?.Field.Label ?? unsaved.Field,
            judging.Condition?.Field.Unit,
            judging.Condition?.Glucose ?? FlagFactGlucose.None,
            judging.Condition?.Field.Color,
            judging.Condition is { } condition ? GoalCatalogue.ScaleMaxOf(condition) : null,
            RangeOf(judging),
            read?.Value,
            read?.Window is { } window ? PeriodOf(window) : null,
            read?.Outcome switch
            {
                null => null,
                FlagOutcome.NoData => GoalFigureData.NoData,
                FlagOutcome.TooLittleData => GoalFigureData.TooLittleData,
                _ => GoalFigureData.Enough,
            },
            read?.Coverage,
            judging.Uncheckable,
            judging.MissingScope);
    }

    /// <summary>
    /// Whether <paramref name="goal"/> is in force past its due date: the goal is due by the end of that day, so it is
    /// overdue from the day after. A goal that ended, or was never in force, is not.
    /// </summary>
    internal static bool IsOverdue(Goal goal, DateOnly today) =>
        goal.State == GoalState.Active && goal.DueOn is { } due && due < today;

    /// <summary>
    /// The glucose the judged fact counts: a consensus band's own edges, for a band of the person's target group the range
    /// the judgement read, or for a band of the person's own range the bound it read.
    /// </summary>
    internal static GoalRange? RangeOf(GoalJudging judging)
    {
        if (judging.Condition?.Fact is not { Band: { } band } fact)
            return null;
        if (!fact.OwnRange)
            return FlagJudgement.EdgesOf(band, judging.Judgement?.ConsensusRange) is { } edges
                ? new GoalRange(edges.FromMgdl, edges.ToMgdl, false)
                : null;
        if (judging.Judgement?.Bound is not { } bound)
            return null;

        return band.Kind switch
        {
            FlagFactBandKind.Below or FlagFactBandKind.VeryLow => new GoalRange(null, bound.Low, bound.VariesOverDay),
            FlagFactBandKind.Above or FlagFactBandKind.VeryHigh => new GoalRange(bound.High, null, bound.VariesOverDay),
            _ => new GoalRange(bound.Low, bound.High, bound.VariesOverDay),
        };
    }

    /// <summary>
    /// Whether an owner may put <paramref name="goal"/> in force now, as <paramref name="all"/> (every goal of the site)
    /// stands: a proposal whose predecessor is active, or that follows none on a fact with no active goal.
    /// </summary>
    internal static bool CanAccept(Goal goal, IReadOnlyDictionary<Guid, Goal> all) => AcceptRefusalOf(goal, all) is null;

    /// <summary>Why no owner may put <paramref name="goal"/> in force now; null when one may (<see cref="CanAccept"/>).</summary>
    internal static GoalAcceptRefusal? AcceptRefusalOf(Goal goal, IReadOnlyDictionary<Guid, Goal> all)
    {
        if (goal.State != GoalState.Proposed)
            return GoalAcceptRefusal.NotProposed;
        if (goal.PreviousGoalId is { } previous)
            return all.GetValueOrDefault(previous) is { State: GoalState.Active } ? null : GoalAcceptRefusal.PredecessorReplaced;

        return ActiveOn(goal.Dataset, goal.Field, all.Values) is null ? null : GoalAcceptRefusal.FactHasActiveGoal;
    }

    /// <summary>The goal in force on the fact <paramref name="field"/> of <paramref name="dataset"/>, if it has one.</summary>
    internal static Goal? ActiveOn(string dataset, string field, IEnumerable<Goal> all) =>
        all.FirstOrDefault(g => g.State == GoalState.Active && g.Dataset == dataset && g.Field == field);

    /// <summary>
    /// The state a reader sees: one kept from the record (<see cref="GoalJudging.ShowsRecord"/>) sees a replacement, not
    /// what it judged. The goals dataset's steps show it too.
    /// </summary>
    internal static GoalState StateOf(Goal goal, bool showsRecord) =>
        showsRecord || !WasReplaced(goal) ? goal.State : GoalState.Replaced;

    private static bool WasReplaced(Goal goal) =>
        goal.State == GoalState.Reached
        || (goal.State == GoalState.Retired && goal.Events.Any(e => e.Kind == GoalEventKind.Replaced));

    /// <summary>The goal's progress: null unless both periods were judged.</summary>
    internal static GoalProgress? ProgressOf(Goal goal, GoalJudging judging)
    {
        if (judging is not { Judgement: { } now, Previous: { } before } || now.Window is not { } window || before.Window is not { } previousWindow)
            return null;

        var previousJudged = before.Outcome is FlagOutcome.Matched or FlagOutcome.NotMatched;
        return new GoalProgress(
            OutcomeOf(now.Outcome),
            now.Matches,
            now.Value,
            Difference(now.Value, goal.Value),
            before.Value,
            previousJudged && before.Value is { } previous ? Difference(now.Value, previous) : null,
            PeriodOf(window),
            PeriodOf(previousWindow),
            now.Coverage,
            now.Bound is { } bound ? new GoalOwnRange(bound.Low, bound.High, bound.VariesOverDay) : null,
            OutcomeOf(before.Outcome),
            before.Coverage);
    }

    /// <summary>
    /// <paramref name="a"/> less <paramref name="b"/>, rounded to the places the two are given to, so the difference of two
    /// figures to one place carries no binary remainder.
    /// </summary>
    internal static double? Difference(double? a, double b)
    {
        if (a is not { } value)
            return null;
        if (!ValueLimits.IsWithin(value, ValueLimits.Unscaled) || !ValueLimits.IsWithin(b, ValueLimits.Unscaled))
            return value - b;
        var places = Math.Min(Math.Max(PlacesOf(value), PlacesOf(b)), 15);
        return ScaledRounding.Round(value - b, places);
    }

    private static int PlacesOf(double value) => value.ToDecimal().Scale;

    internal static GoalOutcome OutcomeOf(FlagOutcome outcome) => outcome switch
    {
        FlagOutcome.Matched => GoalOutcome.Met,
        FlagOutcome.NotMatched => GoalOutcome.NotMet,
        FlagOutcome.NoData => GoalOutcome.NoData,
        FlagOutcome.TooLittleData => GoalOutcome.TooLittleData,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "A judged goal has an outcome of its read."),
    };

    private static GoalPeriod PeriodOf(ReportWindow window) =>
        new(DateTimeOffset.FromUnixTimeMilliseconds(window.From), DateTimeOffset.FromUnixTimeMilliseconds(window.To));

    private static GoalPerson? PersonOf(Guid? subjectId, IReadOnlyList<GoalEvent> events) =>
        subjectId is { } id
            ? new GoalPerson(id, events.FirstOrDefault(e => e.SubjectId == id && e.SubjectName is not null)?.SubjectName)
            : null;

    /// <summary>The chain that ends at <paramref name="goal"/>, first step first. A step whose goal is gone ends it.</summary>
    private static IReadOnlyList<GoalStep> StepsOf(Goal goal, IReadOnlyDictionary<Guid, Goal> all, bool canCheck)
    {
        var steps = new List<GoalStep>();
        var seen = new HashSet<Guid>();
        for (var step = goal; step is not null && seen.Add(step.Id);
             step = step.PreviousGoalId is { } previous ? all.GetValueOrDefault(previous) : null)
        {
            steps.Add(new GoalStep(
                step.Id, step.Comparison, step.Value, StateOf(step, canCheck), step.AgreedAt, step.EndedAt, canCheck ? step.ReachedAt : null));
        }
        steps.Reverse();
        return steps;
    }
}
