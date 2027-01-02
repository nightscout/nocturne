using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// <see cref="IDecomposedTreatmentKeys"/> over <see cref="DecomposedTreatmentTables"/> and the state
/// spans of overrides and temporary targets, one context of the scope's reader per call.
/// </summary>
public sealed class DecomposedTreatmentKeys(INocturneDbContextFactory contexts, TimeProvider time) : IDecomposedTreatmentKeys
{
    /// <summary><see cref="StateSpanCategories.TreatmentSpans"/> by name, as the span rows store them.</summary>
    public static IReadOnlyList<string> TreatmentSpanCategories { get; } =
        [.. StateSpanCategories.TreatmentSpans.Select(category => category.ToString())];

    /// <inheritdoc />
    /// <remarks>
    /// Reads with the history clamp lifted, as <see cref="V4RepositoryBase{TModel,TEntity}.GetHeldLegacyIdsAsync"/> does.
    /// </remarks>
    public async Task<HeldLegacyIds> GetHeldLegacyIdsAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        HashSet<string> ids = [.. legacyIds];
        return await db.WriteWithHistoryClampLiftedAsync(token => HeldAsync(db, ids, token), ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads with the history clamp lifted, as <see cref="GetHeldLegacyIdsAsync"/> does. One query when a person deleted
    /// none of them.
    /// </remarks>
    public async Task<IReadOnlySet<string>> GetDeletedAfterReplacedAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
    {
        if (legacyIds.Count == 0)
            return new HashSet<string>();

        await using var db = await contexts.CreateAsync(ct);
        var deleted = await ReadAsync(LegacyIdCase.LookupForms(legacyIds), rows => rows.Where(r => r.DeletedAt != null && r.ByUser));
        if (deleted.Count == 0)
            return new HashSet<string>();

        // A partial index holds the legacy ids of the live rows and another those of the deleted ones, so each is asked for alone.
        var rows = (await ReadAsync(
                LegacyIdCase.LookupForms(deleted.Select(r => r.LegacyId)),
                rows => rows.Where(r => r.DeletedAt == null).Concat(rows.Where(r => r.DeletedAt != null))))
            .ToLookup(r => LegacyIdCase.Stored(r.LegacyId), StringComparer.Ordinal);
        return legacyIds.Where(id => IsDeletedAfterReplaced(rows[LegacyIdCase.Stored(id)])).ToHashSet(StringComparer.Ordinal);

        Task<List<TreatmentRowLife>> ReadAsync(
            string[] forms, Func<IQueryable<TreatmentRowLife>, IQueryable<TreatmentRowLife>> of) =>
            db.WriteWithHistoryClampLiftedAsync(
                lifted => db.LookUpPlannedForAsync(forms.Length, token => of(Lives(db, forms)).ToListAsync(token), lifted), ct);
    }

    private static bool IsDeletedAfterReplaced(IEnumerable<TreatmentRowLife> rows)
    {
        var bySystem = rows.Where(r => !r.ByUser).ToList();
        var byUser = rows.Where(r => r.ByUser).Max(r => r.DeletedAt);
        return bySystem.Count > 0 && bySystem.TrueForAll(r => r.DeletedAt is { } at && at < byUser)
            && rows.All(r => r.DeletedAt is not null);
    }

    /// <summary>The rows and treatment spans stored under <paramref name="legacyIdForms"/>, deleted ones and the blocks of erased ones included.</summary>
    private static IQueryable<TreatmentRowLife> Lives(NocturneDbContext db, string[] legacyIdForms)
    {
        string[] erasable =
        [
            .. V3CollectionTables.Collections[V3Collection.Treatments].Entities.Select(e => db.Model.FindEntityType(e)!.GetTableName()!),
        ];
        var others = db.StateSpans.IncludingDeleted().WhereCategoryIsCurrent()
            .Where(s => s.LegacyId != null && legacyIdForms.Contains(s.LegacyId))
            .Select(s => new TreatmentRowLife
            {
                LegacyId = s.LegacyId!,
                DeletedAt = s.DeletedAt,
                ByUser = EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty),
            })
            .Concat(db.RecreationBlocks
                .Where(b => b.KeyKind == RecreationBlockKind.LegacyId && erasable.Contains(b.RecordTable) && legacyIdForms.Contains(b.Key))
                .Select(b => new TreatmentRowLife { LegacyId = b.Key, DeletedAt = b.DeletedAt, ByUser = true }));
        return DecomposedTreatmentTables.All.Aggregate(others, (rows, table) => rows.Concat(table.Lives(db, legacyIdForms)));
    }

