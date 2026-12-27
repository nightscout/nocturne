using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// An excursion that is open, or whose opening or close owes work: <see cref="CloseOwedAt"/> is the
/// stamp of a close that does. One that is open and not <see cref="IsTracked"/> is not the active
/// excursion of its rule's tracker state, so no close of the rule ends it.
/// </summary>
public sealed record UnfinishedExcursion(Guid Id, bool IsOpen, bool IsTracked, bool OpeningOwed, DateTime? CloseOwedAt);

/// <summary>
/// Repository for alert tracker state and excursion persistence. Each call runs on its own context,
/// or on the caller's <see cref="DbUnitOfWork"/> when constructed over one.
/// Methods are virtual to allow mocking with CallBase in tests.
/// </summary>
/// <remarks>
/// An excursion opened or closed is announced (<see cref="IRecordChangePublisher"/>) as
/// <see cref="AlertExcursion"/>, naming no record, once committed: by
/// <see cref="ExecuteInTransactionAsync{T}"/> after the unit it opened commits, or by the owner of the
/// unit the repository was constructed over (<see cref="DbUnitOfWork.AnnounceAsync"/>).
/// </remarks>
public class AlertTrackerRepository : IAlertTrackerRepository
{
    private readonly INocturneDbContextFactory? _contexts;
    private readonly DbUnitOfWork? _unit;
    private readonly IRecordChangePublisher? _changes;

    /// <summary>A repository whose calls each open their own context.</summary>
    public AlertTrackerRepository(INocturneDbContextFactory contexts, IRecordChangePublisher? changes = null)
    {
        _contexts = contexts;
        _changes = changes;
        Timers = new ConditionTimerRepository(contexts);
    }

    /// <summary>A repository whose calls run on <paramref name="unit"/>, which the caller owns.</summary>
    public AlertTrackerRepository(DbUnitOfWork unit)
    {
        _unit = unit;
        Timers = new ConditionTimerRepository(unit);
    }

    private ValueTask<DbContextLease> OpenAsync(CancellationToken ct) => DbContextLease.OpenAsync(_unit, _contexts, ct);

    /// <inheritdoc/>
    public IConditionTimerStore Timers { get; }

    /// <summary>
    /// Get the tracker state for a specific alert rule.
    /// </summary>
    /// <param name="alertRuleId">The unique identifier of the alert rule.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The tracker state, or null if not found.</returns>
    public virtual async Task<AlertTrackerState?> GetTrackerStateAsync(
        Guid alertRuleId,
        CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var row = await db.AlertTrackerState
            .Where(s => s.AlertRuleId == alertRuleId)
            .Select(s => new
            {
                State = s,
                Excursion = db.AlertExcursions
                    .Where(e => e.Id == s.ActiveExcursionId)
                    .Select(e => new
                    {
                        e.RenotifyFrom,
                        e.AcknowledgedAt,
                        e.AcknowledgedBy,
                        e.AcknowledgementGivenAt,
                        e.WatchedUntil,
                        e.SilencedAt,
                        MutedAt = db.AlertExcursionMutes
                            .Where(m => m.AlertExcursionId == e.Id)
                            .Min(m => (DateTime?)m.CreatedAt),
                        SnoozedUntil = e.Instances
                            .Where(i => i.ResolvedAt == null && !i.IsTest)
                            .OrderBy(i => i.TriggeredAt)
                            .Select(i => i.SnoozedUntil)
                            .FirstOrDefault(),
                    })
                    .FirstOrDefault(),
                HeldBackBy = db.AlertHoldBacks
                    .Where(h => h.AlertRuleId == s.AlertRuleId && h.EndedAt == null)
                    .Select(h => h.HeldBackById)
                    .ToList(),
            })
            .FirstOrDefaultAsync(ct);

        if (row == null)
            return null;
        var state = MapTrackerState(row.State);
        state.HeldBackBy = row.HeldBackBy;
        if (row.Excursion is { } excursion)
        {
            state.RenotifyFrom = excursion.RenotifyFrom;
            // An acknowledgement the host made itself as it sent an info alert answers nothing.
            if (excursion.AcknowledgedBy != AlertExcursion.AutoAcknowledgedBy
                && (excursion.AcknowledgedAt ?? excursion.MutedAt) is { } answeredAt)
                state.Answer = new ExcursionAnswer(
                    answeredAt, excursion.AcknowledgedAt is not null, excursion.WatchedUntil,
                    excursion.SnoozedUntil, excursion.SilencedAt,
                    excursion.WatchedUntil is null ? null : excursion.AcknowledgementGivenAt);
        }
        return state;
    }

