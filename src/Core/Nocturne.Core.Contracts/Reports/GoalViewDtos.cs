using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Goals;
using Nocturne.Core.Models.Identity;

namespace Nocturne.Core.Contracts.Reports;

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

/// <summary>Why a reader cannot put a goal in force.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GoalAcceptRefusal>))]
public enum GoalAcceptRefusal
{
    /// <summary>The goal is not a proposal.</summary>
    NotProposed,

    /// <summary>The goal it is the next step of is no longer in force.</summary>
    PredecessorReplaced,

    /// <summary>It follows no goal, and its fact now has a goal in force.</summary>
    FactHasActiveGoal,

    /// <summary>An owner could accept it, and the reader does not act as one.</summary>
    NotOwner,
}

/// <summary>Why a reader cannot set a goal, and can at most propose one.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GoalSetRefusal>))]
public enum GoalSetRefusal
{
    /// <summary>The reader does not hold <c>goals.write</c>.</summary>
    NoWriteAccess,

    /// <summary>The reader is not an owner of the site.</summary>
    NotOwner,

    /// <summary>
    /// The reader is an owner, on a delegated credential that does not hold full access: they set goals from a sign-in
    /// session.
    /// </summary>
    OwnerNeedsOwnSession,
}

/// <summary>A range of time a figure was read over.</summary>
public sealed record GoalPeriod([property: Required] DateTimeOffset From, [property: Required] DateTimeOffset To);

/// <summary>
/// The glucose a goal's fact counts, in mg/dL: a null <see cref="Low"/> counts every value below <see cref="High"/>, a
/// null <see cref="High"/> every value above <see cref="Low"/>.
/// </summary>
/// <param name="Low">The lower bound; null when there is none.</param>
/// <param name="High">The upper bound; null when there is none.</param>
/// <param name="VariesOverDay">The person's own range changes over the day, so its bounds are its widest edges.</param>
public sealed record GoalRange(double? Low, double? High, [property: Required] bool VariesOverDay);

/// <summary>The person's own target range an own-range figure was measured against, in mg/dL.</summary>
/// <param name="Low">The lower edge of the range.</param>
/// <param name="High">The upper edge of the range.</param>
/// <param name="VariesOverDay">The range changes over the day, so its low and high are its widest edges.</param>
public sealed record GoalOwnRange(
    [property: Required] double Low,
    [property: Required] double High,
    [property: Required] bool VariesOverDay);

/// <summary>A goal's figure now and over the period before, and how it stands against the goal.</summary>
/// <param name="Outcome">What the judgement of <see cref="Period"/> found.</param>
/// <param name="Met">Whether the figure meets the goal; for too little data, whether the data there is meets it.</param>
/// <param name="Value">The figure over <see cref="Period"/>, in the fact's unit; null when there is none.</param>
/// <param name="Distance">The figure less the goal's value, in the fact's unit; null when there is no figure.</param>
/// <param name="PreviousValue">The figure over <see cref="PreviousPeriod"/>, the same number of days before.</param>
/// <param name="Change">
/// The figure less the previous one; null when either is missing, or when <see cref="PreviousOutcome"/> is neither met
/// nor not met, since a previous period with too little data gives no figure to change from.
/// </param>
/// <param name="Period">The days the goal is judged over now.</param>
/// <param name="PreviousPeriod">The period just before <see cref="Period"/>.</param>
/// <param name="Coverage">For a fact with a coverage field, the percent of the period the data covers.</param>
/// <param name="OwnRange">
/// The person's own range the figure was measured against; null for a figure measured against none.
/// </param>
/// <param name="PreviousOutcome">What the judgement of <see cref="PreviousPeriod"/> found.</param>
/// <param name="PreviousCoverage">For a fact with a coverage field, the percent of the previous period the data covers.</param>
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
    GoalOwnRange? OwnRange,
    [property: Required] GoalOutcome PreviousOutcome,
    double? PreviousCoverage);

/// <summary>One entry of a goal's record.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="SubjectId">
/// Who made the change; null for the system (a reached entry), and when their account was deleted. A member removed from
/// the site stays named.
/// </param>
/// <param name="Name">Their name when the change was read.</param>
/// <param name="At">When it happened.</param>
public sealed record GoalRecordEntry(
    [property: Required] GoalEventKind Kind,
    Guid? SubjectId,
    string? Name,
    [property: Required] DateTime At);

