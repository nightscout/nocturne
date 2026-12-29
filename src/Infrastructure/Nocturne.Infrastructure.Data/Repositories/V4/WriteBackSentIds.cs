using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary><see cref="IWriteBackSentIds{T}"/> over the rows of one kind of document.</summary>
public abstract class WriteBackSentIds<T>(INocturneDbContextFactory contexts, ILogger logger) : IWriteBackSentIds<T>
{
    /// <summary>A stored row of a document, deleted ones included.</summary>
    /// <param name="Id">The row's id.</param>
    /// <param name="SentId">The id upstream accepted the document under, as the row keeps it.</param>
    /// <param name="IsDeleted">Whether the row is deleted.</param>
    /// <param name="IsPulled">Whether its source says that upstream held the document before.</param>
    /// <param name="IsStamped">Whether an accepted send is kept on it.</param>
    /// <param name="IsReplaced">Whether it was deleted before another row of the document was stored.</param>
    protected sealed record Row(Guid Id, string? SentId, bool IsDeleted, bool IsPulled, bool IsStamped = true, bool IsReplaced = false);

    /// <summary>The rows of each document of <paramref name="ids"/> that has any, by the id it was asked for.</summary>
    protected abstract Task<IReadOnlyDictionary<string, IReadOnlyList<Row>>> RowsAsync(
        NocturneDbContext db, IReadOnlyCollection<string> ids, CancellationToken ct);

    /// <summary>Writes each of <paramref name="sentIds"/> onto its row (<see cref="WriteAsync{TEntity}"/>).</summary>
    protected abstract Task WriteAsync(NocturneDbContext db, IReadOnlyDictionary<Guid, string> sentIds, CancellationToken ct);

    /// <summary>Whether the rows of a document whose send can have replaced none of another writer leave that open.</summary>
    protected virtual bool MayBeAnothers(string id, IReadOnlyList<Row> rows) => Standing(rows).Any(row => row.IsPulled);

    /// <summary>The live rows of a document, or all of them once it is deleted.</summary>
    private static IEnumerable<Row> Standing(IReadOnlyList<Row> rows) =>
        rows.Any(row => !row.IsDeleted) ? rows.Where(row => !row.IsDeleted) : rows;

