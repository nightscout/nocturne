using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// Joins, in one table, the rows of a document that is stored twice (<see cref="SecondCopy"/>): under the key it names
/// and under its own <c>_id</c>.
/// </summary>
public static class StoredCopies
{
    /// <summary><see cref="IDecomposedTreatmentKeys.GatherCopiesAsync"/> for the rows of one table.</summary>
    /// <param name="db">The context, whose changes are left to the caller to save.</param>
    /// <param name="table">The table's rows, without a filter.</param>
    /// <param name="copies">The documents stored twice.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <returns>The copies whose rows took their key.</returns>
    internal static async Task<IReadOnlyList<SecondCopy>> StageGatherAsync<T>(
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
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var copy in twice)
        {
            var held = stored[copy.Key].ToList();
            var rows = stored[copy.CopyId].ToList();
            var live = rows.Where(e => e.DeletedAt is null).ToList();
            if (taken.Contains(copy.Key) || held.Exists(e => e.DeletedAt is null))
                continue;

            // A person who deletes the row under the key while the copy is live takes one of two doses away, not both,
            // and one who corrects the copy after the delete keeps it.
            var kept = live.Exists(e => e is IPersonEditedEntity { EditedFields.Length: > 0 });
            var arrived = kept ? DateTime.MinValue : live.Count > 0 ? live.Min(e => e.SysCreatedAt) : DateTime.MaxValue;
            if (held.Exists(e => e.DeletedAt < arrived) || (erased.TryGetValue(copy.Key, out var erasedAt) && erasedAt < arrived))
                continue;

            foreach (var row in rows)
                row.LegacyId = copy.Key;
            taken.Add(copy.Key);
            gathered.Add(copy);
        }

