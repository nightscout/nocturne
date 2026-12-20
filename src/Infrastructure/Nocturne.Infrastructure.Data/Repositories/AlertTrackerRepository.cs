using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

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
                RenotifyFrom = db.AlertExcursions
                    .Where(e => e.Id == s.ActiveExcursionId)
                    .Select(e => e.RenotifyFrom)
                    .FirstOrDefault(),
            })
            .FirstOrDefaultAsync(ct);

        if (row == null)
            return null;
        var state = MapTrackerState(row.State);
        state.RenotifyFrom = row.RenotifyFrom;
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
        DateTime? silencedAt,
        DateTime? renotifyFrom,
        CancellationToken ct = default)
    {
        var excursion = new AlertExcursionEntity
        {
            Id = Guid.CreateVersion7(),
            AlertRuleId = alertRuleId,
            StartedAt = startedAt,
            OpenedOwedAt = startedAt,
            SilencedAt = silencedAt,
            RenotifyFrom = renotifyFrom,
        };

        await using var lease = await OpenAsync(ct);
        lease.Context.AlertExcursions.Add(excursion);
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

    /// <summary>
    /// Clear the hysteresis timestamp on an excursion (when resuming from hysteresis).
    /// </summary>
    /// <param name="excursionId">The unique identifier of the excursion.</param>
    /// <param name="renotifyFrom">When the excursion may notify again, or null for no wait.</param>
    /// <param name="ct">The cancellation token.</param>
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
            token => work(bound, token), standsWithoutCheck, ReadUnderLock, ct), ct);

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
            or AlertConditionNotTrueEntity;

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