/// <summary>A member a goal names, by their name when it was read.</summary>
public sealed record GoalPerson([property: Required] Guid SubjectId, string? Name);

/// <summary>One step of a goal's chain.</summary>
/// <param name="GoalId">The goal that is this step.</param>
/// <param name="Comparison">Whether the figure had to be at least or at most <see cref="Value"/>.</param>
/// <param name="Value">The value to reach, in the fact's unit.</param>
/// <param name="State">Its state, limited for the reader as <see cref="GoalView.State"/> is.</param>
/// <param name="AgreedAt">When an owner put the step in force; null when none has.</param>
/// <param name="EndedAt">When it was replaced, retired or declined; null when it was not.</param>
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
/// <param name="Glucose">What <see cref="Value"/> measures in glucose, so a reader sees it in their own unit.</param>
/// <param name="ReachedAt">When the daily judging first found it met; null when it never has, or the reader cannot check its fact.</param>
/// <param name="State">
/// Its state. For a reader who cannot check its fact, a goal reached or retired by a next step is replaced, since which
/// of the two it is, is a judgement of the fact.
/// </param>
/// <param name="Record">Who set, proposed, agreed to, declined, retired and replaced it, and when it was reached, newest first.</param>
/// <param name="Steps">The goals this one follows and the goal itself, the first step first.</param>
/// <param name="Progress">For an active or proposed goal the reader can check; else null.</param>
/// <param name="Uncheckable">Why the reader cannot check the goal's fact, and so gets no progress and no reached entry.</param>
/// <param name="MissingScope">The scope the reader lacks, when <see cref="Uncheckable"/> is a missing scope.</param>
/// <param name="CanAccept">Whether the reader may put the goal in force now: <see cref="CannotAccept"/> is null.</param>
/// <param name="Label">The fact's label; the stored field name for a fact the engine no longer has.</param>
/// <param name="Color">The fact's colour; null for a fact with none.</param>
/// <param name="ScaleMax">
/// The top of the pin's bar, in <see cref="Unit"/>; a figure above it draws at the top. Null for a fact the engine no
/// longer has.
/// </param>
/// <param name="Range">
/// The glucose the fact counts: the consensus bounds the engine judges with, or the person's own range as the judging read
/// it. Null for a fact that counts no range, and for an own-range fact that was not judged for the reader.
/// </param>
/// <param name="Overdue">
/// The goal is in force and its due date is before today on the person's calendar. It says nothing of whether the goal
/// is met: <see cref="Progress"/> does.
/// </param>
/// <param name="CannotAccept">
/// Why the reader cannot put the goal in force; null when they can. What keeps an owner from it comes before the reader
/// not being one: the goal is not a proposal, it is a next step of a goal no longer active, or it follows none on a fact
/// that now has an active goal. An owner may still decline it.
/// </param>
/// <param name="Id">Names the goal in every request about it.</param>
/// <param name="Dataset">The dataset of the reports engine that holds the goal's fact.</param>
/// <param name="Field">The field of <see cref="Dataset"/> that is the fact.</param>
/// <param name="Days">How many of the last days the fact is read over.</param>
/// <param name="Comparison">Whether the figure has to be at least or at most <see cref="Value"/>.</param>
/// <param name="Value">The value to reach, in <see cref="Unit"/>.</param>
/// <param name="DueOn">The day to reach it by, on the person's calendar; null for a goal without one.</param>
/// <param name="PreviousGoalId">The goal this one is the next step of; null when it follows none.</param>
/// <param name="ProposedBy">Who made the goal, an owner who set it at once included.</param>
/// <param name="AgreedBy">The owner who put it in force; null when none has.</param>
/// <param name="AgreedAt">When it was put in force; null when it was not.</param>
/// <param name="EndedAt">When it was replaced, retired or declined; null when it was not.</param>
/// <param name="CreatedAt">When it was set or proposed.</param>
public sealed record GoalView(
    [property: Required] Guid Id,
    [property: Required] string Dataset,
    [property: Required] string Field,
    [property: Required] int Days,
    [property: Required] GoalComparison Comparison,
    [property: Required] double Value,
    string? Unit,
    [property: Required] FlagFactGlucose Glucose,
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
    string? MissingScope,
    [property: Required] bool CanAccept,
    [property: Required] string Label,
    ChartColor? Color,
    double? ScaleMax,
    GoalRange? Range,
    [property: Required] bool Overdue,
    GoalAcceptRefusal? CannotAccept = null);