        return gathered;
    }

    /// <summary>
    /// Before the document is written onto the row under the key: gives that row the fields a person changed on the copy
    /// where the table marks such fields, so the write and all that follows from it leave them alone, and takes into
    /// <paramref name="corrections"/> what a person changed on the row in the other tables, which the write replaces.
    /// </summary>
    public static async Task PrepareAsync(
        NocturneDbContext db, IReadOnlyCollection<SecondCopy> copies, KeptCorrections corrections, IReadOnlySet<Type> except,
        CancellationToken ct)
    {
        foreach (var table in DecomposedTreatmentTables.All.Where(table => !except.Contains(table.Model)))
            await table.StageMergeAsync(db, copies, corrections, written: false, ct);
        await StageMergeAsync(db, DecomposedTreatmentKeys.TreatmentSpans(db), copies, corrections, written: false, ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Moves what a person did to the copy of a record onto the row under its key, in each table where both are live: the
    /// values they corrected, the foods and the site. Where both rows were corrected the later correction of each
    /// value counts; the start and the end of an interval are one value (<see cref="Interval"/>). The copies stay, for the caller to delete in the same transaction, which holds the rows locked.
    /// </summary>
    /// <returns>The ids of the rows under a key that have a live copy, by model.</returns>
    public static async Task<IReadOnlyDictionary<Type, IReadOnlyList<Guid>>> MergeAsync(
        NocturneDbContext db, IReadOnlyCollection<SecondCopy> copies, KeptCorrections corrections, IReadOnlySet<Type> except,
        CancellationToken ct)
    {
        var kept = new Dictionary<Type, IReadOnlyList<Guid>>();
        foreach (var table in DecomposedTreatmentTables.All.Where(table => !except.Contains(table.Model)))
        {
            var pairs = await table.StageMergeAsync(db, copies, corrections, written: true, ct);
            if (pairs.Count == 0)
                continue;

            kept[table.Model] = [.. pairs.Select(p => p.Kept)];
            if (table.Model == typeof(CarbIntake))
            {
                foreach (var (row, copy) in pairs)
                    await TakeFoodsAsync(db, row, copy, ct);
            }
            else if (table.Model == typeof(Bolus) || table.Model == typeof(DeviceEvent))
            {
                await TakeSitesAsync(db, pairs, ct);
            }
        }

        var spans = await StageMergeAsync(db, DecomposedTreatmentKeys.TreatmentSpans(db), copies, corrections, written: true, ct);
        if (spans.Count > 0)
            kept[typeof(StateSpan)] = [.. spans.Select(p => p.Kept)];
        await db.SaveChangesAsync(ct);
        return kept;
    }

    /// <summary>One table of <see cref="PrepareAsync"/>, or of <see cref="MergeAsync"/> once the document is <paramref name="written"/>.</summary>
    /// <returns>The ids of the live row under the key and of the live copy, for each document that has both.</returns>
    internal static async Task<IReadOnlyList<(Guid Kept, Guid Copy)>> StageMergeAsync<T>(
        NocturneDbContext db, IQueryable<T> table, IReadOnlyCollection<SecondCopy> copies, KeptCorrections corrections,
        bool written, CancellationToken ct)
        where T : class, ILegacyIdentified
    {
        var ids = LegacyIdCase.LookupForms(copies.SelectMany(c => new[] { c.Key, c.CopyId }));
        if (written)
            await LockAsync<T>(db, ids, ct);
        var live = (await table.Where(e => e.LegacyId != null && ids.Contains(e.LegacyId)).ToListAsync(ct))
            .ToLookup(e => LegacyIdCase.Stored(e.LegacyId)!, StringComparer.Ordinal);
        var pairs = copies
            .Select(c => (Kept: live[c.Key].FirstOrDefault(), Copy: live[c.CopyId].FirstOrDefault()))
            .Where(p => p is { Kept: not null, Copy: not null })
            .Select(p => (Kept: p.Kept!, Copy: p.Copy!))
            .ToList();
        if (pairs.Count == 0)
            return [];

        var changes = await PersonChangesAsync<T>(db, [.. pairs.SelectMany(p => new[] { p.Kept.Id, p.Copy.Id })], ct);
        foreach (var (kept, copy) in pairs)
        {
            var ofKept = StandingIn(db.Entry(kept), changes[kept.Id], name => corrections.Values.ContainsKey((kept.Id, name)));
            var ofCopy = StandingIn(db.Entry(copy), changes[copy.Id], _ => false);
            if (kept is StateSpanEntity)
            {
                AddMarked(ofKept, kept);
                AddMarked(ofCopy, copy);
            }

            bool KeptIsLater(IReadOnlyList<string> properties) =>
                properties.Max(p => LastAt(ofKept, p)) is { } keptAt
                && (properties.Max(p => LastAt(ofCopy, p)) is not { } copyAt || keptAt > copyAt);

            // The document is written between the two, by the marks the row has, which must not hold its values for the copy's.
            if (kept is IPersonEditedEntity && (written || kept is not StateSpanEntity))
                PersonEdits.Take(kept, copy, KeptIsLater);
            if (PersonEdits.MarksEveryEdit(typeof(T)))
                continue;

            var row = db.Entry(kept);
            var interval = Interval.Of(row.Metadata);
            if (!written)
            {
                foreach (var name in interval is { } own && own.Names.Any(ofKept.ContainsKey) ? ofKept.Keys.Union(own.Names) : ofKept.Keys)
                    corrections.Values.TryAdd((kept.Id, name), ValueOf(row, name));
                continue;
            }

            if (interval is { } times && times.Names.Any(n => ofKept.ContainsKey(n) || ofCopy.ContainsKey(n))
                && !MarksItsTimes(KeptIsLater(times.Names) ? kept : copy))
                TakeInterval(row, db.Entry(copy), times, ofKept, ofCopy, KeptIsLater(times.Names), corrections);
            foreach (var name in ofKept.Keys.Union(ofCopy.Keys).Except(interval?.Names ?? []))
            {
                if (ofCopy.ContainsKey(name) && !KeptIsLater([name]))
                    SetValue(row, name, ValueOf(db.Entry(copy), name));
                else if (corrections.Values.TryGetValue((kept.Id, name), out var corrected))
                    SetValue(row, name, corrected);
            }
        }

        return [.. pairs.Select(p => (p.Kept.Id, p.Copy.Id))];
    }

    /// <summary>
    /// The properties of a row that lasts. A person who corrected its start corrected both, since the end was theirs to
    /// leave; one who corrected the end alone corrected how long it lasts, which then counts from the start the
    /// document has now. Taken one by one, an old start could meet a new end.
    /// </summary>
    private readonly record struct Interval(string Start, string End)
    {
        public string[] Names => [Start, End];

        public static Interval? Of(IEntityType entity) =>
            entity.FindProperty(nameof(StateSpanEntity.EndTimestamp)) is not { } end ? null
            : new Interval(
                entity.FindProperty(nameof(StateSpanEntity.StartTimestamp))?.Name ?? nameof(IV4TimeSeriesEntity.Timestamp), end.Name);
    }

    /// <summary>
    /// Whether <paramref name="row"/> says itself which of its start and length a person set, and has them by now: the
    /// write leaves a marked one alone, and the other follows the document. Not a span, whose times are settled with its neighbours
    /// (<see cref="SettleSpansAsync"/>).
    /// </summary>
    private static bool MarksItsTimes(object row) =>
        row is not StateSpanEntity
        && row is IPersonEditedEntity { EditedFields: { } edited }
        && (edited.Contains(nameof(IV4TimeSeriesEntity.Timestamp)) || edited.Contains(nameof(TempBasalEntity.EndTimestamp)));

    private static void TakeInterval(
        EntityEntry row, EntityEntry copy, Interval times, Dictionary<string, DateTime> ofKept,
        Dictionary<string, DateTime> ofCopy, bool keptIsLater, KeptCorrections corrections)
    {
        DateTime start;
        DateTime? end;
        if (keptIsLater)
        {
            if (!corrections.Values.TryGetValue((((IIdentified)row.Entity).Id, times.Start), out var keptStart))
                return;
            (start, end) = ((DateTime)keptStart!, (DateTime?)corrections.Values[(((IIdentified)row.Entity).Id, times.End)]);
        }
        else
        {
            (start, end) = ((DateTime)copy.Property(times.Start).CurrentValue!, (DateTime?)copy.Property(times.End).CurrentValue);
        }

        if (end < start)
            return;
        if (!(keptIsLater ? ofKept : ofCopy).ContainsKey(times.Start))
        {
            var now = (DateTime)row.Property(times.Start).CurrentValue!;
            (start, end) = (now, end is { } until ? now + (until - start) : null);
        }

        if (row.Entity is StateSpanEntity span)
        {
            corrections.Spans[span.Id] = (start, end);
            return;
        }

        row.Property(times.Start).CurrentValue = start;
        row.Property(times.End).CurrentValue = end;
    }

    /// <summary>
    /// Gives the spans the times a person corrected, and settles them with their neighbours. After the copies are deleted,
    /// so none of those ends or is ended by the span it is a copy of.
    /// </summary>
    public static async Task SettleSpansAsync(NocturneDbContext db, KeptCorrections corrections, CancellationToken ct)
    {
        if (corrections.Spans.Count == 0)
            return;

        db.ChangeTracker.Clear();
        Guid[] ids = [.. corrections.Spans.Keys];
        var rows = await db.StateSpans.Where(s => ids.Contains(s.Id)).ToListAsync(ct);
        var settlement = new StateSpanSettlement(db, rows, await db.SupersedersAsync(rows, ct));
        foreach (var row in rows)
        {
            var (start, end) = corrections.Spans[row.Id];
            row.StartTimestamp = start;
            var corrected = StateSpanMapper.ToDomainModel(row);
            corrected.EndTimestamp = end;
            settlement.Take(row, corrected, SpanEndBy.Person);
        }

        await settlement.SaveAsync(ct);
        corrections.Spans.Clear();
    }

    /// <summary>The documents among <paramref name="copies"/> with a live row under both ids in one table.</summary>
    public static async Task<IReadOnlySet<SecondCopy>> LiveTwiceAsync(
        NocturneDbContext db, IReadOnlyCollection<SecondCopy> copies, CancellationToken ct)
    {
        string[] ids = [.. copies.SelectMany(c => new[] { c.Key, c.CopyId }).Distinct(StringComparer.Ordinal)];
        var twice = new HashSet<SecondCopy>();
        foreach (var table in DecomposedTreatmentTables.All)
            Take((await table.LiveUnderAsync(db, ids, ct)).Select(r => r.LegacyId));
        var forms = LegacyIdCase.LookupForms(ids);
        Take(await DecomposedTreatmentKeys.TreatmentSpans(db).AsNoTracking()
            .Where(s => s.LegacyId != null && forms.Contains(s.LegacyId)).Select(s => s.LegacyId!).ToListAsync(ct));
        return twice;

        void Take(IEnumerable<string> live)
        {
            var held = live.Select(LegacyIdCase.Stored).ToHashSet(StringComparer.Ordinal);
            twice.UnionWith(copies.Where(c => held.Contains(c.Key) && held.Contains(c.CopyId)));
        }
    }

    /// <summary>Adds the properties a person changed on <paramref name="row"/> before what the audit log still holds.</summary>
    private static void AddMarked(Dictionary<string, DateTime> changes, object row)
    {
        foreach (var property in PersonEdits.PropertiesMarked(row))
            changes.TryAdd(property, DateTime.MinValue);
    }

    private static DateTime? LastAt(Dictionary<string, DateTime> changes, string property) =>
        changes.TryGetValue(property, out var at) ? at : null;

    /// <summary>Keeps a person from changing a row between the merge that reads it and the delete that takes it.</summary>
    private static async Task LockAsync<T>(NocturneDbContext db, string[] legacyIds, CancellationToken ct)
        where T : class, ILegacyIdentified
    {
        if (!db.Database.IsNpgsql())
            return;

        var entity = db.Model.FindEntityType(typeof(T))!;
        await db.Database.ExecuteSqlRawAsync(
            LiveRows.Expand(
                "SELECT 1 FROM " + SqlIdentifier.Require(entity.GetTableName()!, nameof(T)) + " r WHERE LIVE_ROWS(r) AND r."
                + SqlIdentifier.Require(entity.FindProperty(nameof(ILegacyIdentified.LegacyId))!.GetColumnName(), nameof(ILegacyIdentified.LegacyId))
                + " = ANY({1}) ORDER BY r.id FOR UPDATE",
                "{0}", "r"),
            [db.TenantId, legacyIds], ct);
    }

    /// <summary>
    /// What persons changed on each of <paramref name="rows"/> by the audit log, and when each property was last. The
    /// marks on a row (<see cref="IPersonEditedEntity"/>) do not say when.
    /// </summary>
    private static async Task<ILookup<Guid, PersonChange>> PersonChangesAsync<T>(
        NocturneDbContext db, Guid[] rows, CancellationToken ct)
        where T : class =>
        (await PersonWritesAsync<T>(db, rows, ct))
            .Where(a => a.ChangesJson is not null)
            .SelectMany(a => ChangesIn<T>(db, a.ChangesJson!).Select(c => (Row: a.EntityId!.Value, Change: new PersonChange(c.Name, c.New, a.CreatedAt))))
            .ToLookup(c => c.Row, c => c.Change);

    private sealed record PersonChange(string Property, JsonElement? New, DateTime At);

    /// <summary>
    /// When each property of <paramref name="row"/> was last corrected, of those that still hold what the person gave them:
    /// the source may have written over it since. A property <paramref name="taken"/> before the document was written stands
    /// whatever the row holds now, and a table that marks every edit says itself what stands.
    /// </summary>
    private static Dictionary<string, DateTime> StandingIn(
        EntityEntry row, IEnumerable<PersonChange> changes, Func<string, bool> taken) =>
        changes.GroupBy(c => c.Property, StringComparer.Ordinal)
            .Select(g => g.MaxBy(c => c.At)!)
            .Where(c => PersonEdits.MarksEveryEdit(row.Entity.GetType()) || taken(c.Property) || Holds(row, c))
            .ToDictionary(c => c.Property, c => c.At, StringComparer.Ordinal);

    /// <summary>
    /// What persons edited on each of <paramref name="rows"/> that holds an edit, by the properties it is stored in: what the
    /// row marks, and what the audit log names and nothing has written over since. The marks name only the edits of a
    /// record that a connector reads.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<Guid, IReadOnlySet<string>>> EditedAsync<T>(NocturneDbContext db, IReadOnlyCollection<T> rows, CancellationToken ct)
        where T : class, ILegacyIdentified
    {
        var changes = (await PersonWritesAsync<T>(db, [.. rows.Select(r => r.Id)], ct))
            .Where(a => a is { Action: "update", ChangesJson: not null })
            .SelectMany(a => ChangesIn<T>(db, a.ChangesJson!).Select(c => (Row: a.EntityId!.Value, Change: new PersonChange(c.Name, c.New, a.CreatedAt))))
            .ToLookup(c => c.Row, c => c.Change);
        return rows
            .Select(r => (r.Id, Edited: changes[r.Id].GroupBy(c => c.Property, StringComparer.Ordinal)
                .Where(g => Holds(db.Entry(r), g.MaxBy(c => c.At)!)).Select(g => g.Key)
                .Union(PersonEdits.PropertiesMarked(r)).ToHashSet(StringComparer.Ordinal)))
            .Where(r => r.Edited.Count > 0)
            .ToDictionary(r => r.Id, r => (IReadOnlySet<string>)r.Edited);
    }

    private static bool Holds(EntityEntry row, PersonChange change)
    {
        var held = ValueOf(row, change.Property);
        if (IsKeyOfJson(change.Property))
            return change.New is { } json
                ? held is string text && JsonNode.DeepEquals(JsonNode.Parse(text), JsonNode.Parse(json.GetRawText()))
                : held is null;
        if (change.New is not { } given)
            return false;

        // The store keeps a time to the microsecond, the audit log as it was written.
        if (held is string document && row.Property(change.Property).Metadata.GetColumnType() == "jsonb")
            return given.ValueKind == JsonValueKind.String && JsonNode.DeepEquals(JsonNode.Parse(document), JsonNode.Parse(given.GetString()!));
        if (held is DateTime at)
            return given.ValueKind == JsonValueKind.String && given.TryGetDateTime(out var then)
                && (at.ToUniversalTime() - then.ToUniversalTime()).Duration() < TimeSpan.FromMilliseconds(1);
        return held is null ? given.ValueKind == JsonValueKind.Null : JsonSerializer.Serialize(held) == JsonSerializer.Serialize(given);
    }

    /// <summary>
    /// Between a JSON column and one of its keys. Every edit writes such a column whole and the store writes its text
    /// another way, so what a person changed in it is told key by key.
    /// </summary>
    private const char KeySeparator = '/';

    private static bool IsKeyOfJson(string name) => name.Contains(KeySeparator);

    /// <summary>The value of a property, or the JSON text a key of a JSON column holds, null when it has no such key.</summary>
    private static object? ValueOf(EntityEntry row, string name)
    {
        if (!IsKeyOfJson(name))
            return row.Property(name).CurrentValue;

        var path = name.Split(KeySeparator, 2);
        return ObjectIn(row.Property(path[0]).CurrentValue as string) is { } json && json.TryGetPropertyValue(path[1], out var held)
            ? held?.ToJsonString() ?? "null"
            : null;
    }

    private static void SetValue(EntityEntry row, string name, object? value)
    {
        if (!IsKeyOfJson(name))
        {
            row.Property(name).CurrentValue = value;
            return;
        }

        if (Equals(ValueOf(row, name), value))
            return;

        var path = name.Split(KeySeparator, 2);
        var json = ObjectIn(row.Property(path[0]).CurrentValue as string) ?? [];
        json.Remove(path[1]);
        if (value is string text)
            json[path[1]] = JsonNode.Parse(text);
        row.Property(path[0]).CurrentValue = json.Count == 0 ? null : json.ToJsonString();
    }

    private static JsonObject? ObjectIn(string? json) =>
        string.IsNullOrEmpty(json) ? null : JsonNode.Parse(json) as JsonObject;

    /// <summary>The creates and updates of <paramref name="rows"/> the audit log holds of persons.</summary>
    internal static async Task<List<MutationAuditLogEntity>> PersonWritesAsync<T>(NocturneDbContext db, Guid[] rows, CancellationToken ct)
        where T : class
    {
        var type = MutationAuditInterceptor.EntityName(typeof(T));
        return await db.MutationAuditLog.AsNoTracking()
            .Where(a => a.EntityType == type && (a.Action == "update" || a.Action == "create")
                && a.EntityId != null && rows.Contains(a.EntityId.Value)
                && a.ActorSubjectId != null && PersonEdits.PersonAuthTypes.Contains(a.AuthType!))
            .ToListAsync(ct);
    }

    /// <summary>
    /// The properties a change to a row lists that are a person's to change. What says which record a row is, who wrote
    /// it, or which other row it belongs to follows the row.
    /// </summary>
    private static List<(string Name, JsonElement? New)> ChangesIn<T>(NocturneDbContext db, string changesJson)
    {
        var entity = db.Model.FindEntityType(typeof(T))!;
        using var changes = JsonDocument.Parse(changesJson);
        return
        [
            .. changes.RootElement.EnumerateObject()
                .Where(p => !Provenance.Contains(p.Name)
                    && entity.FindProperty(p.Name) is { } property
                    && (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) != typeof(Guid))
                .SelectMany(p => !PersonEdits.MarksEveryEdit(typeof(T)) && entity.FindProperty(p.Name)!.GetColumnType() == "jsonb"
                    ? KeysChanged(p.Name, TextOf(p.Value, "old"), TextOf(p.Value, "new"))
                    : [(p.Name, Side(p.Value, "new"))]),
        ];
    }

    private static JsonElement? Side(JsonElement change, string side) =>
        change.ValueKind == JsonValueKind.Object && change.TryGetProperty(side, out var value) ? value.Clone() : null;

    private static string? TextOf(JsonElement change, string side) =>
        Side(change, side) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    /// <summary>The keys of the JSON column <paramref name="property"/> that a change gave another value, added or removed.</summary>
    private static IEnumerable<(string Name, JsonElement? New)> KeysChanged(string property, string? before, string? after)
    {
        var (old, now) = (ObjectIn(before) ?? [], ObjectIn(after) ?? []);
        foreach (var key in old.Select(p => p.Key).Union(now.Select(p => p.Key)))
        {
            var had = old.TryGetPropertyValue(key, out var was);
            var has = now.TryGetPropertyValue(key, out var value);
            if (had != has || !JsonNode.DeepEquals(was, value))
                yield return ($"{property}{KeySeparator}{key}", has ? JsonSerializer.SerializeToElement(value) : null);
        }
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
    private static async Task TakeFoodsAsync(NocturneDbContext db, Guid kept, Guid copy, CancellationToken ct)
    {
        var lines = await db.TreatmentFoods.AsNoTracking()
            .Where(line => line.CarbIntakeId == kept || line.CarbIntakeId == copy)
            .Select(line => new { line.Id, line.CarbIntakeId, line.SysUpdatedAt })
            .ToListAsync(ct);
        Guid[] own = [.. lines.Where(line => line.CarbIntakeId == kept).Select(line => line.Id)];
        var takenAt = lines.Where(line => line.CarbIntakeId == copy).Select(line => (DateTime?)line.SysUpdatedAt).Max();
        if (lines.Any(line => line.CarbIntakeId == kept && (takenAt is null || line.SysUpdatedAt > takenAt)))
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

    /// <summary>
    /// Hands the site of the copy of each pair to the row that stays, when that has none or a person set the copy's later.
    /// </summary>
    private static async Task TakeSitesAsync(
        NocturneDbContext db, IReadOnlyCollection<(Guid Kept, Guid Copy)> pairs, CancellationToken ct)
    {
        Guid[] ids = [.. pairs.SelectMany(p => new[] { p.Kept, p.Copy })];
        var placements = await db.SitePlacements
            .Where(p => (p.BolusId != null && ids.Contains(p.BolusId.Value))
                || (p.DeviceEventId != null && ids.Contains(p.DeviceEventId.Value)))
            .ToListAsync(ct);
        if (placements.Count == 0)
            return;

        var setAt = (await PersonWritesAsync<SitePlacementEntity>(db, [.. placements.Select(p => p.Id)], ct))
            .GroupBy(a => a.EntityId!.Value).ToDictionary(g => g.Key, g => g.Max(a => a.CreatedAt));
        foreach (var (kept, copy) in pairs)
        {
            var own = placements.Find(p => p.BolusId == kept || p.DeviceEventId == kept);
            if (placements.Find(p => p.BolusId == copy || p.DeviceEventId == copy) is not { } taken)
                continue;

            if (own is null)
            {
                if (taken.BolusId is not null)
                    taken.BolusId = kept;
                else
                    taken.DeviceEventId = kept;
            }
            else if (setAt.TryGetValue(taken.Id, out var takenAt) && (!setAt.TryGetValue(own.Id, out var ownAt) || takenAt > ownAt))
            {
                (own.Timestamp, own.PlacedAtSetByUser) = (taken.Timestamp, taken.PlacedAtSetByUser);
                (own.RemovedAt, own.RemovedAtSetByUser) = (taken.RemovedAt, taken.RemovedAtSetByUser);
                (own.BodySite, own.RawBodySite) = (taken.BodySite, taken.RawBodySite);
                (own.Arrow, own.RawArrow) = (taken.Arrow, taken.RawArrow);
                (own.Notes, own.EditedByUser) = (taken.Notes ?? own.Notes, true);
            }
        }
    }
}

/// <summary>
/// What a person had changed on the rows under a key before a document stored twice was written onto them, by row and
/// property (<see cref="StoredCopies.PrepareAsync"/>).
/// </summary>
public sealed class KeptCorrections
{
    internal Dictionary<(Guid Row, string Property), object?> Values { get; } = [];

    /// <summary>The times <see cref="StoredCopies.SettleSpansAsync"/> is to give the spans.</summary>
    internal Dictionary<Guid, (DateTime Start, DateTime? End)> Spans { get; } = [];
}
