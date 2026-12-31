using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Repositories.Health;

/// <summary>
/// Which row each record of a health series batch writes, for every writer of such a table. A record has up to
/// two keys: its sync key (<see cref="SoftDeleteDedupExtensions.SyncKey(ISyncDedupable)"/>), and its id, which
/// names a row by <c>OriginalId</c> or by the primary key it derives (<see cref="Mappers.RecordIdKey.ParseIdToGuid"/>).
/// </summary>
/// <remarks>
/// <para>
/// For one key a live row wins over a deleted one and over a block (<see cref="RecreationBlockStore"/>). A record
/// either of whose keys then names one the user deleted is not written, whatever the other key names. Otherwise it
/// writes the live row of its sync key, else the live row of its id, else the row of its id that the system deleted,
/// which it revives: an insert beside that row would collide with its primary key. When a live row already has the sync
/// key the revived row would hold, the record writes that live row, and the deleted one stays as it is. A row the
/// system deleted that only the sync key names stays as it is, and a new row is stored beside it.
/// </para>
/// <para>
/// Of the records of a batch that share a key or a row, the last that is not refused is written. The sync key of the
/// row a record writes counts as a key of that record.
/// </para>
/// <para>
/// What a record writes onto a row follows <see cref="PersonEdits"/>, so a writer saves the plan inside
/// <see cref="PersonEdits.AgainAsync{TRow, TResult}"/>.
/// </para>
/// <para>
/// The unique indexes span the whole tenant, so a history-clamped writer's keys are read again with the clamp
/// lifted where it is shown no live row. A row found only then is answered as the writer sent the record, under the
/// row's id, and as updated even when it already held the same. A record that would move such a row into the window is
/// refused (<see cref="HistoryClampRefusalException"/>).
/// </para>
/// </remarks>
/// <param name="DeletedByUser">The positions of the records not written because the user deleted them, in batch order.</param>
/// <param name="RefusedMoves">The positions of the records not written because they would move a hidden row into the window, in batch order.</param>
/// <param name="Writes">The records written, in batch order. The rows are changed in the context and not saved.</param>
internal sealed record HealthSeriesUpsertPlan<TEntity>(
    IReadOnlyList<int> DeletedByUser, IReadOnlyList<int> RefusedMoves, IReadOnlyList<HealthSeriesUpsertPlan<TEntity>.Write> Writes)
    where TEntity : class
{
    /// <param name="Position">The record's position in the batch.</param>
    /// <param name="Row">The row it writes. One that is <see cref="UpsertOutcome.Created"/> is not in the context yet.</param>
    /// <param name="Outcome">What the save does to the row.</param>
    /// <param name="Answer">What the writer is told once the save is done.</param>
    public sealed record Write(int Position, TEntity Row, UpsertOutcome Outcome, TEntity Answer);

    /// <exception cref="HistoryClampRefusalException">Nothing is written, and a record of the batch was refused for a move.</exception>
    public void ThrowIfOnlyRefused()
    {
        if (Writes.Count == 0 && RefusedMoves.Count > 0)
            throw new HistoryClampRefusalException();
    }

    public IEnumerable<TEntity> Inserted => Writes.Where(w => w.Outcome == UpsertOutcome.Created).Select(w => w.Row);
}

