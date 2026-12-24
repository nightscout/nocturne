using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Entries;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Logging;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Decomposes legacy <see cref="Entry"/> records into v4 granular models.
/// Maps <see cref="Entry.Type"/> to the appropriate v4 type:
/// <c>sgv</c> → <see cref="SensorGlucose"/>,
/// <c>mbg</c> → <see cref="MeterGlucose"/>,
/// <c>cal</c> → <see cref="Calibration"/>.
/// Supports idempotent create-or-update via <c>LegacyId</c> matching.
/// </summary>
/// <seealso cref="IEntryDecomposer"/>
internal class EntryDecomposer : DecomposerBase, IEntryDecomposer
{
    private readonly ISensorGlucoseRepository _sensorGlucoseRepository;
    private readonly IMeterGlucoseRepository _meterGlucoseRepository;
    private readonly ICalibrationRepository _calibrationRepository;
    private readonly IGlucoseProcessingResolver _glucoseResolver;
    private readonly IPatientDeviceStamper _patientDeviceStamper;
    private readonly IAuditContext _auditContext;
    private readonly INocturneDbContextFactory _contexts;
    private readonly IDecomposedEntryKeys _keys;
    private readonly TimeProvider _time;

    public EntryDecomposer(
        ISensorGlucoseRepository sensorGlucoseRepository,
        IMeterGlucoseRepository meterGlucoseRepository,
        ICalibrationRepository calibrationRepository,
        IGlucoseProcessingResolver glucoseResolver,
        IPatientDeviceStamper patientDeviceStamper,
        IAuditContext auditContext,
        INocturneDbContextFactory contexts,
        IDecomposedEntryKeys keys,
        TimeProvider time,
        ILogger<EntryDecomposer> logger)
        : base(logger)
    {
        _sensorGlucoseRepository = sensorGlucoseRepository;
        _meterGlucoseRepository = meterGlucoseRepository;
        _calibrationRepository = calibrationRepository;
        _glucoseResolver = glucoseResolver;
        _patientDeviceStamper = patientDeviceStamper;
        _auditContext = auditContext;
        _contexts = contexts;
        _keys = keys;
        _time = time;
    }

    /// <summary>The tables an entry decomposes into, all keyed by its legacy id.</summary>
    private StoredCorrelationLookup[] EntryTables =>
    [
        _sensorGlucoseRepository.GetCorrelationIdsByLegacyIdAsync,
        _meterGlucoseRepository.GetCorrelationIdsByLegacyIdAsync,
        _calibrationRepository.GetCorrelationIdsByLegacyIdAsync,
    ];

    /// <inheritdoc />
    /// <remarks>
    /// A batch of one under the caller's attribution, since a user's edit is their trail
    /// (<see cref="DecomposerBase.SystemAttributedBatchWrites"/>); its id names the stored reading as
    /// reads resolve it (<see cref="EntryTable{TRecord}.Named"/>).
    /// </remarks>
    public async Task<DecompositionResult> DecomposeAsync(Entry entry, WriteOrigin origin, CancellationToken ct = default)
        => await DecomposeBatchAsync([entry], origin, edit: true, ct);

    /// <inheritdoc />
    public Task<InvalidatingDecomposition<Entry>> DecomposeBatchAsync(
        IReadOnlyList<Entry> entries, WriteOrigin origin, CancellationToken ct = default)
        => DecomposeBatchAsync(entries, origin, edit: false, ct);

    /// <inheritdoc />
    public async Task ImportSeededAsync(IReadOnlyList<Entry> entries, CancellationToken ct = default)
    {
        List<SensorGlucose> sensorGlucose = [];
        List<MeterGlucose> meterGlucose = [];
        List<Calibration> calibrations = [];
        var unsupported = 0;
        foreach (var entry in entries)
        {
            switch (entry.Type.ToLowerInvariant())
            {
                case "sgv":
                    sensorGlucose.Add(await BuildSensorGlucoseAsync(entry, Guid.CreateVersion7(), ct));
                    break;
                case "mbg":
                    meterGlucose.Add(MapToMeterGlucose(entry, Guid.CreateVersion7()));
                    break;
                case "cal":
                    calibrations.Add(MapToCalibration(entry, Guid.CreateVersion7()));
                    break;
                default:
                    unsupported++;
                    break;
            }
        }

        await AttributeAsync(sensorGlucose, DeviceAttributionCategories.SensorGlucose, ct);
        await AttributeAsync(meterGlucose, DeviceAttributionCategories.MeterGlucose, ct);
        if (unsupported > 0)
        {
            throw new ArgumentException(
                $"{unsupported} entries are of a type Nocturne does not store.", nameof(entries));
        }

        await _sensorGlucoseRepository.BulkCreateAsync(sensorGlucose, WriteOrigin.Backfill, ct);
        await _meterGlucoseRepository.BulkCreateAsync(meterGlucose, WriteOrigin.Backfill, ct);
        await _calibrationRepository.BulkCreateAsync(calibrations, WriteOrigin.Backfill, ct);
    }