    /// <inheritdoc />
    public async Task<StoredTreatmentRecords> GetStoredAtAsync(
        IReadOnlyCollection<DateTime> times, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        DateTime[] at = [.. times.Distinct()];
        return await db.WriteWithHistoryClampLiftedAsync(
            lifted => db.LookUpPlannedForAsync(
                at.Length,
                async token =>
                {
                    var records = new List<Core.Models.V4.IV4Record>();
                    foreach (var table in DecomposedTreatmentTables.All)
                        records.AddRange(await table.StoredAtAsync(db, at, token));
                    var spans = await TreatmentSpans(db).AsNoTracking()
                        .Where(s => at.Contains(s.StartTimestamp)).OrderBy(s => s.Id).ToListAsync(token);
                    return new StoredTreatmentRecords(records, [.. spans.Select(StateSpanMapper.ToDomainModel)]);
                },
                lifted),
            ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredGroupRow>?> GetStoredGroupRowsAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        if (!db.HistoryClamped)
            return null;

        if (legacyIds.Count == 0)
            return [];

        string[] ids = [.. legacyIds.Distinct(StringComparer.Ordinal)];
        return await db.WriteWithHistoryClampLiftedAsync(
            async token =>
            {
                var rows = new List<StoredGroupRow>();
                foreach (var table in DecomposedTreatmentTables.All)
                    rows.AddRange(await table.LiveUnderAsync(db, ids, token));
                return rows;
            },
            ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads with the history clamp lifted, as <see cref="GetHeldLegacyIdsAsync"/> does: the rows decide only
    /// the id a re-send is written under, and whether a user delete of its own record skips it.
    /// </remarks>
    public async Task<IReadOnlyList<HeldClientIds>> GetHeldClientIdsAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
    {
        if (legacyIds.Count == 0)
            return [];

        await using var db = await contexts.CreateAsync(ct);
        HashSet<string> ids = [.. legacyIds];
        return await db.WriteWithHistoryClampLiftedAsync(token => HeldClientIdsAsync(db, ids, token), ct);
    }

    private static async Task<List<HeldClientIds>> HeldClientIdsAsync(
        NocturneDbContext db, HashSet<string> ids, CancellationToken ct)
    {
        var held = new List<HeldClientIds>();
        foreach (var table in DecomposedTreatmentTables.All)
            held.AddRange(await table.HeldClientIdsAsync(db, ids, ct));

        var forms = LegacyIdCase.LookupForms(ids);
        held.AddRange((await db.StateSpans.IncludingDeleted().AsNoTracking()
                .Where(s => s.LegacyId != null && forms.Contains(s.LegacyId))
                .WhereBlocksSpanRecreation()
                .Select(s => new { Key = s.LegacyId!, Live = s.DeletedAt == null, s.MetadataJson })
                .ToListAsync(ct))
            .Select(s => new HeldClientIds(s.Key, s.Live, TreatmentClientId.AllOf(s.MetadataJson))));
        held.AddRange((await db.HeldKeysAsync<StateSpanEntity>(RecreationBlockKind.LegacyId, ids, ct))
            .Select(key => new HeldClientIds(key, false, SoftDeleteDedupExtensions.ErasedRecordClientIds)));
        return held;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<(Type Model, string SyncIdentifier), string>> GetFreedSyncIdentifiersAsync(
        string source, IReadOnlyCollection<string> syncIdentifiers, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        string[] ids = [.. syncIdentifiers];
        var freed = new Dictionary<(Type Model, string SyncIdentifier), string>();
        foreach (var table in DecomposedTreatmentTables.All)
        {
            foreach (var (syncIdentifier, legacyId) in await table.FreedSyncIdentifiersAsync(db, source, ids, ct))
                freed[(table.Model, syncIdentifier)] = legacyId;
        }

        return freed;
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> GetDeletedLegacyIdsAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        HashSet<string> ids = [.. legacyIds];
        var deleted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var table in DecomposedTreatmentTables.All)
            deleted.UnionWith(await table.DeletedAsync(db, ids, ct));

        var forms = LegacyIdCase.LookupForms(ids);
        deleted.UnionWith(await db.StateSpans.IncludingDeleted().AsNoTracking()
            .WhereCategoryIsCurrent()
            .Where(s => s.DeletedAt != null && s.LegacyId != null && forms.Contains(s.LegacyId))
            .Select(s => s.LegacyId!)
            .ToListAsync(ct));
        deleted.UnionWith(await db.HeldKeysAsync<StateSpanEntity>(RecreationBlockKind.LegacyId, ids, ct));
        return deleted;
    }

    /// <inheritdoc />
    /// <remarks>Matches the jsonb boolean, so a string <c>"false"</c> is not taken for it.</remarks>
    public async Task<IReadOnlyList<string>> GetLiveInvalidLegacyIdsAsync(CancellationToken ct = default)
    {
        const string invalid = """{"isValid": false}""";
        string[] categories = [.. TreatmentSpanCategories];
        await using var db = await contexts.CreateAsync(ct);
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        await foreach (var row in RowsReadPaging.SearchAsync(
            KeyedRow.Start, key => db.TempBasals.AsNoTracking().After(key.Position), SearchPage,
            t => new KeyedRow(t.Timestamp, t.Id, t.LegacyId),
            t => t.LegacyId != null && EF.Functions.JsonContains(t.AdditionalPropertiesJson!, invalid), ct))
            ids.Add(row.LegacyId!);
        await foreach (var row in RowsReadPaging.SearchAsync(
            KeyedRow.Start, key => db.ProfileActivations.AsNoTracking().After(key.Position), SearchPage,
            p => new KeyedRow(p.Timestamp, p.Id, p.LegacyId),
            p => p.LegacyId != null && EF.Functions.JsonContains(p.AdditionalPropertiesJson!, invalid), ct))
            ids.Add(row.LegacyId!);
        await foreach (var row in RowsReadPaging.SearchAsync(
            KeyedRow.Start, SpansAfter, SearchPage,
            s => new KeyedRow(s.StartTimestamp, s.Id, s.LegacyId),
            s => s.LegacyId != null && categories.Contains(s.Category) && EF.Functions.JsonContains(s.MetadataJson!, invalid), ct))
            ids.Add(row.LegacyId!);
        return [.. ids];

        IOrderedQueryable<StateSpanEntity> SpansAfter(KeyedRow key)
        {
            var (at, id, _) = key;
            return db.StateSpans.AsNoTracking()
                .Where(s => s.StartTimestamp >= at && (s.StartTimestamp > at || s.Id > id))
                .OrderBy(s => s.StartTimestamp).ThenBy(s => s.Id);
        }
    }

    /// <summary>Rows a statement of <see cref="GetLiveInvalidLegacyIdsAsync"/> reads, each with its JSON.</summary>
    private const int SearchPage = 5_000;

    private readonly record struct KeyedRow(DateTime At, Guid Id, string? LegacyId)
    {
        public static readonly KeyedRow Start = new(TimedKey.Start.At, TimedKey.Start.Id, null);

        public TimedKey Position => new(At, Id);
    }

    /// <inheritdoc />
    public async Task StoreDeletedAsync(
        IReadOnlyCollection<Core.Models.V4.IV4Record> records, IReadOnlyCollection<StateSpan> spans,
        CancellationToken ct = default)
    {
        if (records.Count == 0 && spans.Count == 0)
            return;

        await using var db = await contexts.CreateAsync(ct);
        var deletedAt = DateTime.UtcNow;
        foreach (var record in records)
            DecomposedTreatmentTables.Of(record).AddDeleted(db, record, deletedAt);
        foreach (var span in spans)
        {
            var row = StateSpanMapper.ToEntity(span);
            row.DeletedAt = deletedAt;
            db.StateSpans.Add(row);
        }

        await db.SaveChangesAsync(ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A row the user deleted stays under the client id and its tombstone is copied onto every
    /// equivalent, because <see cref="SoftDeleteDedupExtensions.WhereBlocksRecreation{TEntity}"/> blocks
    /// only the id a tombstone carries; left in place, it still reaches an equivalent a later publish
    /// delivers. The rows and holds are read before the transaction the moves and copies commit in.
    /// </remarks>
    public async Task<ClientIdRekey> RekeyClientIdsAsync(
        string source, IReadOnlyList<ClientIdEquivalent> equivalents, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var groups = new Dictionary<string, List<ClientIdEquivalent>>(StringComparer.Ordinal);
        foreach (var equivalent in equivalents)
        {
            var clientId = LegacyIdCase.Stored(equivalent.ClientId)!;
            if (!groups.TryGetValue(clientId, out var group))
                groups[clientId] = group = [];
            group.Add(equivalent);
        }

        if (groups.Count == 0)
            return new ClientIdRekey(0, Written: false);

        string[] clientIds = [.. groups.Keys];
        var stored = new List<(StoredLegacyId Row, bool Live)>();
        foreach (var table in DecomposedTreatmentTables.All)
            stored.AddRange(await table.ClientIdRowsAsync(db, source, clientIds, ct));
        stored.AddRange((await StateSpansFromSource(db, source, clientIds).AsNoTracking()
                .Select(s => new { Key = s.LegacyId!, s.StartTimestamp, Live = s.DeletedAt == null })
                .ToListAsync(ct))
            .Select(s => (new StoredLegacyId(s.Key, s.StartTimestamp), s.Live)));
        if (stored.Count == 0)
            return new ClientIdRekey(0, Written: false);

        var (held, _) = await HeldAsync(db, equivalents.Select(e => e.Id).ToHashSet(), ct);
        var moves = new List<(string From, string To)>();
        var copies = new List<(string From, string[] To)>();
        foreach (var rows in stored.GroupBy(r => r.Row.LegacyId, StringComparer.Ordinal))
        {
            var group = groups[rows.Key];
            if (!rows.Any(r => r.Live))
            {
                string[] unheld = [.. group.Select(e => e.Id).Where(id => !held.Contains(id)).Distinct()];
                if (unheld.Length > 0)
                    copies.Add((rows.Key, unheld));
                continue;
            }

            var storedAt = rows.Select(r => r.Row.At.ToMills()).ToHashSet();
            var target = group.FirstOrDefault(e => storedAt.Contains(e.Mills)) ?? group[0];
            if (!held.Contains(target.Id))
                moves.Add((rows.Key, target.Id));
        }

        if (moves.Count == 0 && copies.Count == 0)
            return new ClientIdRekey(0, Written: false);

        var rekeyed = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            var moved = 0;
            foreach (var (from, to) in moves)
            {
                foreach (var table in DecomposedTreatmentTables.All)
                    moved += await table.RekeyAsync(db, source, from, to, ct);

                moved += await StateSpansFromSource(db, source, [from])
                    .RekeyAsync(LegacyIdCase.Stored(to)!, ct);
            }

            foreach (var (from, to) in copies)
            {
                foreach (var table in DecomposedTreatmentTables.All)
                    await table.AddTombstoneCopiesAsync(db, source, from, to, ct);

                var spanTombstones = await StateSpansFromSource(db, source, [from]).AsNoTracking()
                    .Where(s => s.DeletedAt != null).ToListAsync(ct);
                AddTombstoneCopies(db, spanTombstones, to, (s, id) => s.LegacyId = id);
            }

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return moved;
        });

        return new ClientIdRekey(rekeyed, Written: true);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Saved through the change tracker, which stamps the row as updated: a v3 history reader follows the update
    /// stamp, and would otherwise keep the record under its old id. A row stored under a new id between the read and
    /// the save fails the whole save. The second attempt reads that id as held, so only its own row stays; when
    /// that one fails too, every row stays.
    /// </remarks>
    public async Task<IReadOnlySet<Guid>> HandOverAsync(
        IReadOnlyCollection<LegacyIdHandover> handovers, CancellationToken ct = default)
    {
        if (handovers.Count == 0)
            return new HashSet<Guid>();

        for (var retried = false; ; retried = true)
        {
            try
            {
                return await TryHandOverAsync(handovers, ct);
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation())
            {
                if (retried)
                    return new HashSet<Guid>();
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// A pump suspension is keyed by the event that opened it, so it takes the key along, unless the key has a live one.
    /// Saved through the change tracker, as <see cref="HandOverAsync"/> is, for the same reason.
    /// </remarks>
    public async Task<int> GatherCopiesAsync(IReadOnlyCollection<SecondCopy> copies, CancellationToken ct = default)
    {
        if (copies.Count == 0)
            return 0;

        try
        {
            return await TryGatherCopiesAsync(copies, ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // Another writer stored a row under a key since the read, so the second attempt finds that key held.
            return await TryGatherCopiesAsync(copies, ct);
        }
    }

    private async Task<int> TryGatherCopiesAsync(IReadOnlyCollection<SecondCopy> copies, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                foreach (var table in DecomposedTreatmentTables.All)
                {
                    var gathered = await table.StageGatherAsync(db, copies, token);
                    if (table.Model == typeof(Core.Models.V4.DeviceEvent) && gathered.Count > 0)
                        await StoredCopies.StageGatherAsync(
                            db, db.StateSpans,
                            [
                                .. gathered.Select(c => new SecondCopy(
                                    PumpSuspensionSpanKeys.OfDeviceEvent(c.Key), PumpSuspensionSpanKeys.OfDeviceEvent(c.CopyId))),
                            ],
                            token);
                }

                await StoredCopies.StageGatherAsync(db, TreatmentSpans(db), copies, token);
                return db.ChangeTracker.HasChanges() ? await db.SaveChangesAsync(token) : 0;
            },
            standsWithoutCheck: rows => rows == 0,
            ct: ct);
    }

    /// <inheritdoc />
    public async Task MarkCarbsKeptForSplitAsync(
        IReadOnlyDictionary<string, string> waiting, IReadOnlyCollection<string> written, CancellationToken ct = default)
    {
        if (waiting.Count == 0 && written.Count == 0)
            return;

        await using var db = await contexts.CreateAsync(ct);
        foreach (var (legacyId, mark) in waiting)
        {
            var forms = LegacyIdCase.LookupForms(legacyId);
            await db.CarbIntakes.Where(c => c.LegacyId != null && forms.Contains(c.LegacyId))
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.UpstreamFingerprint, mark), ct);
        }

        var ids = LegacyIdCase.LookupForms(written);
        var marked = (await db.CarbIntakes.AsNoTracking()
                .Where(c => c.LegacyId != null && ids.Contains(c.LegacyId) && c.UpstreamFingerprint != null)
                .Select(c => new { c.Id, c.UpstreamFingerprint })
                .ToListAsync(ct))
            .Where(c => StoredFingerprint.IsKeptForSplit(c.UpstreamFingerprint)).Select(c => c.Id).ToArray();
        if (marked.Length > 0)
            await db.CarbIntakes.Where(c => marked.Contains(c.Id))
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.UpstreamFingerprint, (string?)null), ct);
    }

    /// <summary>
    /// One attempt of <see cref="HandOverAsync"/>, in one transaction under <see cref="WriteBackSentStamp.LockAsync"/>,
    /// so no stamp of the record a row leaves lands on the row after its sends are cleared.
    /// </summary>
    private async Task<IReadOnlySet<Guid>> TryHandOverAsync(
        IReadOnlyCollection<LegacyIdHandover> handovers, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                await WriteBackSentStamp.LockAsync(db, token);
                var heldElsewhere = await HeldBesideAsync(db, handovers, token);
                var moved = new HashSet<Guid>();
                foreach (var table in DecomposedTreatmentTables.All)
                {
                    var rows = handovers
                        .Where(h => h.Model == table.Model && heldElsewhere.Contains(LegacyIdCase.Stored(h.From)!)).ToList();
                    if (rows.Count > 0)
                        moved.UnionWith(await table.StageHandoverAsync(db, rows, token));
                }

                if (moved.Count > 0)
                    await db.SaveChangesAsync(token);
                return moved;
            },
            standsWithoutCheck: moved => moved.Count == 0,
            ct: ct);
    }