    /// <inheritdoc />
    /// <remarks>
    /// Runs with the member history clamp lifted, as <see cref="WriteBackSentStamp.RunAsync"/> does, and by statement,
    /// so no save stamps the row as changed.
    /// </remarks>
    public async Task RecordSentAsync(IReadOnlyCollection<SentDocument> sent, CancellationToken ct = default)
    {
        if (sent.Count == 0)
            return;

        try
        {
            await StampAsync(sent, ct);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "{Count} documents upstream accepted could not be recorded, so a delete of them stays here", sent.Count);
        }
    }

    private async Task StampAsync(IReadOnlyCollection<SentDocument> sent, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        await db.WriteWithHistoryClampLiftedAsync(
            async token =>
            {
                var stored = await RowsAsync(db, [.. sent.Select(d => d.Id).Distinct(StringComparer.Ordinal)], token);
                var sentIds = new Dictionary<Guid, string>();
                foreach (var document in sent)
                {
                    if (!stored.TryGetValue(document.Id, out var rows)
                        || !(rows.Any(row => row.SentId is not null) || (document.IsNocturnes && !MayBeAnothers(document.Id, rows))))
                        continue;
                    foreach (var row in Standing(rows).Where(row => row.IsStamped && row.SentId != document.Id))
                        sentIds[row.Id] = document.Id;
                }

                if (sentIds.Count > 0)
                    await WriteAsync(db, sentIds, token);
                return sentIds.Count;
            },
            ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> GetSentIdsAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return (await RowsAsync(db, ids, ct)).Values
            .SelectMany(rows => rows)
            .Select(row => row.SentId)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Writes those of <paramref name="sentIds"/> whose row is one of <paramref name="rows"/>, deleted or not.</summary>
    protected static Task WriteAsync<TEntity>(
        IQueryable<TEntity> rows, IReadOnlyDictionary<Guid, string> sentIds, CancellationToken ct)
        where TEntity : class, IWriteBackSentId, ISoftDeletable
    {
        Guid[] ids = [.. sentIds.Keys];
        string[] values = [.. sentIds.Values];
        return rows.IncludingDeleted()
            .Where(e => ids.Contains(e.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.WriteBackSentId, e => values[Array.IndexOf(ids, e.Id)]), ct);
    }

    /// <summary>The ids among <paramref name="ids"/> that name a row by its own uuid.</summary>
    protected static Guid[] RowIds(IEnumerable<string> ids) =>
        [.. ids.Select(id => Guid.TryParse(id, out var row) ? row : (Guid?)null).OfType<Guid>()];
}

/// <summary>
/// The sent ids of device statuses, over the three snapshot tables and the extras. A status is sent under its legacy id,
/// else the uuid of the row that anchors it, which is the row of its extras while it has no snapshot. An edit that adds
/// a snapshot can change that id, so the rows of one status may keep more than one.
/// </summary>
public sealed class DeviceStatusSentIds(INocturneDbContextFactory contexts, ILogger<DeviceStatusSentIds> logger)
    : WriteBackSentIds<DeviceStatus>(contexts, logger)
{
    private sealed class Part
    {
        public Guid Id { get; init; }
        public string? LegacyId { get; init; }
        public Guid? CorrelationId { get; init; }
        public string? DataSource { get; init; }
        public string? SentId { get; init; }
        public bool IsDeleted { get; init; }
        public bool IsSnapshot { get; init; }
    }

    protected override async Task<IReadOnlyDictionary<string, IReadOnlyList<Row>>> RowsAsync(
        NocturneDbContext db, IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        var forms = LegacyIdCase.LookupForms(ids);
        var rowIds = RowIds(ids);
        // A partial index holds the legacy ids of the live rows and another those of the deleted ones, so each is asked for alone.
        List<Part> named =
        [
            .. await Snapshots(db, live: true).Where(p => forms.Contains(p.LegacyId!)).ToListAsync(ct),
            .. await Snapshots(db, live: false).Where(p => forms.Contains(p.LegacyId!)).ToListAsync(ct),
        ];
        if (rowIds.Length > 0)
            named = [.. named.Concat(await Parts(db).Where(p => rowIds.Contains(p.Id)).ToListAsync(ct)).DistinctBy(p => p.Id)];
        Guid?[] groups = [.. named.Select(p => p.CorrelationId).Where(id => id is not null && id != Guid.Empty).Distinct()];
        var siblings = groups.Length == 0
            ? []
            : await Parts(db).Where(p => groups.Contains(p.CorrelationId)).ToListAsync(ct);

        var documents = new Dictionary<string, IReadOnlyList<Row>>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var own = named.Where(p => LegacyIdCase.Stored(p.LegacyId) == LegacyIdCase.Stored(id) || p.Id.ToString() == LegacyIdCase.Stored(id)).ToList();
            if (own.Count == 0)
                continue;

            // An edit keys a snapshot it adds to a status without a legacy id by the ObjectId of the row that anchored
            // it. A sibling under any other legacy id is another status that an old batch stored under one correlation id.
            var parts = own.Concat(siblings.Where(s => own.Any(o => o.CorrelationId == s.CorrelationId))).DistinctBy(p => p.Id).ToList();
            var keys = own.Select(p => LegacyIdCase.Stored(p.LegacyId)).Concat(parts.Select(p => MongoObjectId.FromGuid(p.Id))).ToHashSet(StringComparer.Ordinal);
            parts.RemoveAll(p => p.LegacyId is not null && !keys.Contains(LegacyIdCase.Stored(p.LegacyId)));

            // A row without a legacy id may be such another status's, so what it keeps counts only when it names this one.
            // The extras this id names are the status's own: an edit that took its last snapshot left them the id it had.
            keys.UnionWith(parts.Select(p => p.Id.ToString()));
            var hasSnapshot = parts.Any(p => p is { IsSnapshot: true, IsDeleted: false });
            documents[id] =
            [
                .. parts.Select(p => new Row(
                    p.Id,
                    keys.Contains(LegacyIdCase.Stored(p.SentId)) || (!p.IsSnapshot && own.Contains(p)) ? p.SentId : null,
                    p.IsDeleted,
                    IsOfASite(p.DataSource),
                    p.IsSnapshot || !hasSnapshot)),
            ];
        }

        return documents;
    }

    /// <summary>
    /// Whether a status came from the site upstream is, by a pull or an import. Nightscout has no update of a status, so an
    /// edit of such a one takes the place of the original, of which the copy is then all that is left there.
    /// </summary>
    private static bool IsOfASite(string? dataSource) =>
        DataSources.IsOfANightscoutSite(dataSource);

    /// <remarks>The rows such a status had count when they are deleted too: an edit may have left it none but its extras, which name no source when they were stored before it was kept.</remarks>
    protected override bool MayBeAnothers(string id, IReadOnlyList<Row> rows) => rows.Any(row => row.IsPulled);

    private static IQueryable<Part> Snapshots(NocturneDbContext db, bool live) =>
        Snapshots(ByLife(db.ApsSnapshots, live)).Concat(Snapshots(ByLife(db.PumpSnapshots, live))).Concat(Snapshots(ByLife(db.UploaderSnapshots, live)));

    private static IQueryable<TEntity> ByLife<TEntity>(IQueryable<TEntity> rows, bool live)
        where TEntity : class, ISoftDeletable =>
        live ? rows : rows.IncludingDeleted().Where(e => e.DeletedAt != null);

    private static IQueryable<Part> Parts(NocturneDbContext db) =>
        Snapshots(db.ApsSnapshots.IncludingDeleted()).Concat(Snapshots(db.PumpSnapshots.IncludingDeleted()))
            .Concat(Snapshots(db.UploaderSnapshots.IncludingDeleted()))
            .Concat(db.DeviceStatusExtras.IncludingDeleted().Select(e => new Part
            {
                Id = e.Id,
                LegacyId = null,
                CorrelationId = e.CorrelationId,
                DataSource = e.DataSource,
                SentId = e.WriteBackSentId,
                IsDeleted = e.DeletedAt != null,
                IsSnapshot = false,
            }));

    private static IQueryable<Part> Snapshots<TEntity>(IQueryable<TEntity> rows)
        where TEntity : V4TimeSeriesEntityBase, IWriteBackSentId =>
        rows.Select(e => new Part
        {
            Id = e.Id,
            LegacyId = e.LegacyId,
            CorrelationId = e.CorrelationId,
            DataSource = e.DataSource,
            SentId = e.WriteBackSentId,
            IsDeleted = e.DeletedAt != null,
            IsSnapshot = true,
        });

    protected override async Task WriteAsync(NocturneDbContext db, IReadOnlyDictionary<Guid, string> sentIds, CancellationToken ct)
    {
        await WriteAsync(db.ApsSnapshots, sentIds, ct);
        await WriteAsync(db.PumpSnapshots, sentIds, ct);
        await WriteAsync(db.UploaderSnapshots, sentIds, ct);
        await WriteAsync(db.DeviceStatusExtras, sentIds, ct);
    }
}

