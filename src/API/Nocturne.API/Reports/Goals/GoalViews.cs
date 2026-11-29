using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Nocturne.Core.Models.Goals;

namespace Nocturne.API.Reports.Goals;

/// <summary>What a goal's judgement found.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GoalOutcome>))]
public enum GoalOutcome
{
    Met,

    NotMet,

    /// <summary>The fact has no value over the period.</summary>
    NoData,

    /// <summary>
    /// The data covers too little of the period to judge it. <see cref="GoalProgress.Met"/> still says whether the data
    /// there is meets the goal.
    /// </summary>
    TooLittleData,
}

/// <summary>Why a reader gets a goal without its progress.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GoalUncheckableReason>))]
public enum GoalUncheckableReason
{
    /// <summary>The reader reads only the last 24 hours of the person, so a figure over a period is not theirs to read.</summary>
    HistoryLimited,

    /// <summary>The reader lacks a scope the fact needs (<see cref="GoalView.MissingScope"/>).</summary>
    MissingScope,

    /// <summary>The reports engine no longer has the goal's fact.</summary>
    UnknownFact,
}

/// <summary>A range of time a figure was read over.</summary>
public sealed record GoalPeriod([property: Required] DateTimeOffset From, [property: Required] DateTimeOffset To);

/// <summary>The person's own target range an own-range figure was measured against, in mg/dL.</summary>
/// <param name="VariesOverDay">The range changes over the day, so its low and high are its widest edges.</param>
public sealed record GoalOwnRange(
    [property: Required] double Low,
    [property: Required] double High,
    [property: Required] bool VariesOverDay);

/// <summary>A goal's figure now and over the period before, and how it stands against the goal.</summary>
/// <param name="Met">Whether the figure meets the goal; for too little data, whether the data there is meets it.</param>
/// <param name="Value">The figure over <see cref="Period"/>, in the fact's unit; null when there is none.</param>
/// <param name="Distance">The figure less the goal's value, in the fact's unit; null when there is no figure.</param>
/// <param name="PreviousValue">The figure over <see cref="PreviousPeriod"/>, the same number of days before.</param>
/// <param name="Change">The figure less the previous one; null when either is missing.</param>
/// <param name="Coverage">For a fact with a coverage field, the percent of the period the data covers.</param>
public sealed record GoalProgress(
    [property: Required] GoalOutcome Outcome,
    [property: Required] bool Met,
    double? Value,
    double? Distance,
    double? PreviousValue,
    double? Change,
    [property: Required] GoalPeriod Period,
    [property: Required] GoalPeriod PreviousPeriod,
    double? Coverage,
    GoalOwnRange? OwnRange);

/// <summary>One entry of a goal's record.</summary>
/// <param name="SubjectId">Who made the change; null for the system (a reached entry) and for someone since removed.</param>
/// <param name="Name">Their name when the change was read.</param>
public sealed record GoalRecordEntry(
    [property: Required] GoalEventKind Kind,
    Guid? SubjectId,
    string? Name,
    [property: Required] DateTime At);

/// <summary>A member a goal names, by their name when it was read.</summary>
public sealed record GoalPerson([property: Required] Guid SubjectId, string? Name);

/// <summary>One step of a goal's chain.</summary>
/// <param name="ReachedAt">When the step was first reached; null when it never was, or the reader cannot check its fact.</param>
public sealed record GoalStep(
    [property: Required] Guid GoalId,
    [property: Required] GoalComparison Comparison,
    [property: Required] double Value,
    [property: Required] GoalState State,
    DateTime? AgreedAt,
    DateTime? EndedAt,
    DateTime? ReachedAt);

