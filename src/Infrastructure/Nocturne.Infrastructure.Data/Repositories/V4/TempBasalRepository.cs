using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// Repository for temporary basal records: a sync-key upsert participant and a deduplication
/// participant, keeping only the span-specific queries and the field
/// preservation of <see cref="ApplySyncUpsert"/>.
/// </summary>
public class TempBasalRepository : SyncUpsertRepositoryBase<TempBasal, TempBasalEntity>, ITempBasalRepository
{
    /// <summary>
    /// Initializes a new instance of the <see cref="TempBasalRepository"/> class.
    /// </summary>
    /// <param name="contextFactory">The tenant database context factory.</param>
    /// <param name="linker">Links committed inserts into their duplicate groups.</param>
    /// <param name="auditContext">The audit context for tracking mutations.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="changes">Optional; null tells no one of a write.</param>
    public TempBasalRepository(
        INocturneDbContextFactory contextFactory,
        IDuplicateLinker linker,
        IAuditContext auditContext,
        ILogger<TempBasalRepository> logger,
        IRecordChangePublisher? changes = null)
        : base(contextFactory, auditContext, logger, changes, linker: linker)
    {
    }

    /// <inheritdoc />
    protected override TempBasalEntity ToEntity(TempBasal model) => TempBasalMapper.ToEntity(model);

    /// <inheritdoc />
    protected override TempBasal ToDomain(TempBasalEntity entity) => TempBasalMapper.ToDomainModel(entity);

    /// <inheritdoc />
    protected override void ApplyUpdate(TempBasalEntity target, TempBasal source) => TempBasalMapper.UpdateEntity(target, source);

    /// <summary>
    /// Keeps the stored value of every field the write path cannot express.
    /// </summary>
    /// <remarks>
    /// The match is made from the incoming record alone — the caller never read the stored row, so a
    /// retry carries no value for the insulin context the server resolved
    /// or for identity carried in from an import. Taking the incoming null for those would drop state
    /// the retry never disputed. Fields the request
    /// can carry stay unconditional, so an omitted one still means "clear it".
    /// </remarks>
    protected override void ApplySyncUpsert(TempBasalEntity entity, TempBasal model)
    {
        var legacyId = entity.LegacyId;
        var insulinContextJson = entity.InsulinContextJson;
        var additionalPropertiesJson = entity.AdditionalPropertiesJson;

        TempBasalMapper.UpdateEntity(entity, model);

        entity.LegacyId ??= legacyId;
        entity.InsulinContextJson ??= insulinContextJson;
        entity.AdditionalPropertiesJson ??= additionalPropertiesJson;
    }

    /// <inheritdoc />
    public async Task<IEnumerable<TempBasal>> GetDeliveriesAsync(
        DateTime from, DateTime to, IReadOnlyCollection<string>? dataSources, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await PagedRead(
                ctx.TempBasals.AsNoTracking(), from, to, device: null, source: null, int.MaxValue, offset: 0, descending: false,
                query => OfSources(query, dataSources))
            .Select(e => new TempBasal
            {
                Id = e.Id,
                StartTimestamp = e.Timestamp,
                EndTimestamp = e.EndTimestamp,
                Rate = e.Rate,
                ScheduledRate = e.ScheduledRate,
                ExtendedBolusRate = e.ExtendedBolusRate,
                CorrelationId = e.CorrelationId,
                Origin = TempBasalOriginColumns.OriginOf(e.Origin),
                OriginEvidence = TempBasalOriginColumns.EvidenceOf(e.OriginEvidence),
                DataSource = e.DataSource,
                DeviceId = e.DeviceId,
                Device = e.Device,
                App = e.App,
                LegacyId = e.LegacyId,
                ApsSnapshotId = e.ApsSnapshotId,
            })
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(TempBasal Record, bool BesideCopy)>> GetByIdsBesideCopiesAsync(
        IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0)
            return [];

        var window = DuplicateMatching.WideMatchingWindow.TotalMinutes;
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var rows = await ctx.TempBasals.AsNoTracking()
            .Where(t => ids.Contains(t.Id))
            .Select(t => new
            {
                Row = t,
                BesideCopy = t.IsDuplicate || ctx.TempBasals.Any(copy => copy.IsDuplicate
                    && copy.Timestamp >= t.Timestamp.AddMinutes(-window)
                    && copy.Timestamp <= t.Timestamp.AddMinutes(window)),
            })
            .ToListAsync(ct);
        return [.. rows.Select(r => (ToDomain(r.Row), r.BesideCopy))];
    }

