using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services.Deduplication;

namespace Nocturne.Infrastructure.Data.Services;

/// <summary>A live row that <see cref="LegacyIdCaseBackfill"/> soft-deleted, and the one that holds its id from then on.</summary>
internal readonly record struct RetiredCopy(string Table, Guid Copy, Guid Kept);

/// <param name="Retired">The rows soft-deleted.</param>
/// <param name="Left">The live rows that keep their id as it is, since a row of another source holds it in another case.</param>
/// <param name="Unlinked">The rows taken out of their duplicate group, to be linked anew once the transaction has committed.</param>
internal sealed record SettledCopies(IReadOnlyList<RetiredCopy> Retired, IReadOnlyList<Guid> Left, IReadOnlyList<Guid> Unlinked)
{
    public static SettledCopies None { get; } = new([], [], []);
}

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
/// <para>
/// When a row was written is its <c>sys_updated_at</c>, which work of the system can move too. An edit that no mark names is
/// seen as long as the audit log is kept.
/// </para>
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
        nameof(IUpstreamFingerprinted.UpstreamFingerprint), nameof(IKeepsStayedCopies.StayedCopyIds),
        nameof(StateSpanEntity.SupersededById), nameof(StateSpanEntity.EndTimestamp),
        nameof(V4TimeSeriesEntityBase.AdditionalPropertiesJson), nameof(StateSpanEntity.MetadataJson),
    };

    /// <summary>How a bolus was given, which only means something together.</summary>
    private static readonly string[] ShapeOfBolus =
        [nameof(BolusEntity.BolusType), nameof(BolusEntity.Duration), nameof(BolusEntity.ImmediateInsulin)];

    /// <summary>What belongs to the insulin it was sent with, and to no other amount.</summary>
    private static readonly string[] PartsOfInsulin =
        [.. ShapeOfBolus, nameof(BolusEntity.Programmed), nameof(BolusEntity.Delivered), nameof(BolusEntity.Unabsorbed)];

    private static readonly Dictionary<Type, Type> Models = V4RecordTables.All.ToDictionary(t => t.Entity, t => t.Model);

    private static readonly Type[] TreatmentEntities = [.. V4RecordTables.OfKind(V4RecordKind.Treatment).Select(t => t.Entity)];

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
        await db.PlanForEachArrayAsync(ids.Length, ct);
        if (DuplicateGroupPrimaries.RecordTypeOf<T>() is { } recordType)
        {
            // In the order GlucoseStreamFlags states, before any row is locked.
            await LinkedRecordTypes.LockWritesAsync(db, ct);
            if (recordType == RecordType.SensorGlucose)
                await GlucoseStreamFlags.LockAsync(db, ct);
        }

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
                    .OrderByDescending(r => edited.ContainsKey(r.Id)).ThenByDescending(r => r.SysUpdatedAt).ThenByDescending(r => r.Id).ToList();
                kept.Add(ranked[0].Id);
                retired.AddRange(ranked.Skip(1).Select(copy => (copy, ranked[0].Id)));
            }

            if (kept.Count > 1)
                left.AddRange(one.Where(c => c.Held != c.Stored && kept.Contains(c.Id)).Select(c => c.Id));
        }

        var unlinked = retired.Count == 0 ? [] : await RetireAsync(db, retired, rows, edited, scope, ct);
        return new SettledCopies([.. retired.Select(r => new RetiredCopy(entity.GetTableName()!, r.Copy.Id, r.Kept))], left, unlinked);
    }

    /// <summary>
    /// Links <see cref="SettledCopies.Unlinked"/> as new records are. The linker lets a record written again into the group
    /// its deleted copy is in, where another source's copy of the dose would else count beside it.
    /// </summary>
    public static async Task LinkAsync<T>(
        INocturneDbContextFactory contexts, IDuplicateLinker linker, IReadOnlyList<Guid> unlinked, CancellationToken ct)
        where T : class, ILegacyIdentified
    {
        await using var db = await contexts.CreateAsync(ct);
        var rows = await db.LookUpPlannedForAsync(
            unlinked.Count, token => db.Set<T>().AsNoTracking().Where(e => unlinked.Contains(e.Id)).ToListAsync(token), ct);
        var recordType = DuplicateGroupPrimaries.RecordTypeOf<T>()!.Value;
        await linker.DeduplicateBatchAsync(recordType, LinkedRecordTypes.InputsOf(recordType, rows), ct);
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

    /// <returns>The rows that stay and left their duplicate group.</returns>
    private static async Task<IReadOnlyList<Guid>> RetireAsync<T>(
        NocturneDbContext db, List<(T Copy, Guid Kept)> retired, IReadOnlyDictionary<Guid, T> rows,
        IReadOnlyDictionary<Guid, IReadOnlySet<string>> edited, string scope, CancellationToken ct)
        where T : class, ILegacyIdentified, ISystemTimestamped
    {
        Guid[] copies = [.. retired.Select(r => r.Copy.Id)];
        Guid[] kept = [.. retired.Select(r => r.Kept)];
        await TakeLinksAsync(db, typeof(T), copies, kept, ct);
        await JoinTreatmentsAsync(db, retired.Select(r => (Copy: (object)r.Copy, Kept: (object)rows[r.Kept])).ToList(), ct);
        var beside = await BesideOtherSourcesAsync<T>(db, copies, kept, ct);
        await db.AuditedSoftDeleteAsync(db.Set<T>().Where(e => copies.Contains(e.Id)), auditContext: null, scope, ct: ct);

        // Read after the delete, which can open a span that one of the copies had ended. A unique key of a copy is free by then.
        db.ChangeTracker.Clear();
        var staying = await db.Set<T>().AsTracking().Where(e => kept.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct);
        foreach (var (copy, row) in retired)
            Fill(db.Entry(staying[row]), db.Entry(copy), edited.GetValueOrDefault(row) ?? new HashSet<string>());
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        if (beside.Length == 0)
            return [];

        var recordType = DuplicateGroupPrimaries.RecordTypeOf<T>()!.Value;
        await DuplicateGroupPrimaries.LeaveGroupsAsync(db, recordType, beside, ct);
        await DuplicateGroupPrimaries.RepairFlagsAsync(db, recordType, beside, ct);
        return beside;
    }

    /// <summary>The rows of <paramref name="kept"/> whose copy is in a duplicate group with a live row of another source, and that are not in it.</summary>
    private static async Task<Guid[]> BesideOtherSourcesAsync<T>(NocturneDbContext db, Guid[] copies, Guid[] kept, CancellationToken ct)
        where T : class
    {
        if (DuplicateGroupPrimaries.RecordTypeOf<T>() is not { } recordType)
            return [];

        var groups = (await DuplicateGroupPrimaries.GroupLinksAsync(db, recordType, copies, ct))
            .GroupBy(link => link.CanonicalId, link => link.RecordId).ToList();
        var live = await DuplicateGroupPrimaries.LiveIdsAsync(
            db, recordType, [.. groups.SelectMany(g => g).Except(copies).Distinct()], ct);
        var keptOf = copies.Zip(kept).ToDictionary(p => p.First, p => p.Second);
        return
        [
            .. groups.SelectMany(group => group.Where(keptOf.ContainsKey).Select(copy => keptOf[copy])
                .Where(row => !group.Contains(row) && group.Any(live.Contains))).Distinct(),
        ];
    }

    /// <summary>
    /// Gives the rows of one upload one correlation id. Each table chooses its row by itself, so the bolus and the carbs of a
    /// meal can be kept from two uploads, and only the correlation says that they are one meal.
    /// </summary>
    private static async Task JoinTreatmentsAsync(
        NocturneDbContext db, IReadOnlyList<(object Copy, object Kept)> pairs, CancellationToken ct)
    {
        var moves = pairs
            .Select(p => (p.Copy, p.Kept, Of: (p.Copy as IV4Entity)?.CorrelationId, With: (p.Kept as IV4Entity)?.CorrelationId))
            .Where(p => TreatmentEntities.Contains(p.Kept.GetType()) && p.Of is not null && p.With is not null)
            .GroupBy(p => ((ILegacyIdentified)p.Kept).Id)
            .SelectMany(record =>
            {
                var ids = record.SelectMany(p => new[] { p.Of!.Value, p.With!.Value }).Distinct().OrderBy(id => id.ToString(), StringComparer.Ordinal).ToList();
                var stored = LegacyIdCase.Stored(((ILegacyIdentified)record.First().Kept).LegacyId)!;
                return ids.Skip(1).Select(id => (From: id, To: ids[0], Stored: stored));
            })
            .ToList();
        if (moves.Count == 0)
            return;

        foreach (var table in TreatmentEntities.Select(t => db.Model.FindEntityType(t)!).Where(t => t.FindProperty(nameof(IV4Entity.CorrelationId)) is not null))
        {
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE " + table.GetTableName() + " t SET correlation_id = v.target "
                + "FROM unnest({1}::uuid[], {2}::uuid[], {3}::text[]) AS v(origin, target, stored) "
                + "WHERE t.tenant_id = {0} AND t.correlation_id = v.origin AND lower(t.legacy_id) = v.stored",
                [db.TenantId, moves.Select(m => m.From).ToArray(), moves.Select(m => m.To).ToArray(), moves.Select(m => m.Stored).ToArray()], ct);
        }
    }

    /// <summary>
    /// Gives <paramref name="kept"/> what <paramref name="copy"/> holds where it has nothing. Values that only mean something
    /// together (<see cref="PersonEdits.EditableFields"/>) are taken together or not at all. A property whose lack is a state,
    /// and one in <paramref name="edited"/>, which a person can have cleared, stays without a value.
    /// </summary>
    private static void Fill(EntityEntry kept, EntityEntry copy, IReadOnlySet<string> edited)
    {
        var fields = PersonEdits.EditableFields(kept.Entity);
        var marks = ((copy.Entity as IPersonEditedEntity)?.EditedFields ?? []).ToHashSet(StringComparer.Ordinal);
        var sameInsulin = kept.Entity is not BolusEntity own || own.Insulin.Equals(((BolusEntity)copy.Entity).Insulin);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var model = Models[kept.Metadata.ClrType];
        IReadOnlyList<string>[] groups = [.. fields.Select(f => f.Properties).Where(p => p.Count > 1), ShapeOfBolus];
        foreach (var property in kept.Metadata.GetProperties().Where(p => p.IsNullable && !p.IsShadowProperty()
            && !OfTheRow.Contains(p.Name) && !edited.Contains(p.Name) && !DuplicateCopyFill.IsState(model, p.Name)))
        {
            if (!sameInsulin && PartsOfInsulin.Contains(property.Name))
                continue;

            var together = groups.FirstOrDefault(p => p.Contains(property.Name) && kept.Metadata.FindProperty(p[0]) is not null);
            if (together?.Any(name => edited.Contains(name) || (!taken.Contains(name) && kept.Property(name).CurrentValue is not null)) == true)
                continue;

            if (kept.Property(property.Name).CurrentValue is null && copy.Property(property.Name).CurrentValue is { } value)
            {
                kept.Property(property.Name).CurrentValue = value;
                taken.Add(property.Name);
            }
        }

        if (kept.Entity is StateSpanEntity open && !edited.Contains(nameof(StateSpanEntity.EndTimestamp)))
            FillEnd(open, (StateSpanEntity)copy.Entity, taken);
        if (kept.Entity is IKeepsStayedCopies keeper && ((IKeepsStayedCopies)copy.Entity).StayedCopyIds is { Length: > 0 } stayed)
            keeper.StayedCopyIds = [.. (keeper.StayedCopyIds ?? []).Union(stayed).Order()];
        FillKeys(kept, copy, nameof(V4TimeSeriesEntityBase.AdditionalPropertiesJson), edited);
        if (kept.Entity is not StateSpanEntity span || span.Category == ((StateSpanEntity)copy.Entity).Category)
            FillKeys(kept, copy, nameof(StateSpanEntity.MetadataJson), edited);
        if (kept.Entity is IWriteBackTracked row && copy.Entity is IWriteBackTracked { WrittenLive: true })
            row.WrittenLive = true;
        if (kept.Entity is IPersonEditedEntity { } marked
            && fields.Where(f => marks.Contains(f.Name) && f.Properties.Any(taken.Contains)).Select(f => f.Name).ToList() is { Count: > 0 } theirs)
            marked.EditedFields = [.. (marked.EditedFields ?? []).Union(theirs).Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// A span that nothing has ended yet ends where the copy did, when that is after its start. An older version stores a
    /// span open that this one had ended at the start of the next, and it would then run on over all that followed.
    /// </summary>
    private static void FillEnd(StateSpanEntity kept, StateSpanEntity copy, HashSet<string> taken)
    {
        if (kept.EndTimestamp is not null || copy.EndTimestamp is not { } endedAt || endedAt <= kept.StartTimestamp)
            return;

        kept.EndTimestamp = endedAt;
        taken.Add(nameof(StateSpanEntity.EndTimestamp));
        if (copy.SupersededById is { } by && by != kept.Id)
            kept.SupersededById = by;
    }

    private static void FillKeys(EntityEntry kept, EntityEntry copy, string property, IReadOnlySet<string> edited)
    {
        if (kept.Metadata.FindProperty(property) is null
            || ObjectIn(copy.Property(property).CurrentValue) is not { Count: > 0 } others)
            return;

        var held = ObjectIn(kept.Property(property).CurrentValue) ?? [];
        var before = held.Count;
        foreach (var (key, value) in others)
        {
            if (!UploadedLengths.Contains(key) && !edited.Contains($"{property}/{key}"))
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
