using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using static Nocturne.Infrastructure.Data.Services.Deduplication.DuplicateMatching;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>Why v3 clients are not told of a treatment row (<see cref="LoopRecords"/>).</summary>
public enum LoopWithholding : short
{
    /// <summary>They are told of it.</summary>
    None = 0,

    /// <summary>A delete of a whole source took it, and AAPS, which recorded it, keeps its own record.</summary>
    Kept = 1,

    /// <summary>Another source's record of what a <see cref="Kept"/> row says. v3 clients are told of its delete, which does nothing where they never held it.</summary>
    Copy = 2,
}

/// <summary>
/// The treatment records AAPS recorded itself that went with a delete of a whole source. AAPS doses by what it
/// recorded, and a delete it is told of takes the insulin out of its count, so v3 clients are not told of these: neither
/// of the delete, nor of another source's copy, which AAPS would count a second time, whether it was stored before the
/// delete or arrives after it.
/// </summary>
/// <remarks>
/// A live row AAPS recorded is never marked: AAPS knows it for its own. A delete of single records marks none. A client
/// that follows AAPS over v3 keeps the records until it reads everything again.
/// </remarks>
public static class LoopRecords
{
    private const string AapsApp = DataSources.AndroidAps;
    private static readonly string AapsUploader = UploadedAppFields.AapsEnteredBy.ToLowerInvariant();

    /// <summary>Ids matched in one statement.</summary>
    private const int ChunkSize = 5_000;

    /// <summary>The entities behind the v3 <c>treatments</c> collection, which carry the mark.</summary>
    public static readonly IReadOnlySet<Type> Entities = new HashSet<Type>
    {
        typeof(BolusEntity), typeof(CarbIntakeEntity), typeof(TempBasalEntity), typeof(BGCheckEntity), typeof(NoteEntity),
        typeof(DeviceEventEntity), typeof(BolusCalculationEntity), typeof(StateSpanEntity), typeof(ProfileActivationEntity),
    };

    /// <summary>The rows v3 clients are told of.</summary>
    public static IQueryable<T> ToldToLoops<T>(this IQueryable<T> rows) where T : class, ISoftDeletable =>
        rows.Where(e => EF.Property<LoopWithholding>(e, NocturneDbContext.LoopWithholdingProperty) == LoopWithholding.None
            || (EF.Property<LoopWithholding>(e, NocturneDbContext.LoopWithholdingProperty) == LoopWithholding.Copy && e.DeletedAt != null));

    /// <summary>Those of <paramref name="rows"/> v3 clients are not told of.</summary>
    public static async Task<IReadOnlySet<Guid>> WithheldAsync(NocturneDbContext db, IReadOnlyCollection<Guid> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
            return new HashSet<Guid>();

        var query = Entities.Select(entity => MarksOf(entity).Withheld(db, rows)).Aggregate(Queryable.Concat);
        return await db.LookUpPlannedForAsync(rows.Count, token => query.ToHashSetAsync(token), ct);
    }

    /// <summary>
    /// Marks those of <paramref name="deleted"/>, which the caller's transaction just deleted, that AAPS recorded, and the
    /// live copies in their duplicate groups.
    /// </summary>
    internal static async Task WithholdAsync<T>(NocturneDbContext db, IReadOnlyCollection<Guid> deleted, CancellationToken ct)
        where T : class, ISoftDeletable
    {
        foreach (var ids in deleted.Chunk(ChunkSize))
        {
            await db.PlanForEachArrayAsync(ids.Length, ct);
            var recorded = await RecordedByAapsAsync(RowsOf<T>(db, ids), ct);
            if (recorded.Count == 0)
                continue;

            await MarkAsync<T>(db, [.. recorded], LoopWithholding.Kept, ct);
            await MarkCopiesAsync<T>(db, (await GroupsOfAsync<T>(db, recorded, ct)).Select(link => link.RecordId).Except(ids), ct);
        }
    }