    /// <summary>
    /// Four phases with a fixed set of queries whatever the batch's size: the correlation ids its
    /// legacy ids are stored under and the rows its served-shaped ids name are read, one query per
    /// table each; every entry is mapped; the readings are attributed to devices in one stamp per
    /// reading table; and each table is written in one bulk upsert.
    /// </summary>
    /// <remarks>
    /// <paramref name="edit"/> marks a user's edit of the readings its ids name, which may carry no
    /// legacy id or another one. Otherwise an upload's id that only names a reading with no legacy id
    /// is that reading's echo and is skipped (<see cref="EntryTable{TRecord}.Echoes"/>), and each
    /// other entry is pointed at the reading it names (<see cref="PointEntriesAtStoredRecordsAsync"/>),
    /// where a write-back echo is skipped too. An edit made upstream to a reading write-back sent is written
    /// under the reading's own source, and becomes what the next pull is compared with. An edit whose id
    /// reaches a reading of another type changed its type, and moves it (<see cref="IEntryTable.MoveAsync"/>).
    /// </remarks>
    private async Task<InvalidatingDecomposition<Entry>> DecomposeBatchAsync(
        IReadOnlyList<Entry> entries, WriteOrigin origin, bool edit, CancellationToken ct)
    {
        var result = new InvalidatingDecomposition<Entry>();
        if (entries.Count == 0)
            return result;

        var sensor = new EntryTable<SensorGlucose>(_sensorGlucoseRepository, _sensorGlucoseRepository, (entry, id) => BuildSensorGlucoseAsync(entry, id, ct), Logger);
        var meter = new EntryTable<MeterGlucose>(_meterGlucoseRepository, _meterGlucoseRepository, (entry, id) => Task.FromResult(MapToMeterGlucose(entry, id)), Logger);
        var calibration = new EntryTable<Calibration>(_calibrationRepository, _calibrationRepository, (entry, id) => Task.FromResult(MapToCalibration(entry, id)), Logger);

        await sensor.ReadServedAsync(ServedIds("sgv"), KeyedIds(), ct);
        await meter.ReadServedAsync(ServedIds("mbg"), KeyedIds(), ct);
        await calibration.ReadServedAsync(ServedIds("cal"), KeyedIds(), ct);
        var echoes = new HashSet<Entry>(ReferenceEqualityComparer.Instance);
        var upstreamEdits = new List<(Entry Entry, PlannedIdentity Edit)>();
        if (!edit)
        {
            echoes.UnionWith(entries.Where(e => !ReadFromNightscout && e.Type.ToLowerInvariant() switch
            {
                "sgv" => sensor.Echoes(e.Id),
                "mbg" => meter.Echoes(e.Id),
                "cal" => calibration.Echoes(e.Id),
                _ => false,
            }));
            foreach (var (entry, planned) in await PointEntriesAtStoredRecordsAsync(entries.Where(e => !echoes.Contains(e)), ct))
            {
                if (planned.Echo)
                    echoes.Add(entry);
                if (!planned.UpstreamEdit)
                    continue;
                entry.DataSource = planned.Owner;
                upstreamEdits.Add((entry, planned));
            }
        }

        var correlationIds = await GetStoredCorrelationIdsAsync(entries.Select(e => e.Id), EntryTables, ct);

        var batch = entries.Select((entry, index) => new BatchEntry(index, entry)).ToList();
        var uploads = batch
            .Where(b => !echoes.Contains(b.Entry) || (b.Entry.IsValid == false && !ReadFromNightscout))
            .ToList();
        var invalid = new HashSet<Entry>(ReferenceEqualityComparer.Instance);
        var tables = new Dictionary<string, IEntryTable>(StringComparer.Ordinal)
        {
            ["sgv"] = sensor,
            ["mbg"] = meter,
            ["cal"] = calibration,
        };
        invalid.UnionWith(await sensor.SortInvalidAsync(OfType(uploads, "sgv"), OfType(batch, "sgv"), edit, correlationIds, ReachedElsewhere(sensor), ct));
        invalid.UnionWith(await meter.SortInvalidAsync(OfType(uploads, "mbg"), OfType(batch, "mbg"), edit, correlationIds, ReachedElsewhere(meter), ct));
        invalid.UnionWith(await calibration.SortInvalidAsync(OfType(uploads, "cal"), OfType(batch, "cal"), edit, correlationIds, ReachedElsewhere(calibration), ct));
        var moves = new List<Move>();
        var unsupportedTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries.Where(e => !echoes.Contains(e) && !invalid.Contains(e)))
        {
            if (!tables.TryGetValue(entry.Type.ToLowerInvariant(), out var table))
            {
                result.SkippedUnsupported++;
                unsupportedTypes.Add(LogText.Sanitize(entry.Type));
                continue;
            }

            var movedFrom = entry.Id is { } id ? ReachedElsewhere(table)(id) : [];
            var model = await table.AddAsync(entry, edit, correlationIds, result, movedFrom.Count > 0 ? movedFrom[0].Row : null);
            if (movedFrom.Count > 0)
                moves.Add(new Move(table, model, movedFrom));
        }

        if (result.SkippedUnsupported > 0)
        {
            Logger.LogWarning(
                "Skipped {Count} entries whose type Nocturne does not store: {Types}",
                result.SkippedUnsupported, string.Join(", ", unsupportedTypes));
        }

        await AttributeAsync(sensor.Models, DeviceAttributionCategories.SensorGlucose, ct);
        await AttributeAsync(meter.Models, DeviceAttributionCategories.MeterGlucose, ct);

        // An entry can name its reading by another id, so the ids are those the models are written under.
        using var restated = OpenRestatedScope(
        [
            .. sensor.Models.Select(m => m.LegacyId),
            .. meter.Models.Select(m => m.LegacyId),
            .. calibration.Models.Select(m => m.LegacyId),
        ]);

        using (SystemAttributedBatchWrites(_auditContext))
        {
            await sensor.SettleInvalidAsync(result, origin, ct);
            await meter.SettleInvalidAsync(result, origin, ct);
            await calibration.SettleInvalidAsync(result, origin, ct);
        }

