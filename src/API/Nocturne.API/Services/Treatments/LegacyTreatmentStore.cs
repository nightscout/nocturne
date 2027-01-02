using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Nocturne.API.Helpers;
using Nocturne.API.Services.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Serializers;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories.V4;

namespace Nocturne.API.Services.Treatments;

/// <summary>What a client-sent treatment id names, as <see cref="LegacyTreatmentStore.ResolveAsync"/> resolved it.</summary>
internal abstract record LegacyResolvedTreatment
{
    /// <summary>The treatment served for it, or none.</summary>
    internal abstract Task<Treatment?> ReadAsync(CancellationToken ct);

    /// <summary>The treatment a write by it changes, as <see cref="EditAsync"/> hands it over, under the id it is served by.</summary>
    internal abstract Task<Treatment?> ReadNamedAsync(CancellationToken ct);

    /// <inheritdoc cref="ITreatmentStore.GetUploadAsync"/>
    internal abstract Task<StoredUpload?> ReadUploadAsync(CancellationToken ct);

    /// <summary>The treatment an upload by it with <c>isValid: false</c> deletes, under the id clients hold it by.</summary>
    internal abstract Task<Treatment?> ReadInvalidatedAsync(CancellationToken ct);

    /// <summary>
    /// Runs <paramref name="write"/> on the treatment served for it under the id the decomposer upserts
    /// it on, or answers none when it serves nothing. <paramref name="mode"/> decides which treatment that is.
    /// </summary>
    internal abstract Task<Treatment?> EditAsync(
        Func<Treatment, CancellationToken, Task<TreatmentEdit>> write, TreatmentWriteMode mode, CancellationToken ct);

    /// <summary>
    /// Re-decomposes <paramref name="treatment"/> under the id the decomposer upserts it on and reads
    /// it back, or none when it serves nothing. <paramref name="mode"/> decides which record is written.
    /// </summary>
    /// <param name="treatment">The treatment to write.</param>
    /// <param name="mode">Whether the write is an edit or an upload's replace.</param>
    /// <param name="kept">As <see cref="ITreatmentStore.UpdateAsync"/> takes it.</param>
    /// <param name="ct">Cancels the operation.</param>
    internal abstract Task<Treatment?> UpdateAsync(
        Treatment treatment, TreatmentWriteMode mode, ICollection<StateSpanCategory>? kept, CancellationToken ct);

    internal abstract Task<TreatmentDeletion?> DeleteAsync(CancellationToken ct);

    /// <inheritdoc cref="ITreatmentStore.TakeBackAsync"/>
    internal abstract Task<TreatmentDeletion?> TakeBackAsync(CancellationToken ct);
}

