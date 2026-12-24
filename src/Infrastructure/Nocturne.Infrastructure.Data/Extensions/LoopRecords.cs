using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services.Deduplication;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The treatment records AAPS recorded itself that went with a delete of a whole source. AAPS doses by what it
/// recorded, and a delete it is told of takes the insulin out of its count, so v3 clients are not told of these: neither
/// of the delete, nor of another source's copy that reads show in its place, which AAPS would count a second time. A
/// marked row keeps the mark until it is restored.
/// </summary>
/// <remarks>
/// A delete of single records marks none. A client that follows AAPS over v3 keeps the records until it reads
/// everything again.
/// </remarks>
public static class LoopRecords
{
    private const string AapsApp = "aaps";
    private const string AapsUploader = "openaps://androidaps";

    /// <summary>Ids matched in one statement.</summary>
    private const int ChunkSize = 5_000;

    /// <summary>The entities behind the v3 <c>treatments</c> collection, which carry the mark.</summary>
    public static readonly IReadOnlySet<Type> Entities = new HashSet<Type>
    {
        typeof(BolusEntity), typeof(CarbIntakeEntity), typeof(TempBasalEntity), typeof(BGCheckEntity), typeof(NoteEntity),
        typeof(DeviceEventEntity), typeof(BolusCalculationEntity), typeof(StateSpanEntity), typeof(ProfileActivationEntity),
    };

    /// <summary>The rows v3 clients are told of.</summary>
    public static IQueryable<T> ToldToLoops<T>(this IQueryable<T> rows) where T : class =>
        rows.Where(e => !EF.Property<bool>(e, NocturneDbContext.WithheldFromLoopsProperty));

    /// <summary>Those of <paramref name="rows"/> v3 clients are not told of.</summary>
    public static async Task<IReadOnlySet<Guid>> WithheldAsync(NocturneDbContext db, IReadOnlyCollection<Guid> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
            return new HashSet<Guid>();

        var query = Entities.Select(entity => ((IMarks)Activator.CreateInstance(typeof(Marks<>).MakeGenericType(entity))!).Withheld(db, rows))
            .Aggregate(Queryable.Concat);
        return await db.LookUpPlannedForAsync(rows.Count, token => query.ToHashSetAsync(token), ct);
    }

    /// <summary>The ids of the rows of <paramref name="rows"/> AAPS recorded.</summary>
    internal static async Task<List<Guid>> RecordedByAapsAsync<T>(IQueryable<T> rows, CancellationToken ct) where T : class
    {
        if (rows is IQueryable<StateSpanEntity> spans)
        {
            return
            [
                .. (await spans.AsNoTracking().Select(s => new { s.Id, s.Source, s.MetadataJson }).ToListAsync(ct))
                    .Where(s => IsAaps(s.Source) || IsAapsMetadata(s.MetadataJson)).Select(s => s.Id),
            ];
        }

        return await rows.AsNoTracking().Where(RecordedByAaps<T>()).Select(e => EF.Property<Guid>(e, "Id")).ToListAsync(ct);
    }

    /// <summary>
    /// Marks <paramref name="recorded"/>, just deleted in the caller's transaction, and the live copies in their duplicate
    /// groups: one of them is shown in its place, or under another id than before.
    /// </summary>
    internal static async Task WithholdAsync<T>(NocturneDbContext db, IReadOnlyCollection<Guid> recorded, CancellationToken ct) where T : class
    {
        var key = DuplicateGroupPrimaries.RecordTypeOf<T>() is { } type ? RecordTypeKeys.Key(type) : null;
        foreach (var ids in recorded.Chunk(ChunkSize))
        {
            await db.PlanForEachArrayAsync(ids.Length, ct);
            await MarkAsync(e => ids.Contains(EF.Property<Guid>(e, "Id")));
            if (key is null)
                continue;

            var copies = await db.LinkedRecords.AsNoTracking()
                .Where(link => link.RecordType == key && db.LinkedRecords
                    .Any(own => own.RecordType == key && own.CanonicalId == link.CanonicalId && ids.Contains(own.RecordId)))
                .Select(link => link.RecordId).Distinct().ToListAsync(ct);
            Guid[] others = [.. copies.Except(ids)];
            if (others.Length > 0)
                await MarkAsync(e => others.Contains(EF.Property<Guid>(e, "Id")) && EF.Property<DateTime?>(e, nameof(ISoftDeletable.DeletedAt)) == null);
        }

        Task MarkAsync(Expression<Func<T, bool>> which) => db.WriteWithHistoryClampLiftedAsync(
            token => db.Set<T>().IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey]).Where(which)
                .ExecuteUpdateAsync(s => s.SetProperty(e => EF.Property<bool>(e, NocturneDbContext.WithheldFromLoopsProperty), true), token),
            ct);
    }

    /// <summary>Clears the mark of a row being restored.</summary>
    internal static void Release(NocturneDbContext db, object restored)
    {
        if (Entities.Contains(restored.GetType()))
            db.Entry(restored).Property<bool>(NocturneDbContext.WithheldFromLoopsProperty).CurrentValue = false;
    }

    private static Expression<Func<T, bool>> RecordedByAaps<T>()
    {
        if (typeof(T) == typeof(ProfileActivationEntity))
            return (Expression<Func<T, bool>>)(object)(Expression<Func<ProfileActivationEntity, bool>>)(e =>
                e.DataSource == AapsApp || e.App!.ToLower() == AapsApp || e.EnteredBy!.ToLower().StartsWith(AapsUploader));

        return e => EF.Property<string?>(e, nameof(V4TimeSeriesEntityBase.DataSource)) == AapsApp
            || EF.Property<string?>(e, nameof(V4TimeSeriesEntityBase.App))!.ToLower() == AapsApp
            || EF.Property<string?>(e, nameof(V4TimeSeriesEntityBase.Device))!.ToLower().StartsWith(AapsUploader);
    }

    private static bool IsAaps(string? name) =>
        string.Equals(name, AapsApp, StringComparison.OrdinalIgnoreCase)
        || name?.StartsWith(AapsUploader, StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsAapsMetadata(string? metadata)
    {
        if (metadata is null)
            return false;

        using var document = JsonDocument.Parse(metadata);
        return document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.EnumerateObject().Any(field =>
                field.Name is "app" or "enteredBy" && field.Value.ValueKind == JsonValueKind.String && IsAaps(field.Value.GetString()));
    }

    private interface IMarks
    {
        IQueryable<Guid> Withheld(NocturneDbContext db, IReadOnlyCollection<Guid> rows);
    }

    private sealed class Marks<T> : IMarks where T : class
    {
        public IQueryable<Guid> Withheld(NocturneDbContext db, IReadOnlyCollection<Guid> rows) =>
            db.Set<T>().IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey])
                .Where(e => rows.Contains(EF.Property<Guid>(e, "Id")) && EF.Property<bool>(e, NocturneDbContext.WithheldFromLoopsProperty))
                .Select(e => EF.Property<Guid>(e, "Id"));
    }
}