/// <inheritdoc cref="HealthSeriesUpsertPlan{TEntity}"/>
internal static class HealthSeriesUpsertPlan
{
    public static async Task<HealthSeriesUpsertPlan<TEntity>> CreateAsync<TModel, TEntity>(
        NocturneDbContext db, IEnumerable<TModel> records, Func<TModel, TEntity> toEntity, Action<TEntity, TModel> applyUpdate,
        Func<TEntity, long> recencyMillsOf, CancellationToken ct)
        where TModel : class, IProcessableDocument
        where TEntity : class, ITenantScoped, ISoftDeletable, IOriginalIdentified, ISyncDedupable
    {
        var sent = records.Select(model => new Sent<TModel, TEntity>(model, toEntity(model))).ToList();
        var stored = await StoredKeys<TEntity>.ReadAsync(db, sent, ct);
        var matches = sent.Select(stored.Match).ToList();
        var refusedMoves = Enumerable.Range(0, sent.Count)
            .Where(i => matches[i].Row is { } row && stored.IsHidden(row) && !PersonEdits.KeepsTime(row, db.AuditContext)
                && HistoryClampRefusalException.Refuses(db, recencyMillsOf(sent[i].Entity)))
            .ToList();
        foreach (var position in refusedMoves)
            matches[position] = (true, null);
        var refusedAMove = refusedMoves.ToHashSet();
        var last = LastOfEachKey(sent, matches);

        var deletedByUser = new List<int>();
        var writes = new List<HealthSeriesUpsertPlan<TEntity>.Write>();
        for (var position = 0; position < sent.Count; position++)
        {
            var (model, entity) = sent[position];
            var (refused, row) = matches[position];
            if (refused)
            {
                if (!refusedAMove.Contains(position))
                    deletedByUser.Add(position);
            }
            else if (!last.Contains(position))
                continue;
            else if (row is null)
                writes.Add(new(position, entity, UpsertOutcome.Created, entity));
            else
            {
                PersonEdits.Write(row, db.AuditContext, () => row.UpsertKeepingSyncKey(() => applyUpdate(row, model)));
                row.DeletedAt = null;
                var entry = db.Entry(row);
                db.CutToStored(entry);
                if (stored.IsHidden(row))
                {
                    (entity.Id, entity.OriginalId) = (row.Id, row.OriginalId);
                    writes.Add(new(position, row, UpsertOutcome.Updated, entity));
                }
                else
                    writes.Add(new(
                        position, row, NocturneDbContext.WritesNothing(entry) ? UpsertOutcome.Unchanged : UpsertOutcome.Updated, row));
            }
        }

        return new(deletedByUser, refusedMoves, writes);
    }

    /// <summary>
    /// The positions left when each record gives way to a later one with one of its keys or its row.
    /// A record that itself gives way, or that is refused, takes nothing from the ones before it.
    /// </summary>
    private static HashSet<int> LastOfEachKey<TModel, TEntity>(
        List<Sent<TModel, TEntity>> sent, List<(bool Refused, TEntity? Row)> matches)
        where TModel : class, IProcessableDocument
        where TEntity : class, IIdentified, ISyncDedupable
    {
        var last = new HashSet<int>();
        var taken = new HashSet<object>();
        for (var position = sent.Count - 1; position >= 0; position--)
        {
            var (refused, row) = matches[position];
            var entity = sent[position].Entity;
            object?[] keys = [entity.Id, entity.SyncKey(), row, row?.SyncKeyOnceUpserted(entity)];
            if (refused || keys.OfType<object>().Any(taken.Contains))
                continue;

            taken.UnionWith(keys.OfType<object>());
            last.Add(position);
        }

        return last;
    }

    private sealed record Sent<TModel, TEntity>(TModel Model, TEntity Entity)
        where TModel : class, IProcessableDocument
    {
        /// <summary>The id the record came with. One that came with none has a primary key no row can hold yet.</summary>
        public string? Id => string.IsNullOrEmpty(Model.Id) ? null : Model.Id;
    }

