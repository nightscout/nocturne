using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;

namespace Nocturne.Infrastructure.Data.Services;

/// <summary>A live row that <see cref="LegacyIdCaseBackfill"/> soft-deleted, and the one that holds its id from then on.</summary>
internal readonly record struct RetiredCopy(Guid Copy, Guid Kept);

/// <param name="Retired">The rows soft-deleted.</param>
/// <param name="Left">The live rows that keep their id as it is, since a row of another source holds it in another case.</param>
internal sealed record SettledCopies(IReadOnlyList<RetiredCopy> Retired, IReadOnlyList<Guid> Left);

/// <summary>A live row whose id another live row of the table holds in another case.</summary>
/// <param name="Id">The row's id.</param>
/// <param name="Held">Its legacy id as the column holds it.</param>
/// <param name="Stored">That id in lower case.</param>
internal sealed record ContestedRow(Guid Id, string Held, string Stored);

/// <summary>
/// Leaves one live row of a record that is stored several times under one legacy id in different cases.
/// </summary>
/// <remarks>
/// Rows are one record only when they are of one source too. A row that a person edited stays before one that nobody did,
/// and otherwise the one written last, as if each upload had been written onto one row. What the row that stays has, it
/// keeps. Where it has nothing it takes what the others hold (<see cref="Fill"/>), with their foods and their site, and what
/// pointed at one of them points at it.
/// </remarks>
internal static class LegacyIdCaseCopies
{
    /// <summary>
    /// Properties that say which row it is, what was last read from or sent for it, or who wrote it, and the end of a span,
    /// which <see cref="Fill"/> decides by itself.
    /// </summary>
    private static readonly HashSet<string> OfTheRow = new(StringComparer.Ordinal)
    {
        nameof(ILegacyIdentified.LegacyId), nameof(IWireHashedKey.LegacyIdHash), nameof(CarbIntakeEntity.SplitCarbsHash),
        nameof(ISoftDeletable.DeletedAt), nameof(IPersonEditedEntity.EditedFields), nameof(ISourcedEntity.DataSource),
        nameof(StateSpanEntity.Source), nameof(V4TimeSeriesEntityBase.WriterGrantId), "CreatedBySubjectId",
        nameof(IUpstreamFingerprinted.UpstreamFingerprint), nameof(BolusEntity.StayedCopyIds),
        nameof(StateSpanEntity.SupersededById), nameof(StateSpanEntity.EndTimestamp),
        nameof(V4TimeSeriesEntityBase.AdditionalPropertiesJson), nameof(StateSpanEntity.MetadataJson),
    };

    /// <summary>The parts of a bolus, which are parts of its own insulin and of no other amount.</summary>
    private static readonly string[] PartsOfInsulin =
        [nameof(BolusEntity.Programmed), nameof(BolusEntity.Delivered), nameof(BolusEntity.ImmediateInsulin), nameof(BolusEntity.Unabsorbed)];

    /// <summary>Uploaded fields that say how long the record lasts, which goes with the end the row has.</summary>
    private static readonly string[] UploadedLengths =
        [StateSpanMetadataExtensions.UploadedDurationKey, UploadedLength.ExactKey, StateSpanMetadataExtensions.ExpiredEndKey];

    /// <summary>
    /// Settles <paramref name="contested"/>, every live row of some ids, in the transaction of the caller. The rows are locked,
    /// so nobody edits one between the choice and the delete.
    /// </summary>
    public static async Task<SettledCopies> SettleAsync<T>(
        NocturneDbContext db, IReadOnlyCollection<ContestedRow> contested, string scope, CancellationToken ct)
        where T : class, ILegacyIdentified, ISystemTimestamped
    {
        var entity = db.Model.FindEntityType(typeof(T))!;
        Guid[] ids = [.. contested.Select(c => c.Id)];
        await db.Database.ExecuteSqlRawAsync(
            "SELECT 1 FROM " + entity.GetTableName() + " WHERE tenant_id = {0} AND id = ANY({1}) ORDER BY id FOR UPDATE", [db.TenantId, ids], ct);
        var rows = await db.Set<T>().AsNoTracking().Where(e => ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct);
        var edited = await StoredCopies.EditedAsync(db, rows.Values, ct);
        var retired = new List<(T Copy, Guid Kept)>();
        var left = new List<Guid>();
        foreach (var one in contested.Where(c => rows.ContainsKey(c.Id)).GroupBy(c => c.Stored, StringComparer.Ordinal))
        {
            var kept = new List<Guid>();
            foreach (var record in one.GroupBy(c => SourceOf(db.Entry(rows[c.Id]))))
            {
                var ranked = record.Select(c => rows[c.Id])
                    .OrderByDescending(r => edited.Contains(r.Id)).ThenByDescending(r => r.SysUpdatedAt).ThenByDescending(r => r.Id).ToList();
                kept.Add(ranked[0].Id);
                retired.AddRange(ranked.Skip(1).Select(copy => (copy, ranked[0].Id)));
            }

            if (kept.Count > 1)
                left.AddRange(one.Where(c => c.Held != c.Stored && kept.Contains(c.Id)).Select(c => c.Id));
        }

        if (retired.Count > 0)
            await RetireAsync(db, retired, scope, ct);
        return new SettledCopies([.. retired.Select(r => new RetiredCopy(r.Copy.Id, r.Kept))], left);
    }

