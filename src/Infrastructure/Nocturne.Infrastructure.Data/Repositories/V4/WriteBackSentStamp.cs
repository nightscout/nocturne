using Microsoft.EntityFrameworkCore;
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

    /// <summary><see cref="IWriteBackSentRecords.GetDeletedSentKeysAsync"/> over one table, whatever live row holds the keys.</summary>
    public static async Task<IEnumerable<string>> DeletedSentKeysAsync<T>(
        this IQueryable<T> rows, Guid[] rowIds, CancellationToken ct)
        where T : class, IWriteBackSent =>
        await rows.IncludingDeleted().AsNoTracking().WhereSendAccepted()
            .Where(e => rowIds.Contains(e.Id) && e.DeletedAt != null && e.LegacyId != ""
                && EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty))
            .Select(e => e.LegacyId ?? e.Id.ToString())
            .ToListAsync(ct);

    /// <summary><see cref="IWriteBackSentKeys.GetSentKeysAsync"/> over one table whose rows are named by their legacy id.</summary>
    public static async Task<IEnumerable<string>> SentKeysAsync<T>(
        this IQueryable<T> rows, IReadOnlyCollection<string> ids, CancellationToken ct)
        where T : class, IWriteBackSent
    {
        var forms = LegacyIdCase.LookupForms(ids);
        var rowIds = RowIds(ids);
        return (await rows.AsNoTracking().WhereSendAccepted()
                .Where(e => (e.LegacyId != null && forms.Contains(e.LegacyId)) || rowIds.Contains(e.Id))
                .Select(e => new { e.Id, e.LegacyId })
                .ToListAsync(ct))
            .Select(e => e.LegacyId ?? e.Id.ToString());
    }

    /// <summary><see cref="IWriteBackSentKeys.GetSentKeysAsync"/> over one table whose rows are named by their original id.</summary>
    public static async Task<IEnumerable<string>> SentKeysByOriginalIdAsync<T>(
        this IQueryable<T> rows, IReadOnlyCollection<string> ids, CancellationToken ct)
        where T : class, IOriginalIdentified, IWriteBackFingerprinted
    {
        var forms = LegacyIdCase.LookupForms(ids);
        var rowIds = RowIds(ids);
        return (await rows.AsNoTracking().WhereSendAccepted()
                .Where(e => (e.OriginalId != null && forms.Contains(e.OriginalId)) || rowIds.Contains(e.Id))
                .Select(e => new { e.Id, e.OriginalId })
                .ToListAsync(ct))
            .Select(e => e.OriginalId ?? e.Id.ToString());
    }

    private static Guid[] RowIds(IEnumerable<string> ids) =>
        [.. ids.Select(id => Guid.TryParse(id, out var row) ? row : (Guid?)null).OfType<Guid>()];
}

/// <summary>A row of a record write-back sends, that send, and what the row stores of earlier ones.</summary>
internal sealed record SentRow(Guid Id, WriteBackSentRecord Sent, string? Stored, string? Key = null);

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
        WriteBackFingerprint.Accepted(stored, sent.Documents, now, sent.Replaced);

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

    /// <summary>Stamps the live rows among <paramref name="rows"/> a record names by its legacy id or its own.</summary>
    public async Task WriteAsync<T>(IQueryable<T> rows, CancellationToken ct)
        where T : class, IIdentified, IWriteBackSent
    {
        var ids = LegacyIdCase.LookupForms(ByLegacyId.Keys);
        Guid[] rowIds = [.. ByRow.Keys];
        var found = await rows.AsNoTracking()
            .Where(e => (e.LegacyId != null && ids.Contains(e.LegacyId)) || rowIds.Contains(e.Id))
            .Select(e => new { e.Id, e.LegacyId, e.WriteBackSentFingerprint })
            .ToListAsync(ct);
        // A delete that commits after the read above keeps the stamp.
        await WriteAsync(
            rows.IncludingDeleted(),
            found.Select(r => new SentRow(r.Id, ByRow.GetValueOrDefault(r.Id) ?? NamedBy(r.LegacyId)!, r.WriteBackSentFingerprint, r.LegacyId)),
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
    /// Stamps the live rows among <paramref name="rows"/> a record names by their original id or their own.
    /// An original id is not read under <see cref="LegacyIdCase.Stored"/>, so it is looked up in that form.
    /// </summary>
    public async Task WriteByOriginalIdAsync<T>(IQueryable<T> rows, CancellationToken ct)
        where T : class, IOriginalIdentified, IWriteBackFingerprinted
    {
        var ids = LegacyIdCase.LookupForms(ByLegacyId.Keys);
        Guid[] rowIds = [.. ByRow.Keys];
        var found = await rows.AsNoTracking()
            .Where(e => (e.OriginalId != null && ids.Contains(e.OriginalId)) || rowIds.Contains(e.Id))
            .Select(e => new { e.Id, e.OriginalId, e.WriteBackSentFingerprint })
            .ToListAsync(ct);
        await WriteAsync(
            rows,
            found.Select(r => new SentRow(
                r.Id, ByRow.GetValueOrDefault(r.Id) ?? NamedBy(LegacyIdCase.Stored(r.OriginalId))!, r.WriteBackSentFingerprint)),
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
}