/// <summary>The sent ids of foods, each one row that a delete keeps and a create of the same id restores.</summary>
public sealed class FoodSentIds(INocturneDbContextFactory contexts, ILogger<FoodSentIds> logger)
    : WriteBackSentIds<Food>(contexts, logger)
{
    protected override async Task<IReadOnlyDictionary<string, IReadOnlyList<Row>>> RowsAsync(
        NocturneDbContext db, IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        string[] originalIds = [.. ids];
        var rowIds = RowIds(ids);
        var rows = await db.Foods.IncludingDeleted().AsNoTracking()
            .Where(f => (f.OriginalId != null && originalIds.Contains(f.OriginalId)) || rowIds.Contains(f.Id))
            .Select(f => new { f.Id, f.OriginalId, f.ExternalSource, f.WriteBackSentId, IsDeleted = f.DeletedAt != null })
            .ToListAsync(ct);
        return rows
            .GroupBy(f => f.OriginalId is { } originalId && ids.Contains(originalId) ? originalId : ids.First(id => Guid.TryParse(id, out var row) && row == f.Id))
            .ToDictionary(
                g => g.Key,
                IReadOnlyList<Row> (g) => [.. g.Select(f => new Row(f.Id, f.WriteBackSentId, f.IsDeleted, DataSources.IsNightscoutConnector(f.ExternalSource)))],
                StringComparer.Ordinal);
    }

    protected override Task WriteAsync(NocturneDbContext db, IReadOnlyDictionary<Guid, string> sentIds, CancellationToken ct) =>
        WriteAsync(db.Foods, sentIds, ct);
}