    /// <summary>
    /// Insert or update the tracker state for a rule.
    /// </summary>
    /// <param name="state">The tracker state to upsert.</param>
    /// <param name="ct">The cancellation token.</param>
    public virtual async Task UpsertTrackerStateAsync(
        AlertTrackerState state,
        CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var existing = await db.AlertTrackerState
            .FirstOrDefaultAsync(s => s.AlertRuleId == state.AlertRuleId, ct);

        if (existing == null)
        {
            db.AlertTrackerState.Add(new AlertTrackerStateEntity
            {
                AlertRuleId = state.AlertRuleId,
                State = state.State,
                ActiveExcursionId = state.ActiveExcursionId,
                UpdatedAt = state.UpdatedAt,
                HysteresisStartedAt = state.HysteresisStartedAt,
                AwaitingRearm = state.AwaitingRearm,
                NextChangeAt = state.NextChangeAt,
                NextChangeKnown = state.NextChangeKnown,
                NextChangeGlucose = state.NextChangeGlucose,
                HeldSince = state.HeldSince,
                HeldFacts = state.HeldFacts,
            });
        }
        else
        {
            existing.State = state.State;
            existing.ActiveExcursionId = state.ActiveExcursionId;
            existing.UpdatedAt = state.UpdatedAt;
            existing.HysteresisStartedAt = state.HysteresisStartedAt;
            existing.AwaitingRearm = state.AwaitingRearm;
            existing.NextChangeAt = state.NextChangeAt;
            existing.NextChangeKnown = state.NextChangeKnown;
            existing.NextChangeGlucose = state.NextChangeGlucose;
            existing.HeldSince = state.HeldSince;
            existing.HeldFacts = state.HeldFacts;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task RecordHoldBacksAsync(
        Guid alertRuleId,
        IReadOnlyCollection<Guid> heldBackBy,
        DateTime at,
        CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var open = db.AlertHoldBacks.Where(h => h.AlertRuleId == alertRuleId && h.EndedAt == null);
        await open.Where(h => !heldBackBy.Contains(h.HeldBackById))
            .ExecuteUpdateAsync(s => s.SetProperty(h => h.EndedAt, at), ct);

        var standing = await open.Select(h => h.HeldBackById).ToListAsync(ct);
        var starting = heldBackBy.Except(standing).ToList();
        if (starting.Count == 0)
            return;
        var names = await db.AlertRules
            .Where(r => starting.Contains(r.Id))
            .ToDictionaryAsync(r => r.Id, r => r.Name, ct);
        db.AlertHoldBacks.AddRange(starting.Select(id => new AlertHoldBackEntity
        {
            AlertRuleId = alertRuleId,
            HeldBackById = id,
            HeldBackByName = names.GetValueOrDefault(id, string.Empty),
            StartedAt = at,
        }));
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Get the alert rule configuration.
    /// </summary>
    /// <param name="alertRuleId">The unique identifier of the alert rule.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The alert rule, or null if not found or not readable (<see cref="AlertRuleMapper.IsReadable(AlertRuleEntity)"/>).</returns>
    public virtual async Task<AlertRule?> GetRuleAsync(
        Guid alertRuleId,
        CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        var entity = await lease.Context.AlertRules
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == alertRuleId, ct);

        return entity is null || !AlertRuleMapper.IsReadable(entity) ? null : MapAlertRule(entity);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> IsDisabledAsync(Guid alertRuleId, CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        return await lease.Context.AlertRules.AnyAsync(r => r.Id == alertRuleId && !r.IsEnabled, ct);
    }

    /// <inheritdoc/>
    public virtual async Task<AlertExcursion?> GetExcursionAsync(Guid excursionId, CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        var entity = await lease.Context.AlertExcursions
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == excursionId, ct);
        return entity is null ? null : MapAlertExcursion(entity);
    }

    /// <inheritdoc/>
    public virtual async Task<AlertExcursion> CreateExcursionAsync(
        Guid alertRuleId,
        DateTime startedAt,
        ExcursionSilence? silence,
        DateTime? renotifyFrom,
        CancellationToken ct = default)
    {
        var excursion = new AlertExcursionEntity
        {
            Id = Guid.CreateVersion7(),
            AlertRuleId = alertRuleId,
            StartedAt = startedAt,
            OpenedOwedAt = startedAt,
            SilencedAt = silence?.At,
            RenotifyFrom = renotifyFrom,
        };

        await using var lease = await OpenAsync(ct);
        lease.Context.AlertExcursions.Add(excursion);
        if (silence is not null)
            await AlertExcursionEventLog.AddSupersededAsync(
                lease.Context, excursion.Id, silence.At, silence.SupersededBy, ct);
        await lease.Context.SaveChangesAsync(ct);
        await lease.WroteAsync(_changes, typeof(AlertExcursion));
        return MapAlertExcursion(excursion);
    }

    /// <inheritdoc/>
    public virtual async Task CloseExcursionAsync(
        Guid excursionId,
        DateTime endedAt,
        CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        var excursion = await lease.Context.AlertExcursions
            .FirstOrDefaultAsync(e => e.Id == excursionId, ct);

        if (excursion != null)
        {
            excursion.EndedAt = endedAt;
            excursion.ClosedOwedAt = endedAt;
            await lease.Context.SaveChangesAsync(ct);
            await lease.WroteAsync(_changes, typeof(AlertExcursion));
        }
    }

    /// <summary>
    /// Record the start of hysteresis on an excursion.
    /// </summary>
    /// <param name="excursionId">The unique identifier of the excursion.</param>
    /// <param name="hysteresisStartedAt">The timestamp when hysteresis started.</param>
    /// <param name="ct">The cancellation token.</param>
    public virtual async Task SetHysteresisStartedAsync(
        Guid excursionId,
        DateTime hysteresisStartedAt,
        CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        var excursion = await lease.Context.AlertExcursions
            .FirstOrDefaultAsync(e => e.Id == excursionId, ct);

        if (excursion != null)
        {
            excursion.HysteresisStartedAt = hysteresisStartedAt;
            await lease.Context.SaveChangesAsync(ct);
        }
    }

    /// <inheritdoc/>
    public virtual async Task ClearHysteresisAsync(
        Guid excursionId,
        DateTime? renotifyFrom,
        CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        var excursion = await lease.Context.AlertExcursions
            .FirstOrDefaultAsync(e => e.Id == excursionId, ct);

        if (excursion != null)
        {
            excursion.HysteresisStartedAt = null;
            excursion.RenotifyFrom = renotifyFrom is { } from ? NocturneDbContext.AtStoredPrecision(from) : null;
            await lease.Context.SaveChangesAsync(ct);
        }
    }

    /// <summary>The excursion while it is open and holds the acknowledgement for everyone <paramref name="read"/> did, or none.</summary>
    private static IQueryable<AlertExcursionEntity> Answered(NocturneDbContext db, Guid excursionId, ExcursionAnswer read)
    {
        var acknowledgedAt = read.ForEveryone ? read.At : (DateTime?)null;
        return db.AlertExcursions.OfCondition()
            .Where(e => e.Id == excursionId && e.EndedAt == null && e.AcknowledgedAt == acknowledgedAt);
    }

    /// <inheritdoc/>
    public virtual async Task WatchExcursionAsync(
        Guid excursionId,
        ExcursionAnswer read,
        DateTime? watchedUntil,
        CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        var until = watchedUntil is { } at ? NocturneDbContext.AtStoredPrecision(at) : (DateTime?)null;
        await Answered(lease.Context, excursionId, read)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.WatchedUntil, until), ct);
    }

