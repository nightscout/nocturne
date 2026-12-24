using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// Joins, in one table, the rows of a document that is stored twice (<see cref="SecondCopy"/>): under the key it names
/// and under its own <c>_id</c>.
/// </summary>
internal static class StoredCopies
{
    /// <summary><see cref="IDecomposedTreatmentKeys.GatherCopiesAsync"/> for the rows of one table.</summary>
    /// <param name="db">The context, whose changes are left to the caller to save.</param>
    /// <param name="table">The table's rows, without a filter.</param>
    /// <param name="copies">The documents stored twice.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <returns>The copies whose rows took their key.</returns>
    public static async Task<IReadOnlyList<SecondCopy>> StageGatherAsync<T>(
        NocturneDbContext db, IQueryable<T> table, IReadOnlyCollection<SecondCopy> copies, CancellationToken ct)
        where T : class, ILegacyIdentified, ISystemCreated
    {
        var ids = LegacyIdCase.LookupForms(copies.SelectMany(c => new[] { c.Key, c.CopyId }));
        var stored = (await table.IncludingDeleted()
                .Where(e => e.LegacyId != null && ids.Contains(e.LegacyId))
                .WhereBlocksRecreation()
                .ToListAsync(ct))
            .ToLookup(e => LegacyIdCase.Stored(e.LegacyId)!, StringComparer.Ordinal);
        var twice = copies.Where(c => stored[c.CopyId].Any()).ToList();
        if (twice.Count == 0)
            return [];

        var erased = await db.ErasedAtAsync<T>(twice.Select(c => c.Key), ct);
        var gathered = new List<SecondCopy>();
        foreach (var copy in twice)
        {
            var held = stored[copy.Key].ToList();
            var rows = stored[copy.CopyId].ToList();
            var live = rows.Where(e => e.DeletedAt is null).ToList();
            if (held.Exists(e => e.DeletedAt is null))
                continue;

            // A person who deletes the row under the key while the copy is live takes one of two doses away, not both,
            // and one who corrects the copy after the delete keeps it.
            var kept = live.Exists(e => e is IPersonEditedEntity { EditedFields.Length: > 0 });
            var arrived = kept ? DateTime.MinValue : live.Count > 0 ? live.Min(e => e.SysCreatedAt) : DateTime.MaxValue;
            if (held.Exists(e => e.DeletedAt < arrived) || (erased.TryGetValue(copy.Key, out var erasedAt) && erasedAt < arrived))
                continue;

            foreach (var row in rows)
                row.LegacyId = copy.Key;
            gathered.Add(copy);
        }

        return gathered;
    }

    /// <summary><see cref="IDecomposedTreatmentKeys.MergeCopiesAsync"/> for the rows of one table.</summary>
    /// <inheritdoc cref="StageGatherAsync{T}" path="/param"/>
    /// <returns>The ids of the live row under the key and of the live copy, for each document that has both.</returns>
    public static async Task<IReadOnlyList<(Guid Kept, Guid Copy)>> StageMergeAsync<T>(
        NocturneDbContext db, IQueryable<T> table, IReadOnlyCollection<SecondCopy> copies, CancellationToken ct)
        where T : class, ILegacyIdentified
    {
        var ids = LegacyIdCase.LookupForms(copies.SelectMany(c => new[] { c.Key, c.CopyId }));
        var live = (await table.Where(e => e.LegacyId != null && ids.Contains(e.LegacyId)).ToListAsync(ct))
            .ToLookup(e => LegacyIdCase.Stored(e.LegacyId)!, StringComparer.Ordinal);
        var pairs = copies
            .Select(c => (Kept: live[c.Key].FirstOrDefault(), Copy: live[c.CopyId].FirstOrDefault()))
            .Where(p => p is { Kept: not null, Copy: not null })
            .Select(p => (Kept: p.Kept!, Copy: p.Copy!))
            .ToList();
        if (pairs.Count == 0)
            return [];

        var edits = await PersonEditsOfAsync<T>(db, [.. pairs.SelectMany(p => new[] { p.Kept.Id, p.Copy.Id })], ct);
        foreach (var (kept, copy) in pairs)
        {
            var keptEdits = edits.GetValueOrDefault(kept.Id);
            var copyEdits = edits.GetValueOrDefault(copy.Id);
            var keptIsLater = keptEdits is not null && (copyEdits is null || keptEdits.LastAt > copyEdits.LastAt);
            if (kept is IPersonEditedEntity)
            {
                PersonEdits.Take(kept, copy, keptIsLater);
                continue;
            }

            if (copyEdits is null)
                continue;

            foreach (var name in copyEdits.Properties.Where(name => !keptIsLater || !keptEdits!.Properties.Contains(name)))
                db.Entry(kept).Property(name).CurrentValue = db.Entry(copy).Property(name).CurrentValue;
        }

        return [.. pairs.Select(p => (p.Kept.Id, p.Copy.Id))];
    }

    /// <summary>What persons changed on one row, and when they last did.</summary>
    private sealed record PersonChanges(IReadOnlySet<string> Properties, DateTime LastAt);

