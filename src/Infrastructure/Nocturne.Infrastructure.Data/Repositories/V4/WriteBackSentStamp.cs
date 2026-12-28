using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary><see cref="WriteBackFingerprint.SendAccepted"/> in a query.</summary>
internal static class WriteBackSendAcceptedQuery
{
    /// <summary>The rows of <paramref name="rows"/> whose record upstream accepted a send of.</summary>
    public static IQueryable<T> WhereSendAccepted<T>(this IQueryable<T> rows)
        where T : class, IWriteBackFingerprinted =>
        rows.Where(e => e.WriteBackSentFingerprint != null
            && !e.WriteBackSentFingerprint.StartsWith(WriteBackFingerprint.NoSendAccepted));

    /// <summary>What the rows of <paramref name="rows"/> that hold a send upstream accepted say of their documents.</summary>
    public static async Task<List<KeptSend>> KeptSendsAsync<T>(
        this IQueryable<T> rows, Expression<Func<T, KeptSend>> read, CancellationToken ct)
        where T : class, IWriteBackFingerprinted =>
        await rows.AsNoTracking().WhereSendAccepted().Select(read).ToListAsync(ct);

    /// <summary>
    /// <see cref="IWriteBackSentKeys.GetRowsOfDeleteAsync"/> over one table, of which <paramref name="named"/> are the
    /// live rows the delete names. A person's delete takes the copies of those with it, also what a history clamp hides.
    /// </summary>
    public static async Task<IEnumerable<RowOfDelete>> RowsOfDeleteAsync<T>(
        this NocturneDbContext db, IQueryable<T> live, Expression<Func<T, bool>> named, Expression<Func<T, KeyValuePair<Guid, string?>>> read,
        CancellationToken ct)
        where T : class, IWriteBackFingerprinted
    {
        Guid[] ids = await live.AsNoTracking().Where(named).Select(e => e.Id).ToArrayAsync(ct);
        if (ids.Length == 0)
            return [];

        if (V4RecordTables.RecordTypeOf(typeof(T)) is { } recordType)
            ids = [.. ids.Union((await DuplicateGroupPrimaries.GroupLinksAsync(db, recordType, ids, ct)).Select(l => l.RecordId))];
        var rows = await db.WriteWithHistoryClampLiftedAsync(
            token => live.AsNoTracking().Where(e => ids.Contains(e.Id)).Select(read).ToListAsync(token), ct);
        return rows.Select(row => new RowOfDelete(row.Key, row.Value ?? row.Key.ToString()));
    }

    /// <summary><see cref="IWriteBackSentKeys.GetSentDocumentsOfDeletedAsync"/> over one table.</summary>
    public static async Task<IEnumerable<SentDocument>> SentDocumentsOfDeletedAsync<T>(
        this NocturneDbContext db, IQueryable<T> rows, IReadOnlyCollection<Guid> rowIds, Expression<Func<T, KeptSend>> read, CancellationToken ct)
        where T : class, IWriteBackFingerprinted, ISoftDeletable =>
        (await db.WriteWithHistoryClampLiftedAsync(
            token => rows.IncludingDeleted().Where(e => e.DeletedAt != null && rowIds.Contains(e.Id)).KeptSendsAsync(read, token), ct))
        .Where(send => !send.HeldBefore || (send.DeletedByPerson && WriteBackFingerprint.OwnSendAccepted(send.Kept)))
        .Select(send => send.Document);

    /// <summary>
    /// <see cref="IWriteBackSentKeys.GetDocumentsOfOvertakenAsync"/> over <paramref name="named"/>, the rows of each table
    /// that <paramref name="key"/> names, live or deleted.
    /// </summary>
    /// <remarks>
    /// Only the rows deleted last count: the send was stamped on each deleted row of the key, and an earlier delete may
    /// have been a person's where the last was the source's.
    /// </remarks>
    public static async Task<IReadOnlyList<SentDocument>> DocumentsOfOvertakenAsync(
        this IWriteBackSentKeys keys, NocturneDbContext db, string key, IReadOnlyList<IQueryable<NamedRow>> named, CancellationToken ct)
    {
        var rows = await db.WriteWithHistoryClampLiftedAsync(async token =>
        {
            List<NamedRow> all = [];
            foreach (var table in named)
                all.AddRange(await table.ToListAsync(token));
            return all;
        }, ct);
        if (!rows.Any(row => KeptSend.IsOfASite(row.Source)))
            return [new SentDocument(key, IsNocturnes: true)];
        if (rows.Any(row => row.DeletedAt is null))
            return [];

        var last = rows.Max(row => row.DeletedAt);
        return await keys.GetSentDocumentsOfDeletedAsync([.. rows.Where(row => row.DeletedAt == last).Select(row => row.Id)], ct);
    }