    /// <inheritdoc/>
    public virtual async Task<Guid?> EndAcknowledgementAsync(
        Guid excursionId,
        ExcursionAnswer read,
        DateTime endedAt,
        DateTime mutedBy,
        bool renotify,
        DateTime? renotifyFrom,
        CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var at = NocturneDbContext.AtStoredPrecision(endedAt);
        var from = renotifyFrom is { } clock ? NocturneDbContext.AtStoredPrecision(clock) : (DateTime?)null;

        // The mute the evaluation read as the answer ends whatever its age: a clock put back dates it ahead.
        var mutesEnd = !read.ForEveryone && read.At > mutedBy ? read.At : mutedBy;
        // A release decided while the alert was acknowledged sends nothing. Moving the silence's start makes
        // one that has not landed yet lose, so the next is decided on the alert as this leaves it.
        var silencedAt = read.SilencedSince is null ? (DateTime?)null : at;

        // Clearing the acknowledgement first holds the excursion's row, so no acknowledgement or close
        // lands between this check and the writes below.
        if (await Answered(db, excursionId, read)
                .Where(e => e.SilencedAt == read.SilencedSince
                            && e.Instances
                                .Where(i => i.ResolvedAt == null && !i.IsTest)
                                .OrderBy(i => i.TriggeredAt)
                                .Select(i => i.SnoozedUntil)
                                .FirstOrDefault() == read.SnoozedUntil
                            && (read.ForEveryone
                                || db.AlertExcursionMutes.Any(
                                    m => m.AlertExcursionId == e.Id && (m.GivenAt ?? m.CreatedAt) <= mutesEnd)))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.AcknowledgedAt, (DateTime?)null)
                    .SetProperty(e => e.AcknowledgedBy, (string?)null)
                    .SetProperty(e => e.AcknowledgedApp, (string?)null)
                    .SetProperty(e => e.AcknowledgementGivenAt, (DateTime?)null)
                    .SetProperty(e => e.WatchedUntil, (DateTime?)null)
                    .SetProperty(e => e.SilencedAt, silencedAt)
                    .SetProperty(e => e.RenotifyFrom, from), ct) == 0)
            return null;

        await db.AlertExcursionMutes
            .Where(m => m.AlertExcursionId == excursionId && (m.GivenAt ?? m.CreatedAt) <= mutesEnd)
            .ExecuteDeleteAsync(ct);
        await db.AlertExcursionEvents
            .Where(e => e.AlertExcursionId == excursionId && e.EndedAt == null
                        && (e.Kind == AlertExcursionEventKind.Acknowledged
                            || (e.Kind == AlertExcursionEventKind.Muted
                                && !db.AlertExcursionMutes.Any(
                                    m => m.AlertExcursionId == excursionId && m.SubjectId == e.ActorId))))
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.EndedAt, at), ct);

        var instances = db.AlertInstances.OfCondition()
            .Where(i => i.AlertExcursionId == excursionId && i.ResolvedAt == null);
        // An alert that members only muted was never acknowledged, so its escalation goes on from where it is.
        if (read.ForEveryone)
            await instances.ExecuteUpdateAsync(s => s
                .SetProperty(i => i.Status, "triggered")
                .SetProperty(i => i.RenotifyCount, 0)
                .SetProperty(i => i.RenotifyLevel, 0), ct);
        await lease.WroteAsync(_changes, typeof(AlertExcursion));
        if (!renotify)
            return null;

        await instances.ExecuteUpdateAsync(s => s
            .SetProperty(i => i.RenotifiedAt, at)
            .SetProperty(i => i.RenotifyCause, AlertRenotifyCauses.Gap)
            .SetProperty(i => i.SuppressionReason, (string?)null), ct);
        await db.AlertExcursions.OfCondition().Where(e => e.Id == excursionId && e.OpenedOwedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.OpenedOwedAt, at), ct);
        return await instances.OrderBy(i => i.TriggeredAt).Select(i => (Guid?)i.Id).FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// The rules' excursions that are open, or whose opening or close still owes work
    /// (<see cref="IAlertRepository.SettleTransitionAsync"/>), test fires and notices left out.
    /// </summary>
    public async Task<IReadOnlyList<UnfinishedExcursion>> GetUnfinishedExcursionsAsync(
        IReadOnlyCollection<Guid> alertRuleIds, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        return await db.AlertExcursions
            .AsNoTracking()
            .OfCondition()
            .Where(e => alertRuleIds.Contains(e.AlertRuleId)
                        && (e.EndedAt == null || e.OpenedOwedAt != null || e.ClosedOwedAt != null))
            .Select(e => new UnfinishedExcursion(
                e.Id, e.EndedAt == null, db.AlertTrackerState.Any(s => s.ActiveExcursionId == e.Id),
                e.OpenedOwedAt != null, e.ClosedOwedAt))
            .ToListAsync(ct);
    }

    private const int TransitionLockClass = 0x4E41_5254;

    /// <inheritdoc/>
    /// <remarks>See <see cref="AdvisoryLockExtensions"/>.</remarks>
    /// <exception cref="InvalidOperationException">
    /// The repository is not the one <see cref="ExecuteInTransactionAsync{T}"/> handed its work, or
    /// no transaction is open on its unit.
    /// </exception>
    public virtual Task LockRuleAsync(Guid alertRuleId, CancellationToken ct = default) =>
        _unit is null
            ? throw new InvalidOperationException("An advisory lock is taken inside a transaction")
            : _unit.Context.LockForTransactionAsync(TransitionLockClass, alertRuleId, ct);

    /// <inheritdoc/>
    /// <remarks>
    /// Runs as a <see cref="DbUnitOfWork"/>: this repository's own when it was constructed over one,
    /// else a new unit, and hands the work a repository over it. Opening the connection sets the
    /// tenant GUCs (TenantConnectionInterceptor), so every statement in the transaction runs under the
    /// context's tenant. Tracker state, excursions and timers are detached before each attempt even
    /// when tracked before the call, so the work reads them fresh under the rule's lock.
    /// </remarks>
    public virtual Task<T> ExecuteInTransactionAsync<T>(
        Func<IAlertTrackerRepository, CancellationToken, Task<T>> work,
        CancellationToken ct = default) =>
        CommitAsync((unit, bound) => unit.CommitAsync(
            token => work(bound, token), detachBeforeEachAttempt: ReadUnderLock, ct: ct), ct);

    /// <inheritdoc/>
    /// <remarks>
    /// Runs as <see cref="ExecuteInTransactionAsync{T}"/> does, judged by the transaction
    /// (<see cref="RetryingTransactionExtensions.ExecuteInTransactionJudgedByCommitAsync{T}"/>).
    /// </remarks>
    public virtual Task<T> ExecuteInTransactionJudgedByCommitAsync<T>(
        Func<IAlertTrackerRepository, CancellationToken, Task<T>> work,
        Func<T, bool> standsWithoutCheck,
        CancellationToken ct = default) =>
        CommitAsync((unit, bound) => unit.Context.ExecuteInTransactionJudgedByCommitAsync(
            token => work(bound, token), standsWithoutCheck, ReadUnderLock, ct: ct), ct);

    private async Task<T> CommitAsync<T>(
        Func<DbUnitOfWork, IAlertTrackerRepository, Task<T>> commit, CancellationToken ct)
    {
        if (_unit is not null)
            return await commit(_unit, this);

        await using var unit = await DbUnitOfWork.OpenAsync(_contexts!, ct);
        var result = await commit(unit, new AlertTrackerRepository(unit));
        await unit.AnnounceAsync(_changes);
        return result;
    }

    private static bool ReadUnderLock(object entity) =>
        entity is AlertTrackerStateEntity or AlertExcursionEntity or AlertConditionTimerEntity
            or AlertConditionNotTrueEntity or AlertHoldBackEntity;

    private static AlertTrackerState MapTrackerState(AlertTrackerStateEntity entity) => new()
    {
        AlertRuleId = entity.AlertRuleId,
        State = entity.State,
        ActiveExcursionId = entity.ActiveExcursionId,
        UpdatedAt = entity.UpdatedAt,
        HysteresisStartedAt = entity.HysteresisStartedAt,
        AwaitingRearm = entity.AwaitingRearm,
        NextChangeAt = entity.NextChangeAt,
        NextChangeKnown = entity.NextChangeKnown,
        NextChangeGlucose = entity.NextChangeGlucose,
        HeldSince = entity.HeldSince,
        HeldFacts = entity.HeldFacts,
    };

    private static AlertRule MapAlertRule(AlertRuleEntity entity) => new()
    {
        Id = entity.Id,
        Name = entity.Name,
        Description = entity.Description,
        ConditionType = entity.ConditionType,
        ConditionParams = entity.ConditionParams,
        Severity = entity.Severity,
        ClientConfiguration = entity.ClientConfiguration,
        IsEnabled = entity.IsEnabled,
        EnabledAt = entity.EnabledAt,
        SortOrder = entity.SortOrder,
        AutoResolveEnabled = entity.AutoResolveEnabled,
        AutoResolveParams = entity.AutoResolveParams,
        OnUnknown = entity.OnUnknown,
        GlucoseFreshnessMinutes = entity.GlucoseFreshnessMinutes,
        Renotify = Core.Models.Alerts.AlertRenotify.FromStored(entity.Renotify),
        CreatedAt = entity.CreatedAt,
        UpdatedAt = entity.UpdatedAt,
    };

    private static AlertExcursion MapAlertExcursion(AlertExcursionEntity entity) => new()
    {
        Id = entity.Id,
        AlertRuleId = entity.AlertRuleId,
        StartedAt = entity.StartedAt,
        EndedAt = entity.EndedAt,
        AcknowledgedAt = entity.AcknowledgedAt,
        AcknowledgedBy = entity.AcknowledgedBy,
        HysteresisStartedAt = entity.HysteresisStartedAt,
    };
}
