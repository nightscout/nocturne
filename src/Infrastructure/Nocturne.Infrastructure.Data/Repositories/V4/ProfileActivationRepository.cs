using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// Repository for <see cref="ProfileActivation"/> records: legacy-id keyed for the activations
/// decomposed from treatments, sync-key upserted for a connector's.
/// </summary>
public class ProfileActivationRepository
    : SyncUpsertRepositoryBase<ProfileActivation, ProfileActivationEntity>, IProfileActivationRepository
{
    private readonly ICategoryReadContext? _reader;

    public ProfileActivationRepository(
        INocturneDbContextFactory contextFactory,
        IAuditContext auditContext,
        ILogger<ProfileActivationRepository> logger,
        IRecordChangePublisher? changes = null,
        ICategoryReadContext? reader = null)
        : base(contextFactory, auditContext, logger, changes)
    {
        _reader = reader;
    }

    protected override ProfileActivationEntity ToEntity(ProfileActivation model) => ProfileActivationMapper.ToEntity(model);

    protected override ProfileActivation ToDomain(ProfileActivationEntity entity) =>
        ProfileActivationMapper.ToDomainModelFor(entity, _reader is { IsHistoryClamped: true });

    protected override DateTime? RecencyOf(ProfileActivationEntity row) => row.EndTimestamp;

    /// <remarks>A changed activation is settled among its neighbours, and the writer cannot see which ones the stored one ended.</remarks>
    protected override bool LeavesHiddenAsStored => true;

    protected override IReadOnlyList<string> SettledProperties { get; } =
    [
        nameof(ProfileActivationEntity.EndTimestamp),
        nameof(ProfileActivationEntity.RequestedActivationId),
        nameof(ProfileActivationEntity.PatientDeviceId),
    ];

    protected override void ApplyUpdate(ProfileActivationEntity target, ProfileActivation source) =>
        ProfileActivationMapper.UpdateEntity(target, source);

    public Task<IReadOnlyList<ProfileActivation>> GetOverlappingAsync(
        DateTime from, DateTime to, int limit, CancellationToken ct = default) =>
        BetweenActivationsAsync(("overlapping", limit), from, to, () => ReadOverlappingAsync(from, to, limit, ct), ct);

    public Task<IReadOnlyList<ProfileActivation>> GetOverlappingWithoutSnapshotsAsync(
        DateTime from, DateTime to, int limit, CancellationToken ct = default) =>
        BetweenActivationsAsync(
            ("overlapping without snapshots", limit), from, to, () => ReadOverlappingWithoutSnapshotsAsync(from, to, limit, ct), ct);

    private Task<IReadOnlyList<ProfileActivation>> BetweenActivationsAsync(
        object what, DateTime from, DateTime to, Func<Task<IReadOnlyList<ProfileActivation>>> read, CancellationToken ct) =>
        HistoryReadWindow.BetweenChangesAsync(
            this, what, [from, to],
            async (first, last) =>
            {
                await using var ctx = await ContextFactory.CreateAsync(ct);
                var spans = await ctx.ProfileActivations.AsNoTracking()
                    .OverlapsWindow(e => e.Timestamp, e => e.EndTimestamp, first, last)
                    .Select(e => new { e.Timestamp, e.EndTimestamp })
                    .ToListAsync(ct);
                return [.. spans.Select(s => s.Timestamp), .. spans.Select(s => s.EndTimestamp).OfType<DateTime>()];
            },
            read);

    private async Task<IReadOnlyList<ProfileActivation>> ReadOverlappingAsync(
        DateTime from, DateTime to, int limit, CancellationToken ct)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await Overlapping(ctx, from, to, limit).ToListAsync(ct);
        return entities.Select(ToDomain).Reverse().ToList();
    }

    private async Task<IReadOnlyList<ProfileActivation>> ReadOverlappingWithoutSnapshotsAsync(
        DateTime from, DateTime to, int limit, CancellationToken ct)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await Overlapping(ctx, from, to, limit)
            .Select(e => new ProfileActivationEntity
            {
                Id = e.Id,
                Timestamp = e.Timestamp,
                UtcOffset = e.UtcOffset,
                Device = e.Device,
                App = e.App,
                DataSource = e.DataSource,
                CorrelationId = e.CorrelationId,
                LegacyId = e.LegacyId,
                SysCreatedAt = e.SysCreatedAt,
                SysUpdatedAt = e.SysUpdatedAt,
                EndTimestamp = e.EndTimestamp,
                Phase = e.Phase,
                Origin = e.Origin,
                BaseProfileName = e.BaseProfileName,
                Percentage = e.Percentage,
                TimeshiftMs = e.TimeshiftMs,
                RequestedDurationMs = e.RequestedDurationMs,
                RequestedActivationId = e.RequestedActivationId,
                SnapshotIsCustomized = e.SnapshotIsCustomized,
                EnteredBy = e.EnteredBy,
                EndedAt = e.EndedAt,
                EndedBy = e.EndedBy,
                SyncIdentifier = e.SyncIdentifier,
                DeviceId = e.DeviceId,
                PatientDeviceId = e.PatientDeviceId,
                ReopenedIntoWindow = e.ReopenedIntoWindow,
            })
            .ToListAsync(ct);
        return entities.Select(ToDomain).Reverse().ToList();
    }

    private static IQueryable<ProfileActivationEntity> Overlapping(NocturneDbContext ctx, DateTime from, DateTime to, int limit) =>
        ctx.ProfileActivations.AsNoTracking()
            .OverlapsWindow(e => e.Timestamp, e => e.EndTimestamp, from, to, OverlapEdges.EndAtFromExcluded)
            .OrderByDescending(e => e.Timestamp)
            .ThenByDescending(e => e.Id)
            .Take(limit);

    public async Task<IReadOnlyList<ProfileActivation>> GetStartingAfterAsync(
        DateTime after, int limit, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await ctx.ProfileActivations.AsNoTracking()
            .Where(e => e.Timestamp > after)
            .OrderBy(e => e.Timestamp)
            .ThenBy(e => e.Id)
            .Take(limit)
            .ToListAsync(ct);
        return entities.Select(ToDomain).ToList();
    }

    public async Task<IReadOnlyList<ProfileActivation>> GetRequestedAtOrBeforeAsync(
        DateTime at, int limit, CancellationToken ct = default)
    {
        var requested = nameof(ProfileActivationPhase.Requested);
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await ctx.ProfileActivations.AsNoTracking()
            .Where(e => e.Phase == requested && e.Timestamp <= at)
            .OrderByDescending(e => e.Timestamp)
            .ThenByDescending(e => e.Id)
            .Take(limit)
            .ToListAsync(ct);
        return entities.Select(ToDomain).ToList();
    }

    public async Task<IReadOnlyList<(string? DataSource, string? App, string? EnteredBy, DateTime FirstStart)>> GetEffectiveSourcesAsync(
        CancellationToken ct = default)
    {
        var effective = nameof(ProfileActivationPhase.Effective);
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var rows = await ctx.ProfileActivations.AsNoTracking()
            .Where(e => e.Phase == effective)
            .GroupBy(e => new { e.DataSource, e.App, e.EnteredBy })
            .Select(g => new { g.Key.DataSource, g.Key.App, g.Key.EnteredBy, FirstStart = g.Min(e => e.Timestamp) })
            .ToListAsync(ct);
        return rows.Select(r => (r.DataSource, r.App, r.EnteredBy, r.FirstStart)).ToList();
    }

    public async Task<IReadOnlyList<ProfileActivation>> GetIncludingDeletedAsync(
        IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0)
            return [];

        var wanted = ids.ToList();
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await ctx.ProfileActivations.IncludingDeleted().AsNoTracking()
            .Where(e => wanted.Contains(e.Id))
            .ToListAsync(ct);
        return entities.Select(ToDomain).ToList();
    }

    public async Task<IReadOnlyList<ProfileActivation>> GetSettledByAsync(
        IReadOnlyCollection<DateTime> starts, IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        var ends = starts.Select(s => (DateTime?)s).ToList();
        var requestedIds = ids.Select(i => (Guid?)i).ToList();
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await ctx.ProfileActivations.AsNoTracking()
            .Where(e => ends.Contains(e.EndTimestamp) || requestedIds.Contains(e.RequestedActivationId))
            .OrderBy(e => e.Timestamp)
            .ThenBy(e => e.Id)
            .ToListAsync(ct);
        return entities.Select(ToDomain).ToList();
    }

    public async Task<bool> IsHeldByAnotherWriterAsync(
        string dataSource, string syncIdentifier, CancellationToken ct = default)
    {
        var uploader = nameof(ProfileActivationOrigin.Uploader);
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.WriteWithHistoryClampLiftedAsync(
            token => ctx.ProfileActivations.AnyAsync(
                e => e.DataSource == dataSource && e.SyncIdentifier == syncIdentifier
                    && (e.Origin != uploader || e.LegacyId != null), token),
            ct);
    }

    public async Task<int> SettleAsync(
        IReadOnlyDictionary<Guid, DateTime?> ends, IReadOnlyDictionary<Guid, Guid?> confirms, CancellationToken ct = default)
    {
        var ids = ends.Keys.Concat(confirms.Keys).Distinct().ToList();
        if (ids.Count == 0)
            return 0;

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await ctx.ProfileActivations.Where(e => ids.Contains(e.Id)).ToListAsync(ct);
        foreach (var entity in entities)
        {
            if (ends.TryGetValue(entity.Id, out var end))
            {
                entity.ReopenedIntoWindow = WithheldSpanSources.OfClampedWriter(ctx)
                    && WithheldSpanSources.ReopenedIntoWindow(ctx, entity.EndTimestamp, entity.ReopenedIntoWindow, end);
                entity.EndTimestamp = end;
            }
            if (confirms.TryGetValue(entity.Id, out var requested))
                entity.RequestedActivationId = requested;
        }
        return entities.Count == 0 ? 0 : await SaveChangedAsync(ctx, entities, ct);
    }

    public async Task ReplaceByDataSourceAsync(
        string dataSource, IReadOnlyCollection<ProfileActivation> activations, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var purged = await ctx.ExecuteInTransactionAsync(async token =>
        {
            var count = await ctx.ProfileActivations.PurgeAsync(a => a.DataSource == dataSource, token);
            ctx.ProfileActivations.AddRange(activations.Select(ProfileActivationMapper.ToEntity));
            await ctx.SaveChangesAsync(token);
            return count;
        }, ct: ct);
        if (purged > 0 || activations.Count > 0)
            await ReportWrittenAsync();
    }

    public async Task<IReadOnlyList<ProfileActivation>> GetUnattributedAsync(
        DateTime? from, DateTime? to, int limit, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await ctx.GetUnattributedAsync<ProfileActivationEntity>(from, to, limit, ct);
        return entities.Select(ToDomain).ToList();
    }

    public async Task<int> SetPatientDeviceIdsAsync(
        IReadOnlyDictionary<Guid, Guid> patientDeviceIdByRecordId, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.SetPatientDeviceIdsAsync<ProfileActivationEntity>(patientDeviceIdByRecordId, ct);
    }

    /// <summary>
    /// Saves only the rows whose values moved, so an unchanged end writes no row version. The rows were found under the
    /// caller's history clamp, which is lifted for the save, since one may now end before the window.
    /// </summary>
    private async Task<int> SaveChangedAsync(
        NocturneDbContext ctx, List<ProfileActivationEntity> entities, CancellationToken ct)
    {
        var changed = entities.Count(e => ctx.Entry(e).State == EntityState.Modified);
        if (changed > 0)
        {
            await ctx.WriteWithHistoryClampLiftedAsync(ctx.SaveChangesAsync, ct);
            await ReportWrittenAsync();
        }
        return changed;
    }
}