    /// <summary>
    /// The source of a row. A row without one is told apart by what uploaded it, so that two of them are not one record for
    /// want of a name.
    /// </summary>
    private static (string? Source, string? Device, string? App) SourceOf(EntityEntry row)
    {
        var source = Text(nameof(ISourcedEntity.DataSource)) ?? Text(nameof(StateSpanEntity.Source));
        return string.IsNullOrEmpty(source)
            ? (null, Text(nameof(V4TimeSeriesEntityBase.Device)), Text(nameof(V4TimeSeriesEntityBase.App)))
            : (source, null, null);

        string? Text(string property) => row.Metadata.FindProperty(property) is null ? null : (string?)row.Property(property).CurrentValue;
    }

    private static async Task RetireAsync<T>(
        NocturneDbContext db, List<(T Copy, Guid Kept)> retired, string scope, CancellationToken ct)
        where T : class, ILegacyIdentified, ISystemTimestamped
    {
        Guid[] copies = [.. retired.Select(r => r.Copy.Id)];
        Guid[] kept = [.. retired.Select(r => r.Kept)];
        await TakeLinksAsync(db, typeof(T), copies, kept, ct);
        await db.AuditedSoftDeleteAsync(db.Set<T>().Where(e => copies.Contains(e.Id)), auditContext: null, scope, ct: ct);

        // Read after the delete, which can open a span that one of the copies had ended. A unique key of a copy is free by then.
        db.ChangeTracker.Clear();
        var staying = await db.Set<T>().AsTracking().Where(e => kept.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct);
        foreach (var (copy, row) in retired)
            Fill(db.Entry(staying[row]), db.Entry(copy));
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    /// <summary>
    /// Gives <paramref name="kept"/> what <paramref name="copy"/> holds where it has nothing. Values that only mean something
    /// together (<see cref="PersonEdits.EditableFields"/>) are taken together or not at all.
    /// </summary>
    internal static void Fill(EntityEntry kept, EntityEntry copy)
    {
        var fields = PersonEdits.EditableFields(kept.Entity);
        var marks = ((copy.Entity as IPersonEditedEntity)?.EditedFields ?? []).ToHashSet(StringComparer.Ordinal);
        var sameInsulin = kept.Entity is not BolusEntity own || own.Insulin.Equals(((BolusEntity)copy.Entity).Insulin);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in kept.Metadata.GetProperties().Where(p => p.IsNullable && !p.IsShadowProperty() && !OfTheRow.Contains(p.Name)))
        {
            if (!sameInsulin && PartsOfInsulin.Contains(property.Name))
                continue;

            var together = fields.Select(f => f.Properties).FirstOrDefault(p => p.Count > 1 && p.Contains(property.Name));
            if (together?.Any(name => !taken.Contains(name) && kept.Property(name).CurrentValue is not null) == true)
                continue;

            if (kept.Property(property.Name).CurrentValue is null && copy.Property(property.Name).CurrentValue is { } value)
            {
                kept.Property(property.Name).CurrentValue = value;
                taken.Add(property.Name);
            }
        }

        FillEnd(kept, copy, taken);
        FillKeys(kept, copy, nameof(V4TimeSeriesEntityBase.AdditionalPropertiesJson));
        if (kept.Entity is not StateSpanEntity span || span.Category == ((StateSpanEntity)copy.Entity).Category)
            FillKeys(kept, copy, nameof(StateSpanEntity.MetadataJson));
        if (kept.Entity is IWriteBackTracked row && copy.Entity is IWriteBackTracked { WrittenLive: true })
            row.WrittenLive = true;
        if (kept.Entity is IPersonEditedEntity { } marked
            && fields.Where(f => marks.Contains(f.Name) && f.Properties.Any(taken.Contains)).Select(f => f.Name).ToList() is { Count: > 0 } theirs)
            marked.EditedFields = [.. (marked.EditedFields ?? []).Union(theirs).Order(StringComparer.Ordinal)];
    }

    /// <summary>An open span or temp basal ends where the copy ended, when that is after its start.</summary>
    private static void FillEnd(EntityEntry kept, EntityEntry copy, HashSet<string> taken)
    {
        if (kept.Metadata.FindProperty(nameof(StateSpanEntity.EndTimestamp)) is not { } end
            || kept.Property(end.Name).CurrentValue is not null
            || copy.Property(end.Name).CurrentValue is not DateTime endedAt)
            return;

        var start = kept.Metadata.FindProperty(nameof(StateSpanEntity.StartTimestamp))?.Name ?? nameof(IV4TimeSeriesEntity.Timestamp);
        if (endedAt <= (DateTime)kept.Property(start).CurrentValue!)
            return;

        kept.Property(end.Name).CurrentValue = endedAt;
        taken.Add(end.Name);
        if (kept.Entity is StateSpanEntity span && ((StateSpanEntity)copy.Entity).SupersededById is { } by && by != span.Id)
            span.SupersededById = by;
    }