    /// <summary>The rows and blocks that a batch's keys name.</summary>
    private sealed class StoredKeys<TEntity>
        where TEntity : class, ITenantScoped, ISoftDeletable, IOriginalIdentified, ISyncDedupable
    {
        private readonly NocturneDbContext _db;
        private readonly HashSet<TEntity> _hidden = new(ReferenceEqualityComparer.Instance);
        private ILookup<string, TEntity> _bySyncKey;
        private ILookup<string, TEntity> _byOriginalId;
        private Dictionary<Guid, TEntity> _byPrimaryKey;
        private IReadOnlySet<string> _blockedSyncKeys = new HashSet<string>();
        private IReadOnlySet<string> _blockedOriginalIds = new HashSet<string>();
        private IReadOnlySet<string> _blockedPrimaryKeys = new HashSet<string>();

        private StoredKeys(NocturneDbContext db, IReadOnlyCollection<TEntity> rows)
        {
            _db = db;
            (_bySyncKey, _byOriginalId, _byPrimaryKey) = Index(rows);
        }

        public static async Task<StoredKeys<TEntity>> ReadAsync<TModel>(
            NocturneDbContext db, List<Sent<TModel, TEntity>> sent, CancellationToken ct)
            where TModel : class, IProcessableDocument
        {
            var shown = await RowsAsync(db, sent, ct);
            var stored = new StoredKeys<TEntity>(db, shown);
            if (db.HistoryClamped && sent.Where(stored.MissesALiveRow).ToList() is { Count: > 0 } missed)
            {
                stored._hidden.UnionWith(await db.WriteWithHistoryClampLiftedAsync(token => RowsAsync(db, missed, token), ct));
                stored._hidden.ExceptWith(shown);
                (stored._bySyncKey, stored._byOriginalId, stored._byPrimaryKey) = Index([.. shown, .. stored._hidden]);
            }

            await stored.ReadRowsBesideRevivedAsync(sent, ct);

            var named = sent.Where(s => s.Id is not null).ToList();
            stored._blockedSyncKeys = await db.GetStoredSyncKeyBlocksAsync(sent.Select(s => s.Entity), ct);
            stored._blockedOriginalIds = await db.HeldKeysAsync<TEntity>(RecreationBlockKind.OriginalId, named.Select(s => s.Id!), ct);
            stored._blockedPrimaryKeys = await db.HeldKeysAsync<TEntity>(
                RecreationBlockKind.Id, named.Select(s => s.Entity.Id.ToString()), ct);
            return stored;
        }

        /// <summary>Reads the live rows that hold the sync key of a row this batch would revive.</summary>
        private async Task ReadRowsBesideRevivedAsync<TModel>(List<Sent<TModel, TEntity>> sent, CancellationToken ct)
            where TModel : class, IProcessableDocument
        {
            var revived = sent.Where(s => Live(RowsOfSyncKey(s)) is null).Select(RowOfId).OfType<TEntity>()
                .Where(row => row.DeletedAt is not null && row.SyncKey() is not null).ToList();
            if (revived.Count == 0)
                return;

            var beside = await ReadAsync(ct);
            if (_db.HistoryClamped)
            {
                var all = await _db.WriteWithHistoryClampLiftedAsync(ReadAsync, ct);
                _hidden.UnionWith(all.Except(beside).Except(_byPrimaryKey.Values));
                beside = all;
            }

            (_bySyncKey, _byOriginalId, _byPrimaryKey) = Index([.. _byPrimaryKey.Values.Union(beside)]);

            async Task<List<TEntity>> ReadAsync(CancellationToken token) =>
                [.. (await _db.Set<TEntity>().IncludingDeleted().GoverningRowsBySyncKeyAsync(revived, token)).Values
                    .Where(row => row.DeletedAt is null)];
        }

        public bool IsHidden(TEntity row) => _hidden.Contains(row);

        public (bool Refused, TEntity? Row) Match<TModel>(Sent<TModel, TEntity> sent)
            where TModel : class, IProcessableDocument
        {
            var bySyncKey = RowsOfSyncKey(sent);
            var byId = RowsOfId(sent);
            var refused =
                IsHeld(bySyncKey, sent.Entity.SyncKey() is { } key && _blockedSyncKeys.Contains(key))
                || IsHeld(byId, sent.Id is { } id
                    && (_blockedOriginalIds.Contains(id) || _blockedPrimaryKeys.Contains(sent.Entity.Id.ToString())));
            if (refused)
                return (true, null);

            var row = Live(bySyncKey) ?? RowOfId(sent);
            return (false, row?.DeletedAt is null ? row : LiveRowBeside(row, sent.Entity) ?? row);
        }

        /// <summary>The live row with the sync key <paramref name="deleted"/> would hold once it is revived.</summary>
        private TEntity? LiveRowBeside(TEntity deleted, TEntity uploaded) =>
            deleted.SyncKeyOnceUpserted(uploaded) is { } key ? Live([.. _bySyncKey[key]]) : null;

        private TEntity? RowOfId<TModel>(Sent<TModel, TEntity> sent)
            where TModel : class, IProcessableDocument
        {
            var rows = RowsOfId(sent);
            return Live(rows) ?? rows.FirstOrDefault();
        }

        private bool MissesALiveRow<TModel>(Sent<TModel, TEntity> sent)
            where TModel : class, IProcessableDocument =>
            (sent.Entity.SyncKey() is not null && Live(RowsOfSyncKey(sent)) is null)
            || (sent.Id is not null && Live(RowsOfId(sent)) is null);

        private bool IsHeld(List<TEntity> rows, bool blocked) =>
            Live(rows) is null && (blocked || rows.Any(row => _db.BlocksRecreation(row)));

        private static TEntity? Live(List<TEntity> rows) => rows.Find(row => row.DeletedAt is null);

        private List<TEntity> RowsOfSyncKey<TModel>(Sent<TModel, TEntity> sent)
            where TModel : class, IProcessableDocument =>
            sent.Entity.SyncKey() is { } key ? [.. _bySyncKey[key]] : [];

        private List<TEntity> RowsOfId<TModel>(Sent<TModel, TEntity> sent)
            where TModel : class, IProcessableDocument
        {
            if (sent.Id is not { } id)
                return [];

            var rows = _byOriginalId[id].ToList();
            if (_byPrimaryKey.TryGetValue(sent.Entity.Id, out var row) && !rows.Contains(row))
                rows.Add(row);
            return rows;
        }

        private static (ILookup<string, TEntity>, ILookup<string, TEntity>, Dictionary<Guid, TEntity>) Index(
            IReadOnlyCollection<TEntity> rows) =>
            (rows.Where(r => r.SyncKey() is not null).ToLookup(r => r.SyncKey()!, StringComparer.Ordinal),
             rows.Where(r => r.OriginalId is not null).ToLookup(r => r.OriginalId!, StringComparer.Ordinal),
             rows.ToDictionary(r => r.Id));

        /// <summary>The rows either key of <paramref name="sent"/> names, tracked and each once.</summary>
        private static async Task<HashSet<TEntity>> RowsAsync<TModel>(
            NocturneDbContext db, List<Sent<TModel, TEntity>> sent, CancellationToken ct)
            where TModel : class, IProcessableDocument
        {
            var set = db.Set<TEntity>().IncludingDeleted();
            var bySyncKey = await set.GoverningRowsBySyncKeyAsync(sent.Select(s => s.Entity), ct);
            var rows = new HashSet<TEntity>(bySyncKey.Values, ReferenceEqualityComparer.Instance);

            var named = sent.Where(s => s.Id is not null).ToList();
            if (named.Count == 0)
                return rows;

            var keys = named.Select(s => s.Entity.Id).Distinct().ToList();
            var ids = named.Select(s => s.Entity.OriginalId).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            // OriginalId has no index in every series table, and only an ObjectId is ever stored there.
            rows.UnionWith(await (ids.Count == 0
                    ? set.Where(e => keys.Contains(e.Id))
                    : set.Where(e => (e.OriginalId != null && ids.Contains(e.OriginalId)) || keys.Contains(e.Id)))
                .ToListAsync(ct));
            return rows;
        }
    }
}
