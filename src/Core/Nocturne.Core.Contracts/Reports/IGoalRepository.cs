using Nocturne.Core.Models.Goals;

namespace Nocturne.Core.Contracts.Reports;

/// <summary>
/// The goals of the scope's tenant, and their records. Every write runs under one lock per tenant, so the
/// one-active-goal-per-fact check and the move of a goal's predecessor see every other write of the site.
/// Who may make each write is the caller's to decide.
/// </summary>
public interface IGoalRepository
{
    /// <summary>Every goal of the site, oldest first, each with its record.</summary>
    Task<IReadOnlyList<Goal>> GetAllAsync(CancellationToken ct);

    /// <summary>One goal of the site with its record; null when the site holds none by that id.</summary>
    Task<Goal?> GetAsync(Guid goalId, CancellationToken ct);

    /// <summary>
    /// Adds a goal by <paramref name="subjectId"/>: active at once, with a set event, when <paramref name="byOwner"/>;
    /// else proposed, with a proposed event. A goal that follows another needs that goal active and on the same fact;
    /// one that follows none needs its fact to have no active goal. An owner's next step moves the goal it follows on
    /// (<see cref="AcceptAsync"/>).
    /// </summary>
    Task<GoalWrite> CreateAsync(GoalDraft draft, Guid subjectId, bool byOwner, DateTime now, CancellationToken ct);

    /// <summary>
    /// Puts a proposal in force for <paramref name="subjectId"/>, an owner. A next step moves the goal it follows to
    /// reached when that goal was ever reached, else to retired, with a replaced event that names the owner either way.
    /// </summary>
    Task<GoalWrite> AcceptAsync(Guid goalId, Guid subjectId, DateTime now, CancellationToken ct);

    /// <summary>Declines a proposal for <paramref name="subjectId"/>, an owner.</summary>
    Task<GoalWrite> DeclineAsync(Guid goalId, Guid subjectId, DateTime now, CancellationToken ct);

    /// <summary>Retires an active goal for <paramref name="subjectId"/>, an owner.</summary>
    Task<GoalWrite> RetireAsync(Guid goalId, Guid subjectId, DateTime now, CancellationToken ct);

    /// <summary>
    /// Records the goal's reached event, with no subject, when it is active and has none; whether it did. The goal
    /// stays active.
    /// </summary>
    Task<bool> RecordReachedAsync(Guid goalId, DateTime at, CancellationToken ct);

    /// <summary>
    /// Removes those of <paramref name="goalIds"/> that are proposals, as if never made: soft-deleted at
    /// <paramref name="now"/>, with no event. A goal that is not a proposal is left as it is. Its one caller is the demo
    /// visitor reset, which removes the proposals a visitor made rather than declining them, so the next visitor reads no
    /// decline that nobody made.
    /// </summary>
    /// <returns>How many it removed.</returns>
    Task<int> RemoveProposalsAsync(IReadOnlyCollection<Guid> goalIds, DateTime now, CancellationToken ct);
}
