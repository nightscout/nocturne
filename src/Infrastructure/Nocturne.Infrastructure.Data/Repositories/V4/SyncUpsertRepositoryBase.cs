using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// <see cref="SyncKeyedRepositoryBase{TModel,TEntity}"/> for the record types whose creates upsert on
/// the sync key: a create — single or bulk — whose (DataSource, SyncIdentifier) matches a stored row
/// for the tenant updates that row in place instead of inserting a duplicate, so a connector replaying
/// its catch-up window is idempotent and a re-corrected value moves the stored record rather than
/// doubling it. Tenant scoping is implicit via the DbContext's RLS-equivalent query filter.
/// </summary>
/// <typeparam name="TModel">The V4 domain record type.</typeparam>
/// <typeparam name="TEntity">The EF entity type backing <typeparamref name="TModel"/>.</typeparam>
public abstract class SyncUpsertRepositoryBase<TModel, TEntity> : SyncKeyedRepositoryBase<TModel, TEntity>
    where TModel : class, IV4Record
    where TEntity : class, IV4TimeSeriesEntity, IAuditable, ISystemTimestamped, ISyncDedupable
{
    /// <inheritdoc />
    protected SyncUpsertRepositoryBase(
        INocturneDbContextFactory contextFactory,
        IAuditContext auditContext,
        ILogger logger,
        IRecordChangePublisher? changes = null,
        IDataEventSink<Entry>? entrySink = null,
        IDuplicateLinker? linker = null)
        : base(contextFactory, auditContext, logger, changes, entrySink, linker)
    {
    }

    /// <summary>
    /// Identity for this type is the sync key, which a legacy-id match neither honours nor
    /// deduplicates through; the batch path is <see cref="V4RepositoryBase{TModel,TEntity}.BulkCreateAsync"/>.
    /// </summary>
    public override Task<LegacyUpsertBatch<TModel>> BulkUpsertByLegacyIdAsync(
        IReadOnlyList<TModel> records,
        WriteOrigin origin,
        bool preserveStoredCorrelationId = false,
        CancellationToken ct = default) =>
        throw new NotSupportedException(
            $"{typeof(TModel).Name} upserts on its sync key; use BulkCreateAsync for a batch.");

    /// <summary>
    /// Creates a record, or updates in place the stored row carrying the same
    /// (DataSource, SyncIdentifier).
    /// </summary>
    /// <remarks>
    /// Sealed so the single write has one override point, <see cref="UpsertAsync"/>, that both entry
    /// points pass through.
    /// </remarks>
    /// <param name="model">The record to create.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The created or updated record.</returns>
    /// <exception cref="RecreationBlockedException">
    /// The key is held by a row the user deleted, per
    /// <see cref="SoftDeleteDedupExtensions.WhereBlocksRecreation{TEntity}"/> — the same rule
    /// <see cref="SplitUpsertsAsync"/> applies to a batch.
    /// </exception>
    /// <exception cref="HistoryClampRefusalException">
    /// The key is held by a row the writer's history clamp hides, and the write would move it into the window.
    /// </exception>
    public sealed override async Task<TModel> CreateAsync(TModel model, WriteOrigin origin, CancellationToken ct = default)
        => (await UpsertAsync(model, origin, ct)).Record;

    /// <inheritdoc cref="ISyncKeyedRepository{T}.UpsertAsync" />
    public virtual Task<SyncUpsert<TModel>> UpsertAsync(TModel model, WriteOrigin origin, CancellationToken ct = default) =>
        OverlappingInsert.AgainAsync(
            () => AgainAfterAnEditAsync(() => UpsertStoredAsync(model, origin, ct)),
            lost: ex => ex.Entries.Any(entry => entry.Entity is TEntity));

    private async Task<SyncUpsert<TModel>> UpsertStoredAsync(TModel model, WriteOrigin origin, CancellationToken ct)
    {
        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        using var untold = UntoldGroups.Watch(origin);
        await using var ctx = await ContextFactory.CreateAsync(ct);
        // The domain models carry no sync-key contract, so the key is read off the mapped entity.
        var entity = ToEntity(model);
        var dataSource = entity.DataSource;
        var syncIdentifier = entity.SyncIdentifier;
        if (!string.IsNullOrEmpty(dataSource) && !string.IsNullOrEmpty(syncIdentifier))
        {
            var existing = await ctx.WriteWithHistoryClampLiftedAsync(
                token => FindGoverningRowAsync(ctx, dataSource, syncIdentifier, token), ct);

            if (existing?.DeletedAt != null || (existing is null && await IsBlockedAsync(ctx, dataSource, syncIdentifier, ct)))
                throw RecreationBlockedException.ForSyncKey(typeof(TModel).Name, dataSource, syncIdentifier);

            if (existing != null)
            {
                var hidden = (await HiddenAsync(ctx, [existing], ct)).Count > 0;
                if (hidden && LeavesHiddenAsStored)
                {
                    if (!IsStoredAsSent(ctx, existing, model))
                        RefuseMoveIntoWindow(ctx, entity);
                    return new SyncUpsert<TModel>(AsSent(entity, existing), Created: false, LeftAsStored: true);
                }

                var before = ToDomain(existing);
                WriteSyncUpsert(existing, model, hidden);
                if (hidden)
                    RefuseMoveIntoWindow(ctx, existing);
                var flips = new StreamFlips();
                IReadOnlyList<RegroupedRecord> regrouped = [];
                var left = TreatmentGroups.LeftBy(ctx, [existing]);
                var moved = TreatmentGroups.MovedAmong(ctx, [existing]);
                if (ctx.HistoryClamped || left.Count > 0)
                    await ctx.ExecuteInTransactionJudgedByCommitAsync(
                        token => ctx.WriteWithHistoryClampLiftedAsync(
                            async lifted =>
                            {
                                var saved = await SaveWriteAsync(ctx, existing, before.Timestamp, flips, lifted);
                                regrouped = await TreatmentGroups.MoveAsync(ctx, left, lifted);
                                return saved;
                            },
                            token),
                        standsWithoutCheck: _ => false,
                        ct: ct);
                else
                    await SaveWriteAsync(ctx, existing, before.Timestamp, flips, ct);
                var upserted = hidden ? AsSent(entity, existing) : ToDomain(existing);
                // A single explicit upsert always broadcasts (no material-change gate on the single path).
                await RaiseBroadcastAsync([], [upserted], [], origin, ct, vacated: [before], hidden: HiddenCopies([existing]),
                    regrouped: [.. moved, .. regrouped]);
                await AnnouncePromotedAsync(flips.Promoted, [existing.Id], origin, ct);
                return new SyncUpsert<TModel>(upserted, Created: false);
            }
        }

        return new SyncUpsert<TModel>(await InsertAsync(ctx, entity, origin, ct), Created: true);
    }

    /// <inheritdoc cref="IRepeatableCreateRepository{T}.CreateOnceAsync" />
    /// <remarks>
    /// Two creates of one id can run at the same time, when the sender repeats one the server still works on. The one
    /// that loses the insert runs again and then finds the row. When it still finds none, the row is one the writer cannot reach:
    /// another tenant's, or one the history clamp hides, which the writer could not edit by its id either.
    /// </remarks>
    public async Task<TModel> CreateOnceAsync(TModel model, bool repeat, WriteOrigin origin, CancellationToken ct = default)
    {
        for (var again = false; ; again = true)
        {
            try
            {
                return await StoreOnceAsync(model, repeat, origin, ct);
            }
            catch (DbUpdateException ex) when (ex.IsPrimaryKeyViolationOf<TEntity>())
            {
                if (again)
                    throw IdBlocked(model.Id);
            }
        }
    }

    private static RecreationBlockedException IdBlocked(Guid id) =>
        new(typeof(TModel).Name, RecreationBlockedException.RecordIdIdentity(id));

    /// <remarks>
    /// Only the lookup is cancelled with the request: a row stored or changed without its links and reactions would
    /// wait for a repeat.
    /// </remarks>
    private async Task<TModel> StoreOnceAsync(TModel model, bool repeat, WriteOrigin origin, CancellationToken ct)
    {
        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        using var untold = UntoldGroups.Watch(origin);
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var stored = await ctx.Set<TEntity>().IncludingDeleted().FirstOrDefaultAsync(e => e.Id == model.Id, ct);
        if (stored is null)
            return await InsertAsync(ctx, ToEntity(model), origin, CancellationToken.None);

        if (stored.DeletedAt is not null || stored.SyncKey() is not null || DataSources.IsConnector(stored.DataSource))
            throw IdBlocked(model.Id);

        if (!repeat)
            return ToDomain(stored);

        var before = ToDomain(stored);
        model.LegacyId = before.LegacyId;
        model.AdditionalProperties ??= before.AdditionalProperties;
        WriteSyncUpsert(stored, model, hidden: false);
        V4RecordTables.CutRecordTimes(ctx.Entry(stored));
        var changed = HasMaterialChange(ctx, stored) || model is ISiteSource { InlineSite: not null };
        if (stored is IPatientDeviceLinkedEntity { PatientDeviceId: var link } && model is IDeviceAttributed attributed)
            attributed.PatientDeviceId = link;
        if (changed)
            await UpdateAsync(model.Id, model, origin, CancellationToken.None);
        return await CompleteCreateAsync(model.Id, before, changed, origin, CancellationToken.None);
    }

    /// <summary>
    /// Whether <see cref="UpsertAsync"/> leaves a row of <see cref="V4RepositoryBase{TModel,TEntity}.HiddenAsync"/> as stored
    /// and answers with what was sent.
    /// </summary>
    protected virtual bool LeavesHiddenAsStored => false;

    /// <summary>The properties of a row that the server can settle, so a record sent again can come with another value of them.</summary>
    protected virtual IReadOnlyList<string> SettledProperties => [];

    /// <summary>
    /// Whether writing <paramref name="model"/> onto <paramref name="existing"/> would change none but its
    /// <see cref="SettledProperties"/>, so that it stays before the window. It is mapped onto the tracked row to find
    /// out, and must not be saved after.
    /// </summary>
    /// <remarks>
    /// The answer tells the writer whether the hidden row holds what they sent. The whole record is compared, so a writer
    /// must know every other field to find out one.
    /// </remarks>
    private bool IsStoredAsSent(NocturneDbContext ctx, TEntity existing, TModel model)
    {
        WriteSyncUpsert(existing, model, hidden: true);
        var entry = ctx.Entry(existing);
        ctx.CutToStored(entry);
        foreach (var name in SettledProperties)
            entry.Property(name).IsModified = false;
        return NocturneDbContext.WritesNothing(entry);
    }

    /// <summary>
    /// Writes a create onto the stored row its sync key matched, on both the single and the batch
    /// path. The caller never read that row, so a type holding server-resolved state the write
    /// cannot express overrides this to keep it; the default is <see cref="V4RepositoryBase{TModel,TEntity}.ApplyUpdate"/>.
    /// </summary>
    protected virtual void ApplySyncUpsert(TEntity existing, TModel model) => ApplyUpdate(existing, model);

    /// <summary>
    /// <see cref="ApplySyncUpsert"/>, keeping the row's stored legacy id over the one the create
    /// carries. That id is the key the row was first answered and written back under; a resend
    /// that names the row only by its sync key, under another id, would otherwise move it, and
    /// write-back would look for the row's copy upstream under a key that copy never had. A row the
    /// history clamp hides also keeps its correlation id, and so does one whose record comes with none
    /// (<see cref="V4RepositoryBase{TModel,TEntity}.KeepCorrelationId"/>).
    /// </summary>
    /// <remarks>
    /// The caller never read the row, so a resend whose device has since become ambiguous, or could not be
    /// looked up, would otherwise unattribute it (<see cref="V4RepositoryBase{TModel,TEntity}.SettleDeviceLinks"/>).
    /// </remarks>
    private void WriteSyncUpsert(TEntity existing, TModel model, bool hidden)
    {
        var storedLegacyId = existing.LegacyId;
        var storedCorrelationId = existing.CorrelationId;
        var storedDeviceLinks = DeviceLinks.Of(existing);
        WriteOnto(existing, () => ApplySyncUpsert(existing, model));
        SettleDeviceLinks(existing, storedDeviceLinks);
        if (!string.IsNullOrEmpty(storedLegacyId))
            existing.LegacyId = storedLegacyId;
        if (hidden || existing.CorrelationId is null)
            KeepCorrelationId(existing, storedCorrelationId);
    }

    /// <inheritdoc cref="Core.Contracts.V4.Repositories.ISyncKeyedRepository{T}.IsRecreationBlockedAsync" />
    /// <remarks>
    /// Reads with the history clamp lifted, as <see cref="UpsertAsync"/> matches, so it refuses what that
    /// write would refuse. It tells the caller no more than the write's own refusal does.
    /// </remarks>
    public async Task<bool> IsRecreationBlockedAsync(
        string dataSource, string syncIdentifier, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var governing = await ctx.WriteWithHistoryClampLiftedAsync(
            token => FindGoverningRowAsync(ctx, dataSource, syncIdentifier, token), ct);
        return governing switch
        {
            { DeletedAt: not null } => true,
            null => await IsBlockedAsync(ctx, dataSource, syncIdentifier, ct),
            _ => false,
        };
    }

    /// <summary>Whether an erased record's block holds the sync key (<see cref="RecreationBlockStore"/>).</summary>
    private static async Task<bool> IsBlockedAsync(
        NocturneDbContext ctx, string dataSource, string syncIdentifier, CancellationToken ct)
        => (await ctx.HeldKeysAsync<TEntity>(
            RecreationBlockKind.SyncKey, [SoftDeleteDedupExtensions.SyncKey(dataSource, syncIdentifier)!], ct)).Count > 0;

    /// <inheritdoc cref="ISyncKeyedRepository{T}.GetUpsertTargetTimestampsAsync" />
    /// <remarks>
    /// Reads with the history clamp lifted, as the write matches, so the footprint holds the stored time of
    /// a row the clamp hides. The times only key cache clears and never reach the caller.
    /// </remarks>
    public async Task<IReadOnlyList<DateTime>> GetUpsertTargetTimestampsAsync(
        IReadOnlyCollection<TModel> records, CancellationToken ct = default)
    {
        var keys = records
            .Select(ToEntity)
            .Where(e => !string.IsNullOrEmpty(e.DataSource) && !string.IsNullOrEmpty(e.SyncIdentifier))
            .Select(e => (DataSource: e.DataSource!, SyncIdentifier: e.SyncIdentifier!))
            .ToHashSet();
        if (keys.Count == 0)
            return [];

        var sources = keys.Select(k => k.DataSource).Distinct().ToList();
        var syncIds = keys.Select(k => k.SyncIdentifier).Distinct().ToList();

        await using var ctx = await ContextFactory.CreateAsync(ct);
        // Over-fetches by a Cartesian amount, as SplitUpsertsAsync does, on the same index.
        var rows = await ctx.WriteWithHistoryClampLiftedAsync(
            token => ctx.Set<TEntity>().AsNoTracking()
                .Where(e => sources.Contains(e.DataSource!) && syncIds.Contains(e.SyncIdentifier!))
                .Select(e => new { e.DataSource, e.SyncIdentifier, e.Timestamp })
                .ToListAsync(token),
            ct);

        return [.. rows.Where(r => keys.Contains((r.DataSource!, r.SyncIdentifier!))).Select(r => r.Timestamp)];
    }

    /// <inheritdoc />
    protected override async Task<List<(TModel Record, TEntity Stored)>> UpsertTargetsAsync(
        NocturneDbContext ctx, IReadOnlyList<(TModel Record, TEntity Sent)> records, CancellationToken ct)
    {
        var targets = await base.UpsertTargetsAsync(ctx, records, ct);
        var named = targets.Select(t => t.Record).ToHashSet<TModel>(ReferenceEqualityComparer.Instance);
        var keyed = records.Where(r => !named.Contains(r.Record) && r.Sent.SyncKey() is not null).ToList();
        if (keyed.Count == 0)
            return targets;

        var byKey = await ctx.Set<TEntity>().IncludingDeleted().AsNoTracking()
            .GoverningRowsBySyncKeyAsync([.. keyed.Select(r => r.Sent)], ct);
        foreach (var (record, sent) in keyed)
        {
            if (byKey.TryGetValue(sent.SyncKey()!, out var stored) && stored.DeletedAt is null)
                targets.Add((record, stored));
        }

        return targets;
    }

    /// <inheritdoc cref="ISyncKeyedRepository{T}.FindUpsertTargetsAsync" />
    public async Task<IEnumerable<(TModel Sent, TModel Stored)>> FindUpsertTargetsAsync(
        IReadOnlyCollection<TModel> records, CancellationToken ct = default)
    {
        var keyed = records
            .Select(record => (Record: record, Entity: ToEntity(record)))
            .Where(r => r.Entity.SyncKey() is not null)
            .ToList();
        if (keyed.Count == 0)
            return [];

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var stored = await ctx.Set<TEntity>().AsNoTracking().GoverningRowsBySyncKeyAsync(keyed.Select(r => r.Entity), ct);
        return [.. keyed.Where(r => stored.ContainsKey(r.Entity.SyncKey()!))
            .Select(r => (r.Record, ToDomain(stored[r.Entity.SyncKey()!])))];
    }

    /// <inheritdoc cref="ISyncKeyedRepository{T}.FindHiddenInsulinsAsync" />
    public async Task<IEnumerable<HiddenInsulin<TModel>>> FindHiddenInsulinsAsync(
        IReadOnlyCollection<TModel> records, CancellationToken ct = default)
    {
        var keyed = records
            .Select(record => (Record: record, Entity: ToEntity(record)))
            .Where(r => r.Entity.SyncKey() is not null)
            .ToList();
        if (keyed.Count == 0)
            return [];

        await using var ctx = await ContextFactory.CreateAsync(ct);
        if (!ctx.HistoryClamped)
            return [];

        var stored = await ctx.WriteWithHistoryClampLiftedAsync(
            token => ctx.Set<TEntity>().AsNoTracking().GoverningRowsBySyncKeyAsync(keyed.Select(r => r.Entity), token), ct);
        var hidden = await HiddenAsync(ctx, stored.Values, ct);
        return
        [
            .. from r in keyed
               let row = stored.GetValueOrDefault(r.Entity.SyncKey()!)
               where row is not null && hidden.Contains(row)
               select new HiddenInsulin<TModel>(
                   r.Record, (ToDomain(row) as IInsulinContextHolder)?.InsulinContext?.PatientInsulinId),
        ];
    }

    /// <inheritdoc cref="ISyncKeyedRepository{T}.OfStoredGroupsAsync" />
    public async Task<IEnumerable<TModel>> OfStoredGroupsAsync(
        IReadOnlyCollection<TModel> records, CancellationToken ct = default)
    {
        var keyed = records
            .Select(record => (Record: record, Entity: ToEntity(record)))
            .Where(r => r.Entity.SyncKey() is not null)
            .ToList();
        if (keyed.Count == 0)
            return [];

        var sources = keyed.Select(r => r.Entity.DataSource!).Distinct().ToList();
        var syncIds = keyed.Select(r => r.Entity.SyncIdentifier!).Distinct().ToList();
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var held = (await ctx.Set<TEntity>().AsNoTracking()
                .Where(e => sources.Contains(e.DataSource!) && syncIds.Contains(e.SyncIdentifier!) && e.CorrelationId != null)
                .Select(e => new { e.DataSource, e.SyncIdentifier })
                .ToListAsync(ct))
            .Select(e => SoftDeleteDedupExtensions.SyncKey(e.DataSource, e.SyncIdentifier))
            .ToHashSet();
        return [.. keyed.Where(r => held.Contains(r.Entity.SyncKey())).Select(r => r.Record)];
    }

    /// <inheritdoc cref="ISyncKeyedRepository{T}.GetLiveFromSourceAsync" />
    public async Task<IReadOnlyList<TModel>> GetLiveFromSourceAsync(
        string dataSource, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var rows = await ctx.Set<TEntity>().AsNoTracking()
            .Where(e => e.DataSource == dataSource && e.Timestamp >= from && e.Timestamp <= to)
            .ToListAsync(ct);
        return [.. rows.Select(ToDomain)];
    }

    /// <inheritdoc cref="ISyncKeyedRepository{T}.GetLiveBySyncIdentifierAsync" />
    public async Task<IReadOnlyList<TModel>> GetLiveBySyncIdentifierAsync(
        string dataSource, IReadOnlyCollection<string> syncIdentifiers, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var rows = await ctx.LookUpPlannedForAsync(
            syncIdentifiers.Count,
            token => ctx.Set<TEntity>().AsNoTracking()
                .Where(e => e.DataSource == dataSource && syncIdentifiers.Contains(e.SyncIdentifier!))
                .ToListAsync(token),
            ct);
        return [.. rows.Select(ToDomain)];
    }

    /// <inheritdoc cref="ISyncKeyedRepository{T}.ReplaceChangedAsync" />
    /// <remarks>
    /// The unique index on the sync key counts live rows only, so a row that a user deleted would not stop the
    /// write. <see cref="MatchChangedAsync"/> does, as it stops an upsert. A changed row can match another
    /// event than before, so its duplicate group is judged again once the write has committed. The stored
    /// correlation id stays, as the two halves of a meal are changed apart: a publish that names another group moves
    /// the rest of the stored one with it.
    /// </remarks>
    public Task<BulkWrite<TModel>> ReplaceChangedAsync(
        string dataSource, IReadOnlyList<ChangedRecord<TModel>> changes, WriteOrigin origin, CancellationToken ct = default) =>
        AgainAfterAnEditAsync(() => ReplaceStoredAsync(dataSource, changes, origin, ct));

    private async Task<BulkWrite<TModel>> ReplaceStoredAsync(
        string dataSource, IReadOnlyList<ChangedRecord<TModel>> changes, WriteOrigin origin, CancellationToken ct)
    {
        if (changes.Count == 0)
            return [];

        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        using var untold = UntoldGroups.Watch(origin);
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var split = await ctx.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                var attempt = UpsertSplit.Empty([]);
                foreach (var (row, record) in await MatchChangedAsync(ctx, dataSource, changes, token))
                {
                    var before = ToDomain(row);
                    WriteSyncUpsert(row, record, hidden: false);
                    KeepCorrelationId(row, before.CorrelationId);
                    attempt.Classify(ctx, row, before);
                }

                await attempt.SaveAsync(ctx, token);
                await ctx.RecordSourceChangeAsync<TEntity>(attempt.MateriallyChanged.Count, dataSource, AuditContext, token);
                return attempt;
            },
            standsWithoutCheck: attempt => attempt.UpdatedInPlace.Count == 0,
            ct: ct);

        if (split.MateriallyChanged.Count == 0)
            return [];

        List<TModel> changed = [.. split.MateriallyChanged.Select(ToDomain)];
        return await AnnouncingCommittedAsync(new BulkWrite<TModel>(changed, 0) { Updated = changed }, async () =>
        {
            var moves = await RelinkCommittedAsync(split.MateriallyChanged, ct);
            await RaiseBroadcastAsync(
                [], changed, [], origin, ct,
                vacated: split.Vacated,
                hidden: moves.HiddenWith(HiddenCopies(split.MateriallyChanged)),
                joined: moves.Joined,
                outranked: moves.Hidden,
                separated: await LoadToAnnounceAsync(moves.Separated));
            await AnnounceShownAsync(moves, split.MateriallyChanged, [], origin, ct);
        });
    }

    /// <summary>
    /// Whether <paramref name="row"/> holds <paramref name="amount"/> of what the type counts
    /// (<see cref="ChangedRecord{TRecord}.StoredAmount"/>). A type that counts nothing has no row to replace.
    /// </summary>
    protected virtual bool HoldsAmount(TEntity row, double amount) => false;

    /// <summary>
    /// The tracked row each of <paramref name="changes"/> replaces, with the record. A change is left out when its
    /// stored keys name no row or more than one, when that row holds another amount than the change expects, when
    /// another change names the same row or the same new key, and when the new key is held by a live row, by a row
    /// that a user deleted or by the block of an erased one.
    /// </summary>
    private async Task<List<(TEntity Row, TModel Record)>> MatchChangedAsync(
        NocturneDbContext ctx, string dataSource, IReadOnlyList<ChangedRecord<TModel>> changes, CancellationToken ct)
    {
        var storedKeys = changes.SelectMany(change => change.StoredKeys).Distinct().ToList();
        var rowsByKey = (await ctx.Set<TEntity>()
                .Where(e => e.DataSource == dataSource
                    && (storedKeys.Contains(e.SyncIdentifier!)
                        || (e.SyncIdentifier == null && storedKeys.Contains(e.LegacyId!))))
                .ToListAsync(ct))
            .ToLookup(e => e.SyncIdentifier ?? e.LegacyId!, StringComparer.Ordinal);

        var matched = changes
            .Select(change => (
                change.Record,
                change.StoredAmount,
                Key: ToEntity(change.Record),
                Rows: change.StoredKeys.Distinct().SelectMany(key => rowsByKey[key]).ToList()))
            .Where(match => match.Rows.Count == 1
                && HoldsAmount(match.Rows[0], match.StoredAmount)
                && match.Key.SyncKey() is not null)
            .ToList();
        if (matched.Count == 0)
            return [];

        var entities = matched.Select(match => match.Key).ToList();
        var held = await ctx.Set<TEntity>().IncludingDeleted().AsNoTracking().GoverningRowsBySyncKeyAsync(entities, ct);
        var blocked = await ctx.GetStoredSyncKeyBlocksAsync(entities, ct);
        var claimsOnRow = matched.CountBy(match => match.Rows[0].Id).ToDictionary();
        var claimsOnKey = matched.CountBy(match => match.Key.SyncKey()!, StringComparer.Ordinal).ToDictionary(StringComparer.Ordinal);

        return
        [
            .. matched
                .Where(match => match.Key.SyncKey()! is var key
                    && !held.ContainsKey(key)
                    && !blocked.Contains(key)
                    && claimsOnRow[match.Rows[0].Id] == 1
                    && claimsOnKey[key] == 1)
                .Select(match => (match.Rows[0], match.Record)),
        ];
    }

    /// <summary>
    /// The row that decides a write on the sync key, tracked so a matched live row can be updated
    /// in place. Reads past the soft-delete query filter, which would hide the tombstone holding
    /// the key.
    /// </summary>
    /// <seealso cref="SoftDeleteDedupExtensions.GoverningRow{TEntity}"/>
    private static async Task<TEntity?> FindGoverningRowAsync(
        NocturneDbContext ctx, string dataSource, string syncIdentifier, CancellationToken ct)
        => (await ctx.Set<TEntity>().IncludingDeleted()
                .WhereBlocksRecreation()
                .Where(e => e.DataSource == dataSource && e.SyncIdentifier == syncIdentifier)
                .ToListAsync(ct))
            .GoverningRow();

    /// <summary>
    /// Whether the row a record of a batch was matched to by its legacy id is kept from another record of the batch, with
    /// a legacy id of its own, that holds the same sync key. By default that record is written onto the row, as a
    /// re-corrected dose uploaded again is.
    /// </summary>
    protected virtual bool KeepsRowsMatchedByLegacyId => false;

    /// <summary>
    /// Whether the newest document counts when a Nightscout holds more than one with one sync key: the one MongoDB made
    /// last (<see cref="MongoObjectId.IsOlder"/>), since a document says nothing more of when it was written. The row
    /// takes its legacy id, so a later read of either document is judged the same; one that keeps its own
    /// (<see cref="TakenLegacyIdsAsync"/>) follows an edit of the older document until the newest is read again. In an
    /// upload the later write counts.
    /// </summary>
    protected virtual bool NewestDocumentCounts => !KeepsRowsMatchedByLegacyId && NightscoutDocuments.AreUnderWay;

    /// <summary>
    /// The legacy ids of the entities of <paramref name="newer"/> that the rows they are written onto take. A row keeps its own when
    /// write-back may have sent it, since the echo of that send is known by it, and when another row, or a record the
    /// user deleted, holds the new one.
    /// </summary>
    private static async Task<IReadOnlySet<string>> TakenLegacyIdsAsync(
        NocturneDbContext ctx, IEnumerable<(TEntity Entity, TEntity Existing)> newer, CancellationToken ct)
    {
        var taking = newer
            .Where(n => n.Existing is not IWriteBackSent sent || !LegacyWireIdLookups.MaySend(
                sent.WriteBackSentFingerprint, sent.WrittenLive, n.Existing.DataSource, DataSources.NightscoutConnector))
            .Select(n => n.Entity)
            .ToList();
        if (taking.Count == 0)
            return new HashSet<string>();

        var held = (await BlockingLegacyIdsAsync(ctx, taking, ct)).Held;
        return taking.Select(e => e.LegacyId!).Where(id => !held.Contains(id)).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// SyncId-upsert split: intra-batch keep-last per (DataSource, SyncIdentifier), or keep-newest where
    /// <see cref="NewestDocumentCounts"/>, the kept record taking each device link of another when it has none of its
    /// own, then match existing rows in the DB by that key and apply the write to them. Persists the updates inside the
    /// transaction before returning so the base's insert loop (which clears the tracker) doesn't lose them.
    /// A key held by a row the user deleted drops the record from the batch, per
    /// <see cref="SoftDeleteDedupExtensions.WhereBlocksRecreation{TEntity}"/>, and is counted in
    /// <see cref="V4RepositoryBase{TModel,TEntity}.UpsertSplit.SkippedDeleted"/>. A record with a legacy id of its own
    /// that loses its key to another of the batch is counted in
    /// <see cref="V4RepositoryBase{TModel,TEntity}.UpsertSplit.HeldByAnother"/>.
    /// </summary>
    /// <remarks>
    /// A record with no legacy id is a later version of the row it names, and is written onto it also where
    /// <see cref="KeepsRowsMatchedByLegacyId"/>.
    /// </remarks>
    protected override async Task<UpsertSplit> SplitUpsertsAsync(
        NocturneDbContext ctx, List<TEntity> entities, IReadOnlySet<Guid> matchedByLegacyId, CancellationToken ct) =>
        await WithoutRepeatsOfDeletedAsync(ctx, await SplitBySyncKeyAsync(ctx, entities, matchedByLegacyId, ct), ct);

    /// <summary>
    /// The records of <paramref name="rows"/> whose source holds one event several times under one time
    /// (<see cref="MatchCriteriaMapper.RepeatsEvents"/>).
    /// </summary>
    private static List<(TEntity Row, MatchCriteria Criteria)> RepeatableAmong(IEnumerable<TEntity> rows) =>
        WithRepeatable([.. rows.Where(e => MatchCriteriaMapper.RepeatsEvents(e.DataSource))]);

    /// <summary>Those of <paramref name="candidates"/> that can be repeated (<see cref="MatchCriteria.RepeatableAt"/>).</summary>
    private static List<(TEntity Row, MatchCriteria Criteria)> WithRepeatable(List<TEntity> candidates)
    {
        return DuplicateGroupPrimaries.RecordTypeOf<TEntity>() is { } recordType
            ? [.. candidates.Zip(LinkedRecordTypes.InputsOf(recordType, candidates), (row, input) => (row, input.Criteria))
                .Where(e => e.Criteria.RepeatableAt is not null)]
            : [];
    }

    /// <summary>
    /// <paramref name="rows"/> with each event of a meal (<see cref="IV4Entity.CorrelationId"/>) once, where its source can
    /// hold it several times: the record that is shown, or one copy where that is in another meal. A copy with foods takes
    /// the place of a record without, or its foods would be on no meal.
    /// </summary>
    /// <remarks>
    /// Judged by the rows alone (<see cref="DuplicateMatching.IsRepeat"/>), since a share does not see their links. A shown
    /// record that a person changed no longer agrees with its copies, and then stands for all that its source has in the meal.
    /// </remarks>
    protected static async Task<IReadOnlyList<TEntity>> OncePerMealAsync(
        NocturneDbContext ctx, IReadOnlyList<TEntity> rows, CancellationToken ct)
    {
        static bool IsCopy(TEntity row) => row is IDuplicateFlagged { IsDuplicate: true };

        var meals = RepeatableAmong(rows.Where(row => row.CorrelationId is not null))
            .GroupBy(e => (e.Row.CorrelationId, e.Row.DataSource))
            .Where(meal => meal.Count() > 1 && meal.Any(e => IsCopy(e.Row)))
            .ToList();
        if (meals.Count == 0 || DuplicateGroupPrimaries.RecordTypeOf<TEntity>() is not { } recordType)
            return rows;

        Guid[] ids = [.. meals.SelectMany(meal => meal).Select(e => e.Row.Id)];
        var withFoods = recordType == RecordType.CarbIntake
            ? await ctx.LookUpPlannedForAsync(
                ids.Length,
                token => ctx.TreatmentFoods.Where(line => ids.Contains(line.CarbIntakeId)).Select(line => line.CarbIntakeId).ToHashSetAsync(token),
                ct)
            : [];

        var leftOut = new HashSet<Guid>();
        foreach (var meal in meals)
        {
            var shown = meal.Where(e => !IsCopy(e.Row)).ToList();
            var kept = new List<(TEntity Row, MatchCriteria Criteria)>();
            foreach (var copy in meal.Where(e => IsCopy(e.Row)).OrderByDescending(e => withFoods.Contains(e.Row.Id)).ThenBy(e => e.Row.Id))
            {
                bool Repeats((TEntity Row, MatchCriteria Criteria) other) =>
                    DuplicateMatching.IsRepeat(recordType, other.Criteria, copy.Criteria);

                var hasFoods = withFoods.Contains(copy.Row.Id);
                var standsFor = shown.Where(Repeats).ToList();
                if (hasFoods && standsFor.Find(e => !withFoods.Contains(e.Row.Id) && !leftOut.Contains(e.Row.Id)).Row is { } bare)
                    leftOut.Add(bare.Id);
                else if (!hasFoods && (standsFor.Count > 0 || kept.Exists(Repeats) || shown.Exists(e => e.Criteria.RepeatableChanged)))
                    leftOut.Add(copy.Row.Id);
                kept.Add(copy);
            }
        }

        return [.. rows.Where(row => !leftOut.Contains(row.Id))];
    }

    /// <summary>
    /// The records of a source that repeats events that were written after they were last judged: their time and amount
    /// say whether two of them are one event. The link's stamp says when that was, so one whose judging failed is judged
    /// when the source sends it next. A link that is gone, as one is after a day alone in its group, says nothing, so a row
    /// written again since it was stored is judged and linked. A dose a pump gave
    /// (<see cref="MatchCriteria.RepeatableWhileDelivered"/>) is judged only by the write that changed it: an old group can
    /// hold two of them that no longer count as one, and reading the source again is no reason to split it.
    /// </summary>
    protected override async Task<IReadOnlyList<TEntity>> JudgedAgainAsync(
        NocturneDbContext ctx, IReadOnlyList<TEntity> read, IReadOnlyList<TEntity> changed, CancellationToken ct)
    {
        var given = WithRepeatable([.. changed])
            .Where(e => e.Criteria is { RepeatableWhileDelivered: true, RepeatableChanged: false }).Select(e => e.Row).ToList();
        var repeatable = RepeatableAmong(read).Where(e => !e.Criteria.RepeatableChanged).Select(e => e.Row).ToList();
        if (repeatable.Count == 0 || DuplicateGroupPrimaries.RecordTypeOf<TEntity>() is not { } recordType)
            return given;

        var judged = await LinkedRecordTypes.LinkedAtAsync(ctx, recordType, [.. repeatable.Select(e => e.Id)], ct);
        return
        [
            .. given,
            .. repeatable.Where(e => judged.TryGetValue(e.Id, out var at)
                ? at < e.SysUpdatedAt
                : changed.Contains(e) || e.SysUpdatedAt - e.SysCreatedAt > TimeSpan.FromMinutes(1)),
        ];
    }

    /// <summary>
    /// Leaves out each new record that repeats, to the same time and amount, one a person deleted
    /// (<see cref="DuplicateMatching.IsRepeat"/>), as that one is, unless another copy of it is live: then they deleted
    /// a copy, and the new one joins what is left.
    /// </summary>
    private static async Task<UpsertSplit> WithoutRepeatsOfDeletedAsync(
        NocturneDbContext ctx, UpsertSplit split, CancellationToken ct)
    {
        var repeatable = RepeatableAmong(split.ToInsert);
        if (repeatable.Count == 0 || DuplicateGroupPrimaries.RecordTypeOf<TEntity>() is not { } recordType)
            return split;

        var sources = repeatable.Select(e => e.Row.DataSource).Distinct().ToArray();
        var times = repeatable.Select(e => RecordTime.AtMillisecond(e.Row.Timestamp)).Distinct().ToArray();
        var tombstones = ctx.UserTombstones<TEntity>().Where(e => sources.Contains(e.DataSource));
        // One that a person moved before they deleted it is not at the time the source gave.
        var deleted = await tombstones.Where(e => times.Contains(e.Timestamp)).Select(e => e.Id)
            .Union(tombstones.Where(PersonEdits.IsMoved<TEntity>(true)).Select(e => e.Id))
            .ToListAsync(ct);
        if (deleted.Count == 0)
            return split;

        var live = await ctx.Set<TEntity>().AsNoTracking()
            .Where(e => sources.Contains(e.DataSource) && times.Contains(e.Timestamp))
            .Select(e => e.Id)
            .ToListAsync(ct);
        var info = await LinkedRecordTypes.LoadRecordInfoAsync(ctx, recordType, [.. deleted, .. live], ct);
        await LinkedRecordTypes.MarkPersonActsAsync(ctx, recordType, info, ct);
        var refused = repeatable
            .Where(e => deleted.Exists(id => DuplicateMatching.IsRepeat(recordType, info[id].Given, e.Criteria, exact: true))
                && !live.Exists(id => DuplicateMatching.IsRepeat(recordType, info[id].Given, e.Criteria, exact: true)))
            .Select(e => e.Row)
            .ToHashSet();
        return split with
        {
            ToInsert = [.. split.ToInsert.Where(e => !refused.Contains(e))],
            SkippedDeleted = split.SkippedDeleted + refused.Count,
        };
    }

    private async Task<UpsertSplit> SplitBySyncKeyAsync(
        NocturneDbContext ctx, List<TEntity> entities, IReadOnlySet<Guid> matchedByLegacyId, CancellationToken ct)
    {
        var now = ctx.Clock.GetUtcNow();
        var newestCounts = NewestDocumentCounts;
        bool IsOlder(TEntity entity, TEntity than) => newestCounts && MongoObjectId.IsOlder(entity.LegacyId, than.LegacyId, now);

        // Records without both keys keep a unique grouping key so they're not collapsed.
        var byKey = entities.GroupBy(e => e.SyncKey() is { } key ? $"sync|{key}" : $"id|{e.Id}").ToList();
        List<TEntity> heldByAnother = [];
        entities = byKey
            .Select(g =>
            {
                // Starts at the last, so that one whose age is not known counts only when it is read last.
                var kept = g.Aggregate(g.Last(), (kept, next) => IsOlder(kept, next) ? next : kept);
                var links = DeviceLinks.Of(kept).Or(g.Select(DeviceLinks.Of).Aggregate((earlier, later) => later.Or(earlier)));
                if (kept is IDeviceLinkedEntity device)
                    device.DeviceId = links.DeviceId;
                if (kept is IPatientDeviceLinkedEntity linked)
                    linked.PatientDeviceId = links.PatientDeviceId;
                heldByAnother.AddRange(g.Where(e => !string.IsNullOrEmpty(e.LegacyId) && e.LegacyId != kept.LegacyId));
                return kept;
            })
            .ToList();

        if (!entities.Any(e => e.SyncKey() is not null))
            return UpsertSplit.Empty(entities);

        var existingByKey = await ctx.WriteWithHistoryClampLiftedAsync(
            token => ctx.Set<TEntity>().IncludingDeleted().GoverningRowsBySyncKeyAsync(entities, token), ct);
        var hidden = await HiddenAsync(ctx, existingByKey.Values, ct);
        var blocked = await ctx.GetStoredSyncKeyBlocksAsync(entities, ct);

        // A row of a treatment an import read as re-typed is no document of the dose any more, and is handed over later.
        bool IsRanked(TEntity existing) => existing.DeletedAt == null
            && !(existing.LegacyId is { } id && NightscoutImport.Rows?.IsRetyped(typeof(TModel), id) == true);
        var takenLegacyIds = await TakenLegacyIdsAsync(
            ctx,
            entities.Where(e => e.SyncKey() is { } key && existingByKey.TryGetValue(key, out var row)
                    && IsRanked(row) && !hidden.Contains(row) && IsOlder(row, e))
                .Select(e => (e, existingByKey[e.SyncKey()!])),
            ct);

        var toInsert = new List<TEntity>();
        var split = UpsertSplit.Empty(toInsert);
        var skippedDeleted = 0;
        foreach (var entity in entities)
        {
            if (entity.SyncKey() is { } key && existingByKey.TryGetValue(key, out var existing))
            {
                if (existing.DeletedAt != null)
                {
                    skippedDeleted++;
                    continue;
                }

                if (KeepsRowsMatchedByLegacyId && matchedByLegacyId.Contains(existing.Id) && !string.IsNullOrEmpty(entity.LegacyId))
                {
                    heldByAnother.Add(entity);
                    continue;
                }

                if (IsRanked(existing) && IsOlder(entity, existing))
                {
                    heldByAnother.Add(entity);
                    continue;
                }

                var before = ToDomain(existing);
                var isHidden = hidden.Contains(existing);
                WriteSyncUpsert(existing, ToDomain(entity), isHidden);
                if (entity.LegacyId is { } taken && takenLegacyIds.Contains(taken))
                    existing.LegacyId = taken;
                if (isHidden)
                    RefuseMoveIntoWindow(ctx, existing);
                split.Classify(ctx, existing, before, isHidden ? entity : null);
            }
            else if (entity.SyncKey() is { } heldKey && blocked.Contains(heldKey))
            {
                skippedDeleted++;
            }
            else
            {
                toInsert.Add(entity);
            }
        }

        await split.SaveAsync(ctx, ct);
        return split with { SkippedDeleted = skippedDeleted, HeldByAnother = heldByAnother };
    }
}