    /// <summary>
    /// Marks those of <paramref name="linked"/>, records just linked under the dedup write lock, that say what a
    /// <see cref="LoopWithholding.Kept"/> row does: by their group, or because they match a kept row alone, which a deleted
    /// row is no group for.
    /// </summary>
    internal static Task WithholdLinkedAsync(
        NocturneDbContext db, RecordType type, IReadOnlyList<DeduplicationInput> linked, CancellationToken ct) =>
        linked.Count > 0 && V4RecordTables.Of(type) is { Entity: var entity } && Entities.Contains(entity)
            ? MarksOf(entity).WithholdLinkedAsync(db, type, linked, ct)
            : Task.CompletedTask;

    /// <summary>Clears the mark of a row being restored.</summary>
    /// <returns>Whether AAPS had kept it, so <see cref="ReleaseCopiesAsync{T}"/> follows once the restore is saved.</returns>
    internal static bool Release(NocturneDbContext db, object restored)
    {
        if (!Entities.Contains(restored.GetType()))
            return false;

        var mark = db.Entry(restored).Property(NocturneDbContext.LoopWithholdingProperty);
        if (mark.CurrentValue is not LoopWithholding.Kept)
            return false;

        mark.CurrentValue = LoopWithholding.None;
        return true;
    }

    /// <summary>Clears the mark of the copies of <paramref name="released"/>, whose group holds no other kept row.</summary>
    internal static async Task ReleaseCopiesAsync<T>(NocturneDbContext db, IReadOnlyCollection<Guid> released, CancellationToken ct)
        where T : class, ISoftDeletable
    {
        if (released.Count == 0)
            return;

        var links = await GroupsOfAsync<T>(db, released, ct);
        Guid[] members = [.. links.Select(link => link.RecordId).Distinct()];
        var kept = await RowsOf<T>(db, members)
            .Where(e => EF.Property<LoopWithholding>(e, NocturneDbContext.LoopWithholdingProperty) == LoopWithholding.Kept)
            .Select(e => EF.Property<Guid>(e, "Id")).ToHashSetAsync(ct);
        var held = links.Where(link => kept.Contains(link.RecordId)).Select(link => link.CanonicalId).ToHashSet();
        await MarkAsync<T>(
            db, [.. links.Where(link => !held.Contains(link.CanonicalId)).Select(link => link.RecordId).Distinct()], LoopWithholding.None, ct);
    }