        using (edit ? null : SystemAttributedBatchWrites(_auditContext))
        {
            foreach (var move in moves)
                await move.To.MoveAsync(move.Model, [.. move.From.Select(f => f.Table.Retirement(f.Row))], result, origin, ct);
            await sensor.WriteAsync(result, edit, origin, ct);
            await meter.WriteAsync(result, edit, origin, ct);
            await calibration.WriteAsync(result, edit, origin, ct);
        }

        await _keys.RecordAppliedAsync(
            [.. upstreamEdits
                .Where(e => !RemovesNothing || !invalid.Contains(e.Entry))
                .Select(e => new WriteBackSentRecord(
                    e.Entry.Id, null, [WriteBackFingerprint.Of(e.Entry)], RecordAccepted: e.Edit.RecordAccepted))],
            ct);

        return result;

        // The one rule for which rows of other tables an edit's id reaches: a move retires them, and an
        // invalid edit deletes them.
        Func<string, List<(IEntryTable Table, IV4Record Row)>> ReachedElsewhere(IEntryTable own) => id =>
            edit
                ?
                [
                    .. tables.Values.Where(t => t != own)
                        .Select(t => (Table: t, Row: t.Reached(id)))
                        .Where(r => r.Row is not null)
                        .Select(r => (r.Table, r.Row!)),
                ]
                : [];

        static List<BatchEntry> OfType(IEnumerable<BatchEntry> entries, string type) =>
            [.. entries.Where(b => string.Equals(b.Entry.Type, type, StringComparison.OrdinalIgnoreCase))];

        // An edit may name a reading stored as another type, which it moves.
        IEnumerable<string> ServedIds(string type) => entries
            .Where(e => edit || (string.Equals(e.Type, type, StringComparison.OrdinalIgnoreCase) && !ReadFromNightscout))
            .Select(e => edit ? MongoObjectId.Coerce(e.Id) : e.Id)
            .Where(id => edit ? MongoObjectId.IsObjectId(id) : MongoObjectId.IsGuidPrefixShaped(id))
            .OfType<string>();

