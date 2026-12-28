using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Goals;

/// <summary>How a goal compares the person's figure with its value. Both include the value.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GoalComparison>))]
public enum GoalComparison
{
    AtLeast,

    AtMost,
}

/// <summary>Where a goal is in its life.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GoalState>))]
public enum GoalState
{
    /// <summary>Proposed by a member who is not an owner; waits for an owner to accept or decline it.</summary>
    Proposed,

    /// <summary>In force. Stays active after it is first reached, until a next step replaces it or an owner retires it.</summary>
    Active,

    /// <summary>Replaced by a next step after it was reached.</summary>
    Reached,

    /// <summary>Retired by an owner, or replaced by a next step before it was reached.</summary>
    Retired,

    /// <summary>An owner declined the proposal.</summary>
    Declined,

    /// <summary>
    /// Replaced by a next step, as a reader who cannot check the goal's fact sees a goal that is <see cref="Reached"/>, or
    /// <see cref="Retired"/> by a replacement: which of the two it is, is a judgement of the fact. Never stored.
    /// </summary>
    Replaced,
}

/// <summary>One entry of a goal's record.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GoalEventKind>))]
public enum GoalEventKind
{
    /// <summary>An owner set the goal, in force at once.</summary>
    Set,

    Proposed,

    /// <summary>An owner accepted the proposal.</summary>
    Agreed,

    Declined,

    /// <summary>The daily judging found the goal met for the first time. Recorded by the system, with no subject.</summary>
    Reached,

    /// <summary>An owner retired the goal.</summary>
    Retired,

    /// <summary>
    /// An owner set or accepted a next step, which replaced the goal. Recorded the same way whether or not the goal was
    /// reached, so the record does not say which.
    /// </summary>
    Replaced,
}

/// <summary>One entry of a goal's record: what happened, who did it (null for the system) and when.</summary>
public sealed record GoalEvent(GoalEventKind Kind, Guid? SubjectId, string? SubjectName, DateTime At);

/// <summary>
/// A goal on a person's site: a period fact of the reports engine over the last <see cref="Days"/> days, compared with
/// <see cref="Value"/>.
/// </summary>
/// <param name="Value">In the fact's own unit; a glucose value is in mg/dL.</param>
/// <param name="PreviousGoalId">The goal this one is the next step of.</param>
/// <param name="Events">The goal's record, oldest first.</param>
public sealed record Goal(
    Guid Id,
    string Dataset,
    string Field,
    int Days,
    GoalComparison Comparison,
    double Value,
    DateOnly? DueOn,
    GoalState State,
    Guid? PreviousGoalId,
    Guid? ProposedBy,
    Guid? AgreedBy,
    DateTime? AgreedAt,
    DateTime? EndedAt,
    DateTime CreatedAt,
    IReadOnlyList<GoalEvent> Events)
{
    /// <summary>When the daily judging first found the goal met; null when it never has.</summary>
    public DateTime? ReachedAt => Events.FirstOrDefault(e => e.Kind == GoalEventKind.Reached)?.At;
}

/// <summary>A goal as it is set or proposed, checked against the reports engine.</summary>
public sealed record GoalDraft(
    string Dataset,
    string Field,
    int Days,
    GoalComparison Comparison,
    double Value,
    DateOnly? DueOn,
    Guid? PreviousGoalId);

/// <summary>What a write of a goal found.</summary>
public enum GoalChange
{
    /// <summary>The goal was written.</summary>
    Changed,

    /// <summary>The site holds no such goal, or no such goal to follow.</summary>
    NotFound,

    /// <summary>The goal is not in the state the write needs: only a proposal is accepted or declined, only an active goal retired.</summary>
    WrongState,

    /// <summary>The fact already has an active goal, and the goal is not a next step of it.</summary>
    ActiveForFact,

    /// <summary>The goal is a next step of a goal that is no longer active.</summary>
    PredecessorReplaced,

    /// <summary>The goal is a next step of a goal that is still a proposal, so was never in force.</summary>
    PredecessorProposed,

    /// <summary>A next step names a fact other than the goal it follows.</summary>
    OtherFact,

    /// <summary>The member already has <see cref="GoalLimits.MaxOpenProposals"/> proposals that no owner answered.</summary>
    TooManyProposals,
}

/// <summary>A write of a goal, and the goal as written when <see cref="Change"/> is changed.</summary>
public sealed record GoalWrite(GoalChange Change, Goal? Goal)
{
    public static GoalWrite Refused(GoalChange change) => new(change, null);
}

public static class GoalLimits
{
    /// <summary>The fewest days a goal covers.</summary>
    public const int MinDays = 1;

    /// <summary>The most days a goal covers: the longest range a report reads.</summary>
    public const int MaxDays = 90;

    /// <summary>
    /// The most proposals of one member that wait for an owner. Every read of the goals reads each of them, and a
    /// person has a few goals in force at a time.
    /// </summary>
    public const int MaxOpenProposals = 20;
}
