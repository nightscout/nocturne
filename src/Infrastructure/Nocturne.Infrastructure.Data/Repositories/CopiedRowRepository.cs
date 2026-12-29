using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <inheritdoc cref="ICopiedRowRepository"/>
public sealed class CopiedRowRepository(
    INocturneDbContextFactory contexts, IRecordChangePublisher? changes = null, ILogger<CopiedRowRepository>? logger = null)
    : ICopiedRowRepository
{
    public async Task<IReadOnlyList<CopiedRow>> GetAsync(
        CopiedRowKind kind, string source, DateTime from, DateTime to, DateTime? auditedSince, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return kind switch
        {
            CopiedRowKind.StateSpan => await SpansAsync(
                db, Spans(db, source).Where(s => s.StartTimestamp >= from && s.StartTimestamp <= to), auditedSince, ct),
            CopiedRowKind.SleepSession => await SessionsAsync(
                db, Sessions(db, source).Where(s => s.StartTime >= from && s.StartTime <= to), auditedSince, ct),
            CopiedRowKind.HeartRate => await SeriesAsync(
                db.HeartRates.Where(h => h.DataSource == source && h.Timestamp >= from && h.Timestamp <= to), ct),
            CopiedRowKind.StepCount => await SeriesAsync(
                db.StepCounts.Where(s => s.DataSource == source && s.Timestamp >= from && s.Timestamp <= to), ct),
            CopiedRowKind.Food => await FoodsAsync(db, Foods(db, source), auditedSince, ct),
            CopiedRowKind.ProfileActivation => await ActivationsAsync(
                db, Activations(db, source).Where(a => a.Timestamp >= from && a.Timestamp <= to), auditedSince, ct),
            _ => throw NotRead(kind),
        };
    }

    public async Task<IReadOnlyList<CopiedRow>> GetChangedByPersonAsync(
        CopiedRowKind kind, string source, DateTime from, DateTime to, DateTime? auditedSince, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        if (kind == CopiedRowKind.SleepSession)
        {
            var nights = Sessions(db, source).IncludingDeleted().WhereBlocksRecreation()
                .Where(s => s.StartTime >= from && s.StartTime <= to);
            return await ChangedAsync(nights, await SessionsAsync(db, nights, auditedSince, ct));
        }

        if (kind == CopiedRowKind.ProfileActivation)
        {
            var activations = Activations(db, source).IncludingDeleted().WhereBlocksRecreation()
                .Where(a => a.Timestamp >= from && a.Timestamp <= to);
            return await ChangedAsync(activations, await ActivationsAsync(db, activations, auditedSince, ct));
        }

        if (kind != CopiedRowKind.StateSpan)
            throw NotRead(kind);

        // A span is copied after it started, so one that a person moved out of the range was stored after the range began.
        var spans = Spans(db, source).IncludingDeleted().WhereBlocksRecreation();
        var copiedAs = await CopiedAsAsync(
            db, await spans.Where(s => s.SysCreatedAt >= from).WhereEdited(db, edited: true, auditedSince).Select(s => s.Id).ToArrayAsync(ct), ct);
        Guid[] edited = [.. copiedAs.Keys];
        var candidates = spans.Where(s => (s.StartTimestamp >= from && s.StartTimestamp <= to) || edited.Contains(s.Id));
        return [.. (await ChangedAsync(candidates, await SpansAsync(db, candidates, auditedSince, ct)))
            .Select(row => copiedAs.TryGetValue(row.Id, out var copied)
                ? row with { At = copied.At ?? row.At, Category = copied.Category ?? row.Category }
                : row)
            .Where(row => row.At >= from && row.At <= to)];

        async Task<List<CopiedRow>> ChangedAsync<T>(IQueryable<T> rows, List<CopiedRow> read) where T : class, IIdentified, ISoftDeletable
        {
            var deleted = (await rows.Where(row => row.DeletedAt != null).Select(row => row.Id).ToListAsync(ct)).ToHashSet();
            return read.FindAll(row => row.EditedByPerson || deleted.Contains(row.Id));
        }
    }

    /// <summary>The start and the category each of <paramref name="ids"/> had before a person first changed them, where one did.</summary>
    private static async Task<Dictionary<Guid, (DateTime? At, StateSpanCategory? Category)>> CopiedAsAsync(
        NocturneDbContext db, Guid[] ids, CancellationToken ct) =>
        (await PersonEdits.ChangesOfAsync<StateSpanEntity>(db, ids, ct))
            .GroupBy(change => change.Id, change => change.ChangesJson)
            .ToDictionary(changes => changes.Key, changes => (
                changes.Select(json => PersonEdits.TimeReplacedBy(json, nameof(StateSpanEntity.StartTimestamp))).FirstOrDefault(at => at is not null),
                changes.Select(json => PersonEdits.TextReplacedBy(json, nameof(StateSpanEntity.Category))).FirstOrDefault(name => name is not null) is { } category
                    ? Enum.Parse<StateSpanCategory>(category)
                    : (StateSpanCategory?)null));

    public async Task<IReadOnlyList<CopiedRow>> GetByKeysAsync(
        CopiedRowKind kind, string source, IReadOnlyCollection<string> keys, DateTime? auditedSince, CancellationToken ct = default)
    {
        if (keys.Count == 0)
            return [];

        await using var db = await contexts.CreateAsync(ct);
        return await ByKeysAsync(db, kind, source, keys, auditedSince, ct);
    }

    private static async Task<List<CopiedRow>> ByKeysAsync(
        NocturneDbContext db, CopiedRowKind kind, string source, IReadOnlyCollection<string> keys, DateTime? auditedSince,
        CancellationToken ct)
    {
        string[] names = [.. keys.Distinct(StringComparer.Ordinal)];
        return kind switch
        {
            CopiedRowKind.StateSpan => await SpansAsync(
                db, Spans(db, source).Where(s => names.Contains(s.LegacyId!)), auditedSince, ct),
            CopiedRowKind.SleepSession => await SessionsAsync(
                db, Sessions(db, source).Where(s => names.Contains(s.OriginalId!)), auditedSince, ct),
            CopiedRowKind.HeartRate => await SeriesAsync(db.HeartRates.Where(h => h.DataSource == source).Where(Named<HeartRateEntity>(names)), ct),
            CopiedRowKind.StepCount => await SeriesAsync(db.StepCounts.Where(s => s.DataSource == source).Where(Named<StepCountEntity>(names)), ct),
            CopiedRowKind.Food => await FoodsAsync(db, Foods(db, source).Where(Named<FoodEntity>(names)), auditedSince, ct),
            CopiedRowKind.ProfileActivation => await ActivationsAsync(
                db, Activations(db, source).Where(a => names.Contains(a.SyncIdentifier!)), auditedSince, ct),
            _ => throw NotRead(kind),
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// The rows are locked before the edited ones are left out: an edit that committed first is then seen, and one that did
    /// not waits and finds the row deleted. The groups of the spans come first, the order a delete and an edit take them in.
    /// </remarks>
    public async Task<IReadOnlyList<CopiedRow>> DeleteUneditedAsync(
        CopiedRowKind kind, string source, IReadOnlyCollection<string> keys, DateTime? auditedSince, CancellationToken ct = default)
    {
        if (keys.Count == 0)
            return [];

        await using var db = await contexts.CreateAsync(ct);
        var reopened = new HashSet<Guid>();
        RecordsChanged? spans = null;
        var deleted = await db.ExecuteInTransactionAsync(async token =>
        {
            Guid[] found = [.. (await ByKeysAsync(db, kind, source, keys, auditedSince, token)).Select(row => row.Id)];
            if (kind == CopiedRowKind.StateSpan)
                await DuplicateGroupPrimaries.LockGroupsOfAsync(db, RecordType.StateSpan, found, token);
            await (kind switch
            {
                CopiedRowKind.StateSpan => LockAsync<StateSpanEntity>(),
                CopiedRowKind.SleepSession => LockAsync<SleepSessionEntity>(),
                CopiedRowKind.HeartRate => LockAsync<HeartRateEntity>(),
                CopiedRowKind.StepCount => LockAsync<StepCountEntity>(),
                CopiedRowKind.Food => LockAsync<FoodEntity>(),
                _ => throw NotRead(kind),
            });

            var rows = (await ByKeysAsync(db, kind, source, keys, auditedSince, token)).Where(row => !row.EditedByPerson).ToList();
            Guid[] ids = [.. rows.Select(row => row.Id)];
            reopened.Clear();
            if (kind == CopiedRowKind.StateSpan)
            {
                var result = await db.AuditedSoftDeleteWithEntitiesAsync(
                    db.StateSpans.Where(s => ids.Contains(s.Id)), db.AuditContext, Scope(rows), ct: token);
                spans = await StateSpanRepository.ChangeOfDeletedAsync(db, result, token);
                reopened.UnionWith(result.Reopened);
                return rows;
            }

            await (kind switch
            {
                CopiedRowKind.SleepSession => DeleteAsync<SleepSessionEntity>(),
                CopiedRowKind.HeartRate => DeleteAsync<HeartRateEntity>(),
                CopiedRowKind.StepCount => DeleteAsync<StepCountEntity>(),
                _ => FoodRepository.SoftDeleteAsync(db, await db.Foods.Where(f => ids.Contains(f.Id)).ToListAsync(token), token),
            });
            return rows;

            Task LockAsync<T>() where T : class, IIdentified, ISoftDeletable =>
                db.Set<T>().Where(e => found.Contains(e.Id)).ExecuteUpdateAsync(s => s.SetProperty(e => e.DeletedAt, e => e.DeletedAt), token);

            Task DeleteAsync<T>() where T : class, IIdentified, ISoftDeletable =>
                db.AuditedSoftDeleteAsync(
                    db.Set<T>().Where(e => ids.Contains(e.Id)), db.AuditContext,
                    Scope(rows), ct: token);
        }, ct: ct);

        string Scope(List<CopiedRow> rows) => $"data_source={source};legacy_id={string.Join(",", rows.Select(row => row.Key))}";

        if (deleted.Count == 0)
            return deleted;

        if (spans is not null && changes is not null)
            await changes.PublishAsync(spans, CancellationToken.None);
        else if (kind != CopiedRowKind.StateSpan)
            await changes.PublishWrittenAsync([kind switch
            {
                CopiedRowKind.SleepSession => typeof(SleepSession),
                CopiedRowKind.HeartRate => typeof(HeartRate),
                CopiedRowKind.StepCount => typeof(StepCount),
                _ => typeof(Food),
            }]);
        await ReopenedSpans.AnnounceAsync(db, reopened, changes, logger);
        return deleted;
    }

    private static NotSupportedException NotRead(CopiedRowKind kind) => new($"{kind} has no table of its own.");

    private static IQueryable<StateSpanEntity> Spans(NocturneDbContext db, string source) =>
        db.StateSpans.Where(s => s.Source == source && s.LegacyId != null);

    private static IQueryable<SleepSessionEntity> Sessions(NocturneDbContext db, string source) =>
        db.SleepSessions.Where(s => s.DataSource == source && s.OriginalId != null);

    private static IQueryable<FoodEntity> Foods(NocturneDbContext db, string source) =>
        db.Foods.Where(f => f.ExternalSource == source);

    private static IQueryable<ProfileActivationEntity> Activations(NocturneDbContext db, string source) =>
        db.ProfileActivations.Where(a => a.DataSource == source && a.SyncIdentifier != null);

    /// <summary>Matches the rows a mapper serves under one of <paramref name="names"/>: an ObjectId kept beside the key, or the key.</summary>
    private static Expression<Func<T, bool>> Named<T>(string[] names) where T : class, IOriginalIdentified
    {
        Guid[] keys = [.. names.Select(name => Guid.TryParse(name, out var id) ? id : (Guid?)null).OfType<Guid>()];
        string[] originals = [.. names.Where(MongoObjectId.IsObjectIdAnyCase)];
        return row => (row.OriginalId != null && originals.Contains(row.OriginalId)) || (row.OriginalId == null && keys.Contains(row.Id));
    }

    private static async Task<List<CopiedRow>> SpansAsync(
        NocturneDbContext db, IQueryable<StateSpanEntity> rows, DateTime? auditedSince, CancellationToken ct)
    {
        var edited = (await rows.WhereEdited(db, edited: true, auditedSince).Select(s => s.Id).ToListAsync(ct)).ToHashSet();
        return (await rows.Select(s => new { s.Id, s.LegacyId, s.StartTimestamp, s.Category }).ToListAsync(ct))
            .ConvertAll(s => new CopiedRow(s.Id, s.LegacyId!, s.StartTimestamp, edited.Contains(s.Id), Category: Enum.Parse<StateSpanCategory>(s.Category)));
    }

    private static async Task<List<CopiedRow>> SessionsAsync(
        NocturneDbContext db, IQueryable<SleepSessionEntity> rows, DateTime? auditedSince, CancellationToken ct)
    {
        var since = auditedSince ?? DateTime.MinValue.ToUniversalTime();
        var edited = (await rows.Where(s => s.CreatedAt < since && s.UpdatedAt > s.CreatedAt).Select(s => s.Id).ToListAsync(ct))
            .Union(await rows.WhereTouchedByPerson(db).Select(s => s.Id).ToListAsync(ct))
            .ToHashSet();
        return (await rows.Select(s => new { s.Id, s.OriginalId, s.StartTime }).ToListAsync(ct))
            .ConvertAll(s => new CopiedRow(s.Id, s.OriginalId!, s.StartTime, edited.Contains(s.Id)));
    }

    private static async Task<List<CopiedRow>> ActivationsAsync(
        NocturneDbContext db, IQueryable<ProfileActivationEntity> rows, DateTime? auditedSince, CancellationToken ct)
    {
        var edited = (await rows.WhereEdited(db, edited: true, auditedSince).Select(a => a.Id).ToListAsync(ct)).ToHashSet();
        return (await rows.Select(a => new { a.Id, a.SyncIdentifier, a.Timestamp }).ToListAsync(ct))
            .ConvertAll(a => new CopiedRow(a.Id, a.SyncIdentifier!, a.Timestamp, edited.Contains(a.Id)));
    }

    private static async Task<List<CopiedRow>> FoodsAsync(
        NocturneDbContext db, IQueryable<FoodEntity> rows, DateTime? auditedSince, CancellationToken ct)
    {
        var edited = (await rows.WhereEdited(db, edited: true, auditedSince).Select(f => f.Id).ToListAsync(ct)).ToHashSet();
        return (await rows.Select(f => new { f.Id, f.OriginalId, f.SysCreatedAt }).ToListAsync(ct))
            .ConvertAll(f => new CopiedRow(f.Id, f.OriginalId ?? f.Id.ToString(), f.SysCreatedAt, edited.Contains(f.Id)));
    }

    /// <remarks>The audit log keeps no change of a heart rate or a step count, so the marks alone name an edit.</remarks>
    private static async Task<List<CopiedRow>> SeriesAsync<T>(IQueryable<T> rows, CancellationToken ct)
        where T : class, IOriginalIdentified, IObservationTimestamped, ISyncDedupable, IOriginSourced, IPersonEditedEntity =>
        (await rows.Select(r => new { r.Id, r.OriginalId, r.Timestamp, r.SyncIdentifier, r.OriginSource, r.EditedFields }).ToListAsync(ct))
            .ConvertAll(r => new CopiedRow(r.Id, r.OriginalId ?? r.Id.ToString(), r.Timestamp, r.EditedFields is not null, r.SyncIdentifier, OriginSource: r.OriginSource));
}