    /// <inheritdoc />
    /// <remarks>
    /// A delete of more rows than <see cref="AuditedBulkDeleteExtensions.BroadcastMaterializationCap"/> names none, so
    /// the rows that start or end from <paramref name="nameFrom"/> on are deleted first, a cap at a time. Of the others
    /// clients are told nothing, and only those upstream may hold are named (<see cref="HeldUpstreamAsync"/>).
    /// </remarks>
    public async Task<int> SoftDeleteAbsentBySourceAndDateRangeAsync(
        string source,
        DateTime from,
        DateTime to,
        IReadOnlySet<string> keepLegacyIds,
        DateTime nameFrom,
        WriteOrigin origin,
        CancellationToken ct = default
    )
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        // The global query filter already restricts to active (DeletedAt == null) rows for this
        // tenant. Soft-delete only the window's rows whose legacy id the source no longer reports;
        // a row with no legacy id can't be matched against the incoming set, so treat it as absent.
        var keep = LegacyIdCase.LookupForms(keepLegacyIds);
        var absent = AbsentFromSource(ctx, source, from, to, keep);
        var scope = $"data_source={source};timestamp={from:O}..{to:O}";
        var named = await ctx.ReadPlannedForAsync(keep.Length, token => absent
            .Where(e => e.Timestamp >= nameFrom || e.EndTimestamp >= nameFrom)
            .OrderByDescending(e => e.Timestamp).Select(e => e.Id).ToListAsync(token), ct);
        var count = 0;
        foreach (var ids in named.Chunk(AuditedBulkDeleteExtensions.BroadcastMaterializationCap))
            count += await AuditedSoftDeleteAndBroadcastAsync(
                ctx, ctx.TempBasals.Where(e => ids.Contains(e.Id)), scope, DuplicateDelete.PromoteSurvivor, origin, ct, ids.Length);
        if (from >= nameFrom)
            return count;