    private static IQueryable<T> RowsOf<T>(NocturneDbContext db, IReadOnlyCollection<Guid> ids) where T : class =>
        db.Set<T>().IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey]).Where(e => ids.Contains(EF.Property<Guid>(e, "Id")));

    private static async Task MarkCopiesAsync<T>(NocturneDbContext db, IEnumerable<Guid> copies, CancellationToken ct) where T : class, ISoftDeletable
    {
        Guid[] others = [.. copies.Distinct()];
        if (others.Length == 0)
            return;

        var own = await db.WriteWithHistoryClampLiftedAsync(token => RecordedByAapsAsync(RowsOf<T>(db, others), token), ct);
        await MarkAsync<T>(db, [.. others.Except(own)], LoopWithholding.Copy, ct, liveOnly: true);
    }

    private static async Task MarkAsync<T>(
        NocturneDbContext db, Guid[] ids, LoopWithholding mark, CancellationToken ct, bool liveOnly = false) where T : class, ISoftDeletable
    {
        if (ids.Length == 0)
            return;

        await db.WriteWithHistoryClampLiftedAsync(
            token => RowsOf<T>(db, ids).Where(e => !liveOnly || e.DeletedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(e => EF.Property<LoopWithholding>(e, NocturneDbContext.LoopWithholdingProperty), mark), token),
            ct);
    }

    /// <summary>The links of the duplicate groups <paramref name="rows"/> are in, deleted members included.</summary>
    private static async Task<List<LinkedRecordEntity>> GroupsOfAsync<T>(NocturneDbContext db, IReadOnlyCollection<Guid> rows, CancellationToken ct)
        where T : class
    {
        if (DuplicateGroupPrimaries.RecordTypeOf<T>() is not { } type)
            return [];

        var key = RecordTypeKeys.Key(type);
        return await db.LinkedRecords.AsNoTracking()
            .Where(link => link.RecordType == key && db.LinkedRecords
                .Any(own => own.RecordType == key && own.CanonicalId == link.CanonicalId && rows.Contains(own.RecordId)))
            .ToListAsync(ct);
    }

    /// <summary>The ids of the rows of <paramref name="rows"/> AAPS recorded.</summary>
    private static async Task<List<Guid>> RecordedByAapsAsync<T>(IQueryable<T> rows, CancellationToken ct) where T : class
    {
        if (rows is IQueryable<StateSpanEntity> spans)
        {
            return
            [
                .. (await spans.AsNoTracking().Select(s => new { s.Id, s.Source, s.MetadataJson }).ToListAsync(ct))
                    .Where(s => UploadedAppFields.IsAaps(s.Source, s.Source) || IsAapsMetadata(s.MetadataJson)).Select(s => s.Id),
            ];
        }

        return await rows.AsNoTracking().Where(RecordedByAaps<T>()).Select(e => EF.Property<Guid>(e, "Id")).ToListAsync(ct);
    }

    /// <summary><see cref="UploadedAppFields.IsAaps"/> as a query.</summary>
    private static Expression<Func<T, bool>> RecordedByAaps<T>()
    {
        if (typeof(T) == typeof(ProfileActivationEntity))
            return (Expression<Func<T, bool>>)(object)(Expression<Func<ProfileActivationEntity, bool>>)(e =>
                e.DataSource == AapsApp || e.App!.ToLower() == AapsApp || e.EnteredBy!.ToLower().StartsWith(AapsUploader));

        return e => EF.Property<string?>(e!, nameof(V4TimeSeriesEntityBase.DataSource)) == AapsApp
            || EF.Property<string?>(e!, nameof(V4TimeSeriesEntityBase.App))!.ToLower() == AapsApp
            || EF.Property<string?>(e!, nameof(V4TimeSeriesEntityBase.Device))!.ToLower().StartsWith(AapsUploader);
    }

    private static bool IsAapsMetadata(string? metadata)
    {
        if (metadata is null)
            return false;

        using var document = JsonDocument.Parse(metadata);
        return document.RootElement.ValueKind == JsonValueKind.Object
            && UploadedAppFields.IsAaps(Text(UploadedAppFields.AppKey), Text(UploadedAppFields.EnteredByKey));

        string? Text(string key) =>
            document.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static IMarks MarksOf(Type entity) => (IMarks)Activator.CreateInstance(typeof(Marks<>).MakeGenericType(entity))!;

    private interface IMarks
    {
        IQueryable<Guid> Withheld(NocturneDbContext db, IReadOnlyCollection<Guid> rows);

        Task WithholdLinkedAsync(NocturneDbContext db, RecordType type, IReadOnlyList<DeduplicationInput> linked, CancellationToken ct);
    }

    private sealed record Marked(Guid Id, LoopWithholding Mark, string? Source, DateTime At);

    private sealed class Marks<T> : IMarks where T : class, ISoftDeletable
    {
        private static readonly bool IsSpan = typeof(T) == typeof(StateSpanEntity);

        public IQueryable<Guid> Withheld(NocturneDbContext db, IReadOnlyCollection<Guid> rows) =>
            RowsOf<T>(db, rows)
                .Where(e => EF.Property<LoopWithholding>(e, NocturneDbContext.LoopWithholdingProperty) == LoopWithholding.Kept
                    || (EF.Property<LoopWithholding>(e, NocturneDbContext.LoopWithholdingProperty) == LoopWithholding.Copy && e.DeletedAt == null))
                .Select(e => EF.Property<Guid>(e, "Id"));

        public async Task WithholdLinkedAsync(
            NocturneDbContext db, RecordType type, IReadOnlyList<DeduplicationInput> linked, CancellationToken ct)
        {
            var time = IsSpan ? nameof(StateSpanEntity.StartTimestamp) : nameof(V4TimeSeriesEntityBase.Timestamp);
            var source = IsSpan ? nameof(StateSpanEntity.Source) : nameof(V4TimeSeriesEntityBase.DataSource);
            var from = linked.Min(record => record.Mills).ToUtcDateTime() - WideMatchingWindow;
            var to = linked.Max(record => record.Mills).ToUtcDateTime() + WideMatchingWindow;
            var marked = await db.WriteWithHistoryClampLiftedAsync(
                token => db.Set<T>().IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey]).AsNoTracking()
                    .Where(e => EF.Property<DateTime>(e, time) >= from && EF.Property<DateTime>(e, time) <= to
                        && EF.Property<LoopWithholding>(e, NocturneDbContext.LoopWithholdingProperty) != LoopWithholding.None)
                    .Select(e => new Marked(
                        EF.Property<Guid>(e, "Id"), EF.Property<LoopWithholding>(e, NocturneDbContext.LoopWithholdingProperty),
                        EF.Property<string?>(e, source), EF.Property<DateTime>(e, time)))
                    .ToListAsync(token), ct);
            if (marked.Count == 0)
                return;

            var links = await GroupsOfAsync<T>(db, [.. marked.Select(row => row.Id)], ct);
            var grouped = links.ToLookup(link => link.RecordId, link => link.CanonicalId);
            var members = links.ToLookup(link => link.CanonicalId, link => link.DataSource);
            var info = await LinkedRecordTypes.LoadRecordInfoAsync(db, type, [.. marked.Select(row => row.Id)], ct);
            var copies = new List<(Guid Id, string Source, DateTime At, MatchCriteria Criteria)>(
                marked.Where(row => row.Mark == LoopWithholding.Copy).Select(row => (row.Id, row.Source ?? "", row.At, info[row.Id].Criteria)));
            var kept = marked.Where(row => row.Mark == LoopWithholding.Kept).ToList();
            var found = new List<Guid>();
            foreach (var record in linked.OrderBy(record => record.Mills))
            {
                if (copies.Any(copy => copy.Id == record.RecordId))
                    continue;
                if (!grouped[record.RecordId].Any() && !MatchesAKept(record))
                    continue;

                found.Add(record.RecordId);
                copies.Add((record.RecordId, record.DataSource, record.Mills.ToUtcDateTime(), record.Criteria));
            }

            await MarkCopiesAsync<T>(db, found, ct);

            bool MatchesAKept(DeduplicationInput record)
            {
                var at = record.Mills.ToUtcDateTime();
                if (kept.Any(row => IsWithin(row.At, at, MatchingWindowMillis) && CriteriaMatch(type, info[row.Id].Criteria, record.Criteria) && !IsTaken(row, record)))
                    return true;

                return WideMatchableTypes.Contains(type) && CanEstablishCrossSource(record.DataSource)
                    && kept.Where(row => IsWithin(row.At, at, WideMatchingWindowMillis)
                        && CriteriaMatch(type, info[row.Id].Criteria, record.Criteria, exact: true)).Take(2).ToList() is [var only]
                    && CanEstablishCrossSource(only.Source) && !IsTaken(only, record);
            }

            // One source reports a dose once: a second record of it beside a kept one is another dose.
            bool IsTaken(Marked row, DeduplicationInput record) =>
                string.Equals(row.Source, record.DataSource, StringComparison.OrdinalIgnoreCase)
                || grouped[row.Id].SelectMany(group => members[group]).Contains(record.DataSource, StringComparer.OrdinalIgnoreCase)
                || copies.Any(copy => string.Equals(copy.Source, record.DataSource, StringComparison.OrdinalIgnoreCase)
                    && IsWithin(copy.At, row.At, WideMatchingWindowMillis) && CriteriaMatch(type, copy.Criteria, info[row.Id].Criteria, exact: true)
                    && Math.Abs((copy.At - row.At).Ticks) <= Math.Abs((record.Mills.ToUtcDateTime() - row.At).Ticks));

            static bool IsWithin(DateTime a, DateTime b, long millis) => Math.Abs((a - b).TotalMilliseconds) <= millis;
        }
    }
}
