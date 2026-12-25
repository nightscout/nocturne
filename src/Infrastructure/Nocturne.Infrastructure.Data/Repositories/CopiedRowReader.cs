using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <inheritdoc cref="ICopiedRowReader"/>
public sealed class CopiedRowReader(INocturneDbContextFactory contexts) : ICopiedRowReader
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
            _ => throw NotRead(kind),
        };
    }

    public async Task<IReadOnlyList<CopiedRow>> GetByKeysAsync(
        CopiedRowKind kind, string source, IReadOnlyCollection<string> keys, DateTime? auditedSince, CancellationToken ct = default)
    {
        if (keys.Count == 0)
            return [];

        string[] names = [.. keys.Distinct(StringComparer.Ordinal)];
        await using var db = await contexts.CreateAsync(ct);
        return kind switch
        {
            CopiedRowKind.StateSpan => await SpansAsync(
                db, Spans(db, source).Where(s => names.Contains(s.LegacyId!)), auditedSince, ct),
            CopiedRowKind.SleepSession => await SessionsAsync(
                db, Sessions(db, source).Where(s => names.Contains(s.OriginalId!)), auditedSince, ct),
            CopiedRowKind.HeartRate => await SeriesAsync(db.HeartRates.Where(h => h.DataSource == source).Where(Named<HeartRateEntity>(names)), ct),
            CopiedRowKind.StepCount => await SeriesAsync(db.StepCounts.Where(s => s.DataSource == source).Where(Named<StepCountEntity>(names)), ct),
            CopiedRowKind.Food => await FoodsAsync(db, Foods(db, source).Where(Named<FoodEntity>(names)), auditedSince, ct),
            _ => throw NotRead(kind),
        };
    }

    private static NotSupportedException NotRead(CopiedRowKind kind) => new($"{kind} has no table of its own.");

    private static IQueryable<StateSpanEntity> Spans(NocturneDbContext db, string source) =>
        db.StateSpans.Where(s => s.Source == source && s.LegacyId != null);

    private static IQueryable<SleepSessionEntity> Sessions(NocturneDbContext db, string source) =>
        db.SleepSessions.Where(s => s.DataSource == source && s.OriginalId != null);

    private static IQueryable<FoodEntity> Foods(NocturneDbContext db, string source) =>
        db.Foods.Where(f => f.ExternalSource == source);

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
            .Union(await rows.WhereEditedInAuditLog(db).Select(s => s.Id).ToListAsync(ct))
            .ToHashSet();
        return (await rows.Select(s => new { s.Id, s.OriginalId, s.StartTime }).ToListAsync(ct))
            .ConvertAll(s => new CopiedRow(s.Id, s.OriginalId!, s.StartTime, edited.Contains(s.Id)));
    }

    private static async Task<List<CopiedRow>> FoodsAsync(
        NocturneDbContext db, IQueryable<FoodEntity> rows, DateTime? auditedSince, CancellationToken ct)
    {
        var edited = (await rows.WhereEdited(db, edited: true, auditedSince).Select(f => f.Id).ToListAsync(ct)).ToHashSet();
        return (await rows.Select(f => new { f.Id, f.OriginalId, f.SysCreatedAt }).ToListAsync(ct))
            .ConvertAll(f => new CopiedRow(f.Id, f.OriginalId ?? f.Id.ToString(), f.SysCreatedAt, edited.Contains(f.Id)));
    }

    /// <remarks>No page edits a heart rate or a step count, and the audit log keeps no change of one.</remarks>
    private static async Task<List<CopiedRow>> SeriesAsync<T>(IQueryable<T> rows, CancellationToken ct)
        where T : class, IOriginalIdentified, IObservationTimestamped, ISyncDedupable =>
        (await rows.Select(r => new { r.Id, r.OriginalId, r.Timestamp, r.SyncIdentifier }).ToListAsync(ct))
            .ConvertAll(r => new CopiedRow(r.Id, r.OriginalId ?? r.Id.ToString(), r.Timestamp, EditedByPerson: false, r.SyncIdentifier));
}