/// <summary>The sent ids of profile documents, over the therapy settings, which hold one row for each profile of a document.</summary>
public sealed class ProfileSentIds(INocturneDbContextFactory contexts, ILogger<ProfileSentIds> logger)
    : WriteBackSentIds<Profile>(contexts, logger)
{
    protected override Task<IReadOnlyDictionary<string, IReadOnlyList<Row>>> RowsAsync(
        NocturneDbContext db, IReadOnlyCollection<string> ids, CancellationToken ct) => StoredRowsAsync(db, ids, ct);

    /// <remarks>
    /// A create stores new rows beside those of a document that was deleted here. Upstream may still hold the original of
    /// a deleted one, which such a create would replace. Rows that were all stored before the first of them was deleted are
    /// one document, deleted while its create was sent.
    /// </remarks>
    protected override bool MayBeAnothers(string id, IReadOnlyList<Row> rows) =>
        base.MayBeAnothers(id, rows)
        || (MongoObjectId.IsObjectIdAnyCase(id) && rows.Any(row => row.IsReplaced || row is { IsDeleted: true, IsPulled: true }));

    protected override Task WriteAsync(NocturneDbContext db, IReadOnlyDictionary<Guid, string> sentIds, CancellationToken ct) =>
        WriteAsync(db.TherapySettings, sentIds, ct);

    /// <summary>
    /// The ids upstream holds those of <paramref name="documentIds"/> under that no live profile is left in, on the
    /// caller's context.
    /// </summary>
    public static async Task<IReadOnlyCollection<string>> OfEmptiedDocumentsAsync(
        NocturneDbContext db, IReadOnlyCollection<string> documentIds, CancellationToken ct) =>
    [
        .. (await StoredRowsAsync(db, documentIds, ct)).Values
            .Where(rows => rows.All(row => row.IsDeleted))
            .SelectMany(rows => rows)
            .Select(row => row.SentId)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal),
    ];

    private static async Task<IReadOnlyDictionary<string, IReadOnlyList<Row>>> StoredRowsAsync(
        NocturneDbContext db, IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        var rows = await TherapySettingsRepository.RowsOfDocumentsAsync(db.TherapySettings.IncludingDeleted(), ids, ct);
        return ids.Distinct(StringComparer.Ordinal)
            .Where(id => rows.Contains(LegacyIdCase.Stored(id)!))
            .ToDictionary(
                id => id,
                IReadOnlyList<Row> (id) =>
                [
                    .. rows[LegacyIdCase.Stored(id)!].Select(e => new Row(
                        e.Id, e.WriteBackSentId, e.DeletedAt is not null, DataSources.IsNightscoutConnector(e.DataSource),
                        IsReplaced: e.DeletedAt < rows[LegacyIdCase.Stored(id)!].Max(other => other.SysCreatedAt))),
                ],
                StringComparer.Ordinal);
    }
}