    /// <summary>The ids among <paramref name="ids"/> that are a row's uuid.</summary>
    public static Guid[] RowIds(IEnumerable<string> ids) =>
        [.. ids.Select(id => Guid.TryParse(id, out var row) ? row : (Guid?)null).OfType<Guid>()];
}

/// <summary>A row a key names, with its data source.</summary>
internal sealed record NamedRow(Guid Id, string? Source, DateTime? DeletedAt);

/// <summary>A row that holds a send upstream accepted.</summary>
/// <param name="Id">The row.</param>
/// <param name="LegacyId">The id its record has upstream; null for one that goes under the row's uuid.</param>
/// <param name="Source">Its data source.</param>
/// <param name="Kept">What it stores of the sends.</param>
internal sealed record KeptSend(Guid Id, string? LegacyId, string? Source, string Kept)
{
    /// <summary>
    /// Whether a person or a credential deleted the row, rather than the system. Read only for
    /// <see cref="IWriteBackSentKeys.GetSentDocumentsOfDeletedAsync"/>.
    /// </summary>
    public bool DeletedByPerson { get; init; }

    public string Key => LegacyId ?? Id.ToString();

    /// <summary>Whether <see cref="Key"/> names a document: an empty legacy id is that of carbs sent in their bolus's.</summary>
    public bool NamesADocument => Key.Length > 0;

    /// <summary>
    /// Whether upstream held the record's document before Nocturne had the record, because the Nightscout connector pulled
    /// it or a migration imported it.
    /// </summary>
    public bool HeldBefore => IsOfASite(Source);

    public static bool IsOfASite(string? source) =>
        DataSources.IsNightscoutConnector(source) || (source is not null && DataSources.NamesNoSingleUploader.Contains(source));

    public SentDocument Document => new(Key, IsNocturnes: !HeldBefore);
}

/// <summary>A row of a record write-back sends, that send, and what the row stores of earlier ones.</summary>
internal sealed record SentRow(Guid Id, WriteBackSentRecord Sent, string? Stored, string? Key = null)
{
    /// <summary>A row under <paramref name="legacyId"/>, which the send may have carried in the document of another record alone.</summary>
    public static SentRow Of(Guid id, string? legacyId, WriteBackSentRecord sent, string? stored) =>
        new(id, sent.IsOf(id, legacyId) ? sent : sent with { OnlyCarried = true }, stored, legacyId);
}

/// <summary>
/// One stamp of what write-back sent onto the rows of its records (<see cref="IWriteBackSends"/>), over
/// whichever tables hold them.
/// </summary>
internal sealed class WriteBackSentStamp
{
    /// <summary>Serialises the stamps of a tenant, each of which reads what its rows store and writes it on.</summary>
    private const int LockClass = 0x4E57_4253;

