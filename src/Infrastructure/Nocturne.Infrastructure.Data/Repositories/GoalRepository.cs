using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Models.Goals;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.EntityConfigurations;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary><see cref="IGoalRepository"/>, one context per call, each the scope's tenant reader.</summary>
public sealed class GoalRepository(INocturneDbContextFactory contexts) : IGoalRepository
{
    /// <summary>The advisory lock class every goal write holds per tenant from its first read to its commit.</summary>
    internal const int TenantLockClass = 0x4E47_4F4C;

    public async Task<IReadOnlyList<Goal>> GetAllAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        var rows = await db.Goals.AsNoTracking()
            .Include(g => g.Events)
            .OrderBy(g => g.CreatedAt).ThenBy(g => g.Id)
            .ToListAsync(ct);
        var names = await NamesAsync(db, rows.SelectMany(r => r.Events), ct);
        return [.. rows.Select(r => ToModel(r, names))];
    }

    public async Task<Goal?> GetAsync(Guid goalId, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.Goals.AnyAsync(g => g.Id == goalId, ct) ? await ReadAsync(db, goalId, ct) : null;
    }

    public Task<GoalWrite> CreateAsync(GoalDraft draft, Guid subjectId, bool byOwner, DateTime now, CancellationToken ct) =>
        WriteAsync(async db =>
        {
            GoalEntity? previous = null;
            if (draft.PreviousGoalId is { } previousId)
            {
                previous = await db.Goals.FirstOrDefaultAsync(g => g.Id == previousId, ct);
                if (previous is null)
                    return GoalWrite.Refused(GoalChange.NotFound);
                if (previous.Dataset != draft.Dataset || previous.Field != draft.Field)
                    return GoalWrite.Refused(GoalChange.OtherFact);
                if (previous.State == GoalEntity.Proposed)
                    return GoalWrite.Refused(GoalChange.PredecessorProposed);
                if (previous.State != GoalEntity.Active)
                    return GoalWrite.Refused(GoalChange.PredecessorReplaced);
            }
            else if (await HasActiveAsync(db, draft.Dataset, draft.Field, ct))
            {
                return GoalWrite.Refused(GoalChange.ActiveForFact);
            }

            if (!byOwner
                && await db.Goals.CountAsync(g => g.ProposedBy == subjectId && g.State == GoalEntity.Proposed, ct) >= GoalLimits.MaxOpenProposals)
                return GoalWrite.Refused(GoalChange.TooManyProposals);

            if (byOwner && previous is not null)
                await ReplaceAsync(db, previous, subjectId, now, ct);

            var goal = new GoalEntity
            {
                Id = Guid.CreateVersion7(),
                Dataset = draft.Dataset,
                Field = draft.Field,
                Days = draft.Days,
                Comparison = GoalColumns.Of(draft.Comparison),
                Value = draft.Value,
                DueOn = draft.DueOn,
                State = byOwner ? GoalEntity.Active : GoalEntity.Proposed,
                PreviousGoalId = draft.PreviousGoalId,
                ProposedBy = subjectId,
                AgreedBy = byOwner ? subjectId : null,
                AgreedAt = byOwner ? now : null,
            };
            db.Goals.Add(goal);
            AddEvent(db, goal, byOwner ? GoalEventKind.Set : GoalEventKind.Proposed, subjectId, now);
            await db.SaveChangesAsync(ct);
            return new GoalWrite(GoalChange.Changed, await ReadAsync(db, goal.Id, ct));
        }, ct);

    public Task<GoalWrite> AcceptAsync(Guid goalId, Guid subjectId, DateTime now, CancellationToken ct) =>
        WriteAsync(async db =>
        {
            var goal = await db.Goals.FirstOrDefaultAsync(g => g.Id == goalId, ct);
            if (goal is null)
                return GoalWrite.Refused(GoalChange.NotFound);
            if (goal.State != GoalEntity.Proposed)
                return GoalWrite.Refused(GoalChange.WrongState);

            if (goal.PreviousGoalId is { } previousId)
            {
                var previous = await db.Goals.FirstOrDefaultAsync(g => g.Id == previousId, ct);
                if (previous is not { State: GoalEntity.Active })
                    return GoalWrite.Refused(GoalChange.PredecessorReplaced);
                await ReplaceAsync(db, previous, subjectId, now, ct);
            }
            else if (await HasActiveAsync(db, goal.Dataset, goal.Field, ct))
            {
                return GoalWrite.Refused(GoalChange.ActiveForFact);
            }

            goal.State = GoalEntity.Active;
            goal.AgreedBy = subjectId;
            goal.AgreedAt = now;
            AddEvent(db, goal, GoalEventKind.Agreed, subjectId, now);
            await db.SaveChangesAsync(ct);
            return new GoalWrite(GoalChange.Changed, await ReadAsync(db, goal.Id, ct));
        }, ct);

    public Task<GoalWrite> DeclineAsync(Guid goalId, Guid subjectId, DateTime now, CancellationToken ct) =>
        EndAsync(goalId, GoalEntity.Proposed, GoalEntity.Declined, GoalEventKind.Declined, subjectId, now, ct);

    public Task<GoalWrite> RetireAsync(Guid goalId, Guid subjectId, DateTime now, CancellationToken ct) =>
        EndAsync(goalId, GoalEntity.Active, GoalEntity.Retired, GoalEventKind.Retired, subjectId, now, ct);

    public async Task<bool> RecordReachedAsync(Guid goalId, DateTime at, CancellationToken ct)
    {
        var write = await WriteAsync(async db =>
        {
            var reached = await db.Goals.AnyAsync(
                g => g.Id == goalId && g.State == GoalEntity.Active && !g.Events.Any(e => e.Kind == GoalEventEntity.Reached), ct);
            if (!reached)
                return GoalWrite.Refused(GoalChange.WrongState);

            db.GoalEvents.Add(new GoalEventEntity
            {
                Id = Guid.CreateVersion7(),
                GoalId = goalId,
                Kind = GoalEventEntity.Reached,
                OccurredAt = at,
            });
            await db.SaveChangesAsync(ct);
            return new GoalWrite(GoalChange.Changed, null);
        }, ct);
        return write.Change == GoalChange.Changed;
    }

    public async Task<int> RemoveProposalsAsync(IReadOnlyCollection<Guid> goalIds, DateTime now, CancellationToken ct)
    {
        if (goalIds.Count == 0)
            return 0;

        var ids = goalIds.ToArray();
        var removed = 0;
        await WriteAsync(async db =>
        {
            var proposals = await db.Goals.Where(g => ids.Contains(g.Id) && g.State == GoalEntity.Proposed).ToListAsync(ct);
            foreach (var proposal in proposals)
                proposal.DeletedAt = now;
            await db.SaveChangesAsync(ct);
            removed = proposals.Count;
            return new GoalWrite(GoalChange.Changed, null);
        }, ct);
        return removed;
    }

    private Task<GoalWrite> EndAsync(
        Guid goalId, string from, string to, GoalEventKind kind, Guid subjectId, DateTime now, CancellationToken ct) =>
        WriteAsync(async db =>
        {
            var goal = await db.Goals.FirstOrDefaultAsync(g => g.Id == goalId, ct);
            if (goal is null)
                return GoalWrite.Refused(GoalChange.NotFound);
            if (goal.State != from)
                return GoalWrite.Refused(GoalChange.WrongState);

            goal.State = to;
            goal.EndedAt = now;
            AddEvent(db, goal, kind, subjectId, now);
            await db.SaveChangesAsync(ct);
            return new GoalWrite(GoalChange.Changed, await ReadAsync(db, goal.Id, ct));
        }, ct);

    /// <summary>Runs <paramref name="write"/> in a transaction that holds the tenant's goal lock first.</summary>
    private async Task<GoalWrite> WriteAsync(Func<NocturneDbContext, Task<GoalWrite>> write, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionAsync(async token =>
        {
            await db.LockForTransactionAsync(TenantLockClass, db.TenantId, token);
            return await write(db);
        }, detachBeforeEachAttempt: entity => entity is GoalEntity or GoalEventEntity, ct: ct);
    }

    /// <summary>
    /// Ends <paramref name="previous"/>, which a next step <paramref name="subjectId"/> set or accepted replaces: reached
    /// when it was ever reached, else retired. Its replaced event is the same either way, so only the state, which the
    /// API withholds from a reader who cannot check the fact, says which. Saved at once, so the next step's activation
    /// never meets it in the one-active-goal index.
    /// </summary>
    private static async Task ReplaceAsync(NocturneDbContext db, GoalEntity previous, Guid subjectId, DateTime now, CancellationToken ct)
    {
        var wasReached = await db.GoalEvents.AnyAsync(e => e.GoalId == previous.Id && e.Kind == GoalEventEntity.Reached, ct);
        previous.State = wasReached ? GoalEntity.Reached : GoalEntity.Retired;
        previous.EndedAt = now;
        AddEvent(db, previous, GoalEventKind.Replaced, subjectId, now);
        await db.SaveChangesAsync(ct);
    }

    private static Task<bool> HasActiveAsync(NocturneDbContext db, string dataset, string field, CancellationToken ct) =>
        db.Goals.AnyAsync(g => g.Dataset == dataset && g.Field == field && g.State == GoalEntity.Active, ct);

    private static void AddEvent(NocturneDbContext db, GoalEntity goal, GoalEventKind kind, Guid? subjectId, DateTime at) =>
        db.GoalEvents.Add(new GoalEventEntity
        {
            Id = Guid.CreateVersion7(),
            GoalId = goal.Id,
            Kind = GoalColumns.Of(kind),
            SubjectId = subjectId,
            OccurredAt = at,
        });

    private static async Task<Goal> ReadAsync(NocturneDbContext db, Guid goalId, CancellationToken ct)
    {
        var row = await db.Goals.AsNoTracking().Include(g => g.Events).FirstAsync(g => g.Id == goalId, ct);
        return ToModel(row, await NamesAsync(db, row.Events, ct));
    }

    private static async Task<IReadOnlyDictionary<Guid, string>> NamesAsync(
        NocturneDbContext db, IEnumerable<GoalEventEntity> events, CancellationToken ct)
    {
        var ids = events.Select(e => e.SubjectId).OfType<Guid>().Distinct().ToList();
        return ids.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Subjects.AsNoTracking().Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name, ct);
    }

    private static Goal ToModel(GoalEntity row, IReadOnlyDictionary<Guid, string> names) => new(
        row.Id,
        row.Dataset,
        row.Field,
        row.Days,
        GoalColumns.ComparisonOf(row.Comparison),
        row.Value,
        row.DueOn,
        GoalColumns.StateOf(row.State),
        row.PreviousGoalId,
        row.ProposedBy,
        row.AgreedBy,
        row.AgreedAt,
        row.EndedAt,
        row.CreatedAt,
        [.. row.Events
            .OrderBy(e => e.OccurredAt).ThenBy(e => e.Id)
            .Select(e => new GoalEvent(
                GoalColumns.KindOf(e.Kind),
                e.SubjectId,
                e.SubjectId is { } id ? names.GetValueOrDefault(id) : null,
                e.OccurredAt))]);
}