    private static void FillKeys(EntityEntry kept, EntityEntry copy, string property)
    {
        if (kept.Metadata.FindProperty(property) is null
            || ObjectIn(copy.Property(property).CurrentValue) is not { Count: > 0 } others)
            return;

        var held = ObjectIn(kept.Property(property).CurrentValue) ?? [];
        var before = held.Count;
        foreach (var (key, value) in others)
        {
            if (!UploadedLengths.Contains(key))
                held.TryAdd(key, value?.DeepClone());
        }

        if (held.Count > before)
            kept.Property(property).CurrentValue = held.ToJsonString();
    }

    private static JsonObject? ObjectIn(object? json) =>
        json is string { Length: > 0 } text ? JsonNode.Parse(text) as JsonObject : null;

    /// <summary>
    /// Points at the rows that stay what points at their copies, before the copies are deleted: a span whose end a deleted
    /// one gave is opened again. Foods and a site go over only to a row that has none.
    /// </summary>
    private static async Task TakeLinksAsync(NocturneDbContext db, Type entity, Guid[] copies, Guid[] kept, CancellationToken ct)
    {
        if (entity == typeof(CarbIntakeEntity))
            await TakeFoodsAsync(db, copies, kept, ct);
        if (entity == typeof(BolusEntity) || entity == typeof(DeviceEventEntity) || entity == typeof(BasalInjectionEntity))
            await TakeSitesAsync(db, copies, kept, ct);

        (Type From, string Property)[] links = entity.Name switch
        {
            nameof(BolusCalculationEntity) => [(typeof(BolusEntity), nameof(BolusEntity.BolusCalculationId))],
            nameof(ApsSnapshotEntity) =>
                [(typeof(BolusEntity), nameof(BolusEntity.ApsSnapshotId)), (typeof(TempBasalEntity), nameof(TempBasalEntity.ApsSnapshotId))],
            nameof(StateSpanEntity) => [(typeof(StateSpanEntity), nameof(StateSpanEntity.SupersededById))],
            nameof(DeviceEventEntity) => [(typeof(SitePlacementEntity), nameof(SitePlacementEntity.ClosedByDeviceEventId))],
            _ => [],
        };
        foreach (var (from, property) in links)
        {
            var table = db.Model.FindEntityType(from)!;
            var column = table.FindProperty(property)!.GetColumnName();
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE " + table.GetTableName() + " t SET " + column + " = v.kept FROM unnest({1}::uuid[], {2}::uuid[]) AS v(copy, kept) "
                + "WHERE t.tenant_id = {0} AND t." + column + " = v.copy AND t.id <> v.kept",
                [db.TenantId, copies, kept], ct);
        }
    }

    private static async Task TakeFoodsAsync(NocturneDbContext db, Guid[] copies, Guid[] kept, CancellationToken ct)
    {
        Guid[] all = [.. copies, .. kept];
        var fed = (await db.TreatmentFoods.Where(line => all.Contains(line.CarbIntakeId)).Select(line => line.CarbIntakeId)
                .Union(db.ConnectorFoodEntries.Where(entry => entry.MatchedCarbIntakeId != null && all.Contains(entry.MatchedCarbIntakeId.Value))
                    .Select(entry => entry.MatchedCarbIntakeId!.Value))
                .ToListAsync(ct))
            .ToHashSet();
        foreach (var (copy, row) in copies.Zip(kept))
        {
            if (!fed.Contains(copy) || !fed.Add(row))
                continue;

            await db.MoveFoodsAsync(
                db.TreatmentFoods.Where(line => line.CarbIntakeId == copy),
                db.ConnectorFoodEntries.Where(entry => entry.MatchedCarbIntakeId == copy), row, ct);
        }
    }

    private static async Task TakeSitesAsync(NocturneDbContext db, Guid[] copies, Guid[] kept, CancellationToken ct)
    {
        Guid[] all = [.. copies, .. kept];
        var sites = await db.SitePlacements.AsTracking()
            .Where(p => (p.BolusId != null && all.Contains(p.BolusId.Value)) || (p.DeviceEventId != null && all.Contains(p.DeviceEventId.Value))
                || (p.BasalInjectionId != null && all.Contains(p.BasalInjectionId.Value)))
            .ToListAsync(ct);
        foreach (var (copy, row) in copies.Zip(kept))
        {
            if (sites.Exists(p => IsOf(p, row)) || sites.Find(p => IsOf(p, copy)) is not { } site)
                continue;

            if (site.BolusId == copy)
                site.BolusId = row;
            else if (site.DeviceEventId == copy)
                site.DeviceEventId = row;
            else
                site.BasalInjectionId = row;
        }

        static bool IsOf(SitePlacementEntity site, Guid record) =>
            site.BolusId == record || site.DeviceEventId == record || site.BasalInjectionId == record;

        await db.SaveChangesAsync(ct);
    }
}