/// <summary>
/// The stored side of the legacy treatment projection as a client-sent treatment id reaches it: the
/// records of <see cref="LegacyTreatmentTables.ByServedPrecedence"/> by <see cref="LegacyRecordKey"/>,
/// and once every key has missed, the state spans of <see cref="LegacyTreatmentTables.StateSpanTables"/>
/// in any form they are served in (<see cref="IV4ToLegacyProjectionService.GetProjectedStateSpanTreatmentAsync"/>).
/// A span is not a V4 record, so it has no keyed table.
/// </summary>
internal sealed class LegacyTreatmentStore(
    LegacyTreatmentRepositories repositories,
    IV4ToLegacyProjectionService projection,
    ITreatmentDecomposer decomposer,
    IStateSpanService stateSpans,
    ILogger logger)
{
    private readonly LegacyTreatmentRepositories _repositories = repositories;
    private readonly IV4ToLegacyProjectionService _projection = projection;
    private readonly ITreatmentDecomposer _decomposer = decomposer;
    private readonly IStateSpanService _stateSpans = stateSpans;
    private readonly ILogger _logger = logger;

    private static readonly IReadOnlySet<StateSpanCategory> ServedSpanCategories = StateSpanCategories.TreatmentSpans.ToHashSet();

    /// <summary>
    /// What a client-sent treatment id names, or none. A Note a treatment wrote beside another record
    /// or a span is served as part of it, so it resolves to it; see
    /// <see cref="LegacyTreatmentTables.NotesServedWithAnotherRecord"/>.
    /// </summary>
    internal async Task<LegacyResolvedTreatment?> ResolveAsync(string id, CancellationToken ct)
    {
        var spanId = id;
        if (await FindStoredAsync(LegacyRecordKey.For(id), id, ct) is { } stored)
        {
            if (stored.Record is not Note { LegacyId: { Length: > 0 } legacyId })
                return stored;

            if (await FindInAsync(ServingTables, new LegacyRecordKey.LegacyId(legacyId), id, ct) is { } holder)
                return holder;

            if (!await SpanHoldsAsync(legacyId, ct))
                return stored;

            spanId = legacyId;
        }

        return await _projection.GetProjectedStateSpanTreatmentAsync(spanId, ct) is { } served
            ? new ServedSpan(this, served, spanId, id)
            : null;
    }

    /// <inheritdoc cref="ITreatmentStore.GetCurrentIdAsync"/>
    /// <remarks>
    /// Carbs of a meal hold the legacy id of its bolus, and can be served under their own id. A write by that id never
    /// reaches the bolus, so it must not once the carbs are gone either. Carbs corrected into a bolus leave the same
    /// rows, so their old id names nothing: a dose that stays is safer than one deleted by the id of other carbs.
    /// </remarks>
    internal async Task<string> GetCurrentIdAsync(string id, CancellationToken ct)
    {
        if (await _projection.GetSystemDeletedRowAsync(id, ct) is not { } former || await ResolveAsync(id, ct) is not null)
            return id;

        return former.IsCarbs && await _repositories.Boluses.GetByLegacyIdAsync(former.LegacyId, ct) is not null
            ? id
            : former.LegacyId;
    }

    /// <inheritdoc cref="ITreatmentStore.GetUploadBesideDoseAsync"/>
    internal async Task<Treatment?> GetUploadBesideDoseAsync(Treatment dose, string eventType, CancellationToken ct)
    {
        // An id that a temp basal shares with a dose reads the temp basal.
        if (dose is not { LegacyId: { Length: > 0 } legacyId } || dose.EventType == eventType || TreatmentTypes.IsTempBasal(eventType))
            return null;

        if (await _projection.GetUploadedStateSpanTreatmentAsync(legacyId, ct) is { } span && span.EventType == eventType)
        {
            span.SrvModified = Math.Max(span.SrvModified ?? 0, dose.SrvModified ?? 0);
            return span;
        }

        var key = new LegacyRecordKey.LegacyId(legacyId);
        foreach (var table in TablesBesideDose)
        {
            if (await table.Records.FindAsync(_repositories, key, ct) is not { } record
                || table.Project(record, CarbFoodIndex.Empty).EventType != eventType)
                continue;

            var upload = dose.ShallowCopy();
            upload.EventType = eventType;
            return upload;
        }

        return null;
    }

    /// <summary>The tables of <see cref="LegacyTreatmentTables.ByServedPrecedence"/> whose record a dose is read in place of.</summary>
    private static readonly IReadOnlyList<ILegacyKeyedTreatmentTable> TablesBesideDose =
        [.. LegacyTreatmentTables.ByServedPrecedence.SkipWhile(t => t.Model != typeof(CarbIntake)).Skip(1)];

    /// <summary>
    /// Whether any of <paramref name="ids"/> names a stored profile switch, or a record stored beside one under its
    /// key, whose write reaches both (<see cref="WholeUploadAsync"/>). The ids of a create are read as the write
    /// resolves them (<see cref="ResolveKeysAsync"/>); others also as <see cref="ResolveAsync"/> resolves them for an
    /// edit or a delete.
    /// </summary>
    internal async Task<bool> NamesAProfileSwitchAsync(IReadOnlyCollection<string> ids, bool create, CancellationToken ct)
    {
        var activations = _repositories.ProfileActivations;
        if ((await activations.GetByLegacyIdsAsync(ids, ct)).Any())
            return true;

        List<string> served = [.. ids.Where(MongoObjectId.IsGuidPrefixShaped)];
        if (served.Count > 0 && (await activations.GetByServedIdsAsync(served, ct)).Count > 0)
            return true;

        var uploads = await ResolveKeysAsync(ids, ct);
        foreach (var id in create ? [] : ids)
        {
            if (await ResolveAsync(id, ct) is not { } resolved)
                continue;

            if (resolved is StoredRecord { Named.LegacyId: { } upload })
                uploads.Add(upload);
            if (await resolved.ReadAsync(ct) is { } treatment && EffectiveProfileSwitch.IsAnySwitch(treatment))
                return true;
        }

        uploads.ExceptWith(ids);
        return uploads.Count > 0 && (await activations.GetByLegacyIdsAsync(uploads, ct)).Any();
    }

    /// <summary>
    /// The keys a create under <paramref name="ids"/> is stored under in place of them, in each form
    /// <see cref="TreatmentDecomposer"/> resolves. A switch and what is stored beside it share their key, so only the
    /// forms made of a row's own id are looked up in every table.
    /// </summary>
    private async Task<HashSet<string>> ResolveKeysAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        // Every id of a row stored lately is hashed beside its key. The older ones are hashed here within a time, and
        // no upload may cost that for the whole history.
        var none = DateTime.UnixEpoch;
        var activations = _repositories.ProfileActivations;
        List<WireLegacyId> found =
        [
            .. await activations.ResolveUuidLegacyIdsAsync(ids, ct),
            .. await activations.ResolveHashedLegacyIdsAsync(ids, none, none, ct),
            .. await _repositories.CarbIntakes.ResolvePreBolusCarbsLegacyIdsAsync(ids, none, none, ct),
        ];
        var ownIds = ids.Where(id => MongoObjectId.TryGetOwnIdRange(id, out _, out _)).ToList();
        if (ownIds.Count > 0)
        {
            foreach (var table in LegacyTreatmentTables.ByServedPrecedence)
                found.AddRange(await table.Records.ReadRepository(_repositories, new OwnIds(ownIds, ct)));
        }

        return found.Select(key => key.LegacyId).ToHashSet(StringComparer.Ordinal);
    }

    private sealed class OwnIds(IReadOnlyCollection<string> ids, CancellationToken ct) : IKeyedRepositoryReader<Task<IEnumerable<WireLegacyId>>>
    {
        public Task<IEnumerable<WireLegacyId>> Read<TRecord>(ILegacyKeyedRepository<TRecord> repository) where TRecord : class, IV4Record =>
            repository.ResolveKeyedOwnIdsAsync(ids, ct);
    }

    /// <summary>
    /// Runs <paramref name="write"/> on the whole upload <paramref name="id"/> names a record of (<see cref="WholeUploadAsync"/>).
    /// </summary>
    internal async Task<Treatment?> PatchAsync(
        string id, Func<Treatment, CancellationToken, Task<TreatmentEdit>> write, CancellationToken ct) =>
        await ResolveAsync(id, ct) is { } resolved
            ? await resolved.EditAsync(
                async (stored, token) => await write(await WholeUploadAsync(stored, stored.Id, token), token), TreatmentWriteMode.Patch, ct)
            : null;

    /// <inheritdoc cref="ITreatmentService.GetWholeTreatmentToEditAsync"/>
    internal async Task<Treatment?> GetWholeAsync(string id, CancellationToken ct)
    {
        if (await ResolveAsync(id, ct) is not { } resolved || await resolved.ReadNamedAsync(ct) is not { } stored)
            return null;

        // A write of parts apart from their dose is made by their row, and reaches nothing else under the key.
        return resolved is StoredRecord record && await ApartAsync(record, await ServedTogetherAsync(record, ct), withInsulin: false, ct) is not null
            ? stored
            : await WholeUploadAsync(stored, stored.LegacyId, ct);
    }

    /// <inheritdoc cref="ITreatmentStore.GetSplitUploadAsync"/>
    internal async Task<SplitUpload?> GetSplitUploadAsync(string legacyId, CancellationToken ct)
    {
        var doses = await DoseRowsAsync(legacyId, ct);
        if (doses.Count == 0 || await BesideDoseAsync(legacyId, ct) is not var (beside, record))
            return null;

        var other = record is null
            ? await _projection.GetProjectedStateSpanTreatmentAsync(legacyId, ct)
            : record is Note ? null : await FindProjectedAsync(record.Mills, record.Id, ct);
        var served = new List<Treatment>();
        foreach (var row in doses)
        {
            // Reads can serve the id of a hidden dose with another source's copy, which the write left alone.
            if (await FindProjectedAsync(row.Mills, row.Id, ct) is { } dose && (dose.RecordId == row.Id || dose.CarbsRecordId == row.Id)
                && served.All(t => t.Id != dose.Id))
                served.Add(dose);
        }

        if (other is not null)
            served.Add(other);

        var whole = ProjectAlone(doses);
        await AddBesideAsync(whole, beside, record, legacyId, ct);
        return new SplitUpload(whole, served);
    }

    /// <inheritdoc cref="ITreatmentStore.WithBesideAsync"/>
    internal async Task<Treatment> WithBesideAsync(Treatment dose, string legacyId, CancellationToken ct)
    {
        if (await BesideDoseAsync(legacyId, ct) is not var (beside, record))
            return dose;

        var whole = dose.ShallowCopy();
        await AddBesideAsync(whole, beside, record, legacyId, ct);
        return whole;
    }

    private async Task AddBesideAsync(Treatment dose, Treatment beside, IV4Record? record, string legacyId, CancellationToken ct)
    {
        AddBeside(dose, beside);
        // Another app's document of the dose may take it, whose key names none of these rows.
        dose.CarriedRows = [.. new[] { dose.RecordId, dose.CarbsRecordId, beside.RecordId }.OfType<Guid>().Distinct()];
        // The text of a fingerstick or a temp basal is a record of its own.
        if (record is not (null or Note) && (await _repositories.Notes.GetByLegacyIdsAsync([legacyId], ct)).FirstOrDefault() is { } note)
            NoteBeside.Of(note).ServeOn(dose);
    }

    private static readonly IReadOnlyList<ILegacyKeyedTreatmentTable> DoseTables =
        [.. LegacyTreatmentTables.ByServedPrecedence.Where(t => t.Model == typeof(Bolus) || t.Model == typeof(CarbIntake))];

    /// <summary>The bolus and the carbs stored under <paramref name="legacyId"/>, also where reads show another source's copy.</summary>
    private async Task<IReadOnlyList<IV4Record>> DoseRowsAsync(string legacyId, CancellationToken ct)
    {
        var rows = new List<IV4Record>();
        foreach (var table in DoseTables)
        {
            if (await table.Records.FindAsync(_repositories, new LegacyRecordKey.LegacyId(legacyId), ct) is { } record)
                rows.Add(record);
        }

        return rows;
    }

    /// <summary>
    /// The exercise, the temp basal, the fingerstick or the other event stored under <paramref name="legacyId"/> beside its
    /// dose, with its record unless it is a state span. An extended bolus is part of the dose.
    /// </summary>
    private async Task<(Treatment Upload, IV4Record? Record)?> BesideDoseAsync(string legacyId, CancellationToken ct)
    {
        if (await _projection.GetUploadedStateSpanTreatmentAsync(legacyId, ct) is { } span)
            return (span, null);

        var tempBasals = LegacyTreatmentTables.KeyedTableOf<TempBasal>();
        if (await tempBasals.Records.FindAsync(_repositories, new LegacyRecordKey.LegacyId(legacyId), ct) is TempBasal { ExtendedBolusRate: null } tempBasal)
            return (tempBasals.Project(tempBasal, CarbFoodIndex.Empty), tempBasal);

        foreach (var table in TablesBesideDose.Where(t => t.Model != typeof(BolusCalculation)))
        {
            if (await table.Records.FindAsync(_repositories, new LegacyRecordKey.LegacyId(legacyId), ct) is not { } record)
                continue;

            // The text of a dose is a note as well, of the dose's own event type.
            var part = table.Project(record, CarbFoodIndex.Empty);
            if (record is not Note || part.EventType is TreatmentTypes.Note or TreatmentTypes.Announcement)
                return (part, record);
        }

        return null;
    }

    /// <summary>
    /// <paramref name="stored"/>, whose records hold <paramref name="legacyId"/>, with what the other records of its
    /// upload hold. A dose sent as an exercise or a fingerstick is stored as more than one record under one key, and the
    /// write of a document without one of them drops that record.
    /// </summary>
    private async Task<Treatment> WholeUploadAsync(Treatment stored, string? legacyId, CancellationToken ct)
    {
        if (legacyId is not { Length: > 0 } key)
            return stored;

        if (HoldsDose(stored))
        {
            if (await BesideDoseAsync(key, ct) is var (beside, _))
                AddBeside(stored, beside);
            return stored;
        }

        var doses = await DoseRowsAsync(key, ct);
        if (doses.Count == 0 || doses.Any(row => row.Id == stored.RecordId))
            return stored;

        TakeFields(stored, ProjectAlone(doses), DoseFields.Contains);
        stored.HasDoseBeside = true;
        // Carbs that joined the bolus under a key of their own are not of this document, and stay.
        if (doses is [Bolus { CorrelationId: { } group }]
            && (await _repositories.CarbIntakes.GetGroupCarbsAsync([group], ct)).Any())
            stored.UnreadDoses |= UnreadDoses.Carbs;
        return stored;
    }

    /// <summary>A temp basal has an insulin too, which is no dose of its own.</summary>
    private static bool HoldsDose(Treatment treatment) =>
        !TreatmentTypes.IsTempBasal(treatment.EventType) && (treatment.Insulin is > 0 || TreatmentFallbackKey.HoldsFood(treatment));

    /// <summary>The first of <paramref name="doses"/> as the treatment it is alone, with the dose of the other.</summary>
    private static Treatment ProjectAlone(IReadOnlyList<IV4Record> doses)
    {
        var parts = doses.Select(row => DoseTables.First(t => t.Model == row.GetType()).Project(row, CarbFoodIndex.Empty)).ToList();
        foreach (var part in parts.Skip(1))
            TakeFields(parts[0], part, DoseFields.Contains);
        parts[0].CarbsRecordId = doses is [Bolus, CarbIntake carbs] ? carbs.Id : null;
        return parts[0];
    }

    private static void AddBeside(Treatment dose, Treatment beside)
    {
        TakeFields(dose, beside, field => !DoseFields.Contains(field) && !RowFields.Contains(field)
            && (field is not ("duration" or "durationInMilliseconds") || beside is { HasSetDuration: true, Duration: > 0 }
                || TreatmentTypes.IsTempBasal(beside.EventType)));
        dose.EventType = beside.EventType;
        dose.HasDoseBeside = true;
    }

    private static readonly IReadOnlySet<string> DoseFields = new HashSet<string>(StringComparer.Ordinal)
    {
        "insulin", "carbs", "fat", "protein", "absorptionTime", "foodType", "carbTime", "insulinType",
    };

    /// <summary>The fields that name a record or say when it was stored, which are those of the record written under the key.</summary>
    private static readonly IReadOnlySet<string> RowFields = new HashSet<string>(StringComparer.Ordinal)
    {
        "_id", "identifier", "srvModified", "srvCreated", "syncIdentifier", "date", "mills", "created_at", "timestamp",
    };

    private static void TakeFields(Treatment treatment, Treatment from, Func<string, bool> takes)
    {
        var fields = JsonSerializer.SerializeToNode(from, SetFields)!.AsObject();
        foreach (var name in fields.Select(field => field.Key).Where(name => !takes(name)).ToList())
            fields.Remove(name);
        JsonMergePatch.ApplyInPlace(treatment, JsonSerializer.SerializeToElement(fields), options: SetFields);
    }

    /// <summary>
    /// Carries each stored number as it is, one JSON has no form for and the fraction that clients are not served
    /// included, so that the write of the other fields does not change it.
    /// </summary>
    private static readonly JsonSerializerOptions SetFields = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver().WithAddedModifier(info =>
        {
            foreach (var rounded in info.Properties.Where(property => property.CustomConverter is RoundedNullableDoubleConverter))
                rounded.CustomConverter = null;
        }),
    };

    /// <summary>The deleted records and state spans a client-sent treatment id names.</summary>
    internal async Task<IReadOnlyList<StoredTombstone>> GetTombstonesAsync(string id, CancellationToken ct)
    {
        var found = new List<StoredTombstone>();
        foreach (var table in LegacyTreatmentTables.ByServedPrecedence)
            found.AddRange(await table.Records.GetTombstonesAsync(_repositories, id, ct));

        found.AddRange(await _projection.GetStateSpanTombstonesAsync(id, ct));
        return found;
    }

    /// <summary>
    /// Keys each created treatment whose id Nocturne served for a stored record or state span to its
    /// upsert key, so a client re-sending a document it read back (AAPS's nightscoutId, Loop's
    /// objectIdCache) replaces it, as Nightscout's upsert on <c>_id</c> does, and runs
    /// <paramref name="write"/> (<see cref="KeyedAsync{T}"/>). Only ids shaped like a served one
    /// are looked up, and never by <see cref="LegacyRecordKey.LegacyIdHash"/>, which scans every legacy
    /// id. An id keys its treatment to the record it names, also where reads show another copy in its place
    /// (<see cref="TreatmentWriteMode"/>). Each table is read once for all of them, the records served with
    /// what they name once more, and the state spans once for those no record holds. Only carbs that may share a bolus's
    /// legacy id, and a calculation without its dose, are looked up one by one (<see cref="ApartAsync"/>).
    /// </summary>
    /// <param name="treatments">The treatments of the create, in the order they were sent.</param>
    /// <param name="write">Writes the treatments, once they are keyed.</param>
    /// <param name="storedUnderKey">
    /// Whether the treatment at a batch index was stored under its key, asked once the write has ended,
    /// however it ended. A row whose treatment was not is left without the key again.
    /// </param>
    /// <param name="ct">Cancels the operation.</param>
    internal async Task<T> KeyToServedAsync<T>(
        IReadOnlyList<Treatment> treatments,
        Func<Task<T>> write,
        Func<int, bool> storedUnderKey,
        CancellationToken ct)
    {
        await NamePartsAsServedAsync(treatments, ct);
        var ids = treatments.Select(t => t.Id).Where(MongoObjectId.IsGuidPrefixShaped).OfType<string>()
            .Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
            return await write();

        var found = new Dictionary<ILegacyKeyedTreatmentTable, IReadOnlyList<IV4Record>>();
        foreach (var table in LegacyTreatmentTables.ByServedPrecedence)
            found[table] = await table.Records.FindServedAsync(_repositories, ids, ct);

        var named = new Dictionary<string, StoredRecord>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var stored = LegacyRecordKey.For(id)
                .Where(key => key is not LegacyRecordKey.LegacyIdHash)
                .SelectMany(key => LegacyTreatmentTables.ByServedPrecedence
                    .Select(table => (Table: table, Record: table.Records.Pick(found[table], key))))
                .FirstOrDefault(hit => hit.Record is not null);
            if (stored.Record is not null)
                named[id] = new StoredRecord(this, stored.Table, stored.Record, id);
        }

        var rekeyed = named.Values.Where(s => s.Record.LegacyId != s.Id || !NamesItsUpload(s)).ToList();
        var together = await ServedTogetherAsync(rekeyed, ct);
        var keys = new Dictionary<string, KeyedRecords>(StringComparer.Ordinal);
        foreach (var stored in named.Values)
        {
            var key = await KeyedOfAsync(
                stored, together.GetValueOrDefault(stored) ?? [stored], treatments.Last(t => t.Id == stored.Id).Insulin > 0,
                partial: false, ct);
            if (key.Apart is not null || key.ExtendedApart is not null || key.HiddenCarbs.Count > 0 || stored.Record.LegacyId != stored.Id)
                keys[stored.Id] = key;
        }

        var spanKeys = await _projection.GetStateSpanTreatmentIdsAsync([.. ids.Where(id => !named.ContainsKey(id))], ct);
        var rowKeys = new Dictionary<int, string>();
        for (var index = 0; index < treatments.Count; index++)
        {
            var treatment = treatments[index];
            if (treatment.Id is not { } id)
                continue;
            if (keys.TryGetValue(id, out var rows))
            {
                treatment.Id = rows.Key;
                rowKeys[index] = rows.Key;
            }
            else if (!named.ContainsKey(id) && spanKeys.TryGetValue(id, out var spanKey))
            {
                treatment.Id = spanKey;
            }
        }

        return await KeyedAsync([.. keys.Values], async applied =>
        {
            try
            {
                return await write();
            }
            finally
            {
                applied.UnionWith(rowKeys.Where(row => storedUnderKey(row.Key)).Select(row => row.Value));
            }
        }, spanKeys.Values.ToHashSet(StringComparer.Ordinal), ct);
    }

    /// <summary>
    /// Gives each treatment that names carbs or a calculation by the whole uuid of their record, as v4 answers it, the id
    /// they are served under, by which <see cref="KeyToServedAsync{T}"/> tells them from the dose they were sent with.
    /// </summary>
    private async Task NamePartsAsServedAsync(IReadOnlyList<Treatment> treatments, CancellationToken ct)
    {
        var named = treatments
            .Where(t => !MongoObjectId.IsObjectId(t.Id) && MongoObjectId.TryGetOwnIdRange(t.Id, out _, out _))
            .ToLookup(t => t.Id!, StringComparer.Ordinal);
        if (named.Count == 0)
            return;

        string[] ids = [.. named.Select(n => n.Key)];
        var carbs = (await _repositories.CarbIntakes.ResolveKeyedOwnIdsAsync(ids, ct)).Select(c => c.WireId)
            .Concat((await _repositories.CarbIntakes.FindUnkeyedOwnIdsAsync(ids, DataSources.NightscoutConnector, ct)).Select(c => c.WireId));
        var calculations = (await _repositories.BolusCalculations.ResolveKeyedOwnIdsAsync(ids, ct)).Select(c => c.WireId);
        foreach (var treatment in carbs.Union(calculations, StringComparer.Ordinal).SelectMany(id => named[id]))
            treatment.Id = MongoObjectId.Coerce(treatment.Id);
    }

    /// <summary>
    /// The create response for each decomposed treatment, in order, with the same reads however many
    /// there are: the state spans once for all of them, and the records served together once per table. It
    /// carries the id every read serves for the treatment, so a client that keeps the response id
    /// (Loop's objectIdCache, AAPS's nightscoutId) can edit and delete by it later; the client's own id
    /// stays stored as the records' LegacyId. A treatment stored in none of the projected tables keeps
    /// the id it was sent with.
    /// </summary>
    internal async Task<IReadOnlyList<StoredTreatment>> ToCreatedAsync(
        IReadOnlyList<(Treatment Treatment, DecompositionResult Result)> created, CancellationToken ct)
    {
        var named = created.Select(c => NamedBy(c.Result)).ToList();

        List<string> spanKeys = [.. named.Select(n => n.Span?.OriginalId).OfType<string>().Distinct(StringComparer.Ordinal)];
        var spans = spanKeys.Count == 0
            ? new Dictionary<string, Treatment>()
            : await _projection.GetProjectedStateSpanTreatmentsAsync(spanKeys, ct);
        var servedAs = await ServedAsAsync([.. named.Select(n => n.Served).OfType<IV4Record>()], ct);

        var results = new List<StoredTreatment>(created.Count);
        var served = 0;
        for (var i = 0; i < created.Count; i++)
        {
            var treatment = created[i].Treatment;
            var (tempBasal, storedSpan, record) = named[i];
            if (tempBasal is not null)
            {
                var servedTempBasal = TempBasalToTreatmentMapper.ToTreatment(tempBasal);
                servedTempBasal.Notes = treatment.Notes;
                results.Add(new StoredTreatment.Served(servedTempBasal, tempBasal.Id));
            }
            else if (storedSpan is { OriginalId: { } spanKey })
            {
                if (spans.GetValueOrDefault(spanKey) is not { Id: { } spanId } span)
                {
                    results.Add(new StoredTreatment.Unnamed(treatment));
                    continue;
                }

                treatment.Id = storedSpan.RecordId?.ToString() ?? spanId;
                results.Add(new StoredTreatment.Named(treatment, span.Mills) { ServedId = spanId });
            }
            else if (record is null)
            {
                results.Add(new StoredTreatment.Unnamed(treatment));
            }
            else
            {
                var servedRecord = servedAs[served++];
                treatment.Id = servedRecord.Id.ToString();
                if (record is Bolus or Note or TempBasal)
                    treatment.DurationIsUploaded = treatment.DurationIsSent;
                results.Add(new StoredTreatment.Named(treatment, servedRecord.Mills)
                {
                    ServedId = servedRecord.Mills == record.Mills ? servedRecord.Id.ToString() : null,
                });
            }
        }

        return results;
    }

    /// <summary>
    /// Whether <see cref="ToCreatedAsync"/> reads the database to name a treatment decomposed as
    /// <paramref name="result"/>: for its state span, or for the dose its carb intake or calculation is served with.
    /// </summary>
    internal static bool NeedsRead(DecompositionResult result)
    {
        var (_, span, served) = NamedBy(result);
        return span is not null || (served is not null && PartKey(served) is not null);
    }

    /// <summary>
    /// The data source of the record that names a treatment decomposed as <paramref name="result"/>, which a
    /// resend by another uploader leaves as it was.
    /// </summary>
    internal static string? SourceOf(DecompositionResult result) => NamedBy(result) switch
    {
        ({ } tempBasal, _, _) => tempBasal.DataSource,
        (_, { } span, _) => span.Source,
        (_, _, var served) => served?.DataSource,
    };

    /// <summary>The legacy id of the record that names a treatment decomposed as <paramref name="result"/>, or none.</summary>
    internal static string? LegacyIdOf(DecompositionResult result) => NamedBy(result) switch
    {
        ({ } tempBasal, _, _) => tempBasal.LegacyId,
        (_, { } span, _) => span.OriginalId,
        (_, _, var served) => served?.LegacyId,
    };

    /// <summary>The row of the record that names a treatment decomposed as <paramref name="result"/>, or none.</summary>
    internal static StoredTreatmentRow? NamingRowOf(DecompositionResult result) => NamedBy(result) switch
    {
        ({ } tempBasal, _, _) => new StoredTreatmentRow(typeof(TempBasal), tempBasal.Id),
        (_, { } span, _) => span.RecordId is { } id ? new StoredTreatmentRow(typeof(StateSpan), id) : null,
        (_, _, { } served) => new StoredTreatmentRow(served.GetType(), served.Id),
        _ => null,
    };

    /// <summary>
    /// What names a created treatment, by precedence: its temp basal, else the state span it is served
    /// as, else the first of its records in <see cref="LegacyTreatmentTables.ByServedPrecedence"/>.
    /// </summary>
    private static (TempBasal? TempBasal, StateSpan? Span, IV4Record? Served) NamedBy(DecompositionResult result)
    {
        var records = result.StoredRecords.ToList();
        if (records.OfType<TempBasal>().FirstOrDefault(t => t.ExtendedBolusRate is null) is { } tempBasal)
            return (tempBasal, null, null);

        if (records.OfType<StateSpan>().FirstOrDefault(LegacyTreatmentTables.ServesStateSpan) is { OriginalId: not null } span)
            return (null, span, null);

        var served = LegacyTreatmentTables.ByServedPrecedence
            .Select(table => records.OfType<IV4Record>().FirstOrDefault(table.Model.IsInstanceOfType))
            .OfType<IV4Record>()
            .ToList();
        return (null, null, served.Find(record => record is not TempBasal) is (Bolus or CarbIntake) and var dose ? dose : served.FirstOrDefault());
    }

    /// <summary>
    /// The records of <paramref name="result"/> that reads serve as a treatment beside the one that names it
    /// (<see cref="NamedBy"/>): the event a dose was sent as, or the dose sent as an exercise or another span. None for a
    /// treatment served as one. A Note is part of what it was written beside.
    /// </summary>
    internal static DecompositionResult? BesideOf(DecompositionResult result)
    {
        var isDose = NamedBy(result).Served is not (Bolus or CarbIntake);
        bool IsBeside(object record) => record is IV4Record and not Note
            && isDose == (record is Bolus or CarbIntake || LegacyTreatmentTables.IsPartOfDose(record));
        if (!result.StoredRecords.Any(record => record is Bolus or CarbIntake)
            || !result.StoredRecords.Any(record => IsBeside(record)))
            return null;

        var beside = new DecompositionResult { CorrelationId = result.CorrelationId };
        beside.CreatedRecords.AddRange(result.CreatedRecords.Where(IsBeside));
        beside.UpdatedRecords.AddRange(result.UpdatedRecords.Where(IsBeside));
        beside.UnchangedRecords.AddRange(result.UnchangedRecords.Where(IsBeside));
        return beside;
    }

    /// <summary>
    /// The treatment <see cref="BesideOf"/> records are served as, named by its row, which costs no read. Carbs can be
    /// served with a bolus of another upload, so they are resolved by their id.
    /// </summary>
    internal static StoredTreatment ToBeside(DecompositionResult beside)
    {
        var record = NamedBy(beside).Served!;
        var treatment = LegacyTreatmentTables.ProjectAlone(record)!;
        return new StoredTreatment.Named(treatment, record.Mills) { ServedId = record is CarbIntake ? null : treatment.Id };
    }

    /// <inheritdoc cref="ITreatmentStore.ReadBackAsync"/>
    internal async Task<TreatmentReadBack> ReadBackAsync(
        IReadOnlyList<StoredTreatment> stored, CancellationToken ct)
    {
        List<Guid> tempBasalIds = [.. stored.OfType<StoredTreatment.Served>().Select(s => s.RecordId).Distinct()];
        var tempBasals = tempBasalIds.Count == 0
            ? []
            : (await _repositories.TempBasals.GetByIdsBesideCopiesAsync(tempBasalIds, ct)).ToDictionary(t => t.Record.Id);

        var notes = await NotesBesideAsync(tempBasals.Values.Select(t => t.Record), ct);

        var named = stored.OfType<StoredTreatment.Named>().ToList();
        var atInstants = named.Count == 0
            ? []
            : await _projection.GetProjectedTreatmentsAtAsync([.. named.Select(n => n.Mills)], ct);
        var projected = atInstants
            .Where(t => t.Id is not null)
            .DistinctBy(t => t.Id)
            .ToDictionary(t => t.Id!, StringComparer.Ordinal);
        var whole = await ProjectedWholeAsync(named, ct);

        var served = new List<Treatment?>(stored.Count);
        var withoutCarbsApart = new Dictionary<int, Treatment>();
        foreach (var treatment in stored)
        {
            var atInstant = treatment is StoredTreatment.Named { ServedId: { } servedId } ? projected.GetValueOrDefault(servedId) : null;
            if (treatment.NamedBy is { } row && whole.TryGetValue(row.Id, out var meal)
                && (atInstant is null || atInstant.CarbsRecordId != meal.CarbsRecordId))
            {
                if (atInstant is not null)
                    withoutCarbsApart[served.Count] = atInstant;
                served.Add(meal);
                continue;
            }

            served.Add(treatment switch
            {
                StoredTreatment.Served s => tempBasals.TryGetValue(s.RecordId, out var tempBasal) ? Served(tempBasal.Record, notes) : null,
                _ when atInstant is not null => atInstant,
                { Created.Id: { } id } => await ReadAsync(id, ct),
                _ => null,
            });
        }

        return new TreatmentReadBack(served, tempBasals.Values.Where(t => t.BesideCopy).Select(t => t.Record.Id).ToHashSet())
        {
            WithoutCarbsApart = withoutCarbsApart,
        };
    }

    /// <summary>
    /// The meals of <paramref name="named"/> that a read of one instant can lack the carbs of, by each row served in one.
    /// </summary>
    /// <remarks>
    /// A bolus stored by the write alone, as most uploads are, costs no read: other carbs join one only after it is stored.
    /// </remarks>
    private async Task<IReadOnlyDictionary<Guid, Treatment>> ProjectedWholeAsync(
        IReadOnlyList<StoredTreatment.Named> named, CancellationToken ct)
    {
        var groups = named
            .Where(n => n.NamedBy is { } row && (n.ServedId is null
                || (row.Model == typeof(Bolus) && n.Records.Any(record => !n.InsertedRows.Contains(record.Id)))))
            .Select(n => n.Records.FirstOrDefault(record => record.Id == n.NamedBy!.Value.Id)?.CorrelationId)
            .OfType<Guid>()
            .ToHashSet();
        if (groups.Count == 0)
            return new Dictionary<Guid, Treatment>();

        return (await _projection.GetProjectedOfCorrelationsAsync(groups, ct))
            .SelectMany(t => new[] { t.RecordId, t.CarbsRecordId }.OfType<Guid>().Concat(t.DosePartIds).Select(row => (Row: row, Treatment: t)))
            .DistinctBy(part => part.Row)
            .ToDictionary(part => part.Row, part => part.Treatment);
    }

    private static readonly IReadOnlyList<ILegacyKeyedTreatmentTable> ServingTables =
        [.. LegacyTreatmentTables.ByServedPrecedence.Where(table => table.Model != typeof(Note))];

    /// <summary>
    /// The stored record the keys name. Each key is tried against every table before the next, looser
    /// one, so an exact match always wins over a prefix or hash match. The records of one treatment
    /// share its legacy id, so the tables are tried in <see cref="LegacyTreatmentTables.ByServedPrecedence"/>,
    /// the order <see cref="ToCreatedAsync"/> names a treatment by: a legacy id resolves to the record
    /// the create returned, not to the note a record treatment with notes also writes.
    /// </summary>
    private async Task<StoredRecord?> FindStoredAsync(IEnumerable<LegacyRecordKey> keys, string id, CancellationToken ct)
    {
        foreach (var key in keys)
        {
            if (await FindInAsync(LegacyTreatmentTables.ByServedPrecedence, key, id, ct) is { } stored)
                return stored;
        }

        return null;
    }

    private async Task<StoredRecord?> FindInAsync(
        IEnumerable<ILegacyKeyedTreatmentTable> tables, LegacyRecordKey key, string id, CancellationToken ct)
    {
        foreach (var table in tables)
        {
            if (await table.Records.FindAsync(_repositories, key, ct) is not { } named)
                continue;

            var (record, group) = await ReachedAsync(table, named, ct);
            return new StoredRecord(this, table, record, id) { Named = named, Group = group };
        }

        return null;
    }

    /// <summary>
    /// The record a client-sent id naming <paramref name="named"/> reaches, with its duplicate group
    /// (<see cref="IV4ToLegacyProjectionService.GetServedGroupsAsync"/>) or none: the primary of the group served under its
    /// identity (<see cref="ServedGroup.ReachedFrom"/>), else the record itself.
    /// </summary>
    private async Task<(IV4Record Record, ServedGroup? Group)> ReachedAsync(
        ILegacyKeyedTreatmentTable table, IV4Record named, CancellationToken ct)
    {
        if (!(await _projection.GetServedGroupsAsync([named], ct)).TryGetValue(named.Id, out var group))
            return (named, null);

        var reached = group.ReachedFrom(named.Id) is { } primary
            ? await table.Records.FindAsync(_repositories, new LegacyRecordKey.RecordId(primary), ct)
            : null;
        return (reached ?? named, group);
    }

    private async Task<bool> SpanHoldsAsync(string treatmentId, CancellationToken ct) =>
        await _projection.HoldsStateSpanTreatmentIdAsync(treatmentId, ct);

    /// <summary>
    /// The stored records served as one treatment with each of <paramref name="stored"/>, the one it is served under
    /// first: the bolus and the carb intake of a Meal Bolus, and the parts of its dose, which need not share a
    /// legacy id (a meal entered in Nocturne has none, a connector's carries one per record); else the record alone.
    /// One read per table of <see cref="LegacyTreatmentTables.CorrelatedTables"/> serves all of them.
    /// </summary>
    private async Task<Dictionary<StoredRecord, IReadOnlyList<StoredRecord>>> ServedTogetherAsync(
        IReadOnlyList<StoredRecord> stored, CancellationToken ct)
    {
        var correlated = await CorrelatedAsync(
            [.. stored.Where(s => LegacyTreatmentTables.CorrelatedTables.Contains(s.Table)).Select(s => s.Record.CorrelationId)], ct);
        return stored.Distinct().ToDictionary(
            s => s,
            IReadOnlyList<StoredRecord> (s) =>
            [
                .. PartsOf(s.Record, correlated, withHidden: s.AsUploaded && s.Record is Bolus)
                    .Select(part => s with
                    {
                        Table = LegacyTreatmentTables.ByServedPrecedence.First(t => t.Model == part.GetType()),
                        Record = part,
                        IsCopy = correlated[part.CorrelationId].Any(r => r.IsCopy && r.Record.Id == part.Id),
                    }),
            ]);
    }

    private async Task<IReadOnlyList<StoredRecord>> ServedTogetherAsync(StoredRecord stored, CancellationToken ct) =>
        (await ServedTogetherAsync([stored], ct))[stored];

    /// <summary>
    /// The records of <paramref name="together"/>, those served as one treatment with <paramref name="stored"/>
    /// (<see cref="ServedTogetherAsync(StoredRecord, CancellationToken)"/>), that a write by its id reaches. Reads serve a meal under its bolus's id, so an
    /// id of its carbs is one the client knows them by alone, and a write by it never reaches the bolus. Carbs the id
    /// names that are under the bolus's legacy id were sent with it as one document, which any id of theirs names. It is
    /// the record the id names that tells, not the copy of another source reads show in its place. The same holds for a
    /// part of a dose, which a client may have read before its dose was stored. The records under the legacy id of what
    /// is named were sent with it, and are of the document written: a partial edit would drop the insulin of an extended
    /// bolus it was not handed.
    /// </summary>
    private static IReadOnlyList<StoredRecord> NamedOf(StoredRecord stored, IReadOnlyList<StoredRecord> together) =>
        ((stored.Record is CarbIntake && together[0].Record is Bolus)
            || (LegacyTreatmentTables.IsPartOfDose(stored.Record) && !LegacyTreatmentTables.IsPartOfDose(together[0].Record)))
        && (string.IsNullOrEmpty(stored.Named.LegacyId) || stored.Named.LegacyId != together[0].Record.LegacyId)
            ? [stored, .. SentWith(stored, together)]
            : together;

    /// <summary>
    /// The other records of <paramref name="together"/> under the legacy id of the record <paramref name="stored"/> names.
    /// That of the copy shown in its place is another source's, whose document can hold a bolus.
    /// </summary>
    private static IEnumerable<StoredRecord> SentWith(StoredRecord stored, IReadOnlyList<StoredRecord> together) =>
        stored.Named.LegacyId is { Length: > 0 } key
            ? together.Where(r => r.Record.Id != stored.Record.Id && r.Record.LegacyId == key)
            : [];

    /// <summary>The extended part a write by the id of <paramref name="stored"/> reaches beside it (<see cref="NamedOf"/>).</summary>
    private static IEnumerable<StoredRecord> ExtendedWith(StoredRecord stored, IReadOnlyList<StoredRecord> together) =>
        NamedOf(stored, together).Where(r => r.Record is TempBasal { ExtendedBolusRate: not null } && r.Record.Id != stored.Record.Id);

    /// <summary>
    /// The carbs the id of <paramref name="stored"/> names by their record while they hold the legacy id of a bolus it
    /// does not name, with that bolus, or none (<see cref="PartsApartScope"/>). They were sent with it as one
    /// document, and are served apart from it since, or are the copy shown for the carbs the client sent. The id of a
    /// calculation served with such carbs names them, and that of one served with no dose names it alone. A dose the
    /// client sent with either is stored under the id of their record, which then finds that dose first.
    /// </summary>
    /// <param name="stored">What the id names.</param>
    /// <param name="together">The records served as one treatment with it.</param>
    /// <param name="withInsulin">
    /// Whether the document written holds insulin. One for carbs that another bolus was given with is their own document
    /// again, whose dose it replaces.
    /// </param>
    /// <param name="ct">Cancels the operation.</param>
    private async Task<(PartsApart Parts, Guid? Bolus)?> ApartAsync(
        StoredRecord stored, IReadOnlyList<StoredRecord> together, bool withInsulin, CancellationToken ct)
    {
        var id = LegacyIdCase.Stored(stored.Id);
        if (stored.Record is BolusCalculation alone && together.All(r => r.Record is not (Bolus or CarbIntake)))
        {
            return alone.LegacyId is { Length: > 0 } shared && shared != id && await HoldsDoseAsync(shared, ct)
                ? (new PartsApart(null, alone) { StatesCarbs = CarbsOfTheDose(alone) }, null)
                : null;
        }

        if (stored.Record is Bolus dose && await CalculationOfDoseAsync(dose, id, together, ct) is { } given)
        {
            var ownCarbs = given.CorrelationId is { } added ? await _repositories.CarbIntakes.GetGroupCarbsAsync([added], ct) : [];
            return (new PartsApart(null, given) { StatesCarbs = ownCarbs.Any() ? null : CarbsOfTheDose(given) }, null);
        }

        var carbs = stored.Record switch
        {
            CarbIntake record when NamedOf(stored, together).All(r => r.Record is not Bolus)
                && !(withInsulin && together.Any(r => r.Record is Bolus) && stored.Named.Id == record.Id) => record,
            BolusCalculation when NamedOf(stored, together) is [{ Record: CarbIntake record }, ..] => record,
            Bolus bolus when bolus.LegacyId == id && MongoObjectId.TryGetGuidPrefixRange(stored.Id, out var low, out var high)
                && MongoObjectId.IsGuidPrefixShaped(stored.Id) =>
                await _repositories.CarbIntakes.GetByGuidRangeAsync(low, high, ct),
            _ => null,
        };
        if (carbs?.LegacyId is not { Length: > 0 } key || key == id)
            return null;

        // The group's boluses are read past the caller's history clamp, which may hide the one they were sent with.
        Guid? hidden = carbs.CorrelationId is { } group
            ? (await _repositories.Boluses.GetGroupBolusesAsync([group], ct)).FirstOrDefault(b => b.LegacyId == key)?.Id
            : null;
        var holder = hidden ?? (await _repositories.Boluses.GetByLegacyIdAsync(key, ct))?.Id;
        var calculation = together.Select(r => r.Record).OfType<BolusCalculation>().FirstOrDefault(c => c.LegacyId == key);
        return holder is { } found ? (new PartsApart(carbs, calculation, BolusHidden: hidden is not null), found) : null;
    }

    private static double? CarbsOfTheDose(BolusCalculation calculation) =>
        CalculationCarbs.AreItsOwn(calculation) ? null : calculation.CarbInput;

    /// <summary>
    /// The calculation apart that <paramref name="dose"/> was given to by a write of its id: the bolus is stored under
    /// the id of the calculation's record, which holds the legacy id of the dose it was sent with.
    /// </summary>
    private async Task<BolusCalculation?> CalculationOfDoseAsync(
        Bolus dose, string? id, IReadOnlyList<StoredRecord> together, CancellationToken ct)
    {
        var calculation = together.Select(r => r.Record).OfType<BolusCalculation>()
            .FirstOrDefault(c => MongoObjectId.FromGuid(c.Id) == dose.LegacyId);
        // The records served with a dose are not read when the id is the one it is stored under.
        if (calculation is null && dose.LegacyId == id && MongoObjectId.IsGuidPrefixShaped(id)
            && MongoObjectId.TryGetGuidPrefixRange(id, out var low, out var high))
            calculation = await _repositories.BolusCalculations.GetByGuidRangeAsync(low, high, ct);
        if (calculation is not { LegacyId: { Length: > 0 } key, CorrelationId: var group } || key == dose.LegacyId || group != dose.CorrelationId)
            return null;

        // Its upload, sent again, takes it back.
        return (await _repositories.Boluses.GetByLegacyIdAsync(key, ct))?.CorrelationId != group
            && (await _repositories.CarbIntakes.GetByLegacyIdAsync(key, ct))?.CorrelationId != group
                ? calculation
                : null;
    }

    /// <summary>Whether a stored bolus or carbs hold <paramref name="legacyId"/>, also one the caller's history clamp hides.</summary>
    private async Task<bool> HoldsDoseAsync(string legacyId, CancellationToken ct) =>
        IsLive(await _repositories.Boluses.GetHeldLegacyIdsAsync([legacyId], ct))
        || IsLive(await _repositories.CarbIntakes.GetHeldLegacyIdsAsync([legacyId], ct));

    private static bool IsLive(HeldLegacyIds held) => held.Held.Except(held.DeletedByUser).Any();

    /// <summary>
    /// The records of <paramref name="named"/>, served as one treatment, that hold the legacy id of a bolus not among
    /// them, by row id, with that bolus. A delete by that id would take a dose the treatment was not served with.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, Guid>> OfOtherBolusesAsync(IReadOnlyList<StoredRecord> named, CancellationToken ct)
    {
        if (named is not [{ Record: Bolus { CorrelationId: { } group } bolus }, _, ..]
            || named.All(r => string.IsNullOrEmpty(r.Record.LegacyId) || r.Record.LegacyId == bolus.LegacyId))
            return new Dictionary<Guid, Guid>();

        var others = (await _repositories.Boluses.GetGroupBolusesAsync([group], ct))
            .Where(b => b.LegacyId is { Length: > 0 } && b.LegacyId != bolus.LegacyId)
            .ToLookup(b => b.LegacyId, b => b.Id);
        return named.Where(r => others.Contains(r.Record.LegacyId)).ToDictionary(r => r.Record.Id, r => others[r.Record.LegacyId].First());
    }

    /// <summary>The key a write by the id of <paramref name="stored"/> is made under, with the records it reaches.</summary>
    /// <param name="stored">What the id names.</param>
    /// <param name="together">The records served as one treatment with it.</param>
    /// <param name="withInsulin">As <see cref="ApartAsync"/> is asked.</param>
    /// <param name="partial">Whether the write changes only the fields it names, so it says nothing of carbs it was not handed.</param>
    /// <param name="ct">Cancels the operation.</param>
    private async Task<KeyedRecords> KeyedOfAsync(
        StoredRecord stored, IReadOnlyList<StoredRecord> together, bool withInsulin, bool partial, CancellationToken ct)
    {
        var named = NamedOf(stored, together);
        return await ApartAsync(stored, together, withInsulin, ct) is var (parts, _)
            ? new KeyedRecords(MongoObjectId.FromGuid(parts.Id), named) { Apart = parts }
            : new KeyedRecords(KeyFor(named), named)
            {
                HiddenCarbs = partial || !NamesItsUpload(stored) ? await HiddenCarbsAsync(stored, together, ct) : [],
            };
    }

    /// <summary>
    /// Whether the id is the one the record was uploaded under, by which its app names all it sent. A record stored with
    /// none is given the id of its own row by its first edit (<see cref="UpsertKeyAsync"/>).
    /// </summary>
    private static bool NamesItsUpload(StoredRecord stored) =>
        LegacyIdCase.Stored(stored.Id) == stored.Record.LegacyId && stored.Record.LegacyId != MongoObjectId.FromGuid(stored.Record.Id);

    /// <summary>
    /// The carbs in the group of the bolus <paramref name="stored"/> that it is not served with because reads show another
    /// source's copy of them (<see cref="HiddenMealCarbsScope"/>). None for a bolus that is hidden itself, whose id names
    /// what it was stored with. Read past the caller's history clamp, as the carbs a write takes out are.
    /// </summary>
    private async Task<IReadOnlyList<CarbIntake>> HiddenCarbsAsync(
        StoredRecord stored, IReadOnlyList<StoredRecord> together, CancellationToken ct) =>
        stored.Record is Bolus { CorrelationId: { } group } && !together.Any(r => r.IsCopy)
            ? [.. (await _repositories.CarbIntakes.GetGroupCarbsAsync([group], ct)).Where(c => c.IsCopy).Select(c => c.Record)]
            : [];

    /// <summary>
    /// The treatment a write by the id of <paramref name="stored"/> changes: the one it is served as, unless reads split
    /// its document. Carbs named by an id of their own (<see cref="NamedOf"/>) are without the bolus they are served
    /// with, and a bolus has the carbs under its legacy id also while another bolus of the group is served with them: a
    /// partial edit writes the whole document, and would drop the half it was not handed.
    /// </summary>
    private async Task<Treatment?> ProjectNamedAsync(StoredRecord stored, CancellationToken ct)
    {
        var (document, served, leavesHidden) = await DocumentOfAsync(stored, ct);
        if (stored.AsUploaded)
            return (await _projection.GetUploadAsync(document, ct))?.Treatment;
        var treatment = served
            ? await ProjectAsync(stored.Record, ct, stored.Group)
            : (await _projection.GetProjectedTogetherAsync(document, ct)).FirstOrDefault();
        if (treatment is not null)
            treatment.LeavesHiddenCarbs = leavesHidden;
        return treatment;
    }

    /// <summary>
    /// The records of the treatment <see cref="ProjectNamedAsync"/> answers, whether it is served as they are, and whether
    /// it is without carbs of its bolus (<see cref="HiddenCarbsAsync"/>).
    /// </summary>
    private async Task<(IReadOnlyList<IV4Record> Records, bool Served, bool LeavesHidden)> DocumentOfAsync(StoredRecord stored, CancellationToken ct)
    {
        var together = await ServedTogetherAsync(stored, ct);
        var hidden = await HiddenCarbsAsync(stored, together, ct);
        var named = NamedOf(stored, together);
        if (await ApartAsync(stored, together, withInsulin: false, ct) is ({ Carbs: { } carbs } apart, _))
        {
            return (stored.Record is Bolus
                ? [stored.Record, carbs, .. SentWith(stored, together).Select(r => r.Record).Where(LegacyTreatmentTables.IsPartOfDose)]
                : [carbs, .. new[] { apart.Calculation }.OfType<IV4Record>(), .. ExtendedWith(stored, together).Select(r => r.Record)],
                false, hidden.Count > 0);
        }

        if (named.All(r => r.Record is not CarbIntake)
            && named[0] is { Record: Bolus { CorrelationId: { } group, LegacyId: { Length: > 0 } legacyId } } half)
        {
            if (await FindInAsync(
                    [LegacyTreatmentTables.KeyedTableOf<CarbIntake>()], new LegacyRecordKey.LegacyId(legacyId), stored.Id, ct) is { } other
                && other.Record.CorrelationId == group && other.Record.LegacyId == legacyId && hidden.All(c => c.Id != other.Named.Id))
                named = [half, other, .. named.Skip(1)];
        }

        if (stored.AsUploaded)
            named = await WithHiddenExtendedAsync(stored, named, ct);

        return ([.. named.Select(r => r.Record)], ReferenceEquals(named, together), hidden.Count > 0);
    }

    /// <summary>The treatment of the bolus <paramref name="id"/> with its other parts when it is a hidden copy, which reads do not serve, else none.</summary>
    private async Task<Treatment?> ProjectHiddenAsync(Guid id, CancellationToken ct)
    {
        if (await _repositories.Boluses.GetByIdAsync(id, ct) is not { CorrelationId: { } group } bolus)
            return null;
        var correlated = await CorrelatedAsync([group], ct);
        return correlated[group].Any(r => r.IsCopy && r.Record.Id == id)
            ? (await _projection.GetProjectedTogetherAsync(PartsOf(bolus, correlated), ct)).FirstOrDefault()
            : null;
    }

    /// <summary>
    /// <paramref name="named"/>, the records of an upload, with its extended part where reads show the copy of another app
    /// for that part: it is then not among those served.
    /// </summary>
    private async Task<IReadOnlyList<StoredRecord>> WithHiddenExtendedAsync(
        StoredRecord upload, IReadOnlyList<StoredRecord> named, CancellationToken ct)
    {
        if (upload.Named.LegacyId is not { Length: > 0 } key || named.Any(r => r.Record is TempBasal))
            return named;

        var table = LegacyTreatmentTables.KeyedTableOf<TempBasal>();
        return await table.Records.FindAsync(_repositories, new LegacyRecordKey.LegacyId(key), ct) is TempBasal { ExtendedBolusRate: not null } extended
            && extended.LegacyId == key
                ? [.. named, upload with { Table = table, Record = extended, Named = extended }]
                : named;
    }

    /// <inheritdoc cref="ITreatmentStore.GetUpstreamDocumentAsync"/>
    internal async Task<UpstreamDocument> GetUpstreamDocumentAsync(Treatment written, CancellationToken ct)
    {
        if (written is not { Insulin: null, RecordId: { } row, LegacyId: { Length: > 0 } key })
            return new UpstreamDocument(written);
        if (written.EventType == TreatmentTypes.BolusWizard && await _repositories.BolusCalculations.GetByIdAsync(row, ct) is not null)
            return await GetDocumentOfCalculationAsync(written, key, ct);
        if (written.Carbs is null)
            return new UpstreamDocument(written);
        if (await _repositories.Boluses.GetByLegacyIdAsync(key, ct) is not { } bolus)
        {
            var hidden = (await _repositories.Boluses.GetCorrelationIdsByLegacyIdAsync([key], ct)).Any();
            return new UpstreamDocument(hidden ? null : written);
        }

        var meal = await ProjectAsync(bolus, ct);
        if (meal is { Carbs: not null } || await _repositories.CarbIntakes.GetByIdAsync(row, ct) is not { } carbs)
            return new UpstreamDocument(meal ?? written);
        return new UpstreamDocument(await ProjectJoinedAsync(bolus, carbs, key, ct) ?? meal ?? written);
    }

    /// <summary>
    /// The document upstream holds of <paramref name="written"/>, a calculation served apart from the dose stored under
    /// <paramref name="key"/>: with that dose, though reads can show another source's copy of it. None when the dose is
    /// one that cannot be read, as a document without it would take it away.
    /// </summary>
    private async Task<UpstreamDocument> GetDocumentOfCalculationAsync(Treatment written, string key, CancellationToken ct)
    {
        var bolus = await _repositories.Boluses.GetByLegacyIdAsync(key, ct);
        var carbs = await _repositories.CarbIntakes.GetByLegacyIdAsync(key, ct);
        if (bolus is null && carbs is null)
            return new UpstreamDocument(await HoldsDoseAsync(key, ct) ? null : written);

        var dose = bolus is null ? await ProjectAsync(carbs!, ct) : await ProjectAsync(bolus, ct) ?? await ProjectHiddenAsync(bolus.Id, ct);
        if (bolus is not null && carbs is not null && dose is not { Carbs: not null })
            dose = await ProjectJoinedAsync(bolus, carbs, key, ct) ?? dose;
        if (dose is null)
            return new UpstreamDocument(null);

        var document = dose.ShallowCopy();
        AddBeside(document, written);
        return new UpstreamDocument(document);
    }

    /// <summary>
    /// The treatment of <paramref name="bolus"/> with <paramref name="carbs"/> of another group, which were sent with it
    /// under <paramref name="key"/>, and with their extended part.
    /// </summary>
    private async Task<Treatment?> ProjectJoinedAsync(Bolus bolus, CarbIntake carbs, string key, CancellationToken ct)
    {
        var correlated = await CorrelatedAsync([bolus.CorrelationId, carbs.CorrelationId], ct);
        List<IV4Record> parts = [.. PartsOf(bolus, correlated)];
        var extended = carbs.CorrelationId is { } group && group != bolus.CorrelationId
            ? correlated[group].Select(r => r.Record).OfType<TempBasal>().FirstOrDefault(t => t.LegacyId == key)
            : null;
        carbs.CorrelationId = bolus.CorrelationId ??= Guid.CreateVersion7();
        if (extended is not null)
        {
            extended.CorrelationId = bolus.CorrelationId;
            parts.Add(extended);
        }

        return (await _projection.GetProjectedTogetherAsync([.. parts, carbs], ct)).FirstOrDefault();
    }

    /// <summary>
    /// The id of the meal that carbs under the legacy id of <paramref name="named"/>, a bolus alone, are served with, or none.
    /// </summary>
    private async Task<string?> MealOfItsCarbsAsync(IReadOnlyList<StoredRecord> named, CancellationToken ct)
    {
        if (named[0].Record is not Bolus { LegacyId: { Length: > 0 } key } bolus || named.Any(r => r.Record is CarbIntake)
            || await LegacyTreatmentTables.KeyedTableOf<CarbIntake>().Records.FindAsync(
                _repositories, new LegacyRecordKey.LegacyId(key), ct) is not { } carbs)
            return null;

        var served = await ServedAsAsync(carbs, ct);
        return served.Id == carbs.Id || served.Id == bolus.Id ? null : served.Id.ToString();
    }

    /// <summary>
    /// <see cref="ProjectNamedAsync"/> under the id <paramref name="stored"/> is served by, for a write that deletes it:
    /// clients hold a meal's carbs under the id of the meal, and no other.
    /// </summary>
    private async Task<Treatment?> ProjectDeletedAsync(StoredRecord stored, CancellationToken ct)
    {
        var named = await ProjectNamedAsync(stored, ct);
        if (named is not null && (stored.Record is CarbIntake || LegacyTreatmentTables.IsPartOfDose(stored.Record)))
            named.Id = (await ServedAsAsync(stored.Record, ct)).Id is var id && id != stored.Record.Id ? id.ToString() : named.Id;
        return named;
    }

    /// <summary>The boluses, carb intakes and parts of doses of each correlation.</summary>
    private async Task<ILookup<Guid?, CorrelatedRecord<IV4Record>>> CorrelatedAsync(IEnumerable<Guid?> correlationIds, CancellationToken ct)
    {
        var ids = correlationIds.OfType<Guid>().Distinct().ToList();
        var found = new List<CorrelatedRecord<IV4Record>>();
        if (ids.Count > 0)
        {
            foreach (var table in LegacyTreatmentTables.CorrelatedTables)
                found.AddRange(await table.Records.CorrelatedAsync(_repositories, ids, ct));
        }

        return found.ToLookup(r => r.Record.CorrelationId);
    }

    /// <summary>
    /// The records served as one treatment with <paramref name="record"/>, as <see cref="LegacyTreatmentTables.Assemble"/>
    /// joins them. An extra carb of a correlation is served as a Carb Correction under its own id, so it is alone. A
    /// record reads show is served without the parts whose copy they show instead. A hidden one is served as nothing,
    /// and has every part it was stored with, as a shown one has <paramref name="withHidden"/>: an app that names its
    /// bolus as it uploaded it names the carbs it sent with it too.
    /// </summary>
    private static IReadOnlyList<IV4Record> PartsOf(
        IV4Record record, ILookup<Guid?, CorrelatedRecord<IV4Record>> correlated, bool withHidden = false)
    {
        if (!(record is Bolus or CarbIntake || LegacyTreatmentTables.IsPartOfDose(record)) || record.CorrelationId is not { } correlationId)
            return [record];

        var isWhole = withHidden || correlated[correlationId].Any(r => r.IsCopy && r.Record.Id == record.Id);
        var group = correlated[correlationId].Where(r => isWhole || !r.IsCopy).Select(r => r.Record).ToList();
        var dose = LegacyTreatmentTables.IsPartOfDose(record) ? LegacyTreatmentTables.DoseOf(record, group) : record;
        if (dose is null)
            return [record];

        IV4Record?[] halves = [LegacyTreatmentTables.MealHalf(group.OfType<Bolus>()), LegacyTreatmentTables.MealHalf(group.OfType<CarbIntake>())];
        IReadOnlyList<IV4Record> doses = halves is [{ } bolus, { } carbs] && (bolus.Id == dose.Id || carbs.Id == dose.Id)
            ? [bolus, carbs]
            : [dose];
        return
        [
            .. doses,
            .. group.Where(LegacyTreatmentTables.IsPartOfDose)
                .Where(c => LegacyTreatmentTables.DoseOf(c, group) is { } of && doses.Any(d => d.Id == of.Id)),
        ];
    }

    /// <summary>
    /// The LegacyId the decomposer upserts a stored record on, with every record served beside it
    /// (<see cref="ServedTogetherAsync(IReadOnlyList{StoredRecord}, CancellationToken)"/>): that of the record the treatment is served under, a meal's bolus, else the id
    /// the wire already shows. Never that of a meal's carbs: a client that deletes its carbs by it would take the bolus.
    /// </summary>
    /// <param name="records">A stored record and those served beside it, as <see cref="ServedTogetherAsync(IReadOnlyList{StoredRecord}, CancellationToken)"/> finds them.</param>
    private static string KeyFor(IReadOnlyList<StoredRecord> records) =>
        records[0].Record.LegacyId is { Length: > 0 } held ? held : MongoObjectId.FromGuid(records[0].Record.Id);

    /// <summary>
    /// Gives the key of <paramref name="keyed"/> to each of its records without a legacy id. A native
    /// V4 row has none, so the decomposer could not match it and would insert a duplicate. A record
    /// that holds another keeps it: its source re-syncs it by that id, and the decomposer finds a
    /// meal's carbs through their bolus, which is also how it finds the carbs of <paramref name="ofAnotherWriter"/>, left
    /// without a key (<see cref="MealCarbsOwnership"/>).
    /// </summary>
    /// <param name="keyed">The key, and the records to give it.</param>
    /// <param name="ofAnotherWriter">The carbs <see cref="CarbsOfAnotherWriterAsync"/> found.</param>
    /// <param name="ct">Cancels the operation.</param>
    private async Task UpsertKeyAsync(
        KeyedRecords keyed, IReadOnlySet<Guid> ofAnotherWriter, CancellationToken ct)
    {
        // A write of the dose may not hold the calculation beside it, and would drop one under its key.
        foreach (var record in keyed.Records.Where((r, at) => string.IsNullOrEmpty(r.Record.LegacyId)
                     && !ofAnotherWriter.Contains(r.Record.Id) && (at == 0 || r.Record is not BolusCalculation)
                     && !(r.Record is CarbIntake && keyed.HiddenCarbs.Any(c => c.LegacyId == keyed.Key))))
        {
            record.Record.LegacyId = keyed.Key;
            await record.Table.Records.UpdateAsync(_repositories, record.Record, ct);
            keyed.Given.Add(record);
        }
    }

    /// <summary>
    /// The carbs of the meals of <paramref name="keyed"/> that hold no legacy id and that the writer of their bolus did
    /// not write, by row id.
    /// </summary>
    private async Task<IReadOnlySet<Guid>> CarbsOfAnotherWriterAsync(IReadOnlyList<KeyedRecords> keyed, CancellationToken ct)
    {
        var meals = keyed.Where(k => k.Records is [{ Record: Bolus }, { Record: CarbIntake { LegacyId: null or "" } }, ..])
            .Select(k => (Bolus: k.Records[0].Record, CarbsId: k.Records[1].Record.Id))
            .ToList();
        if (meals.Count == 0)
            return new HashSet<Guid>();

        Guid[] groups = [.. meals.Select(m => m.Bolus.CorrelationId).OfType<Guid>().Distinct()];
        var boluses = (await _repositories.Boluses.GetGroupBolusesAsync(groups, ct)).ToLookup(b => b.Id);
        var carbs = (await _repositories.CarbIntakes.GetGroupCarbsAsync(groups, ct)).ToDictionary(c => c.Record.Id);
        return meals
            .Where(m => carbs.TryGetValue(m.CarbsId, out var stored) && !stored.AreOfTheWriterOf(boluses[m.Bolus.Id]))
            .Select(m => m.CarbsId)
            .ToHashSet();
    }

    /// <summary>
    /// Keys each of <paramref name="keyed"/> (<see cref="UpsertKeyAsync"/>) and runs
    /// <paramref name="write"/>, which adds to the set it is handed each key it applied: the only place
    /// a row is keyed, for an edit and for a create. A key the write did not apply, because it threw or
    /// stored nothing under it, or a key that failed part-way, leaves the records it keyed without a
    /// legacy id again: a row with none is how a V4 client's is told from a connector's. The write names
    /// the records it keys, and the state spans of <paramref name="spanKeys"/>, which hold no record to
    /// key (<see cref="NamedRecordScope"/>).
    /// </summary>
    private async Task<T> KeyedAsync<T>(
        IReadOnlyList<KeyedRecords> keyed, Func<ISet<string>, Task<T>> write, IReadOnlySet<string> spanKeys,
        CancellationToken ct)
    {
        var applied = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var ofAnotherWriter = await CarbsOfAnotherWriterAsync(keyed, ct);
            foreach (var records in keyed)
                await UpsertKeyAsync(records, ofAnotherWriter, ct);
            using var named = NamedRecordScope.Open(keyed
                .SelectMany(k => k.Records.Select(r => r.Record.LegacyId).Append(k.Key))
                .OfType<string>()
                .Concat(spanKeys)
                .ToHashSet(StringComparer.Ordinal));
            using var apart = PartsApartScope.Open(
                keyed.Where(k => k.Apart is not null).DistinctBy(k => k.Key).ToDictionary(k => k.Key, k => k.Apart!, StringComparer.Ordinal));
            using var extended = ExtendedPartScope.Open(
                keyed.Where(k => k.ExtendedApart is not null).DistinctBy(k => k.Key)
                    .ToDictionary(k => k.Key, k => k.ExtendedApart!, StringComparer.Ordinal));
            using var hidden = HiddenMealCarbsScope.Open(
                keyed.Where(k => k.HiddenCarbs.Count > 0).DistinctBy(k => k.Key).ToDictionary(k => k.Key, k => k.HiddenCarbs, StringComparer.Ordinal));
            return await write(applied);
        }
        finally
        {
            await RowsAsRead.ApartAsync(async () =>
            {
                foreach (var records in keyed.Where(k => !applied.Contains(k.Key)))
                    await UnkeyAsync(records);
            });
        }
    }

    /// <summary>
    /// <see cref="KeyedAsync{T}"/> for an edit, or a <paramref name="partial"/> one, of <paramref name="stored"/> and the
    /// records its id reaches with it (<see cref="NamedOf"/>), whose key applies when <paramref name="write"/> answers
    /// <see langword="true"/>.
    /// </summary>
    /// <returns>The key, then the other legacy ids of those records, which hold what a write that dropped the first left.</returns>
    private async Task<IReadOnlyList<string>> KeyedAsync(
        StoredRecord stored, bool withInsulin, bool partial, Func<string, Task<bool>> write, CancellationToken ct)
    {
        var keyed = await KeyedOfAsync(stored, await ServedTogetherAsync(stored, ct), withInsulin, partial, ct);
        var (key, records) = keyed;
        return await KeyedAsync([keyed], async applied =>
        {
            if (await write(key))
                applied.Add(key);
            return (IReadOnlyList<string>)
                [key, .. records.Select(r => r.Record.LegacyId).OfType<string>().Where(id => id.Length > 0 && id != key).Distinct()];
        }, new HashSet<string>(StringComparer.Ordinal), ct);
    }

    /// <summary>
    /// Takes the key of <paramref name="keyed"/> back from the records that were given it and still hold
    /// it, each read afresh so the write does not revert what the failed edit changed. While a record outside them
    /// holds the key they keep it: the failed write, or a concurrent edit, stored it beside them, and it would be served
    /// as a treatment of its own without them. It runs after a
    /// cancellation and never throws, so the failure that ended the edit is the one that reaches the caller.
    /// </summary>
    private async Task UnkeyAsync(KeyedRecords keyed)
    {
        var key = keyed.Key;
        if (keyed.Given.Count == 0 || await HeldBesideAsync(key, keyed.Records))
            return;

        foreach (var stored in keyed.Given)
        {
            try
            {
                var found = await stored.Table.Records.FindAsync(
                    _repositories, new LegacyRecordKey.RecordId(stored.Record.Id), CancellationToken.None);
                if (found is not { } current || current.LegacyId != key)
                    continue;

                current.LegacyId = null;
                await stored.Table.Records.UpdateAsync(_repositories, current, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not take the legacy id {Key} back from record {RecordId}", key, stored.Record.Id);
            }
        }
    }

    /// <summary>
    /// Whether a record not in <paramref name="servedTogether"/> holds <paramref name="key"/>. A read that fails
    /// answers <see langword="true"/>, so the key stays rather than orphan what may hold it.
    /// </summary>
    private async Task<bool> HeldBesideAsync(string key, IReadOnlyList<StoredRecord> servedTogether)
    {
        try
        {
            var ids = servedTogether.Select(s => s.Record.Id).ToHashSet();
            foreach (var table in LegacyTreatmentTables.ByServedPrecedence)
            {
                if (await table.Records.FindAsync(_repositories, new LegacyRecordKey.LegacyId(key), CancellationToken.None) is { } found
                    && !ids.Contains(found.Id))
                    return true;
            }

            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not look for records holding the legacy id {Key}; keeping it", key);
            return true;
        }
    }

    /// <summary>
    /// The Note each of <paramref name="tempBasals"/>' treatments wrote beside it, by treatment id
    /// (<see cref="LegacyTreatmentTables.NotesServedWithAnotherRecord"/>).
    /// </summary>
    private async Task<ILookup<string?, Note>> NotesBesideAsync(IEnumerable<TempBasal> tempBasals, CancellationToken ct)
    {
        List<string> keys = [.. tempBasals.Select(t => t.LegacyId).OfType<string>().Where(id => id.Length > 0).Distinct(StringComparer.Ordinal)];
        IEnumerable<Note> notes = keys.Count == 0 ? [] : await _repositories.Notes.GetByLegacyIdsAsync(keys, ct);
        return notes.OrderBy(note => note.Id).ToLookup(note => note.LegacyId);
    }

    /// <summary>The treatment <paramref name="tempBasal"/> is served as by its own row, with its Note of <paramref name="notes"/>.</summary>
    private static Treatment Served(TempBasal tempBasal, ILookup<string?, Note> notes)
    {
        var treatment = TempBasalToTreatmentMapper.ToTreatment(tempBasal);
        if (tempBasal.LegacyId is { Length: > 0 } key && notes[key].FirstOrDefault() is { } note)
        {
            NoteBeside.Of(note).ServeOn(treatment);
            treatment.SrvModified = Math.Max(treatment.SrvModified ?? 0, note.ModifiedAt.ToMills());
        }

        return treatment;
    }

    /// <remarks>
    /// A temp basal is read from its own row, so an edit writes over what that row holds. The one lists show is named by
    /// the id they serve its duplicate <paramref name="group"/> under. A hidden one keeps its own: under the group's, a
    /// client that sends it back would write its dose over the one shown.
    /// NIGHTSCOUT-COMPAT: a read by the shown record's own id answers a document with the id of the group, which can be
    /// another. Nightscout stores each copy as its own document.
    /// </remarks>
    private async Task<Treatment?> ProjectAsync(IV4Record record, CancellationToken ct, ServedGroup? group = null)
    {
        if (record is TempBasal { ExtendedBolusRate: null } tempBasal)
        {
            var treatment = Served(tempBasal, await NotesBesideAsync([tempBasal], ct));
            if (group?.PrimaryId == tempBasal.Id)
                treatment.Id = group.Copies.ServedId;
            treatment.Copies = group?.Copies;
            if (_repositories.Reader.IsShare)
                TempBasalToTreatmentMapper.WithholdScheduledRate(treatment);
            return treatment;
        }

        var parts = PartsOf(record, await CorrelatedAsync([record is Bolus ? record.CorrelationId : PartKey(record)], ct));
        if (parts is [Bolus bolus, CarbIntake carbs, ..] && bolus.Mills != carbs.Mills)
            return (await _projection.GetProjectedTogetherAsync(parts, ct)).FirstOrDefault();

        var served = parts[0];
        return await FindProjectedAsync(served.Mills, served.Id, ct);
    }

    /// <summary>
    /// The record whose id names the treatment each of <paramref name="records"/> is served as: a carb
    /// intake that is half of a Meal Bolus is served under the bolus's id, a part of a dose under the dose's, any other
    /// record under its own. One read per table serves all of them.
    /// </summary>
    private async Task<IReadOnlyList<IV4Record>> ServedAsAsync(IReadOnlyList<IV4Record> records, CancellationToken ct)
    {
        var correlated = await CorrelatedAsync(records.Select(PartKey), ct);
        return [.. records.Select(record => PartKey(record) is null ? record : PartsOf(record, correlated)[0])];
    }

    /// <summary>The correlation of a record that may be served under another's id, or none.</summary>
    private static Guid? PartKey(IV4Record record) => record is CarbIntake || LegacyTreatmentTables.IsPartOfDose(record) ? record.CorrelationId : null;

    private async Task<IV4Record> ServedAsAsync(IV4Record record, CancellationToken ct) =>
        (await ServedAsAsync([record], ct))[0];

    /// <summary>
    /// The treatment served from the record <paramref name="recordId"/> at <paramref name="mills"/>,
    /// which may carry another row's id (<see cref="ILegacyTreatmentTable.ServeAsync"/>).
    /// </summary>
    private async Task<Treatment?> FindProjectedAsync(long mills, Guid recordId, CancellationToken ct) =>
        (await _projection.GetProjectedTreatmentsAtAsync([mills], ct))
            .FirstOrDefault(t => t.RecordId == recordId || t.Id == recordId.ToString());

    private async Task<Treatment?> ReadAsync(string id, CancellationToken ct) =>
        await ResolveAsync(id, ct) is { } resolved ? await resolved.ReadAsync(ct) : null;

    /// <summary>
    /// Deletes a served span with the Note its treatment wrote beside it before notes were kept on the
    /// span, which is served as part of the span and would otherwise outlive it. A delete naming a live
    /// member of a duplicate group the span stands for (<paramref name="spanId"/>) takes the Note written
    /// under that member's treatment id too, unless <paramref name="spanIdSwept"/>: the caller already
    /// deleted every record under it. The span goes first, since one a person moved out of the categories treatments are
    /// stored as is no treatment any more, and then nothing goes. The Note beside each copy the delete took goes with it, whichever
    /// id the client named.
    /// </summary>
    private async Task<TreatmentDeletion?> DeleteSpanAsync(
        Treatment served, string spanId, bool spanIdSwept, CancellationToken ct)
    {
        if (served.Id is not { } id || await _projection.GetStateSpanTreatmentIdAsync(spanId, ct) is not { } treatmentId)
            return null;

        IReadOnlyList<StateSpan> deleted;
        try
        {
            deleted = await _stateSpans.DeleteStateSpanAsync(id, ServedSpanCategories, WriteOrigin.Live, ct);
        }
        catch (StateSpanCategoryRefusedException)
        {
            return null;
        }

        if (deleted.Count == 0)
            return null;

        await _decomposer.DeleteByLegacyIdAsync(treatmentId, WriteOrigin.Live, ct);
        if (!spanIdSwept && spanId != treatmentId)
            await _decomposer.DeleteByLegacyIdAsync(spanId, WriteOrigin.Live, ct);
        await _decomposer.DeleteNotesServedWithSpansAsync(deleted, ct);
        return new TreatmentDeletion(served);
    }

    private static InvalidOperationException ReadBackFailed(string id) =>
        new($"Treatment {id} did not read back after the update");

    /// <summary>
    /// Deletes the treatment an update sent with <c>isValid: false</c> names, as Nightscout stores the
    /// document it replaces deleted, and answers it as served before, marked deleted.
    /// </summary>
    private async Task<Treatment> InvalidateAsync(string upsertKey, Treatment served, CancellationToken ct)
    {
        await _decomposer.InvalidateAsync([upsertKey], WriteOrigin.Live, ct);
        served.IsValid = false;
        return served;
    }

    /// <summary>
    /// Writes <paramref name="treatment"/> over the treatment stored under <paramref name="key"/>, or
    /// deletes it (<see cref="InvalidateAsync"/>) when it was sent with <c>isValid: false</c>, answering
    /// <paramref name="served"/>, the treatment as reads served it, marked deleted. The write keeps the
    /// client ids <paramref name="served"/> holds that it omits (<see cref="TreatmentClientId.KeepStored"/>).
    /// An <see cref="TreatmentWriteMode.Edit"/> claims no stored part; an upload's replace claims as any upload.
    /// </summary>
    /// <returns>
    /// The treatment as served before, marked deleted, when reads serve it no more: it was deleted, or the edit took a
    /// food log out of what they serve. <see langword="null"/> when they serve the edit.
    /// </returns>
    private async Task<Treatment?> WriteUnderKeyAsync(
        Treatment treatment, string key, Treatment served, TreatmentWriteMode mode, ICollection<StateSpanCategory>? kept,
        CancellationToken ct)
    {
        if (treatment.IsValid == false)
            return await InvalidateAsync(key, served, ct);

        TreatmentClientId.KeepStored(treatment, served);
        treatment.Id = key;
        var written = mode == TreatmentWriteMode.Edit
            ? await _decomposer.EditBatchAsync([treatment], WriteOrigin.Live, ct: ct)
            : await _decomposer.DecomposeBatchAsync([treatment], WriteOrigin.Live, ct);
        written.ThrowIfRejected(0);
        foreach (var category in written.SpansKept.Values)
            kept?.Add(category);

        if (written.HeldFoodLogs.Count == 0)
            return null;

        served.IsValid = false;
        return served;
    }

    /// <summary>
    /// The records <see cref="KeyedAsync{T}"/> gives <paramref name="Key"/>, a stored record and those
    /// served beside it, with <see cref="Given"/> holding each once its key is written.
    /// </summary>
    private sealed record KeyedRecords(string Key, IReadOnlyList<StoredRecord> Records)
    {
        internal List<StoredRecord> Given { get; } = [];

        /// <summary>
        /// The parts the write reaches by row, which keep their legacy id (<see cref="ApartAsync"/>), or none.
        /// </summary>
        internal PartsApart? Apart { get; init; }

        /// <summary>The extended part among <see cref="Records"/> that another legacy id than <see cref="Key"/> names, or none.</summary>
        internal TempBasal? ExtendedApart => Records.Select(r => r.Record).OfType<TempBasal>()
            .FirstOrDefault(t => t is { ExtendedBolusRate: not null, LegacyId.Length: > 0 } && t.LegacyId != Key);

        /// <summary>The carbs the write leaves (<see cref="HiddenCarbsAsync"/>).</summary>
        internal IReadOnlyList<CarbIntake> HiddenCarbs { get; init; } = [];
    }

    /// <summary>A record of a keyed table, resolved from the client-sent id <paramref name="Id"/>.</summary>
    private sealed record StoredRecord(LegacyTreatmentStore Store, ILegacyKeyedTreatmentTable Table, IV4Record Record, string Id)
        : LegacyResolvedTreatment
    {
        /// <summary>Whether reads show another source's copy in place of <see cref="Record"/>, once it is read with those it is served with.</summary>
        internal bool IsCopy { get; init; }

        /// <summary>The record the id names, which <see cref="Record"/> is, or is the copy shown for.</summary>
        internal IV4Record Named { get; init; } = Record;

        /// <summary>The duplicate group <see cref="Record"/> is in, or none.</summary>
        internal ServedGroup? Group { get; init; }

        /// <summary>Whether it is read as it was uploaded (<see cref="IV4ToLegacyProjectionService.GetUploadAsync"/>), and not as it is served.</summary>
        internal bool AsUploaded { get; private init; }

        private StoredRecord Uploaded() => this with { Record = Named, AsUploaded = true };

        /// <summary>Itself for a document sent with <c>isValid: false</c>.</summary>
        private StoredRecord Invalidated() => ReferenceEquals(Named, Record) ? this : Uploaded();

        internal override async Task<Treatment?> ReadAsync(CancellationToken ct) =>
            await Store.ProjectAsync(Record, ct, Group)
                ?? await Store._projection.GetProjectedStateSpanTreatmentAsync(Id, ct);

        internal override async Task<Treatment?> ReadNamedAsync(CancellationToken ct) =>
            await Store.ProjectNamedAsync(this, ct)
                ?? await Store._projection.GetProjectedStateSpanTreatmentAsync(Id, ct);

        internal override async Task<StoredUpload?> ReadUploadAsync(CancellationToken ct) =>
            await Store._projection.GetUploadAsync((await Store.DocumentOfAsync(Uploaded(), ct)).Records, ct)
                ?? (await Store._projection.GetProjectedStateSpanTreatmentAsync(Id, ct) is { } span
                    ? new StoredUpload(span, IsCopy: false)
                    : null);

        internal override Task<Treatment?> ReadInvalidatedAsync(CancellationToken ct) =>
            Invalidated() is { AsUploaded: true } own ? Store.ProjectDeletedAsync(own, ct) : ReadAsync(ct);

        internal override async Task<Treatment?> EditAsync(
            Func<Treatment, CancellationToken, Task<TreatmentEdit>> write, TreatmentWriteMode mode, CancellationToken ct)
        {
            if (mode == TreatmentWriteMode.Upload && !AsUploaded)
                return await Uploaded().EditAsync(write, mode, ct);
            if (await Store.ProjectNamedAsync(this, ct) is not { } existing)
                return null;

            TreatmentEdit? edit = null;
            await Store.KeyedAsync(this, withInsulin: false, partial: true, async key =>
            {
                existing.Id = key;
                edit = await write(existing, ct);
                return edit.Applied;
            }, ct);
            return edit?.Served;
        }

        internal override async Task<Treatment?> UpdateAsync(
            Treatment treatment, TreatmentWriteMode mode, ICollection<StateSpanCategory>? kept, CancellationToken ct)
        {
            if (!ReferenceEquals(Named, Record) && (treatment.IsValid == false || mode == TreatmentWriteMode.Upload))
                return await Uploaded().UpdateAsync(treatment, mode, kept, ct);
            // A copy that names no group is served as nothing, and its source can still take it back.
            if (await (treatment.IsValid == false
                    ? Store.ProjectDeletedAsync(this, ct)
                    : Store.ProjectNamedAsync(this, ct)) is not { } existing)
                return treatment.IsValid == false && !AsUploaded ? await Uploaded().UpdateAsync(treatment, mode, kept, ct) : null;

            Treatment? invalidated = null;
            var upsertKeys = await Store.KeyedAsync(this, treatment.Insulin > 0, partial: treatment.LeavesHiddenCarbs, async key =>
            {
                invalidated = await Store.WriteUnderKeyAsync(treatment, key, existing, mode, kept, ct);
                return true;
            }, ct);

            if (invalidated is not null)
                return invalidated;

            foreach (var upsertKey in upsertKeys)
            {
                if (await Store.ReadAsync(upsertKey, ct) is { } stored)
                    return stored;
            }

            // The key finds the dose of an upload first, which reads may show another source's copy of.
            if (!upsertKeys.Contains(Id) && await Store.ReadAsync(Id, ct) is { } named)
                return named;

            return kept is { Count: > 0 } ? null : throw ReadBackFailed(Id);
        }

        internal override async Task<TreatmentDeletion?> DeleteAsync(CancellationToken ct)
        {
            var served = await Store.ProjectDeletedAsync(this, ct);
            var together = await Store.ServedTogetherAsync(this, ct);
            var named = NamedOf(this, together);
            if (await Store.ApartAsync(this, together, withInsulin: false, ct) is var (apart, bolus))
            {
                if (Record is Bolus)
                    await DeleteOneAsync(served, ct);
                if (apart.Carbs is not null)
                    await LegacyTreatmentTables.KeyedTableOf<CarbIntake>().Records.DeleteAsync(Store._repositories, apart.Carbs, ct);
                if (apart.OwnCalculation is { } calculation)
                    await LegacyTreatmentTables.KeyedTableOf<BolusCalculation>().Records.DeleteAsync(Store._repositories, calculation, ct);
                if (Record is CarbIntake)
                {
                    foreach (var extended in ExtendedWith(this, together))
                        await extended.Table.Records.DeleteAsync(Store._repositories, extended.Record, ct);
                }

                return bolus is { } left
                    ? new TreatmentDeletion(served) { LeftId = left.ToString(), LeftHidden = await Store.ProjectHiddenAsync(left, ct) }
                    : new TreatmentDeletion(served);
            }

            var ofOthers = await Store.OfOtherBolusesAsync(named, ct);
            var leftId = ofOthers.Count > 0 ? ofOthers.Values.First().ToString()
                : named.Count < together.Count ? together[0].Record.Id.ToString() : await Store.MealOfItsCarbsAsync(named, ct);

            using var hidden = HiddenMealCarbsScope.Open(
                Record.LegacyId is { Length: > 0 } key && !NamesItsUpload(this) && await Store.HiddenCarbsAsync(this, together, ct) is { Count: > 0 } carbs
                    ? new Dictionary<string, IReadOnlyList<CarbIntake>>(StringComparer.Ordinal) { [key] = carbs }
                    : new Dictionary<string, IReadOnlyList<CarbIntake>>());
            TreatmentDeletion? deletion = null;
            foreach (var record in named)
            {
                if (ofOthers.ContainsKey(record.Record.Id))
                {
                    await record.Table.Records.DeleteAsync(Store._repositories, record.Record, ct);
                    deletion ??= new TreatmentDeletion(served);
                    continue;
                }

                deletion = await record.DeleteOneAsync(served, ct) ?? deletion;
            }

            return deletion is null
                ? null
                : deletion with
                {
                    LeftId = leftId,
                    LeftHidden = ofOthers.Count > 0 ? await Store.ProjectHiddenAsync(ofOthers.Values.First(), ct) : null,
                };
        }

        internal override async Task<TreatmentDeletion?> TakeBackAsync(CancellationToken ct)
        {
            var own = Uploaded();
            var together = await Store.ServedTogetherAsync(own, ct);
            var named = NamedOf(own, together);
            var uploaded = await Store.WithHiddenExtendedAsync(own, named, ct);
            var copies = await Store._projection.GetCopiesAsync(
                [.. uploaded.Select(r => new StoredTreatmentRow(r.Table.Model, r.Record.Id))], ct);
            if (copies.All(copy => copy.IsOf(Named.DataSource)))
                return await DeleteAsync(ct);

            var served = await Store.ProjectDeletedAsync(Invalidated(), ct) ?? await Store.ProjectDeletedAsync(own, ct);
            // An app can store one dose twice, and one it takes back is not to be served from its second record.
            List<StoredTreatmentRow> second =
                [.. copies.Where(copy => copy.IsOf(Named.DataSource) && uploaded.All(r => r.Record.Id != copy.Row.Id)).Select(copy => copy.Row)];
            var deleted = 0;
            await Store.KeyedAsync(own, withInsulin: false, partial: false, async key =>
            {
                deleted = await Store._decomposer.TakeBackAsync(key, second, WriteOrigin.Live, ct);
                return true;
            }, ct);
            return deleted > 0 ? new TreatmentDeletion(served) : null;
        }

        /// <param name="served">The treatment the deleted record was served as, which the deletion carries.</param>
        /// <param name="ct">Cancels the operation.</param>
        private async Task<TreatmentDeletion?> DeleteOneAsync(Treatment? served, CancellationToken ct)
        {
            // A record written beside another under one legacy id (a bolus wizard's calculation, a
            // correction's note) is deleted by it, so no sibling is left behind as a phantom treatment of
            // its own. The halves of a meal need not share one, so each is deleted by its own.
            if (Record.LegacyId is { Length: > 0 } legacyId)
            {
                var records = await Store._decomposer.DeleteByLegacyIdAsync(legacyId, WriteOrigin.Live, ct);
                var span = await Store.SpanHoldsAsync(legacyId, ct)
                    && await Store._projection.GetProjectedStateSpanTreatmentAsync(legacyId, ct) is { } spanServed
                        ? await Store.DeleteSpanAsync(spanServed, legacyId, spanIdSwept: true, ct)
                        : null;
                return span ?? (records > 0 ? new TreatmentDeletion(served) : null);
            }

            await Table.Records.DeleteAsync(Store._repositories, Record, ct);
            return new TreatmentDeletion(served);
        }
    }

    /// <summary>
    /// A state span served as <paramref name="Served"/>, found by <paramref name="SpanId"/> for the
    /// client-sent id <paramref name="Id"/>. The treatment id it was written under is read only by a
    /// write: a read never asks the gateway for it, a call sequence the span-mocking tests pin.
    /// </summary>
    private sealed record ServedSpan(LegacyTreatmentStore Store, Treatment Served, string SpanId, string Id)
        : LegacyResolvedTreatment
    {
        internal override Task<Treatment?> ReadAsync(CancellationToken ct) => Task.FromResult<Treatment?>(Served);

        /// <summary>The treatment id an upload's span was written under (<see cref="UploadedAsync"/>), or null for the span reads show.</summary>
        private string? UploadedKey { get; init; }

        /// <summary>The span an upload of the id is of, under the id clients hold its duplicate group by.</summary>
        private async Task<ServedSpan> UploadedAsync(CancellationToken ct)
        {
            if (await Store._projection.GetUploadedStateSpanTreatmentAsync(SpanId, ct) is not { LegacyId: { } key } own)
                return this;
            own.Id = Served.Id;
            return this with { Served = own, UploadedKey = key };
        }

        private async Task<string?> UpsertKeyAsync(CancellationToken ct) =>
            UploadedKey ?? await Store._projection.GetStateSpanTreatmentIdAsync(SpanId, ct);

        internal override Task<Treatment?> ReadNamedAsync(CancellationToken ct) => ReadAsync(ct);

        internal override async Task<StoredUpload?> ReadUploadAsync(CancellationToken ct)
        {
            var own = await Store._projection.GetUploadedStateSpanTreatmentAsync(SpanId, ct) ?? Served;
            return new StoredUpload(own, IsCopy: own.RecordId != Served.RecordId);
        }

        internal override async Task<Treatment?> ReadInvalidatedAsync(CancellationToken ct) => (await UploadedAsync(ct)).Served;

        internal override async Task<Treatment?> EditAsync(
            Func<Treatment, CancellationToken, Task<TreatmentEdit>> write, TreatmentWriteMode mode, CancellationToken ct)
        {
            if (mode == TreatmentWriteMode.Upload && UploadedKey is null
                && await UploadedAsync(ct) is { UploadedKey: not null } own)
                return await own.EditAsync(write, mode, ct);
            if (await UpsertKeyAsync(ct) is not { } upsertKey)
                return null;

            Served.Id = upsertKey;
            return (await write(Served, ct)).Served;
        }

        /// <remarks>The decomposer upserts the span on the treatment id it was written under.</remarks>
        internal override async Task<Treatment?> UpdateAsync(
            Treatment treatment, TreatmentWriteMode mode, ICollection<StateSpanCategory>? kept, CancellationToken ct)
        {
            if ((treatment.IsValid == false || mode == TreatmentWriteMode.Upload) && UploadedKey is null
                && await UploadedAsync(ct) is { UploadedKey: not null } own)
                return await own.UpdateAsync(treatment, mode, kept, ct);
            if (Served.Id is not { } servedId || await UpsertKeyAsync(ct) is not { } upsertKey)
                return null;

            if (await Store.WriteUnderKeyAsync(treatment, upsertKey, Served, mode, kept, ct) is { } invalidated)
                return invalidated;

            if (kept is { Count: > 0 })
                return await Store.ReadAsync(upsertKey, ct);

            // An edit of the event type can store the treatment as a record instead.
            return await Store._projection.GetProjectedStateSpanTreatmentAsync(servedId, ct)
                ?? await Store.ReadAsync(upsertKey, ct)
                ?? throw ReadBackFailed(Id);
        }

        internal override async Task<TreatmentDeletion?> TakeBackAsync(CancellationToken ct)
        {
            var own = await UploadedAsync(ct);
            if (own is not { UploadedKey: { } key, Served.RecordId: { } row })
                return await DeleteAsync(ct);

            var copies = await Store._projection.GetCopiesAsync([new StoredTreatmentRow(typeof(StateSpan), row)], ct);
            var source = copies.FirstOrDefault(copy => copy.Row.Id == row)?.Source;
            if (copies.All(copy => copy.IsOf(source)))
                return await DeleteAsync(ct);

            List<StoredTreatmentRow> second = [.. copies.Where(copy => copy.IsOf(source) && copy.Row.Id != row).Select(copy => copy.Row)];
            return await Store._decomposer.TakeBackAsync(key, second, WriteOrigin.Live, ct) > 0 ? new TreatmentDeletion(own.Served) : null;
        }

        internal override Task<TreatmentDeletion?> DeleteAsync(CancellationToken ct) =>
            Store.DeleteSpanAsync(Served, SpanId, spanIdSwept: false, ct);
    }
}