/// <summary>A goal, its record, its chain of steps, and its progress for the reader.</summary>
/// <param name="Unit">The unit of <see cref="Value"/>: the fact's own, mg/dL for glucose; null for a fact without one.</param>
/// <param name="ReachedAt">When the daily judging first found it met; null when it never has, or the reader cannot check its fact.</param>
/// <param name="Record">Who set, proposed, agreed to, declined, reached and retired it, newest first.</param>
/// <param name="Steps">The goals this one follows and the goal itself, the first step first.</param>
/// <param name="Progress">For an active or proposed goal the reader can check; else null.</param>
/// <param name="Uncheckable">Why the reader cannot check the goal's fact, and so gets no progress and no reached entry.</param>
/// <param name="MissingScope">The scope the reader lacks, when <see cref="Uncheckable"/> is a missing scope.</param>
public sealed record GoalView(
    [property: Required] Guid Id,
    [property: Required] string Dataset,
    [property: Required] string Field,
    [property: Required] int Days,
    [property: Required] GoalComparison Comparison,
    [property: Required] double Value,
    string? Unit,
    DateOnly? DueOn,
    [property: Required] GoalState State,
    Guid? PreviousGoalId,
    GoalPerson? ProposedBy,
    GoalPerson? AgreedBy,
    DateTime? AgreedAt,
    DateTime? EndedAt,
    [property: Required] DateTime CreatedAt,
    DateTime? ReachedAt,
    [property: Required] IReadOnlyList<GoalRecordEntry> Record,
    [property: Required] IReadOnlyList<GoalStep> Steps,
    GoalProgress? Progress,
    GoalUncheckableReason? Uncheckable,
    string? MissingScope);

/// <summary>The person's goals for the reader, oldest first, and the writes the reader may make.</summary>
/// <param name="CanSet">The reader is an owner holding <c>goals.write</c>: they set, accept, decline and retire goals.</param>
/// <param name="CanPropose">The reader holds <c>goals.write</c> but is not an owner: a goal they write waits for an owner.</param>
public sealed record GoalsResponse(
    [property: Required] IReadOnlyList<GoalView> Goals,
    [property: Required] bool CanSet,
    [property: Required] bool CanPropose);

/// <summary>Goals and their judgings as the API returns them.</summary>
internal static class GoalViews
{
    /// <summary>
    /// <paramref name="goal"/> as <paramref name="all"/> (every goal of the site) and <paramref name="judging"/> (its
    /// judging for the reader) show it. A reader who cannot check the fact gets no progress, and neither the reached
    /// entries nor any reached date, since a reached date is a judgement of the fact over history.
    /// </summary>
    public static GoalView Of(Goal goal, GoalJudging judging, IReadOnlyDictionary<Guid, Goal> all)
    {
        var events = judging.CanCheck ? goal.Events : [.. goal.Events.Where(e => e.Kind != GoalEventKind.Reached)];
        return new GoalView(
            goal.Id,
            goal.Dataset,
            goal.Field,
            goal.Days,
            goal.Comparison,
            goal.Value,
            judging.Condition?.Field.Unit,
            goal.DueOn,
            goal.State,
            goal.PreviousGoalId,
            PersonOf(goal.ProposedBy, goal.Events),
            PersonOf(goal.AgreedBy, goal.Events),
            goal.AgreedAt,
            goal.EndedAt,
            goal.CreatedAt,
            judging.CanCheck ? goal.ReachedAt : null,
            [.. events.Reverse().Select(e => new GoalRecordEntry(e.Kind, e.SubjectId, e.SubjectName, e.At))],
            StepsOf(goal, all, judging.CanCheck),
            ProgressOf(goal, judging),
            judging.Uncheckable,
            judging.MissingScope);
    }

    /// <summary>The goal's progress: null unless both periods were judged.</summary>
    internal static GoalProgress? ProgressOf(Goal goal, GoalJudging judging)
    {
        if (judging is not { Judgement: { } now, Previous: { } before } || now.Window is not { } window || before.Window is not { } previousWindow)
            return null;

        return new GoalProgress(
            OutcomeOf(now.Outcome),
            now.Matches,
            now.Value,
            now.Value - goal.Value,
            before.Value,
            now.Value - before.Value,
            PeriodOf(window),
            PeriodOf(previousWindow),
            now.Coverage,
            now.Bound is { } bound ? new GoalOwnRange(bound.Low, bound.High, bound.VariesOverDay) : null);
    }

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
                step.Id, step.Comparison, step.Value, step.State, step.AgreedAt, step.EndedAt, canCheck ? step.ReachedAt : null));
        }
        steps.Reverse();
        return steps;
    }
}