    private readonly Func<string?, WriteBackSentRecord, DateTimeOffset, string?> _next;
    private readonly DateTimeOffset _now;
    private readonly HashSet<Guid> _rows = [];
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);

    private WriteBackSentStamp(
        IReadOnlyList<WriteBackSentRecord> records,
        Func<string?, WriteBackSentRecord, DateTimeOffset, string?> next,
        DateTimeOffset now)
    {
        _next = next;
        _now = now;
        foreach (var record in records)
        {
            if (record.LegacyId is { Length: > 0 } legacyId)
                ByLegacyId[LegacyIdCase.Stored(legacyId)!] = record;
            else if (record.RecordId is { } recordId)
                ByRow[recordId] = record;
            foreach (var row in record.Rows ?? [])
                ByRow[row] = record;
        }
    }

    public Dictionary<string, WriteBackSentRecord> ByLegacyId { get; } = new(StringComparer.Ordinal);

    public Dictionary<Guid, WriteBackSentRecord> ByRow { get; } = [];

    /// <summary>The records of which neither the own row nor one under their legacy id is among those written so far, by the own row's id.</summary>
    public IReadOnlyDictionary<Guid, WriteBackSentRecord> WithoutTheirRow()
    {
        var left = new Dictionary<Guid, WriteBackSentRecord>();
        foreach (var record in ByLegacyId.Values.Concat(ByRow.Values))
        {
            if (record.RecordId is { } id && !_rows.Contains(id)
                && (record.LegacyId is not { Length: > 0 } key || !_keys.Contains(LegacyIdCase.Stored(key)!)))
                left[id] = record;
        }

        return left;
    }

    /// <summary>
    /// The legacy ids of the records none of whose rows are among those written so far: a deleted copy whose document
    /// stayed for another record keeps the sends that record makes to it.
    /// </summary>
    public string[] KeysWithoutARow() => [.. ByLegacyId.Keys.Where(key => !_keys.Contains(key))];

    /// <summary>
    /// The names of the records none of whose rows are among those written so far. A record is written live first, so
    /// what is left of a send upstream accepted is of records that were deleted while it was on its way. A sink that
    /// cannot tell a legacy id from a row's uuid names a record by both.
    /// </summary>
    public RowNames Unwritten() => new(
        [.. KeysWithoutARow().Where(key => !Guid.TryParse(key, out var row) || !_rows.Contains(row))],
        [.. ByRow.Keys.Where(row => !_rows.Contains(row) && !_keys.Contains(row.ToString()))]);

    /// <summary>What names rows to stamp.</summary>
    /// <param name="Keys">Their legacy or original ids.</param>
    /// <param name="Rows">Their own ids.</param>
    public sealed record RowNames(string[] Keys, Guid[] Rows)
    {
        public bool Any => Keys.Length + Rows.Length > 0;
    }

    /// <summary>
    /// Stamps the deleted rows of <paramref name="rows"/> under <paramref name="keys"/> that hold a send upstream accepted.
    /// </summary>
    public async Task WriteTakenBackAsync<T>(IQueryable<T> rows, string[] keys, CancellationToken ct)
        where T : class, IWriteBackSent
    {
        var ids = LegacyIdCase.LookupForms(keys);
        var stored = rows.IncludingDeleted();
        var found = await stored.AsNoTracking().WhereSendAccepted()
            .Where(e => e.DeletedAt != null && e.LegacyId != null && ids.Contains(e.LegacyId))
            .Select(e => new { e.Id, e.LegacyId, e.WriteBackSentFingerprint })
            .ToListAsync(ct);
        await WriteAsync(
            stored, found.Select(r => new SentRow(r.Id, NamedBy(LegacyIdCase.Stored(r.LegacyId))!, r.WriteBackSentFingerprint)), ct);
    }

    /// <summary>
    /// The record that names a row by <paramref name="legacyId"/>. A row's legacy id is read under
    /// <see cref="LegacyIdCase.Stored"/>, as the records are keyed.
    /// </summary>
    public WriteBackSentRecord? NamedBy(string? legacyId) => legacyId is not null ? ByLegacyId.GetValueOrDefault(legacyId) : null;

    /// <summary>
    /// Runs <paramref name="stamp"/> in one transaction, under a lock on the tenant, so two sends of one
    /// record cannot each write over what the other added. <paramref name="next"/> gives what a row stores
    /// from what it stored, its record and the time: <see cref="Accepted"/>, <see cref="Sending"/> or
    /// <see cref="Applied"/>.
    /// </summary>
    /// <remarks>
    /// Runs with the member history clamp lifted: the record was sent because its writer may write it, and a
    /// clamped member's edit of a record dated before the window would otherwise stamp nothing, leaving it
    /// reading as never sent.
    /// </remarks>
    public static async Task RunAsync(
        INocturneDbContextFactory contexts,
        TimeProvider time,
        IReadOnlyList<WriteBackSentRecord> records,
        Func<string?, WriteBackSentRecord, DateTimeOffset, string?> next,
        Func<NocturneDbContext, WriteBackSentStamp, CancellationToken, Task> stamp,
        CancellationToken ct)
    {
        if (records.Count == 0)
            return;

        await using var db = await contexts.CreateAsync(ct);
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.WriteWithHistoryClampLiftedAsync(
                async token =>
                {
                    await LockAsync(db, token);
                    await stamp(db, new WriteBackSentStamp(records, next, time.GetUtcNow()), token);
                    // Stryker disable once Boolean : the lift hands back what the write returns, and nothing reads it
                    return true;
                },
                ct);
            await transaction.CommitAsync(ct);
        });
    }

    /// <summary><see cref="WriteBackFingerprint.Accepted"/> for a row of <paramref name="sent"/>.</summary>
    public static string? Accepted(string? stored, WriteBackSentRecord sent, DateTimeOffset now) =>
        WriteBackFingerprint.Accepted(stored, sent.Documents, now, sent.Replaced, sent.OnlyCarried);

    /// <summary><see cref="WriteBackFingerprint.Sending"/> for a row of <paramref name="sent"/>.</summary>
    public static string? Sending(string? stored, WriteBackSentRecord sent, DateTimeOffset now) =>
        WriteBackFingerprint.Sending(stored, sent.Documents, now, sent.Replaced);

    /// <summary><see cref="WriteBackFingerprint.Applied"/> for a row of <paramref name="sent"/>.</summary>
    public static string? Applied(string? stored, WriteBackSentRecord sent, DateTimeOffset now) =>
        WriteBackFingerprint.Applied(stored, sent.Documents, now, sent.RecordAccepted);

    /// <summary>
    /// Takes the lock <see cref="RunAsync"/> stamps under, for a write that carries what a row stores over to
    /// a row that replaces it, or clears it, so no stamp commits between the read and the write and is lost, or
    /// lands after the clear. A stamp takes no other advisory lock but writes rows under this one, so a writer
    /// may take it after its own advisory locks, and must take it before it writes a row.
    /// </summary>
    public static Task LockAsync(NocturneDbContext db, CancellationToken ct) =>
        db.LockForTransactionAsync(LockClass, db.TenantId, ct);

    /// <summary>
    /// Stamps the live rows among <paramref name="rows"/> a record names by its legacy id or its own, or the deleted ones
    /// <paramref name="deleted"/> names.
    /// </summary>
    public async Task WriteAsync<T>(IQueryable<T> rows, CancellationToken ct, RowNames? deleted = null)
        where T : class, IIdentified, IWriteBackSent
    {
        var ids = LegacyIdCase.LookupForms(deleted?.Keys ?? [.. ByLegacyId.Keys]);
        Guid[] rowIds = deleted?.Rows ?? [.. ByRow.Keys];
        var found = await (deleted is null ? rows : rows.IncludingDeleted().Where(e => e.DeletedAt != null)).AsNoTracking()
            .Where(e => (e.LegacyId != null && ids.Contains(e.LegacyId)) || rowIds.Contains(e.Id))
            .Select(e => new { e.Id, e.LegacyId, e.WriteBackSentFingerprint })
            .ToListAsync(ct);
        // A delete that commits after the read above keeps the stamp.
        await WriteAsync(
            rows.IncludingDeleted(),
            found.Select(r => SentRow.Of(r.Id, r.LegacyId, ByRow.GetValueOrDefault(r.Id) ?? NamedBy(r.LegacyId)!, r.WriteBackSentFingerprint)),
            ct);
    }

    /// <summary>
    /// Stamps the deleted rows among <paramref name="rows"/> of the records <see cref="WithoutTheirRow"/> names, each only
    /// while it holds the legacy id its record was sent under, or was sent under none.
    /// </summary>
    public async Task WriteDeletedAsync<T>(
        IQueryable<T> rows, IReadOnlyDictionary<Guid, WriteBackSentRecord> records, CancellationToken ct)
        where T : class, IWriteBackSent
    {
        Guid[] ids = [.. records.Keys];
        var stored = rows.IncludingDeleted();
        var found = await stored.AsNoTracking()
            .Where(e => ids.Contains(e.Id) && e.DeletedAt != null)
            .Select(e => new { e.Id, e.LegacyId, e.WriteBackSentFingerprint })
            .ToListAsync(ct);
        await WriteAsync(
            stored,
            found.Where(r => records[r.Id].LegacyId is not { Length: > 0 } sentUnder || LegacyIdCase.Stored(sentUnder) == LegacyIdCase.Stored(r.LegacyId))
                .Select(r => new SentRow(r.Id, records[r.Id], r.WriteBackSentFingerprint)),
            ct);
    }

    /// <summary>
    /// <see cref="WriteAsync{T}(IQueryable{T}, CancellationToken, RowNames?)"/> for rows a record names by their original id.
    /// It is not read under <see cref="LegacyIdCase.Stored"/>, so it is looked up in that form.
    /// </summary>
    public async Task WriteByOriginalIdAsync<T>(IQueryable<T> rows, CancellationToken ct, RowNames? deleted = null)
        where T : class, IOriginalIdentified, IWriteBackFingerprinted, ISoftDeletable
    {
        var ids = LegacyIdCase.LookupForms(deleted?.Keys ?? [.. ByLegacyId.Keys]);
        Guid[] rowIds = deleted?.Rows ?? [.. ByRow.Keys];
        var found = await (deleted is null ? rows : rows.IncludingDeleted().Where(e => e.DeletedAt != null)).AsNoTracking()
            .Where(e => (e.OriginalId != null && ids.Contains(e.OriginalId)) || rowIds.Contains(e.Id))
            .Select(e => new { e.Id, e.OriginalId, e.WriteBackSentFingerprint })
            .ToListAsync(ct);
        await WriteAsync(
            rows.IncludingDeleted(),
            found.Select(r => new SentRow(
                r.Id, ByRow.GetValueOrDefault(r.Id) ?? NamedBy(LegacyIdCase.Stored(r.OriginalId))!, r.WriteBackSentFingerprint,
                LegacyIdCase.Stored(r.OriginalId))),
            ct);
    }

    /// <summary>Stamps each of <paramref name="sent"/> among <paramref name="rows"/> whose value changes, in one statement.</summary>
    public async Task WriteAsync<T>(IQueryable<T> rows, IEnumerable<SentRow> sent, CancellationToken ct)
        where T : class, IWriteBackFingerprinted
    {
        var stamped = new Dictionary<Guid, string>();
        foreach (var row in sent)
        {
            _rows.Add(row.Id);
            if (row.Key is not null)
                _keys.Add(row.Key);
            if (_next(row.Stored, row.Sent, _now) is { } value && value != row.Stored)
                stamped[row.Id] = value;
        }

        if (stamped.Count == 0)
            return;

        Guid[] rowIds = [.. stamped.Keys];
        string[] values = [.. stamped.Values];
        await rows
            .Where(e => rowIds.Contains(e.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(
                e => e.WriteBackSentFingerprint, e => values[Array.IndexOf(rowIds, e.Id)]), ct);
    }

    /// <summary>
    /// <see cref="IWriteBackSends.RecordRemovalAsync"/> over the tables <paramref name="read"/> reads, each with
    /// <see cref="RemovalAsync"/>. Runs with the member history clamp lifted, as <see cref="RunAsync"/> does.
    /// </summary>
    public static async Task<bool> RemovingAsync(
        INocturneDbContextFactory contexts,
        Func<Task<bool>> remove,
        Func<NocturneDbContext, CancellationToken, Task<List<Func<CancellationToken, Task>>>> read,
        CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        var removals = await db.WriteWithHistoryClampLiftedAsync(token => read(db, token), ct);
        if (!await remove())
            return false;

        await db.WriteWithHistoryClampLiftedAsync(
            async token =>
            {
                foreach (var record in removals)
                    await record(token);
                // Stryker disable once Boolean : the lift hands back what the write returns, and nothing reads it
                return true;
            },
            ct);
        return true;
    }

    /// <summary>
    /// Reads what the deleted rows among <paramref name="rows"/> store of accepted sends, and gives the write that keeps
    /// they are gone upstream. It leaves a row whose value has changed since, by a send accepted meanwhile.
    /// </summary>
    public static async Task<Func<CancellationToken, Task>> RemovalAsync<T>(IQueryable<T> rows, TimeProvider time, CancellationToken ct)
        where T : class, IWriteBackFingerprinted, ISoftDeletable
    {
        var deleted = rows.IncludingDeleted().Where(e => e.DeletedAt != null);
        var kept = await deleted.AsNoTracking().WhereSendAccepted()
            .Select(e => new { e.Id, Stored = e.WriteBackSentFingerprint! })
            .ToListAsync(ct);
        return async token =>
        {
            foreach (var row in kept)
            {
                var removed = WriteBackFingerprint.Removed(row.Stored, time.GetUtcNow());
                await deleted.Where(e => e.Id == row.Id && e.WriteBackSentFingerprint == row.Stored)
                    .ExecuteUpdateAsync(u => u.SetProperty(e => e.WriteBackSentFingerprint, removed), token);
            }
        };
    }
}