    /// <summary>
    /// The changes the audit log holds of persons to <paramref name="rows"/>, by row. Only a few tables mark on the row
    /// what a person changed (<see cref="IPersonEditedEntity"/>), and none says when.
    /// </summary>
    private static async Task<Dictionary<Guid, PersonChanges>> PersonEditsOfAsync<T>(
        NocturneDbContext db, Guid[] rows, CancellationToken ct)
        where T : class
    {
        var type = MutationAuditInterceptor.EntityName(typeof(T));
        var logged = await db.MutationAuditLog.AsNoTracking()
            .Where(a => a.EntityType == type && a.Action == "update" && a.EntityId != null && rows.Contains(a.EntityId.Value)
                && a.ActorSubjectId != null && a.ChangesJson != null)
            .Select(a => new { Id = a.EntityId!.Value, a.CreatedAt, a.ActorSubjectId, a.AuthType, a.ChangesJson })
            .ToListAsync(ct);
        return logged
            .Where(a => AuditContextExtensions.IsPerson(a.ActorSubjectId, a.AuthType))
            .Select(a => (a.Id, a.CreatedAt, Names: PropertiesIn<T>(db, a.ChangesJson!)))
            .Where(a => a.Names.Count > 0)
            .GroupBy(a => a.Id)
            .ToDictionary(g => g.Key, g => new PersonChanges(
                g.SelectMany(a => a.Names).ToHashSet(StringComparer.Ordinal), g.Max(a => a.CreatedAt)));
    }

    /// <summary>
    /// The properties a change to a row lists that are a person's to change. What says which record a row is, who wrote
    /// it, or which other row it belongs to follows the row.
    /// </summary>
    private static List<string> PropertiesIn<T>(NocturneDbContext db, string changesJson)
    {
        var entity = db.Model.FindEntityType(typeof(T))!;
        using var changes = JsonDocument.Parse(changesJson);
        return
        [
            .. changes.RootElement.EnumerateObject().Select(p => p.Name)
                .Where(name => !Provenance.Contains(name)
                    && entity.FindProperty(name) is { } property
                    && (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) != typeof(Guid)),
        ];
    }

    private static readonly HashSet<string> Provenance =
    [
        nameof(ILegacyIdentified.LegacyId), nameof(ISyncDedupable.SyncIdentifier), nameof(ISourcedEntity.DataSource),
        nameof(ISourcedEntity.Device), nameof(StateSpanEntity.Source), nameof(V4TimeSeriesEntityBase.App),
        nameof(V4TimeSeriesEntityBase.UtcOffset), nameof(IUpstreamFingerprinted.UpstreamFingerprint),
        nameof(IWriteBackSent.WriteBackSentFingerprint),
    ];

    /// <summary>
    /// Hands the foods of the carbs <paramref name="copy"/> to <paramref name="kept"/>. When both have foods, those
    /// written last count, and the others stay with the row that goes.
    /// </summary>
    public static async Task TakeFoodsAsync(NocturneDbContext db, Guid kept, Guid copy, CancellationToken ct)
    {
        var lines = await db.TreatmentFoods.AsNoTracking()
            .Where(line => line.CarbIntakeId == kept || line.CarbIntakeId == copy)
            .Select(line => new { line.Id, line.CarbIntakeId, line.SysUpdatedAt })
            .ToListAsync(ct);
        Guid[] own = [.. lines.Where(line => line.CarbIntakeId == kept).Select(line => line.Id)];
        var takenAt = lines.Where(line => line.CarbIntakeId == copy).Select(line => (DateTime?)line.SysUpdatedAt).Max();
        if (takenAt is null || lines.Any(line => line.CarbIntakeId == kept && line.SysUpdatedAt > takenAt))
            return;

        var matched = await db.ConnectorFoodEntries.Where(entry => entry.MatchedCarbIntakeId == kept).Select(entry => entry.Id).ToListAsync(ct);
        await db.MoveFoodsAsync(
            db.TreatmentFoods.Where(line => line.CarbIntakeId == copy),
            db.ConnectorFoodEntries.Where(entry => entry.MatchedCarbIntakeId == copy), kept, ct);
        if (own.Length > 0)
            await db.MoveFoodsAsync(
                db.TreatmentFoods.Where(line => own.Contains(line.Id)),
                db.ConnectorFoodEntries.Where(entry => matched.Contains(entry.Id)), copy, ct);
    }

    /// <summary>Hands the site a person placed the copy of each pair at to the row that stays, when that has none.</summary>
    public static async Task TakeSitesAsync(
        NocturneDbContext db, IReadOnlyCollection<(Guid Kept, Guid Copy)> pairs, CancellationToken ct)
    {
        Guid[] ids = [.. pairs.SelectMany(p => new[] { p.Kept, p.Copy })];
        var placements = await db.SitePlacements
            .Where(p => (p.BolusId != null && ids.Contains(p.BolusId.Value))
                || (p.DeviceEventId != null && ids.Contains(p.DeviceEventId.Value)))
            .ToListAsync(ct);
        foreach (var (kept, copy) in pairs)
        {
            if (placements.Exists(p => p.BolusId == kept || p.DeviceEventId == kept)
                || placements.Find(p => p.BolusId == copy || p.DeviceEventId == copy) is not { } placement)
                continue;

            if (placement.BolusId is not null)
                placement.BolusId = kept;
            else
                placement.DeviceEventId = kept;
        }
    }
}