        IEnumerable<string> KeyedIds() => edit
            ? entries.Select(e => e.Id).OfType<string>().Where(id => !MongoObjectId.IsObjectId(id))
            : [];
    }

    /// <summary>
    /// An edit that changed a reading's type, written to <paramref name="To"/>, and the rows of other types
    /// its id reached.
    /// </summary>
    private sealed record Move(IEntryTable To, IV4Record Model, List<(IEntryTable Table, IV4Record Row)> From);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Entry, PulledCopy>> ReadPulledCopiesAsync(
        IReadOnlyList<Entry> entries, CancellationToken ct = default)
    {
        var copies = new Dictionary<Entry, PulledCopy>(ReferenceEqualityComparer.Instance);
        if (!NightscoutPull.IsUnderWay)
            return copies;

        foreach (var (byType, table) in ByTable(entries))
        {
            foreach (var (entry, planned) in await PlanAsync(byType, table, ct))
                copies[entry] = planned.Copy;
        }

        return copies;
    }

    /// <summary>
    /// Points each entry at the reading it names (<see cref="DecomposerBase.ApplyStoredIdentitiesAsync"/>),
    /// each type against the one table it is stored in.
    /// </summary>
    private async Task<IReadOnlyDictionary<Entry, PlannedIdentity>> PointEntriesAtStoredRecordsAsync(
        IEnumerable<Entry> entries, CancellationToken ct)
    {
        var pointed = new Dictionary<Entry, PlannedIdentity>(ReferenceEqualityComparer.Instance);
        foreach (var (byType, table) in ByTable(entries))
        {
            foreach (var (entry, applied) in await ApplyStoredIdentitiesAsync(
                         await PlanAsync(byType, table, ct), [table], changed => PlanAsync(changed, table, ct), ct))
                pointed[entry] = applied;
        }

        return pointed;
    }

    private IEnumerable<(List<Entry> Entries, KeyedTable Table)> ByTable(IEnumerable<Entry> entries)
    {
        foreach (var byType in entries.GroupBy(e => e.Type.ToLowerInvariant()))
        {
            KeyedTable? table = byType.Key switch
            {
                "sgv" => Table(_sensorGlucoseRepository, WireForms.UuidPrefix),
                "mbg" => Table(_meterGlucoseRepository, WireForms.UuidPrefix),
                "cal" => Table(_calibrationRepository, WireForms.UuidPrefix),
                _ => null,
            };
            if (table is { } keyed)
                yield return ([.. byType], keyed);
        }
    }

    /// <remarks>
    /// An entry another uploader sent names a stored record only by the 24-hex prefix the v1 reads
    /// serve. A uuid it sends is a legacy id of its own, stored beside the record that uuid names,
    /// which <see cref="EntryReadService.GetByIdAsync"/> resolves ahead of it. A pulled copy may still
    /// carry the raw uuid older write-backs sent.
    /// </remarks>
    private Task<Dictionary<Entry, PlannedIdentity>> PlanAsync(IReadOnlyList<Entry> entries, KeyedTable table, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        return PlanStoredIdentitiesAsync(
            entries, [table], ct, MongoObjectId.IsGuidPrefixShaped,
            (entry, stored) => WriteBackFingerprint.MayBeSent(stored, WriteBackFingerprint.Of(entry), now));
    }

    private async Task AttributeAsync<TRecord>(
        List<TRecord> records, IReadOnlyList<DeviceCategory> categories, CancellationToken ct)
        where TRecord : IV4Record, IDeviceAttributed
    {
        if (records.Count == 0)
            return;
        await _patientDeviceStamper.StampAsync(records.Cast<IDeviceAttributed>().ToList(), categories, batchSource: null, ct);
        CarryAttributionAcrossResends(records);
    }

    /// <summary>
    /// Glucose processing type and smoothed/unsmoothed values are resolved from the hints a v1/v3
    /// entry carries in its additional properties.
    /// </summary>
    private async Task<SensorGlucose> BuildSensorGlucoseAsync(Entry entry, Guid? correlationId, CancellationToken ct)
    {
        var model = MapToSensorGlucose(entry, correlationId);

        string? gpHint = null;
        double? smoothedHint = null;
        double? unsmoothedHint = null;

        if (entry.AdditionalProperties is { } props)
        {
            if (TryGetString(props, "glucoseProcessing", out var gpStr))
                gpHint = gpStr;
            if (TryGetDouble(props, "smoothedMgdl", out var sm))
                smoothedHint = sm;
            if (TryGetDouble(props, "unsmoothedMgdl", out var um))
                unsmoothedHint = um;
        }

        await _glucoseResolver.ResolveAsync(model, gpHint, smoothedHint, unsmoothedHint, ct);
        return model;
    }

    /// <summary>What a batch asks of a reading table whatever the type it stores.</summary>
    private interface IEntryTable
    {
        /// <summary>
        /// Maps <paramref name="entry"/> as <see cref="EntryTable{TRecord}.AddAsync"/> does. An edit whose id
        /// reaches <paramref name="movedFrom"/> of another table moves that reading here, under the correlation
        /// it was stored with and, when no reading of this table holds the id, under its legacy id.
        /// </summary>
        Task<IV4Record> AddAsync(
            Entry entry, bool edit, Dictionary<string, Guid> correlationIds, DecompositionResult result, IV4Record? movedFrom);

        /// <summary>The live reading of this table an edit's <paramref name="id"/> reaches.</summary>
        IV4Record? Reached(string id);

        /// <summary>Marks <paramref name="row"/> for the delete <see cref="EntryTable{TRecord}.SettleInvalidAsync"/> makes.</summary>
        void Retire(IV4Record row);

        /// <summary>
        /// Has <see cref="EntryTable{TRecord}.SettleInvalidAsync"/> tell the client of <paramref name="entry"/>, an
        /// edit sent with <c>isValid: false</c> whose rows are <see cref="Retire"/>d, as it does for one that
        /// did not change the type.
        /// </summary>
        void Announce(Entry entry);

        /// <summary>The retirement of <paramref name="row"/>, stored here, by a move to another table.</summary>
        IRecordRetirement Retirement(IV4Record row);

        /// <summary>
        /// Writes <paramref name="model"/> now, taking it off the writes <see cref="AddAsync"/> planned, and retires the
        /// rows it moves <paramref name="from"/> in the same transaction
        /// (<see cref="IMovableRecordRepository{T}.MoveHereAsync"/>).
        /// </summary>
        Task MoveAsync(
            IV4Record model, IReadOnlyList<IRecordRetirement> from, DecompositionResult result, WriteOrigin origin, CancellationToken ct);
    }

    /// <summary>
    /// One reading table's part of a batch: the rows its served-shaped ids name, and the models it
    /// writes by legacy id or onto a stored row.
    /// </summary>
    private sealed class EntryTable<TRecord>(
        ILegacyKeyedRepository<TRecord> repository, IMovableRecordRepository<TRecord> movable, Func<Entry, Guid?, Task<TRecord>> map,
        ILogger logger)
        : IEntryTable
        where TRecord : class, IV4Record
    {
        private IReadOnlyList<TRecord> _served = [];
        private readonly List<TRecord> _upserts = [];
        private readonly List<(TRecord Stored, TRecord Model)> _ontoStored = [];
        private readonly Dictionary<string, TRecord> _live = new(StringComparer.Ordinal);
        private readonly HashSet<string> _invalidatedLegacyIds = new(StringComparer.Ordinal);
        private readonly HashSet<Guid> _invalidatedIds = [];
        private readonly List<TRecord> _storedDeleted = [];
        private readonly List<Entry> _invalidating = [];
        private readonly Dictionary<TRecord, Entry> _entryOf = new(ReferenceEqualityComparer.Instance);

        /// <summary>Every model the batch writes to the table, in batch order.</summary>
        public List<TRecord> Models { get; } = [];

        /// <summary>
        /// Reads the rows <paramref name="objectIds"/> name as reads serve them, and those stored under
        /// <paramref name="legacyIds"/>, ids no served form matches.
        /// </summary>
        public async Task ReadServedAsync(IEnumerable<string> objectIds, IEnumerable<string> legacyIds, CancellationToken ct)
        {
            var ids = objectIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (ids.Count > 0)
                _served = await repository.GetByServedIdsAsync(ids, ct);
            var keyed = legacyIds.Distinct(StringComparer.Ordinal).ToList();
            if (keyed.Count > 0)
                _served = [.. _served, .. await repository.GetByLegacyIdsAsync(keyed, ct)];
        }

        /// <summary>
        /// Whether <paramref name="id"/> is the 24-hex form <see cref="MongoObjectId.FromGuid"/> gave a
        /// stored reading that has no legacy id, sent by an uploader other than the Nightscout
        /// connector. The upload is a read echoed back, so it says nothing the reading does not already
        /// hold, and taking it would overwrite a connector's reading with the fields a v1 read serves. A
        /// pulled copy of it is pointed at it instead
        /// (<see cref="PointEntriesAtStoredRecordsAsync"/>).
        /// </summary>
        public bool Echoes(string? id) => id is not null && ByPrefix(id) is { LegacyId: null };

        /// <summary>
        /// The stored reading an edit's <paramref name="id"/> names when no reading carries it as its
        /// legacy id, as <c>EntryReadService.GetStoredByIdAsync</c> resolves it: a uuid names the reading
        /// with that id, else the one keyed under its ObjectId; a 24-hex id names the reading whose id
        /// it prefixes, else the one whose uuid legacy id it prefixes.
        /// </summary>
        public TRecord? Named(string id)
        {
            if (_served.Any(r => string.Equals(r.LegacyId, id, StringComparison.Ordinal)))
                return null;
            if (Guid.TryParse(id, out var uuid))
            {
                var coerced = MongoObjectId.FromGuid(uuid);
                return _served.FirstOrDefault(r => r.Id == uuid)
                    ?? _served.FirstOrDefault(r => string.Equals(r.LegacyId, coerced, StringComparison.Ordinal));
            }
            return ByPrefix(id)
                ?? _served
                    .Where(r => r.LegacyId is { } legacyId && LegacyWireIdLookups.HasUuidPrefix(legacyId, id))
                    .MinBy(r => r.Id);
        }

        public IV4Record? Reached(string id) =>
            _served.FirstOrDefault(r => string.Equals(r.LegacyId, id, StringComparison.Ordinal)) is { } keyed
                ? keyed
                : Named(id);

        public void Retire(IV4Record row)
        {
            if (row.LegacyId is { } legacyId)
                _invalidatedLegacyIds.Add(legacyId);
            else
                _invalidatedIds.Add(row.Id);
        }

        public void Announce(Entry entry) => _invalidating.Add(entry);

        public IRecordRetirement Retirement(IV4Record row) => movable.Retirement(row.Id);

        public async Task MoveAsync(
            IV4Record model, IReadOnlyList<IRecordRetirement> from, DecompositionResult result, WriteOrigin origin, CancellationToken ct)
        {
            var record = (TRecord)model;
            var onto = _ontoStored.Where(w => ReferenceEquals(w.Model, model)).Select(w => w.Stored).FirstOrDefault();
            _upserts.RemoveAll(m => ReferenceEquals(m, model));
            _ontoStored.RemoveAll(w => ReferenceEquals(w.Model, model));
            if (onto is not null)
                KeepStoredDevice(record, onto);
            await MoveHereAsync(movable, record, onto?.Id, from, result, origin, ct);
        }

        private TRecord? ByPrefix(string id) => _served
            .Where(r => string.Equals(MongoObjectId.FromGuid(r.Id), id, StringComparison.OrdinalIgnoreCase))
            .MinBy(r => r.Id);

        /// <summary>
        /// Maps <paramref name="entry"/> under the correlation id of the row it writes. An edit naming a
        /// row by another id writes under that row's legacy id, or onto the row itself when it has none.
        /// </summary>
        public async Task<IV4Record> AddAsync(
            Entry entry, bool edit, Dictionary<string, Guid> correlationIds, DecompositionResult result, IV4Record? movedFrom)
        {
            var stored = edit && entry.Id is { } id ? Named(id) : null;
            var model = await map(entry, movedFrom?.CorrelationId ?? stored?.CorrelationId ?? CorrelationIdFor(entry.Id, correlationIds));
            Models.Add(model);
            _entryOf[model] = entry;
            result.CorrelationId ??= model.CorrelationId;
            if (stored is null)
            {
                model.LegacyId = movedFrom?.LegacyId ?? model.LegacyId;
                _upserts.Add(model);
            }
            else if (stored.LegacyId is { } legacyId)
            {
                model.LegacyId = legacyId;
                _upserts.Add(model);
            }
            else
            {
                model.LegacyId = null;
                _ontoStored.Add((stored, model));
            }

            return model;
        }

        /// <summary>
        /// Sorts this table's uploads sent with <c>isValid: false</c> by <see cref="InvalidUploads{TUpload}"/>.
        /// A client names a reading by its legacy id, by the 24-hex form the v1 reads serve it under,
        /// or, in an edit, as <see cref="Named"/> resolves it, in this table or, as a move finds it
        /// (<see cref="IEntryTable.Reached"/>), another, since the edit may have changed the type. No id is synthetic: a reading the
        /// creates match by its time alone is not one the upload names.
        /// </summary>
        /// <returns>The uploads the rule took, which write nothing live.</returns>
        public async Task<IReadOnlyList<Entry>> SortInvalidAsync(
            IReadOnlyList<BatchEntry> uploads, IReadOnlyList<BatchEntry> batch, bool edit,
            Dictionary<string, Guid> correlationIds, Func<string, List<(IEntryTable Table, IV4Record Row)>> reachedElsewhere,
            CancellationToken ct)
        {
            if (!uploads.Any(u => u.Entry.IsValid == false))
                return [];

            var ids = uploads.Where(u => u.Entry.IsValid == false).Select(u => u.Entry.Id).OfType<string>()
                .Distinct(StringComparer.Ordinal).ToList();
            foreach (var record in await repository.GetByLegacyIdsAsync(ids, ct))
                _live.TryAdd(record.LegacyId!, record);

            var sorted = await InvalidUploads<BatchEntry>.SortAsync(uploads, batch, new InvalidUploadRule<BatchEntry>(
                u => u.Entry.Id,
                u => u.Index,
                u => u.Entry.IsValid,
                (u, valid) => u.Entry.IsValid = valid,
                u => LiveNamedBy(u.Entry.Id!, edit) is not null || reachedElsewhere(u.Entry.Id!).Count > 0,
                _ => true,
                repository.GetDeletedLegacyIdsAsync), ct);

            foreach (var upload in sorted.Invalidating)
            {
                var elsewhere = reachedElsewhere(upload.Entry.Id!);
                if (LiveNamedBy(upload.Entry.Id!, edit) is { } record)
                {
                    _invalidating.Add(upload.Entry);
                    if (record.LegacyId is { } legacyId)
                        _invalidatedLegacyIds.Add(legacyId);
                    else
                        _invalidatedIds.Add(record.Id);
                }
                else
                {
                    elsewhere[0].Table.Announce(upload.Entry);
                }

                foreach (var (table, row) in elsewhere)
                    table.Retire(row);
            }

            foreach (var upload in sorted.StoredDeleted)
                _storedDeleted.Add(await map(upload.Entry, CorrelationIdFor(upload.Entry.Id, correlationIds)));

            return [.. uploads.Where(u => u.Entry.IsValid == false).Select(u => u.Entry)];
        }

        private TRecord? LiveNamedBy(string id, bool edit) =>
            _live.GetValueOrDefault(id) ?? (edit ? Named(id) : ByPrefix(id));

        /// <summary>
        /// Deletes the readings <see cref="SortInvalidAsync"/> found invalidated, in this table or by an edit of
        /// another type (<see cref="Retire"/>), unless the write <see cref="DecomposerBase.RemovesNothing"/>, and
        /// stores the other invalid uploads as rows already deleted with no device attributed, so a deleted
        /// document registers none.
        /// </summary>
        public async Task SettleInvalidAsync(InvalidatingDecomposition<Entry> result, WriteOrigin origin, CancellationToken ct)
        {
            if (!RemovesNothing && (_invalidatedLegacyIds.Count > 0 || _invalidatedIds.Count > 0))
            {
                await repository.InvalidateAsync(_invalidatedLegacyIds, _invalidatedIds, origin, ct);
                foreach (var entry in _invalidating)
                    result.AddInvalidated(entry);
            }
            if (_storedDeleted.Count > 0)
                await repository.StoreDeletedAsync(_storedDeleted, ct);
        }

        /// <remarks>
        /// A reading of an upload the writer's history clamp refuses is left out and rejected, and the rest are written.
        /// An edit is one reading, whose refusal fails it.
        /// </remarks>
        public async Task WriteAsync(InvalidatingDecomposition<Entry> result, bool edit, WriteOrigin origin, CancellationToken ct)
        {
            await StoreRefusal.WriteEachRefusedAloneAsync(
                _upserts,
                batch => BulkUpsertAsync(repository, [.. batch], result, origin, ct),
                reject: edit ? null : Reject,
                refuses: ex => ex is HistoryClampRefusalException);
            foreach (var (stored, model) in _ontoStored)
                await WriteOntoStoredAsync(repository, stored, model, result, origin, ct);

            void Reject(TRecord model, DbUpdateException refusal)
            {
                logger.LogRefused(typeof(TRecord).Name, refusal.Message, model.DataSource ?? "api", refusal);
                result.Reject(_entryOf[model], refusal.Message);
            }
        }
    }

    /// <summary>An entry of a batch, with its position in it.</summary>
    private sealed record BatchEntry(int Index, Entry Entry);

    /// <summary>
    /// A legacy id sent more than once in a batch is written as its last version; a version that
    /// resolved no device keeps the one an earlier version resolved, as a re-send keeps the device of
    /// the row it updates.
    /// </summary>
    private static void CarryAttributionAcrossResends<TRecord>(List<TRecord> records)
        where TRecord : IV4Record, IDeviceAttributed
    {
        var resolved = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            if (record.LegacyId is not { } legacyId)
                continue;
            if (record.PatientDeviceId is { } deviceId)
                resolved[legacyId] = deviceId;
            else if (resolved.TryGetValue(legacyId, out var earlier))
                record.PatientDeviceId = earlier;
        }
    }

    /// <inheritdoc />
    public async Task<int> DeleteByLegacyIdAsync(string legacyId, WriteOrigin origin, CancellationToken ct = default)
    {
        var deleted = 0;
        deleted += await _sensorGlucoseRepository.DeleteByLegacyIdAsync(legacyId, origin, ct);
        deleted += await _meterGlucoseRepository.DeleteByLegacyIdAsync(legacyId, origin, ct);
        deleted += await _calibrationRepository.DeleteByLegacyIdAsync(legacyId, origin, ct);

        if (deleted > 0)
            Logger.LogDebug("Soft-deleted {Count} v4 records for legacy entry {LegacyId}", deleted, legacyId);

        return deleted;
    }

    /// <inheritdoc />
    public Task<int> DeleteStoredAsync(IV4Record stored, WriteOrigin origin, CancellationToken ct = default)
        => stored.LegacyId is { } legacyId
            ? DeleteByLegacyIdAsync(legacyId, origin, ct)
            : stored switch
            {
                SensorGlucose => DeleteUnkeyedAsync(_sensorGlucoseRepository, stored.Id, origin, ct),
                MeterGlucose => DeleteUnkeyedAsync(_meterGlucoseRepository, stored.Id, origin, ct),
                Calibration => DeleteUnkeyedAsync(_calibrationRepository, stored.Id, origin, ct),
                _ => throw new ArgumentException($"{stored.GetType().Name} is not an entry record", nameof(stored)),
            };

    private static async Task<int> DeleteUnkeyedAsync<TRecord>(
        IV4Repository<TRecord> repository, Guid id, WriteOrigin origin, CancellationToken ct)
        where TRecord : class, IV4Record
    {
        try
        {
            await repository.DeleteAsync(id, origin, ct);
            return 1;
        }
        catch (KeyNotFoundException)
        {
            return 0;
        }
    }

    /// <inheritdoc />
    public async Task<long?> DeleteSingleAsync(string clientId, DateTime timestamp, WriteOrigin origin, CancellationToken ct = default)
    {
        // Pin the delete to a single match across all three tables, even if another row arrives.
        await using var db = await _contexts.CreateAsync(ct);
        var matches = await db.SensorGlucose.MatchingEntry(clientId, timestamp).Select(e => new { e.Id, Type = "sgv" })
            .Concat(db.MeterGlucose.MatchingEntry(clientId, timestamp).Select(e => new { e.Id, Type = "mbg" }))
            .Concat(db.Calibrations.MatchingEntry(clientId, timestamp).Select(e => new { e.Id, Type = "cal" }))
            .Take(2).ToListAsync(ct);

        if (matches.Count == 0)
            return 0;
        if (matches is not [var match])
            return null;

        return match.Type switch
        {
            "sgv" => await _sensorGlucoseRepository.DeleteByClientIdOrTimestampAsync(clientId, timestamp, match.Id, origin, ct),
            "mbg" => await _meterGlucoseRepository.DeleteByClientIdOrTimestampAsync(clientId, timestamp, match.Id, origin, ct),
            "cal" => await _calibrationRepository.DeleteByClientIdOrTimestampAsync(clientId, timestamp, match.Id, origin, ct),
            _ => throw new System.Diagnostics.UnreachableException(),
        };
    }

    /// <inheritdoc />
    public async Task<long> BulkDeleteAsync(string? find, WriteOrigin origin, CancellationToken ct = default)
    {
        var findQuery = Core.Models.Queries.FindQuery.Parse(find);

        if (findQuery.IsEmpty)
        {
            Logger.LogWarning("BulkDelete refused: the find has no conditions");
            return 0;
        }

        if (findQuery.EntryIdOrDate() is { } match)
        {
            var sensor = await _sensorGlucoseRepository.DeleteByClientIdOrTimestampAsync(match.ClientId, match.Timestamp, onlyId: null, origin, ct);
            var meter = await _meterGlucoseRepository.DeleteByClientIdOrTimestampAsync(match.ClientId, match.Timestamp, onlyId: null, origin, ct);
            var calibration = await _calibrationRepository.DeleteByClientIdOrTimestampAsync(match.ClientId, match.Timestamp, onlyId: null, origin, ct);
            return (long)sensor + meter + calibration;
        }

        // A find[type]=x equality narrows the sweep to that record type.
        var typeFilter = findQuery.GetEqualityValue("type");
        if (typeFilter is not null && !LegacyEntryTypes.All.Contains(typeFilter))
        {
            Logger.LogWarning("BulkDelete refused: the find names a record type the sweep does not cover");
            return 0;
        }

        // xDrip4iOS names the readings it thins out by their exact dates.
        if (findQuery.GetListedDates("type") is { } dates)
        {
            var latest = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();
            DateTime[] instants = [.. dates.Where(mills => mills <= latest).Select(mills => mills.ToUtcDateTime())];
            if (instants.Length == 0)
                return 0;

            var listed = 0L;
            if (typeFilter is null or "sgv")
                listed += await _sensorGlucoseRepository.DeleteAtInstantsAsync(instants, origin, ct);
            if (typeFilter is null or "mbg")
                listed += await _meterGlucoseRepository.DeleteAtInstantsAsync(instants, origin, ct);
            if (typeFilter is null or "cal")
                listed += await _calibrationRepository.DeleteAtInstantsAsync(instants, origin, ct);
            return listed;
        }

        // Any other field filter cannot be honored by a by-time sweep, so refuse rather than wipe
        // non-matching records.
        if (findQuery.HasFieldFiltersExcept("type"))
        {
            Logger.LogWarning("BulkDelete refused: the find carries field filters the by-time sweep cannot honor");
            return 0;
        }

        if (!findQuery.TryGetTimeWindow(out var from, out var to))
            return 0;

        // NIGHTSCOUT-COMPAT: Legacy Nightscout allowed arbitrary MongoDB find queries for
        // bulk delete. If the caller passed a find but we couldn't extract any time bounds or
        // a type filter, refuse to delete, otherwise we'd wipe all records.
        if (from is null && to is null && typeFilter is null)
        {
            Logger.LogWarning("BulkDelete refused: the find has no parseable time range or type");
            return 0;
        }

        var sgDeleted = typeFilter is null or "sgv"
            ? await _sensorGlucoseRepository.DeleteByTimeRangeAsync(from, to, origin, ct) : 0;
        var mgDeleted = typeFilter is null or "mbg"
            ? await _meterGlucoseRepository.DeleteByTimeRangeAsync(from, to, origin, ct) : 0;
        var calDeleted = typeFilter is null or "cal"
            ? await _calibrationRepository.DeleteByTimeRangeAsync(from, to, origin, ct) : 0;

        var total = (long)sgDeleted + mgDeleted + calDeleted;
        Logger.LogInformation("BulkDelete: removed {Total} v4 records (sg={Sg}, mg={Mg}, cal={Cal}) from={From} to={To} type={Type}",
            total, sgDeleted, mgDeleted, calDeleted, from, to, typeFilter);

        return total;
    }

    /// <summary>The mg/dL value an entry is stored with, or 0 for a type that stores none.</summary>
    /// <remarks>
    /// <c>sgv</c> and <c>mbg</c> are the fields a legacy client edits; a PATCH or GET-edit-PUT carries a
    /// stale <c>mgdl</c> beside them.
    /// </remarks>
    internal static double WrittenMgdl(Entry entry) => entry.Type.ToLowerInvariant() switch
    {
        "mbg" => entry.Mbg ?? entry.Mgdl,
        "cal" => 0,
        _ => entry.Sgv ?? entry.Mgdl,
    };

    /// <summary>Maps a legacy <see cref="Entry"/> of type <c>sgv</c> to a <see cref="SensorGlucose"/> model.</summary>
    /// <param name="entry">The legacy entry to map.</param>
    /// <param name="correlationId">Optional correlation identifier linking records created in the same decomposition pass.</param>
    /// <returns>A new <see cref="SensorGlucose"/> populated from the entry.</returns>
    internal static SensorGlucose MapToSensorGlucose(Entry entry, Guid? correlationId)
    {
        return new SensorGlucose
        {
            LegacyId = entry.Id,
            Timestamp = entry.Mills.ToUtcDateTime(),
            Mgdl = WrittenMgdl(entry),
            Direction = MapDirection(entry.Direction),
            TrendRate = entry.TrendRate,
            Noise = entry.Noise,
            Filtered = entry.Filtered,
            Unfiltered = entry.Unfiltered,
            Delta = entry.Delta,
            Rssi = entry.Rssi,
            Quality = SensorGlucoseWireFields.ParseQuality(entry.Quality),
            SensorStatus = SensorGlucoseWireFields.FitSensorStatus(entry.SensorStatus),
            OutsideSensorRange = SensorGlucoseWireFields.ParseRangeSide(entry.OutsideSensorRange),
            Device = entry.Device,
            App = entry.App,
            AdditionalProperties = SensorGlucoseWireFields.Keep(entry, EntryUploadedFields.Keep(entry)),
            DataSource = entry.DataSource,
            UtcOffset = entry.UtcOffset,
            CorrelationId = correlationId
        };
    }

    /// <summary>Maps a legacy <see cref="Entry"/> of type <c>mbg</c> to a <see cref="MeterGlucose"/> model.</summary>
    /// <param name="entry">The legacy entry to map.</param>
    /// <param name="correlationId">Optional correlation identifier linking records created in the same decomposition pass.</param>
    /// <returns>A new <see cref="MeterGlucose"/> populated from the entry.</returns>
    internal static MeterGlucose MapToMeterGlucose(Entry entry, Guid? correlationId)
    {
        return new MeterGlucose
        {
            LegacyId = entry.Id,
            Timestamp = entry.Mills.ToUtcDateTime(),
            Mgdl = WrittenMgdl(entry),
            Device = entry.Device,
            App = entry.App,
            AdditionalProperties = EntryUploadedFields.Keep(entry),
            DataSource = entry.DataSource,
            UtcOffset = entry.UtcOffset,
            CorrelationId = correlationId
        };
    }

    /// <summary>Maps a legacy <see cref="Entry"/> of type <c>cal</c> to a <see cref="Calibration"/> model.</summary>
    /// <param name="entry">The legacy entry to map.</param>
    /// <param name="correlationId">Optional correlation identifier linking records created in the same decomposition pass.</param>
    /// <returns>A new <see cref="Calibration"/> populated from the entry.</returns>
    internal static Calibration MapToCalibration(Entry entry, Guid? correlationId)
    {
        return new Calibration
        {
            LegacyId = entry.Id,
            Timestamp = entry.Mills.ToUtcDateTime(),
            Slope = entry.Slope,
            Intercept = entry.Intercept,
            Scale = entry.Scale,
            Device = entry.Device,
            App = entry.App,
            AdditionalProperties = EntryUploadedFields.Keep(entry),
            DataSource = entry.DataSource,
            UtcOffset = entry.UtcOffset,
            CorrelationId = correlationId
        };
    }

    private static bool TryGetDouble(Dictionary<string, object> props, string key, out double value)
    {
        value = default;
        if (!props.TryGetValue(key, out var obj))
            return false;

        if (obj is double d) { value = d; return true; }
        if (obj is System.Text.Json.JsonElement el && el.TryGetDouble(out var elVal))
        { value = elVal; return true; }

        return false;
    }

    /// <summary>
    /// Converts a Nightscout direction string (e.g. <c>"SingleUp"</c>, <c>"NOT COMPUTABLE"</c>) to the
    /// typed <see cref="GlucoseDirection"/> enum. Returns <see langword="null"/> for unknown or empty
    /// values, and for legacy values V4 does not model (triple arrows, CGM error).
    /// </summary>
    /// <param name="direction">The raw direction string from the legacy entry.</param>
    /// <returns>The corresponding <see cref="GlucoseDirection"/> value, or <see langword="null"/> if unrecognised.</returns>
    internal static GlucoseDirection? MapDirection(string? direction) =>
        DirectionExtensions.TryParse(direction, out var parsed) ? parsed.ToGlucoseDirection() : null;

}
