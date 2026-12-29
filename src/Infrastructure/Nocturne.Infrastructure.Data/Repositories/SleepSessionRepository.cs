using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// Repository for managing sleep sessions recorded by wearables or health platforms. Each call runs on
/// its own context, or on the caller's <see cref="DbUnitOfWork"/> when constructed over one.
/// </summary>
/// <remarks>
/// A committed write that stores, changes or deletes a session is announced
/// (<see cref="IRecordChangePublisher"/>) as <see cref="SleepSession"/>, naming no record; one on a unit
/// is announced by the unit's owner after its commit (<see cref="DbUnitOfWork.AnnounceAsync"/>). A
/// re-import release is not: the sessions stay deleted.
/// </remarks>
public class SleepSessionRepository : ISleepSessionRepository
{
    private readonly INocturneDbContextFactory? _contextFactory;
    private readonly DbUnitOfWork? _unit;
    private readonly TimeProvider _time;
    private readonly IRecordChangePublisher? _changes;

    public SleepSessionRepository(
        INocturneDbContextFactory contextFactory, TimeProvider time, IRecordChangePublisher? changes = null)
    {
        _contextFactory = contextFactory;
        _time = time;
        _changes = changes;
    }

    internal SleepSessionRepository(DbUnitOfWork unit, TimeProvider time)
    {
        _unit = unit ?? throw new ArgumentNullException(nameof(unit));
        _time = time;
    }

    private ValueTask<DbContextLease> OpenAsync(CancellationToken ct) =>
        DbContextLease.OpenAsync(_unit, _contextFactory, ct);

    private static async Task<int> AnnouncedAsync(DbContextLease lease, IRecordChangePublisher? changes, int written)
    {
        if (written > 0)
            await lease.WroteAsync(changes, typeof(SleepSession));
        return written;
    }

    /// <inheritdoc />
    public async Task<IEnumerable<SleepSession>> GetSessionsAsync(
        DateTime? from = null, DateTime? to = null, SleepSessionType? type = null, SleepSource? source = null,
        int limit = 100, int offset = 0, bool descending = true, bool includeStages = false,
        CancellationToken cancellationToken = default) =>
        from is not { } start || to is not { } end
            ? await ReadSessionsAsync(from, to, type, source, limit, offset, descending, includeStages, cancellationToken)
            : await HistoryReadWindow.BetweenChangesAsync(
                this, ("sessions", type, source, limit, offset, descending, includeStages), [start, end],
                async (first, last) =>
                {
                    await using var lease = await OpenAsync(cancellationToken);
                    var sessions = await BuildFilteredQuery(lease.Context, first, last, type, source)
                        .Select(e => new { e.StartTime, e.EndTime })
                        .ToListAsync(cancellationToken);
                    return [.. sessions.SelectMany(s => new[] { s.StartTime, s.EndTime })];
                },
                () => ReadSessionsAsync(start, end, type, source, limit, offset, descending, includeStages, cancellationToken));

    private async Task<List<SleepSession>> ReadSessionsAsync(
        DateTime? from, DateTime? to, SleepSessionType? type, SleepSource? source,
        int limit, int offset, bool descending, bool includeStages, CancellationToken cancellationToken)
    {
        await using var lease = await OpenAsync(cancellationToken);
        var ctx = lease.Context;
        var query = BuildFilteredQuery(ctx, from, to, type, source);
        if (includeStages)
            query = query.Include(e => e.Stages);
        query = descending
            ? query.OrderByDescending(e => e.StartTime)
            : query.OrderBy(e => e.StartTime);
        var entities = await query.Skip(offset).Take(limit).ToListAsync(cancellationToken);
        return [.. entities.Select(e => SleepSessionMapper.ToDomainModel(e, includeChildren: includeStages))];
    }