    /// <summary>
    /// The ids <paramref name="handovers"/> take rows from that a live row or treatment span beside those rows
    /// holds.
    /// </summary>
    private static async Task<IReadOnlySet<string>> HeldBesideAsync(
        NocturneDbContext db, IReadOnlyCollection<LegacyIdHandover> handovers, CancellationToken ct)
    {
        var from = LegacyIdCase.LookupForms(handovers.Select(h => h.From));
        Guid[] leaving = [.. handovers.Select(h => h.RowId)];
        var held = await TreatmentSpans(db).AsNoTracking()
            .Where(s => s.LegacyId != null && from.Contains(s.LegacyId))
            .Select(s => s.LegacyId!)
            .ToListAsync(ct);
        foreach (var table in DecomposedTreatmentTables.All)
            held.AddRange(await table.LiveLegacyIdsBesideAsync(db, from, leaving, ct));
        return held.Select(id => LegacyIdCase.Stored(id)!).ToHashSet(StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<StoredFingerprint>>> GetFingerprintsFromSourceAsync(
        string source, IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        string[] ids = [.. legacyIds];
        var stored = new List<(string LegacyId, StoredFingerprint Fingerprint)>();
        foreach (var table in DecomposedTreatmentTables.All)
        {
            stored.AddRange((await table.FingerprintsFromSourceAsync(db, source, ids, ct))
                .Select(row => (row.LegacyId, new StoredFingerprint(row.Fingerprint, table.Model))));
        }

        stored.AddRange((await TreatmentSpans(db).FingerprintsFromSourceAsync(SourcedLegacyRows.Spans, source, ids, ct))
            .Select(span => (span.LegacyId, new StoredFingerprint(span.Fingerprint, typeof(StateSpan)))));

        return stored.GroupBy(r => r.LegacyId, StringComparer.Ordinal).ToDictionary(
            g => g.Key, IReadOnlyList<StoredFingerprint> (g) => [.. g.Select(r => r.Fingerprint)], StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task MarkTempBasalsKeptForUnreadAsync(IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
    {
        var ids = LegacyIdCase.LookupForms(legacyIds);
        await using var db = await contexts.CreateAsync(ct);
        await db.TempBasals
            .Where(t => t.LegacyId != null && ids.Contains(t.LegacyId))
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.UpstreamFingerprint, StoredFingerprint.KeptForUnread), ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> GetTempBasalsKeptForUnreadAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
    {
        var ids = LegacyIdCase.LookupForms(legacyIds);
        await using var db = await contexts.CreateAsync(ct);
        return (await db.TempBasals.AsNoTracking()
                .Where(t => t.LegacyId != null && ids.Contains(t.LegacyId)
                    && t.UpstreamFingerprint == StoredFingerprint.KeptForUnread)
                .Select(t => t.LegacyId!)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task StampUnfingerprintedAsync(
        string source, IReadOnlyDictionary<string, string> fingerprints, CancellationToken ct = default)
    {
        if (fingerprints.Count == 0)
            return;

        string[] ids = [.. fingerprints.Keys];
        string[] values = [.. ids.Select(id => fingerprints[id])];
        await using var db = await contexts.CreateAsync(ct);
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.PlanForEachArrayAsync(ids.Length, ct);
            foreach (var table in DecomposedTreatmentTables.All)
                await table.StampUnfingerprintedAsync(db, source, ids, values, ct);
            await TreatmentSpans(db).StampUnfingerprintedAsync(SourcedLegacyRows.Spans, source, ids, values, ct);
            await transaction.CommitAsync(ct);
        });
    }

    /// <inheritdoc />
    public Task RecordSentAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default)
        => StampAsync(records, WriteBackSentStamp.Accepted, ct, deletedToo: true);

    /// <inheritdoc />
    public Task RecordAppliedAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default)
        => StampAsync(records, WriteBackSentStamp.Applied, ct);

    /// <inheritdoc />
    public Task RecordSendingAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default)
        => StampAsync(records, WriteBackSentStamp.Sending, ct);

    private Task StampAsync(
        IReadOnlyList<WriteBackSentRecord> records,
        Func<string?, WriteBackSentRecord, DateTimeOffset, string?> next,
        CancellationToken ct,
        bool deletedToo = false)
        => WriteBackSentStamp.RunAsync(contexts, time, records, next, async (db, stamp, token) =>
        {
            var byCorrelation = new Dictionary<Guid, WriteBackSentRecord>();
            // Stryker disable once Equality : with no row ids the lookups it skips find nothing
            if (stamp.ByRow.Count > 0)
            {
                Guid[] rowIds = [.. stamp.ByRow.Where(r => r.Value.Rows is null).Select(r => r.Key)];
                foreach (var table in DecomposedTreatmentTables.All)
                {
                    foreach (var (id, correlationId) in await table.CorrelationsAsync(db, rowIds, token))
                        byCorrelation[correlationId] = stamp.ByRow[id];
                }
            }

            var leavesOut = records[0].LeavesOut;
            foreach (var table in DecomposedTreatmentTables.All.Where(table => !leavesOut.Contains(table.Model)))
                await table.StampSentAsync(db, stamp, byCorrelation, token);
            if (!leavesOut.Contains(typeof(StateSpan)))
                await stamp.WriteAsync(TreatmentSpans(db), token);

            // The rows it left out still are the record's.
            if (leavesOut.Count > 0)
                return;

            // Before the deleted rows below, which count as rows of their keys once they are written.
            if (stamp.KeysWithoutARow() is { Length: > 0 } takenBack)
            {
                foreach (var table in DecomposedTreatmentTables.All)
                    await table.StampTakenBackAsync(db, stamp, takenBack, token);
                await stamp.WriteTakenBackAsync(TreatmentSpans(db), takenBack, token);
            }

            if (deletedToo && stamp.WithoutTheirRow() is { Count: > 0 } deleted)
            {
                foreach (var table in DecomposedTreatmentTables.All)
                    await table.StampDeletedAsync(db, stamp, deleted, token);
                await stamp.WriteDeletedAsync(TreatmentSpans(db), deleted, token);
            }
        }, ct);

    /// <inheritdoc />
    public Task<bool> RecordRemovalAsync(string key, Func<Task<bool>> remove, CancellationToken ct = default)
    {
        string[] forms = [.. LegacyIdCase.LookupForms(key)];
        var rowIds = WriteBackSendAcceptedQuery.RowIds([key]);
        return WriteBackSentStamp.RemovingAsync(
            contexts, remove,
            async (db, token) =>
            {
                var removals = new List<Func<CancellationToken, Task>>();
                foreach (var table in DecomposedTreatmentTables.All)
                    removals.Add(await table.RemovalAsync(db, forms, rowIds, time, token));
                removals.Add(await WriteBackSentStamp.RemovalAsync(
                    TreatmentSpans(db).Where(s => (s.LegacyId != null && forms.Contains(s.LegacyId)) || rowIds.Contains(s.Id)), time, token));
                return removals;
            },
            ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads past the caller's history clamp, which can hide the copy a document stayed of. The caller names the rows and
    /// learns no other.
    /// </remarks>
    public async Task<IReadOnlySet<Guid>> GetSentRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default)
    {
        if (rowIds.Count == 0)
            return new HashSet<Guid>();

        await using var db = await contexts.CreateAsync(ct);
        Guid[] ids = [.. rowIds];
        return await db.WriteWithHistoryClampLiftedAsync(
            async token => (await KeptSendsAsync(db, ids, deleted: false, byPerson: null, token)).Select(send => send.Id)
                .Concat((await StayedKeysAsync(db, ids, token)).Keys)
                .ToHashSet(),
            ct);
    }

    /// <inheritdoc />
    /// <remarks>Read past the history clamp of the writer, who names the rows.</remarks>
    public async Task<IReadOnlySet<Guid>> GetRowsInTheirDocumentAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default)
    {
        if (rowIds.Count == 0)
            return new HashSet<Guid>();

        await using var db = await contexts.CreateAsync(ct);
        return await db.WriteWithHistoryClampLiftedAsync(InTheirDocumentAsync, ct);

        async Task<IReadOnlySet<Guid>> InTheirDocumentAsync(CancellationToken token)
        {
            var own = (await KeptSendsAsync(db, [.. rowIds], deleted: false, byPerson: null, token))
                .Where(send => WriteBackFingerprint.OwnSendAccepted(send.Kept)).ToList();
            var forms = LegacyIdCase.LookupForms(own.Select(send => send.LegacyId).OfType<string>());
            var withoutThem = new HashSet<string?>();
            foreach (var table in DecomposedTreatmentTables.All)
                withoutThem.UnionWith((await table.KeptSendsUnderAsync(db, forms, token)).Where(send => send.IsOfThisHalfAlone).Select(send => LegacyIdCase.Stored(send.LegacyId)));
            return own.Where(send => send.IsOfThisHalfAlone || send.LegacyId is null || !withoutThem.Contains(LegacyIdCase.Stored(send.LegacyId)))
                .Select(send => send.Id).ToHashSet();
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlySet<Guid>> GetSentDeletedRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default) =>
        SentDeletedRowsAsync(rowIds, _ => true, ct);

    /// <inheritdoc />
    public Task<IReadOnlySet<Guid>> GetDeletedRowsWithADocumentAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default) =>
        SentDeletedRowsAsync(rowIds, send => WriteBackFingerprint.OwnSendAccepted(send.Kept), ct);

    private async Task<IReadOnlySet<Guid>> SentDeletedRowsAsync(
        IReadOnlyCollection<Guid> rowIds, Func<KeptSend, bool> isAsked, CancellationToken ct)
    {
        if (rowIds.Count == 0)
            return new HashSet<Guid>();

        await using var db = await contexts.CreateAsync(ct);
        return (await KeptSendsAsync(db, [.. rowIds], deleted: true, byPerson: null, ct)).Where(isAsked).Select(send => send.Id).ToHashSet();
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<Guid>> GetConnectorsOwnRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default)
    {
        var own = new HashSet<Guid>();
        if (rowIds.Count == 0)
            return own;

        await using var db = await contexts.CreateAsync(ct);
        Guid[] ids = [.. rowIds];
        await AddAsync(db.Boluses.Where(e => e.WriterGrantId == null && e.EditedFields == null));
        await AddAsync(db.CarbIntakes.Where(e => e.WriterGrantId == null && e.EditedFields == null));
        await AddAsync(db.BolusCalculations.Where(e => e.WriterGrantId == null && e.EditedFields == null));
        await AddAsync(db.TempBasals.Where(TempBasalRepository.IsExtendedBolus).Where(e => e.WriterGrantId == null && e.EditedFields == null));
        own.ExceptWith((await StayedKeysAsync(db, [.. own], ct)).Keys);
        return own;

        async Task AddAsync<T>(IQueryable<T> rows) where T : class, IV4TimeSeriesEntity, IWriteBackSent
        {
            var untouched = await rows.AsNoTracking()
                .Where(e => ids.Contains(e.Id)
                    && (e.WriteBackSentFingerprint == null || e.WriteBackSentFingerprint.StartsWith(WriteBackFingerprint.NoSendAccepted)))
                .Select(e => new { e.Id, e.DataSource })
                .ToListAsync(ct);
            own.UnionWith(untouched
                .Where(e => DataSources.IsConnector(e.DataSource) && !DataSources.IsNightscoutConnector(e.DataSource))
                .Select(e => e.Id));
        }
    }

    private static async Task<List<KeptSend>> KeptSendsAsync(
        NocturneDbContext db, Guid[] ids, bool deleted, bool? byPerson, CancellationToken ct)
    {
        var sends = new List<KeptSend>();
        foreach (var table in DecomposedTreatmentTables.All)
            sends.AddRange(await table.KeptSendsAsync(db, ids, deleted, byPerson, ct));
        sends.AddRange(await TreatmentSpans(db).IncludingDeleted()
            .Where(s => ids.Contains(s.Id) && (s.DeletedAt != null) == deleted
                && (byPerson == null || EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty) == byPerson))
            .KeptSendsAsync(s => new KeptSend(s.Id, s.LegacyId, s.Source, s.WriteBackSentFingerprint!), ct));
        return sends;
    }

    /// <summary>The types of record a treatment row can share a duplicate group as.</summary>
    private static IReadOnlyCollection<RecordType> LinkedTypes { get; } =
        [.. V4RecordTables.Deduplicated.Select(t => t.RecordType).Where(type => type != RecordType.SensorGlucose)];

    /// <summary>
    /// Those of the rows in <paramref name="links"/> that are live reports of their record. An event Nocturne inferred beside
    /// one is none: it outlives a person's delete of that, and never goes upstream.
    /// </summary>
    private static async Task<HashSet<Guid>> LiveAmongAsync(NocturneDbContext db, IReadOnlyList<GroupLink> links, CancellationToken ct)
    {
        var live = new HashSet<Guid>();
        foreach (var ofType in links.GroupBy(l => l.RecordType))
        {
            if (V4RecordTables.Deduplicated.FirstOrDefault(t => RecordTypeKeys.Key(t.RecordType) == ofType.Key) is { } table)
                live.UnionWith(await DuplicateGroupPrimaries.LiveIdsAsync(db, table.RecordType, [.. ofType.Select(l => l.RecordId).Distinct()], ct));
        }

        if (links.Any(l => l.RecordType == RecordTypeKeys.Key(RecordType.DeviceEvent)))
        {
            live.ExceptWith((await DuplicateGroupPrimaries.GroupCopies(db.DeviceEvents).AsNoTracking()
                    .Where(e => live.Contains(e.Id))
                    .Select(e => new { e.Id, e.IsInferred, e.DataSource })
                    .ToListAsync(ct))
                .Where(e => DeviceEventPrecedence.IsInferred(e.IsInferred, e.DataSource)).Select(e => e.Id));
        }

        return live;
    }

    /// <summary>
    /// The sends of the deleted copies beside <paramref name="ids"/> in <paramref name="links"/> whose documents stayed,
    /// since another copy still reported the record. A document that was removed is not among them
    /// (<see cref="WriteBackFingerprint.Removed"/>), nor is the original of a pulled copy, whose source took it back itself.
    /// </summary>
    private static async Task<List<KeptSend>> StayedBesideAsync(
        NocturneDbContext db, IReadOnlyCollection<Guid> ids, IReadOnlyList<GroupLink> links, CancellationToken ct)
    {
        Guid[] beside = [.. links.Select(l => l.RecordId).Except(ids)];
        return beside.Length == 0
            ? []
            :
            [
                .. (await KeptSendsAsync(db, beside, deleted: true, byPerson: null, ct))
                    .Where(send => send.NamesADocument && !send.HeldBefore && WriteBackFingerprint.OwnSendAccepted(send.Kept)),
            ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<SentDocument>>> GetStayedDocumentsAsync(
        IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default)
    {
        if (rowIds.Count == 0)
            return new Dictionary<Guid, IReadOnlyList<SentDocument>>();

        await using var db = await contexts.CreateAsync(ct);
        Guid[] ids = [.. rowIds.Distinct()];
        return (await db.WriteWithHistoryClampLiftedAsync(token => StayedForAsync(db, ids, forThemAlone: true, leftBehind: true, token), ct))
            .ToDictionary(row => row.Key, IReadOnlyList<SentDocument> (row) => [.. row.Value.Select(send => send.Document)]);
    }

    /// <summary>
    /// The sends of the documents that stayed for each of <paramref name="ids"/> that is live, the one of the copy stored
    /// last first, under a key no live row holds now. <paramref name="forThemAlone"/> leaves out those another live row
    /// reports too, but for those of copies a row left behind (<see cref="StayedCopies"/>): no row is to be written onto
    /// such a document, and any that is written takes its place. Without <paramref name="leftBehind"/> they are not read.
    /// </summary>
    private static async Task<Dictionary<Guid, List<KeptSend>>> StayedForAsync(
        NocturneDbContext db, Guid[] ids, bool forThemAlone, bool leftBehind, CancellationToken ct)
    {
        var stayedFor = new Dictionary<Guid, List<KeptSend>>();
        var linked = await DuplicateGroupPrimaries.GroupLinksAsync(db, LinkedTypes, ids, ct);
        var left = leftBehind ? await StayedCopies.LinksAsync(db, ids, linked, ct) : [];
        List<GroupLink> links = [.. linked, .. left];
        var stayed = await StayedBesideAsync(db, [], links, ct);
        if (stayed.Count == 0)
            return stayedFor;

        var live = await LiveAmongAsync(db, links, ct);
        var held = await HeldLiveAsync(db, [.. stayed.Select(send => send.Key)], ct);
        foreach (var group in links.GroupBy(l => l.CanonicalId))
        {
            var members = group.Select(l => l.RecordId).ToHashSet();
            var reportedElsewhere = forThemAlone && members.Except(ids).Any(live.Contains);
            List<KeptSend> sends =
            [
                .. stayed.Where(send => members.Contains(send.Id) && !held.Contains(send.Key))
                    .Where(send => !reportedElsewhere || left.Any(l => l.CanonicalId == group.Key && l.RecordId == send.Id))
                    .OrderByDescending(send => send.Id),
            ];
            if (sends.Count == 0)
                continue;
            foreach (var id in ids.Where(id => members.Contains(id) && live.Contains(id)))
                stayedFor[id] = sends;
        }

        return stayedFor;
    }

    /// <summary>
    /// The key of the document that is upstream's of each of <paramref name="ids"/> whose own accepted no send: the one of
    /// the copy stored last of those that stayed for it (<see cref="StayedForAsync"/>).
    /// </summary>
    private static async Task<Dictionary<Guid, string>> StayedKeysAsync(
        NocturneDbContext db, Guid[] ids, CancellationToken ct, bool leftBehind = true)
    {
        var stayed = await StayedForAsync(db, ids, forThemAlone: false, leftBehind, ct);
        if (stayed.Count == 0)
            return [];

        var own = (await KeptSendsAsync(db, [.. stayed.Keys], deleted: false, byPerson: null, ct))
            .Where(send => WriteBackFingerprint.OwnSendAccepted(send.Kept)).Select(send => send.Id).ToHashSet();
        return stayed.Where(row => !own.Contains(row.Key)).ToDictionary(row => row.Key, row => row.Value[0].Key);
    }

    /// <summary>Those of <paramref name="keys"/> a live treatment row or span holds as its legacy id.</summary>
    private static async Task<HashSet<string>> HeldLiveAsync(NocturneDbContext db, string[] keys, CancellationToken ct)
    {
        var forms = LegacyIdCase.LookupForms(keys);
        List<string> held = await TreatmentSpans(db).AsNoTracking()
            .Where(s => s.LegacyId != null && forms.Contains(s.LegacyId))
            .Select(s => s.LegacyId!)
            .ToListAsync(ct);
        foreach (var table in DecomposedTreatmentTables.All)
            held.AddRange(await table.LiveLegacyIdsBesideAsync(db, keys, [], ct));
        var live = held.Select(LegacyIdCase.Stored).ToHashSet();
        return [.. keys.Where(key => live.Contains(LegacyIdCase.Stored(key)))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DeletedDocument>> GetDeletedDocumentsAsync(
        IReadOnlyCollection<Guid> rowIds, bool asOneDocument = false, CancellationToken ct = default)
    {
        if (rowIds.Count == 0)
            return [];

        await using var db = await contexts.CreateAsync(ct);
        Guid[] ids = [.. rowIds.Distinct()];
        return await db.WriteWithHistoryClampLiftedAsync(token => DeletedDocumentsAsync(db, ids, asOneDocument, token), ct);
    }

    private static async Task<IReadOnlyList<DeletedDocument>> DeletedDocumentsAsync(
        NocturneDbContext db, Guid[] ids, bool asOneDocument, CancellationToken ct)
    {
        if (asOneDocument && await AnyLiveAsync(db, ids, ct))
            return [];

        var linked = await DuplicateGroupPrimaries.GroupLinksAsync(db, LinkedTypes, ids, ct);
        var left = await StayedCopies.LinksAsync(db, ids, linked, ct);
        List<GroupLink> links = [.. linked, .. left];
        var groups = links.ToLookup(l => l.RecordId, l => l.CanonicalId);
        var live = await LiveAmongAsync(db, links, ct);
        var reported = links.Where(l => live.Contains(l.RecordId)).Select(l => l.CanonicalId).ToHashSet();

        // A person's delete takes the copies a history clamp hides from them too, of which they are told nothing.
        var gone = links.Where(l => !reported.Contains(l.CanonicalId)).ToList();
        Guid[] withCopies = [.. ids.Union(gone.Select(l => l.RecordId))];
        var byPerson = (await KeptSendsAsync(db, withCopies, deleted: true, byPerson: true, ct)).Where(IsToGo).ToList();
        var originals = byPerson.Where(send => send.HeldBefore && WriteBackFingerprint.OwnSendAccepted(send.Kept)).ToList();
        var documents = new List<(Guid Row, SentDocument Document)>();
        foreach (var send in byPerson)
        {
            if (!send.HeldBefore)
                documents.Add((AskedRowOf(send), send.Document));
            else if (originals.Contains(send)
                && !originals.Any(other => other.Key != send.Key && groups[other.Id].Intersect(groups[send.Id]).Any()))
                documents.Add((AskedRowOf(send), send.Document));
            // An imported record whose original stays may still have been sent in a document of its own.
            else if (!DataSources.IsNightscoutConnector(send.Source))
                documents.Add((AskedRowOf(send), new SentDocument(send.Key, IsNocturnes: true)));
        }

        var bySystem = (await KeptSendsAsync(db, ids, deleted: true, byPerson: false, ct))
            .Where(send => !DataSources.IsNightscoutConnector(send.Source) && IsToGo(send)).ToList();
        documents.AddRange(bySystem.Select(send => (send.Id, new SentDocument(send.Key, IsNocturnes: true))));
        documents.AddRange((await StayedBesideAsync(db, ids, gone, ct)).Select(send => (AskedRowOf(send), send.Document)));
        if (left.Any(l => reported.Contains(l.CanonicalId)))
        {
            var ofTheirOwn = (await KeptSendsAsync(db, [.. live], deleted: false, byPerson: null, ct))
                .Where(send => WriteBackFingerprint.OwnSendAccepted(send.Kept)).SelectMany(send => groups[send.Id]).ToHashSet();
            var askedDeleted = ids.Where(id => !live.Contains(id)).SelectMany(id => groups[id].Select(group => (Group: group, Id: id)))
                .ToLookup(row => row.Group, row => row.Id);
            List<GroupLink> beside =
                [.. left.Where(l => reported.Contains(l.CanonicalId) && ofTheirOwn.Contains(l.CanonicalId) && askedDeleted.Contains(l.CanonicalId))];
            documents.AddRange((await StayedBesideAsync(db, ids, beside, ct))
                .Select(send => (askedDeleted[beside.First(l => l.RecordId == send.Id).CanonicalId].First(), send.Document)));
        }

        if (documents.Count == 0)
            return [];

        var held = await HeldLiveAsync(db, [.. documents.Select(d => d.Document.Id).Distinct()], ct);
        var ofOneHalf = byPerson.Concat(bySystem).Where(send => send.IsOfThisHalfAlone && held.Contains(send.Key)).Select(send => send.Key).ToHashSet();
        var withNoOther = new HashSet<string>();
        if (ofOneHalf.Count > 0)
        {
            var forms = LegacyIdCase.LookupForms(ofOneHalf);
            var beside = new List<KeptSend>();
            // A note under the id was sent with the dose, but holds none.
            foreach (var table in DecomposedTreatmentTables.All.Where(table => table.Model == typeof(Bolus) || table.Model == typeof(CarbIntake)))
                beside.AddRange(await table.KeptSendsUnderAsync(db, forms, ct));
            var alone = await OnlyTheirDocumentHoldsAsync(db, [.. beside.Select(send => send.Id)], ct);
            withNoOther.UnionWith(beside.Where(send => alone.Contains(send.Id)).Select(send => LegacyIdCase.Stored(send.Key)!));
        }

        return
        [
            .. documents.Distinct().Select(d =>
            {
                var isOfOneHalf = ofOneHalf.Contains(d.Document.Id);
                return new DeletedDocument(
                    d.Row, d.Document, held.Contains(d.Document.Id) && !isOfOneHalf, isOfOneHalf,
                    isOfOneHalf && withNoOther.Contains(LegacyIdCase.Stored(d.Document.Id)!));
            }),
        ];

        bool IsToGo(KeptSend send) => send.NamesADocument && !groups[send.Id].Any(reported.Contains);
        Guid AskedRowOf(KeptSend send) => ids.Contains(send.Id) ? send.Id : ids.First(id => groups[id].Intersect(groups[send.Id]).Any());
    }

    private static async Task<bool> AnyLiveAsync(NocturneDbContext db, Guid[] ids, CancellationToken ct)
    {
        foreach (var table in DecomposedTreatmentTables.All)
        {
            if (await table.AnyLiveAsync(db, ids, ct))
                return true;
        }

        return await TreatmentSpans(db).AnyAsync(s => ids.Contains(s.Id) && s.DeletedAt == null, ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<Guid>> GetRowsWithLiveCopiesAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default)
    {
        if (rowIds.Count == 0)
            return new HashSet<Guid>();

        await using var db = await contexts.CreateAsync(ct);
        var links = await DuplicateGroupPrimaries.GroupLinksAsync(db, LinkedTypes, [.. rowIds], ct);
        var live = await LiveAmongAsync(db, links, ct);
        return links.GroupBy(l => l.CanonicalId, l => l.RecordId)
            .SelectMany(group => group.Where(id => rowIds.Contains(id) && group.Any(other => other != id && live.Contains(other))))
            .ToHashSet();
    }

    /// <inheritdoc />
    /// <remarks>Read past the history clamp of the writer, who is told nothing of the copies.</remarks>
    public async Task<IReadOnlySet<Guid>> GetRowsOnlyTheirDocumentHoldsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default)
    {
        if (rowIds.Count == 0)
            return new HashSet<Guid>();

        await using var db = await contexts.CreateAsync(ct);
        return await db.WriteWithHistoryClampLiftedAsync(token => OnlyTheirDocumentHoldsAsync(db, [.. rowIds], token), ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlySet<Guid>> GetRowsWithASentCopyAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default)
    {
        if (rowIds.Count == 0)
            return new HashSet<Guid>();

        await using var db = await contexts.CreateAsync(ct);
        return await db.WriteWithHistoryClampLiftedAsync<IReadOnlySet<Guid>>(
            async token =>
            {
                var links = await DuplicateGroupPrimaries.GroupLinksAsync(db, LinkedTypes, [.. rowIds], token);
                var sent = (await KeptSendsAsync(db, [.. links.Select(l => l.RecordId).Union(rowIds)], deleted: false, byPerson: null, token))
                    .Where(send => WriteBackFingerprint.SendAccepted(send.Kept)).Select(send => send.Id).ToHashSet();
                var groups = links.Where(l => sent.Contains(l.RecordId)).Select(l => l.CanonicalId).ToHashSet();
                return rowIds.Where(id => sent.Contains(id) || links.Any(l => l.RecordId == id && groups.Contains(l.CanonicalId))).ToHashSet();
            },
            ct);
    }

    private static async Task<HashSet<Guid>> OnlyTheirDocumentHoldsAsync(NocturneDbContext db, Guid[] ids, CancellationToken ct)
    {
        var links = await DuplicateGroupPrimaries.GroupLinksAsync(db, LinkedTypes, ids, ct);
        var live = await LiveAmongAsync(db, links, ct);
        var sent = (await KeptSendsAsync(db, [.. live.Union(ids)], deleted: false, byPerson: null, ct))
            .Where(send => WriteBackFingerprint.OwnSendAccepted(send.Kept)).Select(send => send.Id).ToHashSet();
        var groups = links.Where(l => sent.Contains(l.RecordId) || (live.Contains(l.RecordId) && IsPulled(l)))
            .ToLookup(l => l.CanonicalId, l => l.RecordId);
        return [.. ids.Where(id => sent.Contains(id) && links.Where(l => l.RecordId == id).All(l => groups[l.CanonicalId].All(other => other == id)))];
    }

    /// <summary>Whether the Nightscout connector pulled the linked record. A link can hold its source in lower case.</summary>
    private static bool IsPulled(GroupLink link) =>
        string.Equals(link.DataSource, DataSources.NightscoutConnector, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    /// <remarks>One query of each table when nothing was taken back, as for nearly every upload.</remarks>
    public async Task<IReadOnlyList<TakenBackCopy>> GetCopiesOfTakenBackAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default)
    {
        if (keys.Count == 0)
            return [];

        await using var db = await contexts.CreateAsync(ct);
        string[] forms = [.. LegacyIdCase.LookupForms(keys)];
        var rowIds = WriteBackSendAcceptedQuery.RowIds(keys);
        return await db.WriteWithHistoryClampLiftedAsync(CopiesAsync, ct);

        async Task<IReadOnlyList<TakenBackCopy>> CopiesAsync(CancellationToken token)
        {
            var takenBack = await UnderAsync(deleted: true, token);
            if (takenBack.Count == 0)
                return [];

            var sentAgain = await UnderAsync(deleted: false, token);
            var documents = (await KeptSendsAsync(db, [.. takenBack.Keys], deleted: true, byPerson: null, token))
                .Where(send => !send.HeldBefore && WriteBackFingerprint.OwnSendAccepted(send.Kept)).Select(send => send.Id).ToHashSet();
            var left = await StayedCopies.LinksOfCopiesAsync(db, [.. documents], token);
            // With the groups that the rows which left are in now, whose other copies can hold their dose upstream.
            List<GroupLink> links =
            [
                .. await DuplicateGroupPrimaries.GroupLinksAsync(
                    db, LinkedTypes, [.. takenBack.Keys.Union(sentAgain.Keys).Union(left.Select(l => l.RecordId))], token),
                .. left,
            ];
            var live = await LiveAmongAsync(db, links, token);
            var pulled = RowsBeside(IsPulled);
            var ofTheirOwn = (await KeptSendsAsync(db, [.. live], deleted: false, byPerson: null, token))
                .Where(send => WriteBackFingerprint.OwnSendAccepted(send.Kept)).Select(send => send.Id).ToHashSet();
            var heldBeside = RowsBeside(l => ofTheirOwn.Contains(l.RecordId) && !sentAgain.ContainsKey(l.RecordId));
            return
            [
                .. links.GroupBy(l => l.CanonicalId, l => l.RecordId).SelectMany(group =>
                    from of in @group
                    let key = takenBack.GetValueOrDefault(of) ?? sentAgain.GetValueOrDefault(of)
                    where key is not null
                    from row in @group
                    where live.Contains(row) && !sentAgain.ContainsKey(row) && !pulled.Contains(row)
                    select new TakenBackCopy(of, key, sentAgain.ContainsKey(of), row, documents.Contains(of),
                        ofTheirOwn.Contains(row) ? CopyHeldIn.ItsOwn : heldBeside.Contains(row) ? CopyHeldIn.AnotherCopys : CopyHeldIn.NoOther)).Distinct(),
            ];

            HashSet<Guid> RowsBeside(Func<GroupLink, bool> isHeld)
            {
                var groups = links.Where(l => live.Contains(l.RecordId) && isHeld(l)).Select(l => l.CanonicalId).ToHashSet();
                return [.. links.Where(l => groups.Contains(l.CanonicalId)).Select(l => l.RecordId)];
            }
        }

        async Task<Dictionary<Guid, string>> UnderAsync(bool deleted, CancellationToken token)
        {
            var under = new Dictionary<Guid, string>();
            foreach (var table in DecomposedTreatmentTables.All)
            {
                foreach (var (id, legacyId) in await table.IdsUnderAsync(db, forms, rowIds, deleted, token))
                    under[id] = legacyId ?? id.ToString();
            }

            return under;
        }
    }

    /// <inheritdoc />
    /// <remarks>Read past the history clamp of the writer, who is told nothing of the copy.</remarks>
    public async Task<string?> GetHeldCopyKeyAsync(Guid recordId, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.WriteWithHistoryClampLiftedAsync(
            async token => await DuplicateGroupServing.CopyLegacyIdAsync(db, recordId, DataSources.NightscoutConnector, token)
                ?? (await StayedKeysAsync(db, [recordId], token, leftBehind: false)).GetValueOrDefault(recordId),
            ct);
    }

    /// <inheritdoc />
    /// <remarks>Read past the history clamp of the writer, who is told nothing of the copies.</remarks>
    public async Task<IReadOnlyList<CopyBehindAConnectors>> GetCopiesBehindConnectorsAsync(
        IReadOnlyCollection<Guid> rowIds, bool withTheirMeals = false, CancellationToken ct = default)
    {
        if (rowIds.Count == 0)
            return [];

        await using var db = await contexts.CreateAsync(ct);
        return await db.WriteWithHistoryClampLiftedAsync<IReadOnlyList<CopyBehindAConnectors>>(
            async token =>
            {
                Guid[] ids = [.. rowIds];
                if (withTheirMeals)
                {
                    var halves = db.Boluses.Select(b => new { b.Id, b.CorrelationId }).Concat(db.CarbIntakes.Select(c => new { c.Id, c.CorrelationId }));
                    var meals = halves.Where(half => ids.Contains(half.Id)).Select(half => half.CorrelationId);
                    ids = [.. ids.Union(await halves.Where(half => half.CorrelationId != null && meals.Contains(half.CorrelationId)).Select(half => half.Id).ToListAsync(token))];
                }

                var links = await DuplicateGroupPrimaries.GroupLinksAsync(db, [RecordType.Bolus, RecordType.CarbIntake], ids, token);
                if (links.Count == 0)
                    return [];

                var live = await LiveAmongAsync(db, links, token);
                var sends = (await KeptSendsAsync(db, [.. live], deleted: false, byPerson: null, token)).ToLookup(send => send.Id, send => send.Kept);
                var stayed = await StayedKeysAsync(db, [.. live], token, leftBehind: false);
                return
                [
                    .. from @group in links.Where(link => live.Contains(link.RecordId)).GroupBy(link => link.CanonicalId)
                    where !@group.Any(IsPulled)
                    from shown in @group
                    where shown.IsPrimary && DataSources.IsConnector(shown.DataSource)
                        && !stayed.ContainsKey(shown.RecordId) && !sends[shown.RecordId].Any(WriteBackFingerprint.OwnSendAccepted)
                    from copy in @group
                    where !DataSources.IsConnector(copy.DataSource)
                    select new CopyBehindAConnectors(shown.RecordId, copy.RecordId, sends[copy.RecordId].Any(WriteBackFingerprint.SendAccepted)),
                ];
            },
            ct);
    }

    /// <inheritdoc />
    public async Task<string?> GetLegacyIdAsync(Guid rowId, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.WriteWithHistoryClampLiftedAsync(
            async token =>
            {
                foreach (var table in DecomposedTreatmentTables.All)
                {
                    if (await table.IdsUnderAsync(db, [], [rowId], deleted: false, token) is [var (_, legacyId)])
                        return legacyId;
                }

                return null;
            },
            ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<Guid>> GetCarbsOfMealAsync(Guid bolusId, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.WriteWithHistoryClampLiftedAsync<IReadOnlySet<Guid>>(
            async token => (await db.CarbIntakes.AsNoTracking()
                .Where(c => c.CorrelationId != null && db.Boluses.Any(b => b.Id == bolusId && b.CorrelationId == c.CorrelationId))
                .Select(c => c.Id)
                .ToListAsync(token)).ToHashSet(),
            ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Guid, Type>> GetLiveRowsUnderAsync(string key, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        string[] forms = [.. LegacyIdCase.LookupForms([key])];
        return await db.WriteWithHistoryClampLiftedAsync<IReadOnlyDictionary<Guid, Type>>(
            async token =>
            {
                var rows = new Dictionary<Guid, Type>();
                foreach (var table in DecomposedTreatmentTables.All)
                {
                    foreach (var (id, _) in await table.IdsUnderAsync(db, forms, [], deleted: false, token))
                        rows[id] = table.Model;
                }

                return rows;
            },
            ct);
    }

    /// <inheritdoc />
    /// <remarks>Read past the history clamp of the writer, who is told nothing of it.</remarks>
    public async Task<EverStored> GetEverStoredAsync(
        string? key, IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        string[] forms = key is null ? [] : [.. LegacyIdCase.LookupForms([key])];
        // A record with no legacy id goes upstream under its own id.
        Guid[] ids = [.. rowIds.Concat(Guid.TryParse(key, out var own) ? [own] : []).Distinct()];
        return await db.WriteWithHistoryClampLiftedAsync(
            async token =>
            {
                var sends = new List<string>();
                var kinds = new HashSet<Type>();
                var groups = new HashSet<Guid>();
                foreach (var table in DecomposedTreatmentTables.All)
                {
                    var rows = await table.EverUnderAsync(db, forms, ids, token);
                    if (rows.Count > 0)
                        kinds.Add(table.Model);
                    groups.UnionWith(rows.Select(row => row.Group).OfType<Guid>());
                    sends.AddRange(rows.Select(row => row.Sends).OfType<string>().Where(WriteBackFingerprint.SendAccepted));
                }

                // Only the two halves of a meal are stored under keys of their own.
                Guid?[] shared = [.. groups];
                if (shared.Length > 0 && !kinds.Contains(typeof(Bolus))
                    && await db.Boluses.IncludingDeleted().AsNoTracking().AnyAsync(b => shared.Contains(b.CorrelationId), token))
                    kinds.Add(typeof(Bolus));
                if (shared.Length > 0 && !kinds.Contains(typeof(CarbIntake))
                    && await db.CarbIntakes.IncludingDeleted().AsNoTracking().AnyAsync(c => shared.Contains(c.CorrelationId), token))
                    kinds.Add(typeof(CarbIntake));

                if (await db.StateSpans.IncludingDeleted().AsNoTracking()
                        .AnyAsync(s => (s.LegacyId != null && forms.Contains(s.LegacyId)) || ids.Contains(s.Id), token))
                    kinds.Add(typeof(StateSpan));
                return new EverStored(kinds, sends, time.GetUtcNow());
            },
            ct);
    }

    /// <inheritdoc />
    /// <remarks>Read past the history clamp of the writer, who is told nothing of the copy.</remarks>
    public async Task<bool> IsWrittenOntoAsync(string key, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        string[] forms = [.. LegacyIdCase.LookupForms([key])];
        var rowIds = WriteBackSendAcceptedQuery.RowIds([key]);
        return await db.WriteWithHistoryClampLiftedAsync(
            async token =>
            {
                if (rowIds.Length > 0 && (await KeptSendsAsync(db, rowIds, deleted: false, byPerson: null, token))
                        .Any(send => send.LegacyId is null && WriteBackFingerprint.OwnSendAccepted(send.Kept)))
                    return true;

                foreach (var table in DecomposedTreatmentTables.All)
                {
                    if ((await table.KeptSendsUnderAsync(db, forms, token)).Any(send => WriteBackFingerprint.OwnSendAccepted(send.Kept)))
                        return true;
                }

                return false;
            },
            ct);
    }

    /// <summary>Stages a user tombstone like each of <paramref name="tombstones"/> under each of <paramref name="keys"/>.</summary>
    internal static void AddTombstoneCopies<T>(
        NocturneDbContext context, IEnumerable<T> tombstones, string[] keys, Action<T, string> setKey)
        where T : class, IIdentified
    {
        foreach (var row in tombstones)
        {
            foreach (var key in keys)
            {
                var copy = (T)context.Entry(row).CurrentValues.ToObject();
                copy.Id = Guid.CreateVersion7();
                setKey(copy, key);
                context.Add(copy);
                context.Entry(copy).Property(NocturneDbContext.DeletedByUserProperty).CurrentValue = true;
            }
        }
    }

    private static async Task<HeldLegacyIds> HeldAsync(NocturneDbContext db, HashSet<string> legacyIds, CancellationToken ct)
    {
        var rows = new List<(string Key, bool Live)>();
        foreach (var table in DecomposedTreatmentTables.All)
            rows.AddRange(await table.BlockingAsync(db, legacyIds, ct));

        var spans = await db.GetBlockingSpanLegacyIdsAsync(legacyIds, ct);
        rows.AddRange(spans.Held.Select(id => (id, !spans.DeletedByUser.Contains(id))));

        var blocks = RecreationBlocks<string>.From(rows);
        return blocks.ToHeldLegacyIds();
    }

    /// <summary>
    /// The live spans of <see cref="TreatmentSpanCategories"/> that no activity wrote
    /// (<see cref="StateSpanOrigin.NotWrittenFromActivity"/>).
    /// </summary>
    internal static IQueryable<StateSpanEntity> TreatmentSpans(NocturneDbContext db)
    {
        string[] categories = [.. TreatmentSpanCategories];
        return db.StateSpans.Where(s => categories.Contains(s.Category)).Where(StateSpanOrigin.NotWrittenFromActivity);
    }

    private static IQueryable<StateSpanEntity> StateSpansFromSource(
        NocturneDbContext db, string source, string[] legacyIds) =>
        db.StateSpans.IncludingDeleted().FromSource(SourcedLegacyRows.Spans, source, legacyIds).WhereBlocksSpanRecreation();
}
