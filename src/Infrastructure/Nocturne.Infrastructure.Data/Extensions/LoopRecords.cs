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

    /// <summary>
    /// Another record of what a <see cref="Kept"/> row says. v3 clients are told of its delete, which does nothing where
    /// they never held it.
    /// </summary>
    Copy = 2,
}

/// <summary>
/// The treatment records AAPS recorded itself that went with a delete of a whole source. AAPS doses by what it
/// recorded, and a delete it is told of takes the insulin out of its count, so v3 clients are not told of these: neither
/// of the delete, nor of another record of the same dose, which AAPS would count a second time, whether it was stored
/// before the delete or arrives after it.
/// </summary>
/// <remarks>
/// That holds for a record AAPS uploaded too, when the source it came through is imported again: it has an id AAPS was
/// never given. A delete of single records marks none. A client that follows AAPS over v3 keeps the records until it reads
/// everything again.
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
    /// <returns>Those AAPS recorded, for <see cref="WithholdCopiesAsync{T}"/> once the transaction has committed.</returns>
    internal static async Task<IReadOnlyList<Guid>> WithholdAsync<T>(NocturneDbContext db, IReadOnlyCollection<Guid> deleted, CancellationToken ct)
        where T : class, ISoftDeletable
    {
        var kept = new List<Guid>();
        foreach (var ids in deleted.Chunk(ChunkSize))
        {
            await db.PlanForEachArrayAsync(ids.Length, ct);
            var recorded = await RecordedByAapsAsync(RowsOf<T>(db, ids), ct);
            if (recorded.Count == 0)
                continue;

            await MarkAsync<T>(db, [.. recorded], LoopWithholding.Kept, ct);
            await MarkCopiesOfAsync<T>(db, recorded, ct);
            kept.AddRange(recorded);
        }

        return kept;
    }

    /// <summary>
    /// Marks the live copies of <paramref name="kept"/> again, under the dedup write lock: a record linked while the
    /// delete ran could see no mark, and the delete not its link.
    /// </summary>
    internal static async Task WithholdCopiesAsync<T>(NocturneDbContext db, IReadOnlyList<Guid> kept, CancellationToken ct)
        where T : class, ISoftDeletable
    {
        if (DuplicateGroupPrimaries.RecordTypeOf<T>() is null)
            return;

        foreach (var ids in kept.Chunk(ChunkSize))
        {
            await LinkedRecordTypes.UnderWriteLockAsync(db, async token =>
            {
                await db.PlanForEachArrayAsync(ids.Length, token);
                await MarkCopiesOfAsync<T>(db, ids, token);
                return true;
            }, ct);
        }
    }

    private static async Task MarkCopiesOfAsync<T>(NocturneDbContext db, IReadOnlyCollection<Guid> kept, CancellationToken ct)
        where T : class, ISoftDeletable =>
        await MarkAsync<T>(
            db, [.. (await GroupsOfAsync<T>(db, kept, ct)).Select(link => link.RecordId).Distinct()], LoopWithholding.Copy, ct, liveOnly: true);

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

    /// <summary>
    /// Clears the mark of the copies of <paramref name="released"/>, whose group holds no other kept row. A copy that
    /// arrived after the purge is in no group with it and keeps the mark, as AAPS still holds the dose.
    /// </summary>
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

    private sealed record Marked(Guid Id, LoopWithholding Mark, string Source, long Mills);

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
            List<DeduplicationInput> records = [.. linked.OrderBy(record => record.Mills)];
            var mills = records.ConvertAll(record => record.Mills).ToArray();
            var from = mills[0].ToUtcDateTime() - WideMatchingWindow;
            var to = mills[^1].ToUtcDateTime() + WideMatchingWindow;
            var stored = await db.WriteWithHistoryClampLiftedAsync(
                token => db.Set<T>().IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey]).AsNoTracking()
                    .Where(e => EF.Property<DateTime>(e, time) >= from && EF.Property<DateTime>(e, time) <= to
                        && EF.Property<LoopWithholding>(e, NocturneDbContext.LoopWithholdingProperty) != LoopWithholding.None)
                    .Select(e => new
                    {
                        Id = EF.Property<Guid>(e, "Id"), Mark = EF.Property<LoopWithholding>(e, NocturneDbContext.LoopWithholdingProperty),
                        Source = EF.Property<string?>(e, source), At = EF.Property<DateTime>(e, time),
                    })
                    .ToListAsync(token), ct);
            List<Marked> marked =
            [
                .. stored.Select(row => new Marked(row.Id, row.Mark, row.Source ?? DeduplicationInput.UnknownDataSource, row.At.ToMills()))
                    .Where(row => LowerBoundTimestamp(mills, row.Mills - WideMatchingWindowMillis) < UpperBoundTimestamp(mills, row.Mills + WideMatchingWindowMillis))
                    .OrderBy(row => row.Mills),
            ];
            if (marked.Count == 0)
                return;

            var links = await GroupsOfAsync<T>(db, [.. marked.Select(row => row.Id)], ct);
            var groupOf = links.ToLookup(link => link.RecordId, link => link.CanonicalId);
            var membersOf = links.ToLookup(link => link.CanonicalId, link => new LinkedRecordTypes.GroupMember(link.RecordId, link.DataSource));
            var info = await LinkedRecordTypes.LoadRecordInfoAsync(
                db, type, [.. marked.Select(row => row.Id), .. links.Select(link => link.RecordId), .. records.Select(record => record.RecordId)], ct);

            // The records that say what each kept row does, of which there is one from each source.
            var sayings = marked.Where(row => row.Mark == LoopWithholding.Kept).ToDictionary(
                row => row.Id,
                row => groupOf[row.Id].SelectMany(group => membersOf[group]).Append(new LinkedRecordTypes.GroupMember(row.Id, row.Source)).ToList());
            var kept = marked.Where(row => row.Mark == LoopWithholding.Kept).ToList();
            var keptMills = kept.ConvertAll(row => row.Mills).ToArray();
            var saidByAKept = sayings.Values.SelectMany(members => members).Select(member => member.RecordId).ToHashSet();
            foreach (var copy in marked.Where(row => row.Mark == LoopWithholding.Copy && !saidByAKept.Contains(row.Id)))
                SaidBy(new LinkedRecordTypes.GroupMember(copy.Id, copy.Source), copy.Mills, info[copy.Id].Criteria);

            var copies = new List<Guid>();
            foreach (var record in records)
            {
                if (groupOf[record.RecordId].Any()
                    || SaidBy(new LinkedRecordTypes.GroupMember(record.RecordId, record.DataSource), record.Mills, record.Criteria))
                    copies.Add(record.RecordId);
            }

            // The whole group of each: two records of one source can start one together, and reads show either.
            if (copies.Count > 0)
                await MarkCopiesOfAsync<T>(db, copies, ct);

            bool SaidBy(LinkedRecordTypes.GroupMember record, long at, MatchCriteria criteria)
            {
                var match = Near(at, MatchingWindowMillis, exact: false).OrderBy(row => Math.Abs(row.Mills - at)).FirstOrDefault(IsFree);
                if (match is null && WideMatchableTypes.Contains(type) && CanEstablishCrossSource(record.DataSource)
                    && Near(at, WideMatchingWindowMillis, exact: true).Take(2).ToList() is [var only]
                    && CanEstablishCrossSource(only.Source) && IsFree(only))
                    match = only;
                if (match is null)
                    return false;

                sayings[match.Id].Add(record);
                return true;

                IEnumerable<Marked> Near(long middle, long window, bool exact)
                {
                    for (var i = LowerBoundTimestamp(keptMills, middle - window); i < UpperBoundTimestamp(keptMills, middle + window); i++)
                    {
                        if (CriteriaMatch(type, info[kept[i].Id].Criteria, criteria, exact))
                            yield return kept[i];
                    }
                }

                bool IsFree(Marked row) => !HoldsSourceAgainst(sayings[row.Id], record, info);
            }
        }
    }
}