    /// <inheritdoc />
    public async Task<int> CountSessionsAsync(
        DateTime? from = null, DateTime? to = null, SleepSessionType? type = null, SleepSource? source = null,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        var ctx = lease.Context;
        var query = BuildFilteredQuery(ctx, from, to, type, source);
        return await query.CountAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int> CountSessionsStartingInAsync(DateTime? from, DateTime? to, CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        return await BuildFilteredQuery(lease.Context, null, null, null, null)
            .InWindow(e => e.StartTime, from, to)
            .CountAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> AnySessionOverlappingAsync(DateTime from, DateTime to, CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        return await lease.Context.SleepSessions.AsNoTracking()
            .OverlapsWindow(e => e.StartTime, e => e.EndTime, from, to, OverlapEdges.StartAtToExcluded)
            .AnyAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> AnyStageOverlappingAsync(DateTime from, DateTime to, CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        return await lease.Context.SleepStages.AsNoTracking()
            .OverlapsWindow(e => e.StartTime, e => e.EndTime, from, to, OverlapEdges.BothExcluded)
            .AnyAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> AnyBiometricSampleInAsync(DateTime from, DateTime to, CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        return await lease.Context.SleepBiometricSamples.AsNoTracking()
            .AnyAsync(e => e.Timestamp >= from && e.Timestamp < to, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SleepBiometricSample>> GetBiometricSamplesAsync(
        DateTime from, DateTime to, int limit, CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        return await lease.Context.SleepBiometricSamples.AsNoTracking()
            .Where(s => s.Timestamp >= from && s.Timestamp < to)
            .OrderBy(s => s.Timestamp).Take(limit)
            .Select(s => new SleepBiometricSample
            {
                Timestamp = s.Timestamp,
                HeartRate = s.HeartRate,
                Hrv = s.Hrv,
                Spo2 = s.Spo2,
                RespirationRate = s.RespirationRate,
                Movement = s.Movement,
            })
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task<SleepSession?> GetSessionByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        GetSessionAsync(s => s.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<SleepSession?> GetSessionBySourceRecordAsync(
        SleepSource source, string originalId, CancellationToken cancellationToken = default)
    {
        var storedSource = source.ToString();
        return GetSessionAsync(s => s.Source == storedSource && s.OriginalId == originalId, cancellationToken);
    }

    /// <remarks>
    /// Stages and samples are sibling collections, so a single query joins them into
    /// stages x samples rows (80 x 480 = 38,400 for one overnight); the load is split.
    /// </remarks>
    private async Task<SleepSession?> GetSessionAsync(
        Expression<Func<SleepSessionEntity, bool>> predicate,
        CancellationToken cancellationToken)
    {
        await using var lease = await OpenAsync(cancellationToken);
        var ctx = lease.Context;
        var entity = await ctx.SleepSessions
            .Include(s => s.Stages)
            .Include(s => s.BiometricSamples)
            .AsSplitQuery()
            .AsNoTracking()
            .FirstOrDefaultAsync(predicate, cancellationToken);
        return entity is null ? null : SleepSessionMapper.ToDomainModel(entity, includeChildren: true);
    }

    /// <inheritdoc />
    public async Task<SleepSession> UpsertSessionAsync(SleepSession session, CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        var ctx = lease.Context;
        var upserted = await ctx.ExecuteInTransactionAsync(async token =>
        {
            var entity = SleepSessionMapper.ToEntity(session, ctx.TenantId);
            var sent = (entity.CreatedAt, session.Source, session.OriginalId, session.DataSource);
            SleepSession? answer = null;
            var hidden = false;

            // Dedup by Source + OriginalId first: a re-sync of the same source record replaces
            // that row and keeps its primary key, so the session id (and any reference to it)
            // does not churn. Otherwise dedup by the primary key, which the mapper derives from
            // an incoming session Id, so an upsert carrying an existing session's Id (with a null
            // or different OriginalId) replaces that row rather than inserting a duplicate key, and
            // a live row keeps the source record it was stored under (StoredDataSourceExtensions).
            // Both lookups read soft-deleted rows: a user tombstone forbids re-creating the
            // session, and a system-swept one is replaced like a live row. The unique
            // (tenant, source, original_id) index counts soft-deleted rows, so inserting beside
            // a tombstone would violate it.
            if (!string.IsNullOrEmpty(entity.OriginalId))
            {
                await LockSourceRecordAsync(ctx, entity, token);
                var bySourceRecord = await ctx.WriteWithHistoryClampLiftedAsync(
                    async lifted => await WithSoftDeleted(ctx)
                        .AsNoTracking()
                        .Where(s => s.Source == entity.Source && s.OriginalId == entity.OriginalId)
                        .Select(s => (Guid?)s.Id)
                        .FirstOrDefaultAsync(lifted),
                    token);
                entity.Id = bySourceRecord ?? entity.Id;
            }

            await LockIdAsync(ctx, entity.Id, token);
            await WriteBackSentStamp.LockAsync(ctx, token);
            var existing = await WithSoftDeleted(ctx).FirstOrDefaultAsync(s => s.Id == entity.Id, token);
            if (existing is null && ctx.HistoryClamped)
            {
                existing = await ctx.WriteWithHistoryClampLiftedAsync(
                    async lifted => await WithSoftDeleted(ctx).FirstOrDefaultAsync(s => s.Id == entity.Id, lifted),
                    token);
                hidden = existing is not null;
            }

            if ((existing is { DeletedAt: not null } && ctx.BlocksRecreation(existing))
                || (existing is null && await IsBlockedAsync(ctx, entity, token)))
            {
                throw new RecreationBlockedException(
                    "sleep session", $"original id '{entity.OriginalId}' from '{entity.Source}', which the user deleted");
            }

            if (existing is not null)
            {
                entity.CreatedAt = existing.CreatedAt;
                if (existing.DeletedAt is null)
                {
                    entity.WriteBackSentFingerprint = existing.WriteBackSentFingerprint;
                    entity.UpstreamFingerprint = existing.UpstreamFingerprint;
                    // A session found by its uuid alone is one Nocturne sent, come back as a copy of itself.
                    if (existing.OriginalId != entity.OriginalId
                        || !StoredDataSourceExtensions.UpsertClaims(existing.DataSource, entity.DataSource))
                        entity.DataSource = existing.DataSource;
                }

                if (existing.DeletedAt is null && !StoredDataSourceExtensions.UpsertClaims(existing.Source, entity.Source))
                    (entity.Source, entity.OriginalId) = (existing.Source, existing.OriginalId);
                if (hidden)
                {
                    // The writer is not told what a night it cannot see holds, nor what a person kept in it.
                    answer = SleepSessionMapper.ToDomainModel(entity, includeChildren: true);
                    (answer.CreatedAt, answer.Source, answer.OriginalId, answer.DataSource) = sent;
                }

                // Of a deleted night only what a person changed comes back, not what its source measured.
                await KeepEditsAsync(ctx, existing, entity, session.SentAsActivity && existing.DeletedAt is null, hidden, token);
                if (hidden)
                    HistoryClampRefusalException.ThrowIfRefused(ctx, entity.EndTime);
                ctx.SleepSessions.Remove(existing);
                await SaveAsync(ctx, hidden, token);
            }

            ctx.SleepSessions.Add(entity);
            await ctx.SaveChangesAsync(token);
            return answer ?? SleepSessionMapper.ToDomainModel(entity, includeChildren: true);
        }, ct: cancellationToken);
        await lease.WroteAsync(_changes, typeof(SleepSession));
        return upserted;
    }

    /// <summary>Gives <paramref name="replacement"/> what it keeps of <paramref name="stored"/>, whose place it takes (<see cref="PersonEdits"/>).</summary>
    private static async Task KeepEditsAsync(
        NocturneDbContext ctx, SleepSessionEntity stored, SleepSessionEntity replacement, bool sentAsActivity, bool hidden,
        CancellationToken ct)
    {
        if (!PersonEdits.ReadsWhole(stored, sentAsActivity, ctx.AuditContext))
            return;

        var whole = hidden ? await ctx.WriteWithHistoryClampLiftedAsync(ReadAsync, ct) : await ReadAsync(ct);
        PersonEdits.Onto(whole, replacement, sentAsActivity, ctx.AuditContext);

        // Untracked, so the save of the removed row leaves its stages and samples to the database.
        Task<SleepSessionEntity> ReadAsync(CancellationToken token) =>
            WithSoftDeleted(ctx).AsNoTracking().Include(s => s.Stages).Include(s => s.BiometricSamples).AsSplitQuery()
                .SingleAsync(s => s.Id == stored.Id, token);
    }

    /// <summary>
    /// A save that removes a row a history-clamped writer cannot see runs with the clamp lifted: the
    /// <c>DELETE … WHERE</c> of that row is checked against the SELECT policies, which must show it.
    /// </summary>
    private static Task<int> SaveAsync(NocturneDbContext ctx, bool hidden, CancellationToken ct) =>
        hidden
            ? ctx.WriteWithHistoryClampLiftedAsync(async token => await ctx.SaveChangesAsync(token), ct)
            : ctx.SaveChangesAsync(ct);

    /// <summary>
    /// First key of the two-key advisory lock form for the source-record key. Each key kind has its
    /// own class, so a source-record hash colliding with an id hash is not the same lock.
    /// </summary>
    private const int SourceRecordLockClass = 0x534C_5352;

    /// <summary>First key of the two-key advisory lock form for the primary-key key.</summary>
    private const int IdLockClass = 0x534C_4944;

    /// <summary>
    /// The source-record half of the sleep-session key lock, taken first. It serialises writers of
    /// one key, so a concurrent duplicate waits for the first to commit and then replaces its row
    /// rather than failing a unique index or deleting a row already gone. Two keys of one kind
    /// whose hashes collide only wait for each other. A writer takes this before
    /// <see cref="LockIdAsync"/> and never the reverse, so two writers cannot deadlock.
    /// </summary>
    private static Task LockSourceRecordAsync(NocturneDbContext ctx, SleepSessionEntity entity, CancellationToken ct) =>
        ctx.LockForTransactionAsync(SourceRecordLockClass, $"{ctx.TenantId}|{entity.Source}|{entity.OriginalId}", ct);

    /// <summary>
    /// Whether an erased session's block holds <paramref name="entity"/>'s source record, so it may not
    /// be written again (<see cref="RecreationBlockStore"/>). A session is the source's record, so only a
    /// block from the same source holds it, as the source-record lock and the unique index read it.
    /// </summary>
    private static async Task<bool> IsBlockedAsync(NocturneDbContext ctx, SleepSessionEntity entity, CancellationToken ct) =>
        (!string.IsNullOrEmpty(entity.OriginalId)
         && (await ctx.HeldKeysFromAsync<SleepSessionEntity>(RecreationBlockKind.OriginalId, [entity.OriginalId], entity.Source, ct)).Count > 0)
        || (await ctx.HeldKeysFromAsync<SleepSessionEntity>(RecreationBlockKind.Id, [entity.Id.ToString()], entity.Source, ct)).Count > 0;

    /// <summary>
    /// The primary-key half of the sleep-session key lock, taken after the source-record half. A writer that
    /// re-inserts a session then takes <see cref="WriteBackSentStamp.LockAsync"/>, so the value write-back
    /// stored it carries over is not one a stamp is about to replace.
    /// </summary>
    private static Task LockIdAsync(NocturneDbContext ctx, Guid id, CancellationToken ct) =>
        ctx.LockForTransactionAsync(IdLockClass, $"{ctx.TenantId}|{id}", ct);

    /// <inheritdoc />
    public async Task<SleepSession?> UpdateSessionAsync(Guid id, SleepSession session, CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        var ctx = lease.Context;
        var updated = await ctx.ExecuteInTransactionAsync<SleepSession?>(async token =>
        {
            var stored = await ctx.SleepSessions.AsNoTracking()
                .Where(s => s.Id == id)
                .Select(s => new { s.Source, s.SourceApp, s.OriginalId })
                .FirstOrDefaultAsync(token);
            if (stored is null)
                return null;

            var entity = SleepSessionMapper.ToEntity(session, ctx.TenantId);
            entity.Id = id;
            (entity.Source, entity.SourceApp, entity.OriginalId) = (stored.Source, stored.SourceApp, stored.OriginalId);
            if (!string.IsNullOrEmpty(entity.OriginalId))
                await LockSourceRecordAsync(ctx, entity, token);
            await LockIdAsync(ctx, id, token);
            await WriteBackSentStamp.LockAsync(ctx, token);
            var existing = await ctx.SleepSessions.FirstOrDefaultAsync(s => s.Id == id, token);

            if (existing is null)
                return null;

            entity.CreatedAt = existing.CreatedAt;
            entity.WriteBackSentFingerprint = existing.WriteBackSentFingerprint;
            (entity.DataSource, entity.UpstreamFingerprint) = (existing.DataSource, existing.UpstreamFingerprint);
            await KeepEditsAsync(ctx, existing, entity, session.SentAsActivity, hidden: false, token);
            ctx.SleepSessions.Remove(existing);
            await ctx.SaveChangesAsync(token);

            ctx.SleepSessions.Add(entity);
            await ctx.SaveChangesAsync(token);
            return SleepSessionMapper.ToDomainModel(entity, includeChildren: true);
        }, ct: cancellationToken);
        if (updated is not null)
            await lease.WroteAsync(_changes, typeof(SleepSession));
        return updated;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Soft-deletes, keeping the stages and samples until the retention purge removes the session.
    /// A user's delete leaves a tombstone that keeps a resync from bringing the session back.
    /// </remarks>
    public async Task<bool> DeleteSessionAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        var ctx = lease.Context;
        var deleted = await ctx.ExecuteInTransactionAsync(async token =>
        {
            await LockIdAsync(ctx, id, token);
            var existing = await ctx.SleepSessions.FirstOrDefaultAsync(s => s.Id == id, token);

            if (existing is null)
                return false;

            existing.DeletedAt = _time.GetUtcNow().UtcDateTime;
            await ctx.SaveChangesAsync(token);
            return true;
        }, ct: cancellationToken);
        if (deleted)
            await lease.WroteAsync(_changes, typeof(SleepSession));
        return deleted;
    }

    /// <inheritdoc />
    public async Task<int> PurgeSourceAppAsync(
        SleepSource source, string sourceApp, CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        var storedSource = source.ToString();
        return await AnnouncedAsync(lease, _changes, await lease.Context.SleepSessions.PurgeAsync(
            s => s.Source == storedSource && s.SourceApp == sourceApp, cancellationToken));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SourceRecordKey>> GetSourceAppKeysAsync(
        SleepSource source, string sourceApp, DateTime from, DateTime to, int limit,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        var storedSource = source.ToString();
        return await lease.Context.SleepSessions.AsNoTracking()
            .Where(s => s.Source == storedSource && s.SourceApp == sourceApp
                        && s.EndTime >= from && s.EndTime < to && s.OriginalId != null)
            .Select(s => new SourceRecordKey(s.Id, s.OriginalId!))
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int> RetireAsync(
        SleepSource source, string sourceApp, IReadOnlyCollection<Guid> ids, DateTime deletedAt,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        var storedSource = source.ToString();
        return await AnnouncedAsync(lease, _changes, await lease.Context.SleepSessions
            .Where(s => s.Source == storedSource && s.SourceApp == sourceApp
                        && s.DeletedAt == null && s.EditedFields == null && ids.Contains(s.Id))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.DeletedAt, deletedAt)
                .SetProperty(s => EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty), false),
                cancellationToken));
    }

    /// <inheritdoc />
    public async Task<SleepSessionStats?> DescribeSourceAppAsync(
        SleepSource source, string sourceApp, DateTime? since, DateTime last24Hours,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        return await DescribeAsync(FromSourceApp(lease.Context, source, sourceApp), since, last24Hours, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<SleepSessionStats?> DescribeDataSourceAsync(
        string dataSource, DateTime? since, DateTime last24Hours, CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        return await DescribeAsync(FromDataSource(lease.Context, dataSource), since, last24Hours, cancellationToken);
    }

    private static async Task<SleepSessionStats?> DescribeAsync(
        IQueryable<SleepSessionEntity> sessions, DateTime? since, DateTime last24Hours, CancellationToken cancellationToken)
    {
        sessions = sessions.AsNoTracking();
        if (since is { } from)
            sessions = sessions.Where(s => s.StartTime >= from);
        return await sessions
            .GroupBy(_ => 1)
            .Select(g => new SleepSessionStats(
                g.LongCount(),
                g.Count(s => s.StartTime >= last24Hours),
                g.Max(s => s.StartTime),
                g.Min(s => s.StartTime)))
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int> DeleteSourceAppAsync(
        SleepSource source, string sourceApp, IAuditContext auditContext, string scope,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        var ctx = lease.Context;
        await ctx.ClaimHiddenDeletesAsync(FromSourceApp(ctx, source, sourceApp), auditContext, scope, cancellationToken);
        return await AnnouncedAsync(lease, _changes, await ctx.AuditedSoftDeleteAsync(
            FromSourceApp(ctx, source, sourceApp), auditContext, scope, ct: cancellationToken));
    }

    /// <inheritdoc />
    public async Task<int> DeleteDataSourceAsync(
        string dataSource, IAuditContext auditContext, string scope, CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        var ctx = lease.Context;
        await ctx.ClaimHiddenDeletesAsync(FromDataSource(ctx, dataSource), auditContext, scope, cancellationToken);
        return await AnnouncedAsync(lease, _changes, await ctx.AuditedSoftDeleteAsync(
            FromDataSource(ctx, dataSource), auditContext, scope, ct: cancellationToken));
    }

    /// <inheritdoc />
    public async Task<int> AllowSourceAppReimportAsync(
        SleepSource source, string sourceApp, IAuditContext auditContext, string scope,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        var ctx = lease.Context;
        var released = await ctx.AuditedAllowReimportAsync(
            FromSourceApp(ctx, source, sourceApp), auditContext, scope, cancellationToken);
        // A block keeps the session's source but not its source app, so the release covers every app of the source.
        await ctx.ReleaseAsync<SleepSessionEntity>(RecordSelector.ForSource(source.ToString()), cancellationToken);
        return released;
    }

    /// <inheritdoc />
    public async Task<int> AllowDataSourceReimportAsync(
        string dataSource, IAuditContext auditContext, string scope, CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        var ctx = lease.Context;
        var released = await ctx.AuditedAllowReimportAsync(
            FromDataSource(ctx, dataSource), auditContext, scope, cancellationToken);
        // A block does not keep the connector either: the release covers every session stored from an activity.
        await ctx.ReleaseAsync<SleepSessionEntity>(
            RecordSelector.ForSource(ActivityStateSpanMapper.StoredSleepSessionSource), cancellationToken);
        return released;
    }

    private static IQueryable<SleepSessionEntity> FromDataSource(NocturneDbContext ctx, string dataSource) =>
        ctx.SleepSessions.Where(s => s.DataSource == dataSource);

    private static IQueryable<SleepSessionEntity> FromSourceApp(
        NocturneDbContext ctx, SleepSource source, string sourceApp)
    {
        var storedSource = source.ToString();
        return ctx.SleepSessions.Where(s => s.Source == storedSource && s.SourceApp == sourceApp);
    }

    /// <summary>
    /// This tenant's sessions, soft-deleted ones included, without their stages and samples:
    /// a writer that removes a session leaves those to the <c>ON DELETE CASCADE</c> foreign keys
    /// rather than loading and tracking every child only to delete it.
    /// </summary>
    private static IQueryable<SleepSessionEntity> WithSoftDeleted(NocturneDbContext ctx) =>
        ctx.SleepSessions.IncludingDeleted();

    private static IQueryable<Entities.SleepSessionEntity> BuildFilteredQuery(
        NocturneDbContext ctx, DateTime? from, DateTime? to,
        SleepSessionType? type, SleepSource? source)
    {
        var query = ctx.SleepSessions.AsNoTracking();

        query = query.OverlapsWindow(e => e.StartTime, e => e.EndTime, from, to);

        if (type.HasValue)
        {
            var typeValue = type.Value.ToString();
            query = query.Where(e => e.Type == typeValue);
        }

        if (source.HasValue)
        {
            var sourceValue = source.Value.ToString();
            query = query.Where(e => e.Source == sourceValue);
        }

        return query;
    }
}
