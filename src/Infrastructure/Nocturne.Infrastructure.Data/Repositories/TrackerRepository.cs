using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Abstractions;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// PostgreSQL repository for Tracker operations (definitions, instances, presets). Each call runs
/// on its own context, or on the caller's <see cref="DbUnitOfWork"/> when constructed over one.
/// </summary>
/// <remarks>
/// A committed write of a definition or an instance is announced (<see cref="IRecordChangePublisher"/>)
/// as <see cref="TrackerDefinition"/> or <see cref="TrackerInstance"/>, naming no record; one on a unit is
/// announced by the unit's owner after its commit (<see cref="DbUnitOfWork.AnnounceAsync"/>). Thresholds,
/// presets and an instance's acknowledgement are not announced: no alert fact reads them.
/// </remarks>
public class TrackerRepository : ITrackerRepository, ITrackerConsumableLock
{
    private readonly INocturneDbContextFactory? _contexts;
    private readonly DbUnitOfWork? _unit;
    private readonly TimeProvider _time;
    private readonly IRecordChangePublisher? _changes;

    /// <summary>A repository whose calls each open their own context.</summary>
    public TrackerRepository(
        INocturneDbContextFactory contexts, TimeProvider timeProvider, IRecordChangePublisher? changes = null)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _time = timeProvider;
        _changes = changes;
    }

    /// <summary>A repository whose calls run on <paramref name="unit"/>, which the caller owns.</summary>
    public TrackerRepository(DbUnitOfWork unit, TimeProvider timeProvider)
    {
        _unit = unit;
        _time = timeProvider;
    }

    private ValueTask<DbContextLease> OpenAsync(CancellationToken ct) => DbContextLease.OpenAsync(_unit, _contexts, ct);

    private static IQueryable<TrackerInstanceEntity> Runs(NocturneDbContext db) =>
        db.TrackerInstances.AsNoTracking()
            .Include(i => i.Definition).ThenInclude(d => d.NotificationThresholds);

    private static IReadOnlyList<TrackerInstance> ToDomain(IEnumerable<TrackerInstanceEntity> rows) =>
        [.. rows.Select(TrackerMapper.ToDomain)];

    #region Definitions

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<TrackerDefinition>> GetAllDefinitionsAsync(
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var rows = await lease.Context
            .TrackerDefinitions.AsNoTracking()
            .Include(d => d.NotificationThresholds)
            .OrderBy(d => d.Name)
            .ToListAsync(cancellationToken);
        return [.. rows.Select(TrackerMapper.ToDomain)];
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<TrackerDefinition>> GetDefinitionsByCategoryAsync(
        TrackerCategory category,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var rows = await lease.Context
            .TrackerDefinitions.AsNoTracking()
            .Include(d => d.NotificationThresholds)
            .Where(d => d.Category == category)
            .OrderBy(d => d.Name)
            .ToListAsync(cancellationToken);
        return [.. rows.Select(TrackerMapper.ToDomain)];
    }

    /// <inheritdoc />
    public virtual async Task<TrackerDefinition?> GetDefinitionByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var row = await lease.Context
            .TrackerDefinitions.AsNoTracking()
            .Include(d => d.NotificationThresholds)
            .FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        return row is null ? null : TrackerMapper.ToDomain(row);
    }

    /// <inheritdoc />
    public virtual async Task<TrackerDefinition> CreateDefinitionAsync(
        TrackerDefinition definition,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var row = TrackerMapper.ToEntity(definition);
        row.Id = Guid.CreateVersion7();
        row.CreatedAt = _time.GetUtcNow().UtcDateTime;

        db.TrackerDefinitions.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        await lease.WroteAsync(_changes, typeof(TrackerDefinition));

        return TrackerMapper.ToDomain(row);
    }

    /// <inheritdoc />
    public virtual async Task<TrackerDefinition?> UpdateDefinitionAsync(
        TrackerDefinition definition,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var existing = await db.TrackerDefinitions.FirstOrDefaultAsync(
            d => d.Id == definition.Id,
            cancellationToken
        );

        if (existing == null)
            return null;

        TrackerMapper.Apply(definition, existing);
        existing.UpdatedAt = _time.GetUtcNow().UtcDateTime;

        await db.SaveChangesAsync(cancellationToken);
        await lease.WroteAsync(_changes, typeof(TrackerDefinition));

        await db.Entry(existing).Collection(d => d.NotificationThresholds).LoadAsync(cancellationToken);

        return TrackerMapper.ToDomain(existing);
    }

    /// <inheritdoc />
    public virtual async Task<bool> DeleteDefinitionAsync(
        Guid id,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var definition = await db.TrackerDefinitions.FirstOrDefaultAsync(
            d => d.Id == id,
            cancellationToken
        );

        if (definition == null)
            return false;

        await SitePlacementSettlement.KeepEndsOfRunsAsync(db, db.TrackerInstances.Where(i => i.DefinitionId == id), cancellationToken);
        db.TrackerDefinitions.Remove(definition);
        var result = await db.SaveChangesAsync(cancellationToken);
        if (result == 0)
            return false;

        await lease.WroteAsync(_changes, typeof(TrackerDefinition));
        return true;
    }

    /// <inheritdoc />
    public virtual async Task UpdateNotificationThresholdsAsync(
        Guid definitionId,
        IReadOnlyList<TrackerNotificationThreshold> thresholds,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var existing = await db
            .TrackerNotificationThresholds.Where(t => t.TrackerDefinitionId == definitionId)
            .ToDictionaryAsync(t => t.Id, cancellationToken);

        foreach (var threshold in thresholds)
        {
            if (existing.Remove(threshold.Id, out var kept))
            {
                TrackerMapper.Apply(threshold, kept);
                continue;
            }

            var row = TrackerMapper.ToEntity(threshold);
            row.Id = Guid.CreateVersion7();
            row.TrackerDefinitionId = definitionId;
            db.TrackerNotificationThresholds.Add(row);
        }

        db.TrackerNotificationThresholds.RemoveRange(existing.Values);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <inheritdoc />
    public virtual async Task LinkThresholdRuleAsync(
        Guid thresholdId,
        Guid alertRuleId,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        if (await db.TrackerNotificationThresholds.FindAsync([thresholdId], cancellationToken) is not { } row)
            return;

        row.AlertRuleId = alertRuleId;
        if (_unit is null)
            await db.SaveChangesAsync(cancellationToken);
    }

    #endregion

    #region Instances

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<TrackerInstance>> GetActiveInstancesAsync(
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        return ToDomain(await Runs(lease.Context)
            .Where(i => i.CompletedAt == null)
            .OrderByDescending(i => i.StartedAt)
            .ToListAsync(cancellationToken));
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<TrackerInstance>> GetActiveInstancesForDefinitionAsync(
        Guid definitionId,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        return ToDomain(await Runs(lease.Context)
            .Where(i => i.DefinitionId == definitionId && i.CompletedAt == null)
            .OrderByDescending(i => i.StartedAt)
            .ToListAsync(cancellationToken));
    }

    /// <inheritdoc />
    public virtual async Task<Dictionary<Guid, ActiveTrackerReference>> GetActiveTrackerReferencesAsync(
        IReadOnlySet<Guid> definitionIds,
        DateTime at,
        CancellationToken cancellationToken = default
    ) =>
        await HistoryReadWindow.BetweenChangesAsync(
            this, ("references", string.Join(',', definitionIds.Order())), [at],
            async (from, to) =>
            {
                await using var lease = await OpenAsync(cancellationToken);
                var runs = await lease.Context.TrackerInstances.AsNoTracking()
                    .Where(i => definitionIds.Contains(i.DefinitionId))
                    .OverlapsWindow(i => i.StartedAt, i => i.CompletedAt, from, to)
                    .Select(i => new { i.StartedAt, i.CompletedAt })
                    .ToListAsync(cancellationToken);
                return [.. runs.Select(r => r.StartedAt), .. runs.Select(r => r.CompletedAt).OfType<DateTime>()];
            },
            () => ReadActiveReferencesAsync(definitionIds, at, cancellationToken));

    private async Task<Dictionary<Guid, ActiveTrackerReference>> ReadActiveReferencesAsync(
        IReadOnlySet<Guid> definitionIds, DateTime at, CancellationToken cancellationToken)
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        if (definitionIds.Count == 0)
            return new Dictionary<Guid, ActiveTrackerReference>();

        var ids = definitionIds.ToList();
        var instances = await db
            .TrackerInstances.AsNoTracking()
            .Where(i => ids.Contains(i.DefinitionId))
            .ActiveAt(i => i.StartedAt, i => i.CompletedAt, at)
            .OrderByDescending(i => i.StartedAt)
            .Select(i => new
            {
                i.DefinitionId,
                i.StartedAt,
                i.ScheduledAt,
                i.RecordedAt,
                i.Definition!.Mode,
            })
            .ToListAsync(cancellationToken);

        var references = new Dictionary<Guid, ActiveTrackerReference>();
        foreach (var instance in instances)
        {
            // Newest-first ordering: the first instance seen per definition wins.
            if (references.ContainsKey(instance.DefinitionId))
                continue;

            var reference = instance.Mode == TrackerMode.Event
                ? instance.ScheduledAt
                : instance.StartedAt;
            if (reference is { } referenceAt)
                references[instance.DefinitionId] = new ActiveTrackerReference(
                    referenceAt, instance.RecordedAt, IsScheduled: instance.Mode == TrackerMode.Event);
        }

        return references;
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<TrackerInstance>> GetCompletedInstancesAsync(
        int limit = 100,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        return ToDomain(await Runs(lease.Context)
            .Where(i => i.CompletedAt != null)
            .OrderByDescending(i => i.CompletedAt)
            .Take(limit)
            .ToListAsync(cancellationToken));
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<TrackerInstance>> GetUpcomingInstancesAsync(
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var instances = await Runs(lease.Context)
            .Where(i => i.CompletedAt == null && i.Definition.LifespanHours != null)
            .ToListAsync(cancellationToken);

        return ToDomain(instances.Where(i =>
        {
            var expectedEnd = i.StartedAt.AddHoursOrNull(i.Definition.LifespanHours!.Value);
            return expectedEnd >= from && expectedEnd <= to;
        }));
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<TrackerInstance>> GetRunsOverlappingAsync(
        DateTime from,
        DateTime to,
        int limit,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        return ToDomain(await RunsOverlapping(lease.Context.TrackerInstances.AsNoTracking(), from, to)
            .Include(i => i.Definition)
            .OrderBy(i => i.StartedAt).Take(limit)
            .ToListAsync(cancellationToken));
    }

    /// <inheritdoc />
    public virtual async Task<bool> AnyRunInAsync(
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        return await RunsOverlapping(lease.Context.TrackerInstances, from, to).AnyAsync(cancellationToken);
    }

    internal static IQueryable<TrackerInstanceEntity> RunsOverlapping(
        IQueryable<TrackerInstanceEntity> runs, DateTime from, DateTime to) =>
        runs.OverlapsWindow(i => i.StartedAt, i => i.CompletedAt, from, to, OverlapEdges.BothExcluded);

    /// <inheritdoc />
    public virtual async Task<TrackerInstance?> GetInstanceByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        return await InstanceByIdAsync(lease.Context, id, cancellationToken);
    }

    /// <inheritdoc />
    public virtual async Task<TrackerInstance?> FindRunAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        return await db.WriteWithHistoryClampLiftedAsync(token => InstanceByIdAsync(db, id, token), cancellationToken);
    }

    private static async Task<TrackerInstance?> InstanceByIdAsync(
        NocturneDbContext db, Guid id, CancellationToken cancellationToken) =>
        await Runs(db).FirstOrDefaultAsync(i => i.Id == id, cancellationToken) is { } row
            ? TrackerMapper.ToDomain(row)
            : null;

    /// <inheritdoc />
    public virtual async Task<TrackerInstance> StartInstanceAsync(
        Guid definitionId,
        string createdBy,
        string? startNotes = null,
        string? startTreatmentId = null,
        DateTime? startedAt = null,
        DateTime? scheduledAt = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var now = _time.GetUtcNow().UtcDateTime;
        var instance = new TrackerInstanceEntity
        {
            Id = Guid.CreateVersion7(),
            CreatedBy = createdBy,
            DefinitionId = definitionId,
            StartedAt = startedAt ?? now,
            RecordedAt = now,
            StartNotes = startNotes,
            StartTreatmentId = startTreatmentId,
            ScheduledAt = scheduledAt,
        };

        db.TrackerInstances.Add(instance);
        await db.SaveChangesAsync(cancellationToken);
        await lease.WroteAsync(_changes, typeof(TrackerInstance));

        await db.Entry(instance).Reference(i => i.Definition).LoadAsync(cancellationToken);
        await db.Entry(instance.Definition).Collection(d => d.NotificationThresholds).LoadAsync(cancellationToken);

        return TrackerMapper.ToDomain(instance);
    }

    /// <inheritdoc />
    public virtual async Task<TrackerInstance?> CompleteInstanceAsync(
        Guid instanceId,
        CompletionReason reason,
        string? completionNotes = null,
        string? completeTreatmentId = null,
        DateTime? completedAt = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var end = new RunEnd(completedAt ?? _time.GetUtcNow().UtcDateTime, reason, completionNotes, completeTreatmentId);

        // Lifted so a clamped member can complete a run at a time before the window. It targets only
        // running instances, which the clamp shows (see ShareDataCategories.HiddenSpanEndColumns), and
        // reads back only the one it completed.
        var completed = await db.ExecuteInTransactionJudgedByCommitAsync(
            transaction => db.WriteWithHistoryClampLiftedAsync(
                async token =>
                    await db.TrackerInstances.FirstOrDefaultAsync(i => i.Id == instanceId && i.CompletedAt == null, token) is { } run
                    && await SetEndAsync(db, run, end, token)
                        ? await InstanceByIdAsync(db, instanceId, token)
                        : null,
                transaction),
            standsWithoutCheck: attempt => attempt is null,
            ct: cancellationToken);
        if (completed is not null)
            await lease.WroteAsync(_changes, typeof(TrackerInstance));
        return completed;
    }

    /// <summary>How a run ended; <see cref="None"/> for a running one.</summary>
    private sealed record RunEnd(DateTime? At, CompletionReason? Reason, string? Notes, string? TreatmentId)
    {
        public static readonly RunEnd None = new(null, null, null, null);
    }

    /// <summary>
    /// Gives the tracked <paramref name="run"/> the end <paramref name="end"/>, audited, in a statement that checks it
    /// is still running or ended as it was read, since a person's completion or delete takes no lock.
    /// </summary>
    /// <returns>Whether the run was still as read.</returns>
    private static async Task<bool> SetEndAsync(
        NocturneDbContext db, TrackerInstanceEntity run, RunEnd end, CancellationToken ct)
    {
        var at = end.At is { } time ? NocturneDbContext.AtStoredPrecision(time) : (DateTime?)null;
        var updated = await AsRead(db, run).ExecuteUpdateAsync(
            s => s
                .SetProperty(i => i.CompletedAt, at)
                .SetProperty(i => i.CompletionReason, end.Reason)
                .SetProperty(i => i.CompletionNotes, end.Notes)
                .SetProperty(i => i.CompleteTreatmentId, end.TreatmentId),
            ct);
        if (updated == 0)
        {
            db.Entry(run).State = EntityState.Detached;
            return false;
        }

        run.CompletedAt = at;
        run.CompletionReason = end.Reason;
        run.CompletionNotes = end.Notes;
        run.CompleteTreatmentId = end.TreatmentId;
        await db.AuditAppliedAsync(db.Entry(run), ct);
        await SitePlacementSettlement.AfterRunEndChangedAsync(db, run.Id, ct);
        return true;
    }

    private static IQueryable<TrackerInstanceEntity> AsRead(NocturneDbContext db, TrackerInstanceEntity run)
    {
        var (id, completedAt) = (run.Id, run.CompletedAt);
        return db.TrackerInstances.Where(i => i.Id == id && i.CompletedAt == completedAt);
    }

    /// <summary>Reopens each of <paramref name="ended"/> that is still ended as it was read.</summary>
    private static async Task<IReadOnlyList<TrackerInstance>> ReopenAsync(
        NocturneDbContext db, IQueryable<TrackerInstanceEntity> ended, CancellationToken ct)
    {
        List<Guid> reopened = [];
        foreach (var run in await ended.ToListAsync(ct))
            if (await SetEndAsync(db, run, RunEnd.None, ct))
                reopened.Add(run.Id);
        return reopened.Count == 0
            ? []
            : ToDomain(await Runs(db).Where(i => reopened.Contains(i.Id)).ToListAsync(ct));
    }

    /// <inheritdoc />
    /// <remarks>
    /// A tracked save, so the change is audited and writes only the columns that differ from the row it
    /// checked. A completion takes no lock, so one that lands in between keeps the notes it wrote.
    /// </remarks>
    public virtual async Task<TrackerInstance?> CorrectInstanceAsync(
        Guid instanceId,
        Guid fromDefinitionId,
        DateTime? completedAt,
        Guid definitionId,
        string? startNotes,
        string? completionNotes,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var row = await db.TrackerInstances.FirstOrDefaultAsync(
            i => i.Id == instanceId && i.DefinitionId == fromDefinitionId && i.CompletedAt == completedAt,
            cancellationToken);
        if (row is null)
            return null;

        row.DefinitionId = definitionId;
        row.StartNotes = startNotes;
        row.CompletionNotes = completionNotes;
        if (await db.SaveChangesAsync(cancellationToken) > 0)
            await lease.WroteAsync(_changes, typeof(TrackerInstance));

        return await InstanceByIdAsync(db, instanceId, cancellationToken);
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<TrackerInstance>> GetRunningStartedByAsync(
        IReadOnlyCollection<string> startTreatmentIds,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        if (startTreatmentIds.Count == 0)
            return [];

        var ids = startTreatmentIds.ToList();
        return ToDomain(await Runs(lease.Context)
            .Where(i => i.CompletedAt == null && i.StartTreatmentId != null && ids.Contains(i.StartTreatmentId))
            .ToListAsync(cancellationToken));
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<TrackerInstance>> GetStartedByAsync(
        IReadOnlyCollection<string> startTreatmentIds,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        if (startTreatmentIds.Count == 0)
            return [];

        var ids = startTreatmentIds.ToList();
        var db = lease.Context;
        return await db.WriteWithHistoryClampLiftedAsync(
            async token => ToDomain(await Runs(db)
                .Where(i => i.StartTreatmentId != null && ids.Contains(i.StartTreatmentId))
                .OrderByDescending(i => i.StartedAt)
                .ToListAsync(token)),
            cancellationToken);
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<Guid>?> GetDeviceEventCopiesAsync(
        Guid eventId,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        return (await DuplicateGroupPrimaries.SurvivorsAsync(
            lease.Context, RecordType.DeviceEvent, [eventId], cancellationToken)).GetValueOrDefault(eventId);
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<Guid>> GetDeviceEventGroupAsync(
        Guid eventId,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        return await DuplicateGroupPrimaries.GroupMatesAsync(
            lease.Context, RecordType.DeviceEvent, [eventId], cancellationToken);
    }

    /// <inheritdoc />
    public virtual async Task<bool> HasDeviceEventAsync(
        IReadOnlyCollection<Guid> ids,
        string dataSource,
        string syncIdentifier,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        Guid[] own = [.. ids];
        var db = lease.Context;
        return await db.WriteWithHistoryClampLiftedAsync(
            token => db.DeviceEvents.AnyAsync(
                e => own.Contains(e.Id) && e.DataSource == dataSource && e.SyncIdentifier == syncIdentifier, token),
            cancellationToken);
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<Guid>> GetCopiesOfUnstoredAsync(
        DeviceEvent unstored,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var row = DeviceEventMapper.ToEntity(unstored);
        if (row.Id == Guid.Empty)
            row.Id = Guid.CreateVersion7();
        return await DuplicateLinker.CopiesOfUnstoredAsync(
            lease.Context, RecordType.DeviceEvent, LinkedRecordTypes.InputsOf(RecordType.DeviceEvent, [row]).Single(),
            cancellationToken);
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<TrackerInstance>> GetCompletedByAsync(
        Guid definitionId,
        string completeTreatmentId,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        return await db.WriteWithHistoryClampLiftedAsync(
            async token => ToDomain(await Runs(db)
                .Where(i => i.DefinitionId == definitionId && i.CompleteTreatmentId == completeTreatmentId)
                .ToListAsync(token)),
            cancellationToken);
    }

    /// <inheritdoc />
    public virtual async Task<bool> HasRunEndedAfterAsync(
        Guid definitionId,
        DateTime at,
        string? startTreatmentId = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        return await db.WriteWithHistoryClampLiftedAsync(
            token => db.TrackerInstances.AnyAsync(
                i => i.CompletedAt > at
                    && (i.DefinitionId == definitionId
                        || (startTreatmentId != null && i.StartTreatmentId == startTreatmentId)),
                token),
            cancellationToken);
    }

    /// <inheritdoc />
    public virtual async Task<TrackerStartRevert?> RevertStartAsync(
        Guid definitionId,
        string startTreatmentId,
        DateTime? completedAt = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;

        // Lifted, or a clamped member's start would leave the ended run of its copy in the history, and a run that ended
        // before the window would stay ended by a start that is gone. The runs it gives back are running, which the
        // clamp shows.
        var revert = await db.WriteWithHistoryClampLiftedAsync(
            token => RevertStartAsync(db, definitionId, startTreatmentId, completedAt, token), cancellationToken);
        if (revert is not null)
            await lease.WroteAsync(_changes, typeof(TrackerInstance));
        return revert;
    }

    private static async Task<TrackerStartRevert?> RevertStartAsync(
        NocturneDbContext db, Guid definitionId, string startTreatmentId, DateTime? completedAt, CancellationToken ct)
    {
        var removed = await Runs(db).FirstOrDefaultAsync(
            i => i.DefinitionId == definitionId && i.StartTreatmentId == startTreatmentId && i.CompletedAt == completedAt, ct);
        if (removed == null)
            return null;

        var run = await db.TrackerInstances.FirstOrDefaultAsync(i => i.Id == removed.Id, ct);
        if (run is null || run.CompletedAt != completedAt || await AsRead(db, run).ExecuteDeleteAsync(ct) == 0)
            return null;
        var entry = db.Entry(run);
        entry.State = EntityState.Deleted;
        await db.AuditAppliedAsync(entry, ct);

        var reopened = await ReopenAsync(
            db,
            db.TrackerInstances.Where(i => i.DefinitionId == definitionId && i.CompleteTreatmentId == startTreatmentId),
            ct);
        return new TrackerStartRevert(TrackerMapper.ToDomain(removed), reopened);
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<Guid>> GetDefinitionsCompletedByAsync(
        IReadOnlyCollection<string> completeTreatmentIds,
        CancellationToken cancellationToken = default
    )
    {
        if (completeTreatmentIds.Count == 0)
            return [];

        await using var lease = await OpenAsync(cancellationToken);
        var ids = completeTreatmentIds.ToList();
        var db = lease.Context;
        return await db.WriteWithHistoryClampLiftedAsync(
            token => db.TrackerInstances
                .Where(i => i.CompleteTreatmentId != null && ids.Contains(i.CompleteTreatmentId))
                .Select(i => i.DefinitionId)
                .Distinct()
                .ToListAsync(token),
            cancellationToken);
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<string>> GetCompletersAsync(
        IReadOnlyCollection<string> completeTreatmentIds,
        CancellationToken cancellationToken = default
    )
    {
        if (completeTreatmentIds.Count == 0)
            return [];

        await using var lease = await OpenAsync(cancellationToken);
        var ids = completeTreatmentIds.ToList();
        var db = lease.Context;
        return await db.WriteWithHistoryClampLiftedAsync(
            token => db.TrackerInstances
                .Where(i => i.CompleteTreatmentId != null && ids.Contains(i.CompleteTreatmentId))
                .Select(i => i.CompleteTreatmentId!)
                .Distinct()
                .ToListAsync(token),
            cancellationToken);
    }

    /// <inheritdoc />
    public virtual async Task<TrackerInstance?> MoveEndAsync(
        TrackerInstance ended,
        DateTime completedAt,
        CompletionReason reason,
        string completeTreatmentId,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var end = new RunEnd(completedAt, reason, ended.CompletionNotes, completeTreatmentId);
        var moved = await db.WriteWithHistoryClampLiftedAsync(
            async token =>
                await db.TrackerInstances.FirstOrDefaultAsync(
                    i => i.Id == ended.Id && i.DefinitionId == ended.DefinitionId && i.CompletedAt == ended.CompletedAt
                        && i.CompleteTreatmentId == ended.CompleteTreatmentId && i.StartedAt < completedAt
                        && !db.TrackerInstances.Any(later => later.DefinitionId == i.DefinitionId && later.Id != i.Id
                            && later.StartedAt > i.StartedAt && later.StartedAt < completedAt),
                    token) is { } run
                && await SetEndAsync(db, run, end, token)
                    ? await InstanceByIdAsync(db, run.Id, token)
                    : null,
            cancellationToken);
        if (moved is not null)
            await lease.WroteAsync(_changes, typeof(TrackerInstance));
        return moved;
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<TrackerInstance>> ReopenCompletedByAsync(
        Guid definitionId,
        IReadOnlyCollection<string> completeTreatmentIds,
        CancellationToken cancellationToken = default
    )
    {
        if (completeTreatmentIds.Count == 0)
            return [];

        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var ids = completeTreatmentIds.ToList();
        var ended = db.TrackerInstances
            .Where(i => i.DefinitionId == definitionId
                && i.CompleteTreatmentId != null && ids.Contains(i.CompleteTreatmentId))
            .Where(i => !db.TrackerInstances.Any(
                started => started.StartTreatmentId != null && ids.Contains(started.StartTreatmentId)
                    && started.Id != i.Id && started.DefinitionId != definitionId && started.CompletedAt != null
                    && started.StartedAt > i.StartedAt
                    && started.Definition.Category == i.Definition.Category))
            .Where(i => !db.TrackerInstances.Any(
                later => later.DefinitionId == definitionId && later.Id != i.Id
                    && (later.StartedAt > i.StartedAt || later.CompletedAt == null)));
        var reopened = await db.WriteWithHistoryClampLiftedAsync(
            token => ReopenAsync(db, ended, token), cancellationToken);
        if (reopened.Count > 0)
            await lease.WroteAsync(_changes, typeof(TrackerInstance));
        return reopened;
    }

    private const int SuccessionLockClass = 0x4E54_524B;

    /// <inheritdoc />
    /// <remarks>
    /// Runs as a <see cref="DbUnitOfWork"/>: this repository's own when it was constructed over one,
    /// else a new unit, taking the definition's lock (<see cref="AdvisoryLockExtensions"/>) before
    /// the work and handing it a repository over the unit, and commits it with
    /// <see cref="DbUnitOfWork.CommitJudgedByCommitAsync{T}"/>. Opening the connection sets the tenant
    /// GUCs (TenantConnectionInterceptor), so every statement in the transaction runs under the
    /// context's tenant.
    /// </remarks>
    public virtual Task<T> ExecuteUnderDefinitionLockAsync<T>(
        Guid definitionId,
        Func<ITrackerRepository, CancellationToken, Task<T>> work,
        Func<T, bool> standsWithoutCheck,
        CancellationToken cancellationToken = default
    ) =>
        CommitUnderLockAsync(
            SuccessionLockClass, _ => definitionId, (bound, _, ct) => work(bound, ct), standsWithoutCheck, cancellationToken);

    private const int ConsumableLockClass = 0x4E54_434E;

    /// <inheritdoc />
    /// <remarks>
    /// The lock is keyed on the context's tenant, taken as <see cref="ExecuteUnderDefinitionLockAsync{T}"/>
    /// takes the definition's.
    /// </remarks>
    public virtual Task<T> ExecuteAsync<T>(
        Func<ITrackerRepository, DbUnitOfWork, CancellationToken, Task<T>> work,
        Func<T, bool> standsWithoutCheck,
        CancellationToken cancellationToken = default
    ) =>
        CommitUnderLockAsync(
            ConsumableLockClass, unit => unit.Context.TenantId, work, standsWithoutCheck, cancellationToken);

    private async Task<T> CommitUnderLockAsync<T>(
        int lockClass,
        Func<DbUnitOfWork, Guid> lockKey,
        Func<ITrackerRepository, DbUnitOfWork, CancellationToken, Task<T>> work,
        Func<T, bool> standsWithoutCheck,
        CancellationToken cancellationToken)
    {
        if (_unit is not null)
            return await CommitUnderLockAsync(_unit, this, lockClass, lockKey, work, standsWithoutCheck, cancellationToken);

        await using var unit = await DbUnitOfWork.OpenAsync(_contexts!, cancellationToken);
        var result = await CommitUnderLockAsync(
            unit, new TrackerRepository(unit, _time), lockClass, lockKey, work, standsWithoutCheck, cancellationToken);
        await unit.AnnounceAsync(_changes);
        return result;
    }

    private static Task<T> CommitUnderLockAsync<T>(
        DbUnitOfWork unit,
        ITrackerRepository bound,
        int lockClass,
        Func<DbUnitOfWork, Guid> lockKey,
        Func<ITrackerRepository, DbUnitOfWork, CancellationToken, Task<T>> work,
        Func<T, bool> standsWithoutCheck,
        CancellationToken cancellationToken) =>
        unit.CommitJudgedByCommitAsync(
            async ct =>
            {
                await unit.Context.LockForTransactionAsync(lockClass, lockKey(unit), ct);
                return await work(bound, unit, ct);
            },
            standsWithoutCheck,
            cancellationToken
        );

    /// <inheritdoc />
    public virtual async Task<bool> AckInstanceAsync(
        Guid instanceId,
        int snoozeMins,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var instance = await db.TrackerInstances.FirstOrDefaultAsync(
            i => i.Id == instanceId,
            cancellationToken
        );

        if (instance == null)
            return false;

        instance.LastAckedAt = _time.GetUtcNow().UtcDateTime;
        instance.AckSnoozeMins = snoozeMins;

        var result = await db.SaveChangesAsync(cancellationToken);
        return result > 0;
    }

    /// <inheritdoc />
    public virtual async Task<bool> DeleteInstanceAsync(
        Guid id,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var instance = await db.TrackerInstances.FirstOrDefaultAsync(
            i => i.Id == id,
            cancellationToken
        );

        if (instance == null)
            return false;

        await SitePlacementSettlement.KeepEndsOfRunsAsync(db, db.TrackerInstances.Where(i => i.Id == id), cancellationToken);
        db.TrackerInstances.Remove(instance);
        var result = await db.SaveChangesAsync(cancellationToken);
        if (result == 0)
            return false;

        await lease.WroteAsync(_changes, typeof(TrackerInstance));
        return true;
    }

    /// <inheritdoc />
    public virtual async Task PurgeInstancesAsync(Guid definitionId, CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        if (await lease.Context.TrackerInstances.PurgeAsync(i => i.DefinitionId == definitionId, cancellationToken) > 0)
            await lease.WroteAsync(_changes, typeof(TrackerInstance));
    }

    #endregion

    #region Presets

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<TrackerPreset>> GetPresetsAsync(
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var rows = await lease.Context
            .TrackerPresets.AsNoTracking()
            .Include(p => p.Definition)
            .OrderBy(p => p.Name)
            .ToListAsync(cancellationToken);
        return [.. rows.Select(TrackerMapper.ToDomain)];
    }

    /// <inheritdoc />
    public virtual async Task<TrackerPreset?> GetPresetByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var row = await lease.Context
            .TrackerPresets.AsNoTracking()
            .Include(p => p.Definition)
            .FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        return row is null ? null : TrackerMapper.ToDomain(row);
    }

    /// <inheritdoc />
    public virtual async Task<TrackerPreset> CreatePresetAsync(
        TrackerPreset preset,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var row = new TrackerPresetEntity
        {
            Id = Guid.CreateVersion7(),
            CreatedBy = preset.CreatedBy,
            Name = preset.Name,
            DefinitionId = preset.DefinitionId,
            DefaultStartNotes = preset.DefaultStartNotes,
            CreatedAt = _time.GetUtcNow().UtcDateTime,
        };

        db.TrackerPresets.Add(row);
        await db.SaveChangesAsync(cancellationToken);

        return (await GetPresetByIdAsync(row.Id, cancellationToken))!;
    }

    /// <inheritdoc />
    public virtual async Task<bool> DeletePresetAsync(
        Guid id,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var preset = await db.TrackerPresets.FirstOrDefaultAsync(
            p => p.Id == id,
            cancellationToken
        );

        if (preset == null)
            return false;

        db.TrackerPresets.Remove(preset);
        var result = await db.SaveChangesAsync(cancellationToken);
        return result > 0;
    }

    #endregion
}