        var deleted = await ctx.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                await ctx.PlanForEachArrayAsync(keep.Length, token);
                return await ctx.AuditedSoftDeleteListingIdsAsync(absent, AuditContext, scope, token);
            },
            standsWithoutCheck: _ => false,
            ct: ct);
        if (deleted.Count > 0)
            await ReportSweptAsync(await HeldUpstreamAsync(ctx, [.. deleted]));
        return count + deleted.Count;
    }

    /// <summary>
    /// Those of the deleted <paramref name="ids"/> that upstream may hold a document for: one it accepted a send of, and one
    /// that another record shares a duplicate group with, whose document can have stayed for it. A sweep can delete a
    /// whole history, so no other row is read. None when the read fails: the delete has committed, and is reported whatever
    /// becomes of this, which is uncancellable for the same reason.
    /// </summary>
    private async Task<IReadOnlyList<TempBasal>> HeldUpstreamAsync(NocturneDbContext ctx, Guid[] ids)
    {
        try
        {
            return await ReadHeldUpstreamAsync(ctx, ids, CancellationToken.None);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            Logger.LogWarning(ex, "Whether {Count} swept temp basals have a copy upstream could not be read", ids.Length);
            return [];
        }
    }

    private async Task<IReadOnlyList<TempBasal>> ReadHeldUpstreamAsync(NocturneDbContext ctx, Guid[] ids, CancellationToken ct)
    {
        var rows = ctx.TempBasals.IncludingDeleted().AsNoTracking().Where(e => ids.Contains(e.Id));
        var held = await ctx.LookUpPlannedForAsync(
            ids.Length, token => rows.WhereSendAccepted().Select(e => e.Id).ToListAsync(token), ct);
        held.AddRange((await DuplicateGroupPrimaries.GroupLinksAsync(ctx, RecordType.TempBasal, ids, ct))
            .GroupBy(link => link.CanonicalId)
            .Where(group => group.Count() > 1)
            .SelectMany(group => group.Select(link => link.RecordId)));
        Guid[] read = [.. held.Intersect(ids)];
        return read.Length == 0
            ? []
            : [.. (await ctx.LookUpPlannedForAsync(
                read.Length,
                token => ctx.TempBasals.IncludingDeleted().AsNoTracking().Where(e => read.Contains(e.Id)).ToListAsync(token), ct)).Select(ToDomain)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetAbsentLegacyIdsAsync(
        string source,
        DateTime from,
        DateTime to,
        IReadOnlySet<string> keepLegacyIds,
        CancellationToken ct = default
    )
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var keep = LegacyIdCase.LookupForms(keepLegacyIds);
        return await ctx.ReadPlannedForAsync(
            keep.Length,
            token => AbsentFromSource(ctx, source, from, to, keep)
                .Where(e => e.LegacyId != null)
                .Select(e => e.LegacyId!)
                .ToListAsync(token),
            ct);
    }

    /// <summary>
    /// The rows <see cref="SoftDeleteAbsentBySourceAndDateRangeAsync"/> removes, given the lookup forms of the
    /// legacy ids to keep. The set is bound as an array for the reason given on
    /// <see cref="Services.Deduplication.DuplicateReconciler.PrimariesOf"/>.
    /// </summary>
    internal static IQueryable<TempBasalEntity> AbsentFromSource(
        NocturneDbContext ctx, string source, DateTime from, DateTime to, string[] keep)
    {
        return ctx.TempBasals.Where(e => e.DataSource == source
            && e.Timestamp >= from && e.Timestamp <= to
            && (e.LegacyId == null || !keep.Contains(e.LegacyId)));
    }

    public static readonly Expression<Func<TempBasalEntity, bool>> IsExtendedBolus = e => e.ExtendedBolusRate != null;

    /// <inheritdoc />
    public async Task<IEnumerable<TempBasal>> GetExtendedBolusesByCorrelationIdsAsync(
        IReadOnlyCollection<Guid> correlationIds, CancellationToken ct = default) =>
        [.. (await GetCorrelatedExtendedBolusesAsync(correlationIds, ct)).Where(c => !c.IsCopy).Select(c => c.Record)];

    /// <inheritdoc />
    public async Task<IEnumerable<CorrelatedRecord<TempBasal>>> GetCorrelatedExtendedBolusesAsync(
        IReadOnlyCollection<Guid> correlationIds, CancellationToken ct = default)
    {
        if (correlationIds.Count == 0)
            return [];

        var ids = correlationIds.Select(id => (Guid?)id).ToList();
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return (await ctx.LookUpPlannedForAsync(
                ids.Count,
                token => ctx.TempBasals.AsNoTracking().Where(IsExtendedBolus)
                    .Where(e => ids.Contains(e.CorrelationId)).ToListAsync(token),
                ct))
            .Select(e => new CorrelatedRecord<TempBasal>(ToDomain(e), e.IsDuplicate)).ToList();
    }

    /// <summary>
    /// The two kinds of temp basal whose rate can follow the schedule. Each has an index of its own, which a read of both
    /// at once would sort all of for every page.
    /// </summary>
    private static readonly Expression<Func<TempBasalEntity, bool>>[] FollowTheSchedule =
        [t => t.Percent != null, t => t.ExtendedBolusRate != null && t.Percent == null];

    private static IQueryable<TempBasalEntity> ScheduleDerived(NocturneDbContext ctx, Expression<Func<TempBasalEntity, bool>> kind) =>
        ctx.TempBasals.Where(kind).Where(t => (t.Rate == null || t.RateFromSchedule) && t.Origin != Suspended);

    /// <inheritdoc />
    public async Task<IReadOnlyList<TempBasal>> GetScheduleDerivedAsync(
        DateTime? from, DateTime? to, (DateTime Start, Guid Id)? after, int limit, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = new List<TempBasalEntity>();
        foreach (var kind in FollowTheSchedule)
        {
            var query = ScheduleDerived(ctx, kind).AsNoTracking();
            if (from is { } begin)
                query = query.Where(t => t.Timestamp >= begin);
            if (to is { } end)
                query = query.Where(t => t.Timestamp < end);
            if (after is ({ } start, { } id))
                query = query.Where(t => t.Timestamp > start || (t.Timestamp == start && t.Id.CompareTo(id) > 0));

            entities.AddRange(await query.OrderBy(t => t.Timestamp).ThenBy(t => t.Id).Take(limit).ToListAsync(ct));
        }

        return entities.OrderBy(t => t.Timestamp).ThenBy(t => t.Id).Take(limit).Select(TempBasalMapper.ToDomainModel).ToList();
    }

    /// <inheritdoc />
    public async Task<bool> HasScheduleDerivedAsync(CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        foreach (var kind in FollowTheSchedule)
        {
            if (await ScheduleDerived(ctx, kind).AnyAsync(ct))
                return true;
        }

        return false;
    }

    private const string Suspended = nameof(TempBasalOrigin.Suspended);
    private const string Uncorroborated = nameof(TempBasalOriginEvidence.Uncorroborated);
    private const string Pending = nameof(TempBasalOriginEvidence.Uploader);

    /// <inheritdoc />
    public async Task<bool> SetScheduleDerivedRateAsync(
        Guid id, double? percent, double? readRate, double? rate, double? scheduledRate, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var fromSchedule = rate is not null;
        var stamp = DateTime.UtcNow;
        var updated = await ctx.TempBasals
            .Where(t => t.Id == id && t.DeletedAt == null && t.Percent == percent && t.Rate == readRate
                && (t.Rate == null || t.RateFromSchedule))
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Rate, rate)
                .SetProperty(t => t.ScheduledRate, scheduledRate)
                .SetProperty(t => t.RateFromSchedule, fromSchedule)
                .SetProperty(t => t.OriginEvidence, t => t.OriginEvidence == Uncorroborated ? Pending : t.OriginEvidence) // judged without a rate, judged again with one
                .SetProperty(t => t.SysUpdatedAt, stamp), ct);
        if (updated == 0)
            return false;

        await ReportWrittenAsync();
        return true;
    }

    /// <inheritdoc />
    public async Task<BulkWrite<TempBasal>> CompleteAsync(
        IReadOnlyCollection<TempBasal> completed, WriteOrigin origin, CancellationToken ct = default)
    {
        if (completed.Count == 0)
            return [];

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var stamp = DateTime.UtcNow;
        var written = await ctx.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                List<Guid> ids = [];
                foreach (var row in completed)
                {
                    var live = ctx.TempBasals.Where(t => t.Id == row.Id && t.DeletedAt == null);
                    var updated = row.Origin == TempBasalOrigin.Suspended
                        ? await live
                            .Where(t => t.Origin == Suspended && t.EndTimestamp == null && t.Timestamp <= row.EndTimestamp)
                            .ExecuteUpdateAsync(s => s
                                .SetProperty(t => t.EndTimestamp, row.EndTimestamp)
                                .SetProperty(t => t.SysUpdatedAt, stamp), token)
                        : await live
                            .Where(t => t.Origin != Suspended
                                && t.Rate == null && t.ScheduledRate == null && t.Percent == null)
                            .ExecuteUpdateAsync(s => s
                                .SetProperty(t => t.Rate, row.Rate)
                                .SetProperty(t => t.ScheduledRate, row.ScheduledRate)
                                .SetProperty(t => t.SysUpdatedAt, stamp), token);
                    if (updated > 0)
                        ids.Add(row.Id);
                }

                return ids.Count == 0
                    ? []
                    : await ctx.TempBasals.AsNoTracking().Where(t => ids.Contains(t.Id)).ToListAsync(token);
            },
            standsWithoutCheck: rows => rows.Count == 0,
            ct: ct);
        if (written.Count == 0)
            return [];

        List<TempBasal> updated = [.. written.Select(ToDomain)];
        return await AnnouncingCommittedAsync(
            new BulkWrite<TempBasal>(updated, 0) { Updated = updated },
            () => RaiseBroadcastAsync([], updated, [], origin, ct, hidden: HiddenCopies(written)));
    }

    /// <inheritdoc />
    public async Task<TempBasal?> GetNewestFromSourceAsync(
        string source, DateTime from, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entity = await ctx.TempBasals.AsNoTracking()
            .Where(t => t.DataSource == source && t.Timestamp >= from)
            .InObservationOrder(descending: true)
            .FirstOrDefaultAsync(ct);
        return entity is null ? null : ToDomain(entity);
    }

    /// <inheritdoc />
    public async Task<int> StampScheduledRatesAsync(
        string source, Func<DateTime, double> scheduledRateAt, CancellationToken ct = default)
    {
        var scheduled = nameof(TempBasalOrigin.Scheduled);
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var temps = await ctx.TempBasals
            .Where(t => t.DataSource == source && t.ScheduledRate == null && t.Origin != scheduled)
            .ToListAsync(ct);
        if (temps.Count == 0)
            return 0;

        foreach (var temp in temps)
            temp.ScheduledRate = scheduledRateAt(temp.Timestamp);
        await ctx.SaveChangesAsync(ct);
        await ReportWrittenAsync();
        return temps.Count;
    }

    /// <inheritdoc />
    /// <remarks>Windows on the span start, the timestamp temp basals are attributed by.</remarks>
    public async Task<IReadOnlyList<TempBasal>> GetUnattributedAsync(DateTime? from, DateTime? to, int limit, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await ctx.GetUnattributedAsync<TempBasalEntity>(from, to, limit, ct);
        return entities.Select(TempBasalMapper.ToDomainModel).ToList();
    }

    /// <inheritdoc />
    public async Task<int> SetPatientDeviceIdsAsync(IReadOnlyDictionary<Guid, Guid> patientDeviceIdByRecordId, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.SetPatientDeviceIdsAsync<TempBasalEntity>(patientDeviceIdByRecordId, ct);
    }
}
