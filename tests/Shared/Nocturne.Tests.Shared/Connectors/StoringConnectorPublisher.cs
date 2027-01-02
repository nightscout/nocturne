using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Tests.Shared.Connectors;

/// <summary>
///     A connector publisher that keeps what it is given the way the store does. A record whose type
///     and key are already held is skipped, but for the group (correlation id) it names. A few types are written again instead (below). A second
///     sync of one payload therefore adds nothing only while every record keeps its key. The key is
///     the first of the legacy id, sync identifier, original id and external entry id a record type
///     carries (device events match on the sync identifier, state spans on the original id and
///     connector food entries on the external entry id, for example). A record of such a type with no
///     key has nothing to skip on and is listed in <see cref="Unkeyed"/>. A record type with none of
///     the four (entries and profiles, for example) is only counted in <see cref="NotDeduplicated"/>,
///     because its real key is not modelled. A state span is upserted on its key, as the store writes
///     a span again with what it is given, so a span that ends later replaces the open one held. A bolus, basal injection or
///     carb intake that carries a sync identifier is upserted too, as the store writes it onto the row that holds it. A
///     device status is keyed on its <see cref="DeviceStatus.Id"/>. A repeat of
///     that id through <see cref="PublishDeviceStatusAsync"/> replaces the stored one, the way the store
///     updates it, and through <see cref="PublishRecentDeviceStatusAsync"/> is skipped, as the store
///     publishes only the statuses it does not hold; one without an id is only
///     counted in <see cref="NotDeduplicated"/>, because the store gives it a new id. A patient device
///     is keyed on its <see cref="PatientDevice.Id"/>, the way the store upserts it, and one without an id is unkeyed. A heart rate with no sync identifier is
///     keyed on its <see cref="HeartRate.Id"/>, the way the store matches it. <see cref="Offered"/> counts every
///     record handed over, kept or skipped, so a sync that fetched nothing is not mistaken for one
///     that skipped everything. The connector's state between runs is <see cref="State"/>, an
///     <see cref="InMemoryConnectorStateStore"/> unless the test hands it another.
/// </summary>
public sealed class StoringConnectorPublisher(IConnectorStateStore? state = null) :
    IConnectorPublisher, IGlucosePublisher, ITreatmentPublisher, IDevicePublisher, IMetadataPublisher
{
    private readonly Dictionary<(string Type, string Key), object> _stored = [];
    private readonly List<object> _unkeyed = [];
    private readonly Dictionary<string, int> _notDeduplicated = [];
    private readonly Dictionary<string, int> _offered = [];
    private readonly Dictionary<string, List<object>> _redated = [];
    private readonly List<(IReadOnlyList<string?> LegacyIds, bool Reconcile)> _tempBasalPublishes = [];
    private readonly List<IReadOnlyList<TempBasal>> _tempBasalCompletions = [];
    private readonly List<DateTime?> _resumes = [];
    private readonly List<Func<string, SourcePosition?>?> _positionReaders = [];
    private readonly List<bool> _schedulesAsRead = [];
    private readonly object _gate = new();

    public bool IsAvailable => true;
    public IGlucosePublisher Glucose => this;
    public ITreatmentPublisher Treatments => this;
    public IDevicePublisher Device => this;
    public IMetadataPublisher Metadata => this;
    public ICopiedRecords Copied { get; } = new NothingCopied();
    public IConnectorStateStore State { get; } = state ?? new InMemoryConnectorStateStore();

    public InMemoryUnreadRecordKeeper Unread { get; } = new();

    IUnreadRecordKeeper IConnectorPublisher.Unread => Unread;
    public int SkippedDeleted => 0;

    /// <summary>
    ///     The time of the newest glucose and treatment the store says it holds; <c>null</c>, as an
    ///     empty store says.
    /// </summary>
    public DateTime? Watermark { get; set; }

    /// <summary>The start of the newest state span the store says it holds, as <see cref="Watermark"/>.</summary>
    public DateTime? StateSpanWatermark { get; set; }
    public int Refused => 0;

    public int HeldByAnotherSource => 0;

    /// <summary>The rows the store would hold, keyed by record type name and key.</summary>
    public IReadOnlyDictionary<(string Type, string Key), object> Stored
    {
        get
        {
            lock (_gate) return new Dictionary<(string, string), object>(_stored);
        }
    }

    /// <summary>Each temp basal publish: the legacy ids it carried and whether it reconciled.</summary>
    public IReadOnlyList<(IReadOnlyList<string?> LegacyIds, bool Reconcile)> TempBasalPublishes
    {
        get
        {
            lock (_gate) return [.. _tempBasalPublishes];
        }
    }

    /// <summary>The records of each temp basal completion. The rows of <see cref="Stored"/> are left as they are.</summary>
    public IReadOnlyList<IReadOnlyList<TempBasal>> TempBasalCompletions
    {
        get
        {
            lock (_gate) return [.. _tempBasalCompletions];
        }
    }

    /// <summary>The <c>resumedAt</c> argument of each temp basal completion.</summary>
    public IReadOnlyList<DateTime?> Resumes
    {
        get
        {
            lock (_gate) return [.. _resumes];
        }
    }

    /// <summary>Whether a temp basal completion reports that the store failed.</summary>
    public bool FailCompletions { get; set; }

    /// <summary>The <c>reconcile</c> argument of each temp basal publish.</summary>
    public IReadOnlyList<bool> Reconciles => [.. TempBasalPublishes.Select(publish => publish.Reconcile)];

    /// <summary>The <c>positionOf</c> argument of each temp basal publish.</summary>
    public IReadOnlyList<Func<string, SourcePosition?>?> PositionReaders
    {
        get
        {
            lock (_gate) return [.. _positionReaders];
        }
    }

    /// <summary>The <c>scheduleAsRead</c> argument of each temp basal publish. The rates are kept as given.</summary>
    public IReadOnlyList<bool> SchedulesAsRead
    {
        get
        {
            lock (_gate) return [.. _schedulesAsRead];
        }
    }

    /// <summary>The records handed to a re-date, by record type name.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<object>> Redated
    {
        get
        {
            lock (_gate) return _redated.ToDictionary(r => r.Key, r => (IReadOnlyList<object>)[.. r.Value]);
        }
    }

    private Task<bool> Redate<T>(IEnumerable<T> records) where T : class
    {
        List<object> given = [.. records];
        lock (_gate)
        {
            if (!_redated.TryGetValue(typeof(T).Name, out var held))
                _redated[typeof(T).Name] = held = [];
            held.AddRange(given);
        }

        return Task.FromResult(!FailRedates && RefusesRedate?.Invoke(given) != true);
    }

    /// <summary>Whether a re-date answers that the store did not take the moves.</summary>
    public bool FailRedates { get; set; }

    /// <summary>As <see cref="FailRedates"/>, for a re-date of records this answers true for.</summary>
    public Func<IReadOnlyList<object>, bool>? RefusesRedate { get; set; }

    public IReadOnlyList<object> Unkeyed
    {
        get
        {
            lock (_gate) return [.. _unkeyed];
        }
    }

    public IReadOnlyDictionary<string, int> NotDeduplicated
    {
        get
        {
            lock (_gate) return new Dictionary<string, int>(_notDeduplicated);
        }
    }

    /// <summary>How many records of each type were offered, whether or not the store kept them.</summary>
    public IReadOnlyDictionary<string, int> Offered
    {
        get
        {
            lock (_gate) return new Dictionary<string, int>(_offered);
        }
    }

    public int StoredCount => Stored.Count;

    private static readonly string[] KeyProperties = ["LegacyId", "SyncIdentifier", "OriginalId", "ExternalEntryId"];

    private Task<bool> Keep<T>(IEnumerable<T> records) => Task.FromResult(Add(records) >= 0);

    /// <returns>The number of records newly stored.</returns>
    private int Add<T>(IEnumerable<T> records, bool replaceHeld = false)
    {
        var keyProperties = KeyProperties
            .Select(name => typeof(T).GetProperty(name))
            .OfType<System.Reflection.PropertyInfo>()
            .ToList();
        var added = 0;

        lock (_gate)
        {
            foreach (var record in records)
            {
                _offered[typeof(T).Name] = _offered.GetValueOrDefault(typeof(T).Name) + 1;

                string? key;
                if (record is PatientDevice device)
                    key = device.Id == Guid.Empty ? null : device.Id.ToString();
                else if (record is HeartRate { SyncIdentifier: null or "" } heartRate)
                    key = heartRate.Id;
                else if (keyProperties.Count == 0)
                {
                    _notDeduplicated[typeof(T).Name] = _notDeduplicated.GetValueOrDefault(typeof(T).Name) + 1;
                    continue;
                }
                else
                    key = keyProperties
                        .Select(property => property.GetValue(record) as string)
                        .FirstOrDefault(value => !string.IsNullOrEmpty(value));

                // The store matches the sync key before the legacy id, so a replaced record is found by the one it has now.
                // With no legacy id, it is a row of its own beside the one that was first stored under that key.
                if (record is Bolus or BasalInjection or CarbIntake && record is ISyncIdentified { SyncIdentifier: { } syncIdentifier })
                    key = HolderOf<T>(syncIdentifier)
                        ?? (record is IV4Record { LegacyId: null } && _stored.ContainsKey((typeof(T).Name, syncIdentifier))
                            ? $"sync:{syncIdentifier}"
                            : key);

                if (key is null)
                    _unkeyed.Add(record!);
                else if (_stored.TryAdd((typeof(T).Name, key), record!))
                {
                    added++;
                    if (record is Bolus or BasalInjection or CarbIntake)
                        ((IV4Record)record).CreatedAt = DateTime.UtcNow;
                }
                else if (replaceHeld || record is Bolus { SyncIdentifier.Length: > 0 } or BasalInjection { SyncIdentifier.Length: > 0 } or CarbIntake { SyncIdentifier.Length: > 0 })
                    _stored[(typeof(T).Name, key)] = KeepingLegacyId(record!, _stored[(typeof(T).Name, key)]);
                else if (record is IV4Record { CorrelationId: { } group } && _stored[(typeof(T).Name, key)] is IV4Record held)
                    held.CorrelationId = group;
            }
        }

        return added;
    }

    /// <summary><paramref name="record"/> as an upsert on the sync key leaves it: the stored row keeps its legacy id and when it was created.</summary>
    private static object KeepingLegacyId(object record, object held)
    {
        if (record is Bolus or BasalInjection or CarbIntake && held is IV4Record created)
            ((IV4Record)record).CreatedAt = created.CreatedAt;
        if (record is not (Bolus or BasalInjection or CarbIntake) || held is not IV4Record { LegacyId: { } legacyId } || ((IV4Record)record).LegacyId == legacyId)
            return record;
        var written = (IV4Record)Copy.Invoke(record, null)!;
        written.LegacyId = legacyId;
        return written;
    }

    private Task<int?> KeepCounting<T>(IEnumerable<T> records) => Task.FromResult<int?>(Add(records));

    /// <returns>The number of statuses newly stored.</returns>
    private int AddStatuses(IEnumerable<DeviceStatus> statuses, bool replaceHeld)
    {
        var added = 0;

        lock (_gate)
        {
            foreach (var status in statuses)
            {
                _offered[nameof(DeviceStatus)] = _offered.GetValueOrDefault(nameof(DeviceStatus)) + 1;

                if (string.IsNullOrEmpty(status.Id))
                {
                    _notDeduplicated[nameof(DeviceStatus)] = _notDeduplicated.GetValueOrDefault(nameof(DeviceStatus)) + 1;
                    continue;
                }

                var held = _stored.ContainsKey((nameof(DeviceStatus), status.Id));
                if (!held)
                    added++;
                if (!held || replaceHeld)
                    _stored[(nameof(DeviceStatus), status.Id)] = status;
            }
        }

        return added;
    }

    public Task<bool> PublishEntriesAsync(IEnumerable<Entry> entries, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Keep(entries);
    public Task<int?> PublishRecentEntriesAsync(IEnumerable<Entry> entries, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => KeepCounting(entries);
    public Task<IReadOnlyDictionary<string, DateTime>> GetStoredEntryIdsAsync(string source, DateTime from, DateTime to, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyDictionary<string, DateTime>>(_stored.Values.OfType<SensorGlucose>()
                .Where(reading => reading.LegacyId is not null && reading.Timestamp >= from && reading.Timestamp <= to)
                .ToDictionary(reading => reading.LegacyId!, reading => reading.Timestamp));
    }
    public Task<IReadOnlyList<DateTime>> GetHeldSensorGlucoseTimesAsync(string source, DateTime from, DateTime to, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<DateTime>>([.. _stored.Values.OfType<SensorGlucose>()
                .Select(reading => reading.Timestamp).Where(at => at >= from && at <= to)]);
    }

    /// <summary>The legacy ids of the sensor readings that a person deleted.</summary>
    public HashSet<string> ReadingsDeletedByPerson { get; } = [];

    /// <summary>Each delete of sensor readings, with how it was announced.</summary>
    public List<(IReadOnlySet<string> LegacyIds, WriteOrigin Origin)> DeletedReadings { get; } = [];

    /// <summary>Whether the next delete of sensor readings fails.</summary>
    public Func<bool> FailsReadingDelete { get; set; } = () => false;

    /// <summary>How each BG check was first announced, by legacy id.</summary>
    public Dictionary<string, WriteOrigin> CheckOrigins { get; } = [];

    public Task<HeldLegacyIds> GetHeldSensorGlucoseIdsAsync(IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
    {
        var deleted = legacyIds.Where(ReadingsDeletedByPerson.Contains).ToHashSet();
        lock (_gate)
            return Task.FromResult(new HeldLegacyIds(
                legacyIds.Where(id => deleted.Contains(id) || _stored.ContainsKey((nameof(SensorGlucose), id))).ToHashSet(), deleted));
    }

    public Task<int> DeleteSensorGlucoseAsync(string source, IReadOnlySet<string> legacyIds, WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        if (FailsReadingDelete())
            throw new HttpRequestException("store down");
        DeletedReadings.Add((legacyIds, origin));
        return Remove(key => key.Type == nameof(SensorGlucose) && legacyIds.Contains(key.Key));
    }

    public Task<int> DeleteEntriesAsync(string source, IReadOnlySet<string> legacyIds, CancellationToken cancellationToken = default) => Remove(key => key.Type == nameof(SensorGlucose) && legacyIds.Contains(key.Key));
    public Task<bool> PublishSensorGlucoseAsync(IEnumerable<SensorGlucose> records, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Keep(records);
    public Task<DateTime?> GetLatestEntryTimestampAsync(string source, DateTime notAfter, CancellationToken cancellationToken = default) => WatermarkBy(notAfter);
    public Task<DateTime?> GetLatestSensorGlucoseTimestampAsync(string source, DateTime notAfter, CancellationToken cancellationToken = default) => WatermarkBy(notAfter);

    public Task<bool> PublishTreatmentsAsync(IEnumerable<Treatment> treatments, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Keep(treatments);
    public Task<bool> PublishBolusesAsync(IEnumerable<Bolus> records, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => FailDoses ? Task.FromResult(false) : Keep(records);
    public Task<bool> PublishCarbIntakesAsync(IEnumerable<CarbIntake> records, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => FailDoses ? Task.FromResult(false) : Keep(NotDeleted(records));

    private IEnumerable<CarbIntake> NotDeleted(IEnumerable<CarbIntake> records) =>
        records.Where(row => !DeletedCarbs.Exists(deleted => deleted.Carbs.LegacyId == row.LegacyId));

    /// <summary>Whether a publish of boluses or carb intakes answers that the store did not take it.</summary>
    public bool FailDoses { get; set; }

    public async Task<bool> PublishMealCarbsAsync(IEnumerable<CarbIntake> records, IReadOnlyList<MealEntry> entries, string source, WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        var live = Stored.Values.OfType<CarbIntake>().ToDictionary(row => row.LegacyId!, row => new HeldCarbs(row.Carbs, row.EditedFields is { Length: > 0 }));
        var settled = MealCarbs.Settle([.. records], entries, live, DeletedCarbs.ToDictionary(row => row.Carbs.LegacyId!, row => new HeldCarbs(row.Carbs.Carbs, false)), DeletedCarbs.Select(row => row.Carbs.LegacyId!).ToHashSet());
        await Keep(NotDeleted(settled.Write));
        await Remove(key => key.Type == nameof(CarbIntake) && settled.Delete.Contains(key.Key));
        return true;
    }

    public Task<int> DeleteTempBasalsAsync(string source, IReadOnlySet<string> legacyIds, CancellationToken cancellationToken = default) => Remove(key => key.Type == nameof(TempBasal) && legacyIds.Contains(key.Key));
    public Task<int> DeleteBolusesAsync(string source, IReadOnlySet<string> legacyIds, CancellationToken cancellationToken = default) => Remove(key => key.Type is nameof(Bolus) or nameof(BolusCalculation) && legacyIds.Contains(key.Key));

    /// <summary>Whether the store is down when stored spans are to be corrected.</summary>
    public bool FailCorrections { get; set; }

    /// <summary>Gives the stored spans the length alone.</summary>
    public Task<int> CorrectTempBasalsAsync(IEnumerable<TempBasal> records, string source, WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        if (FailCorrections)
            throw new ConnectorStoreUnavailableException("The store is down.", new InvalidOperationException());

        var corrected = 0;
        lock (_gate)
            foreach (var record in records)
                if (record.EndTimestamp is { } end
                    && _stored.GetValueOrDefault((nameof(TempBasal), record.LegacyId!)) is TempBasal stored
                    && stored.EndTimestamp != stored.StartTimestamp + (end - record.StartTimestamp))
                {
                    stored.EndTimestamp = stored.StartTimestamp + (end - record.StartTimestamp);
                    corrected++;
                }

        return Task.FromResult(corrected);
    }

    public Task<int> WithdrawTreatmentsAsync(SyncDataType type, string source, IReadOnlySet<string> keys, CancellationToken cancellationToken = default)
    {
        var record = type switch
        {
            SyncDataType.Boluses => nameof(Bolus),
            SyncDataType.CarbIntake => nameof(CarbIntake),
            SyncDataType.ManualBG => nameof(BGCheck),
            SyncDataType.Notes => nameof(Note),
            SyncDataType.DeviceEvents => nameof(DeviceEvent),
            _ => nameof(BasalInjection),
        };
        return Remove(key => key.Type == record && keys.Contains(KeyOf(_stored[key]) ?? key.Key));

        static string? KeyOf(object held) => (held as ISyncIdentified)?.SyncIdentifier;
    }

    public Task<int> DeleteUnchangedBolusesAsync(IReadOnlyList<Bolus> rows, string source, CancellationToken cancellationToken = default) =>
        FailBolusReplacements
            ? Down<int>()
            : Remove(key => key.Type == nameof(Bolus)
                && rows.Any(row => _stored[key] is Bolus held && held.SyncIdentifier == row.SyncIdentifier && held.Insulin == row.Insulin));

    public Task<int> DeleteUnchangedCarbIntakesAsync(IReadOnlyList<CarbIntake> rows, string source, CancellationToken cancellationToken = default) =>
        Remove(key => key.Type == nameof(CarbIntake)
            && rows.Any(row => _stored[key] is CarbIntake held && held.LegacyId == row.LegacyId && held.Carbs == row.Carbs));

    private Task<int> Remove(Func<(string Type, string Key), bool> gone)
    {
        lock (_gate)
            return Task.FromResult(_stored.Keys.Where(gone).ToList().Count(_stored.Remove));
    }

    public Task<bool> PublishBGChecksAsync(IEnumerable<BGCheck> records, string source, WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        var checks = records.ToList();
        foreach (var check in checks.Where(check => check.LegacyId is not null))
            CheckOrigins.TryAdd(check.LegacyId!, origin);
        return Keep(checks);
    }
    public Task<bool> PublishBolusCalculationsAsync(IEnumerable<BolusCalculation> records, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Keep(records);
    public Task<bool> PublishTempBasalsAsync(IEnumerable<TempBasal> records, string source, WriteOrigin origin, CancellationToken cancellationToken = default, IReadOnlySet<string>? kept = null, bool reconcile = true, Func<string, SourcePosition?>? positionOf = null, bool scheduleAsRead = false) { var spans = records.ToList(); lock (_gate) { _schedulesAsRead.Add(scheduleAsRead); _positionReaders.Add(positionOf); _tempBasalPublishes.Add(([.. spans.Select(span => span.LegacyId)], reconcile)); } return Keep(spans); }
    public Task<bool> PublishBasalInjectionsAsync(IEnumerable<BasalInjection> records, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Keep(records);
    public Task<bool> CompleteTempBasalsAsync(IEnumerable<TempBasal> records, string source, WriteOrigin origin, CancellationToken cancellationToken = default, DateTime? resumedAt = null) { lock (_gate) { _tempBasalCompletions.Add([.. records]); _resumes.Add(resumedAt); } return Task.FromResult(!FailCompletions); }
    public Task<bool> RedateTempBasalsAsync(IEnumerable<TempBasal> records, string source, CancellationToken cancellationToken = default, IReadOnlySet<string>? keepLengthOf = null, IReadOnlyDictionary<string, DateTime>? movesFrom = null) => Redate(records);
    public Task<bool> RedateBolusesAsync(IEnumerable<Bolus> records, string source, CancellationToken cancellationToken = default) => Redate(records);
    public Task<bool> RedateCarbIntakesAsync(IEnumerable<CarbIntake> records, string source, CancellationToken cancellationToken = default) => Redate(records);
    public Task<bool> RedateBasalInjectionsAsync(IEnumerable<BasalInjection> records, string source, CancellationToken cancellationToken = default) => Redate(records);
    public Task<bool> RedatePumpSnapshotsAsync(IEnumerable<PumpSnapshot> records, string source, CancellationToken cancellationToken = default) => Redate(records);
    public Task<bool> RedateBGChecksAsync(IEnumerable<BGCheck> records, string source, CancellationToken cancellationToken = default) => Redate(records);

    /// <summary>The settings documents given for the configuration history, in order.</summary>
    public List<Settings> AidConfigurations { get; } = [];

    /// <summary>Whether the configuration history refuses what it is given.</summary>
    public bool FailAidConfigurations { get; set; }

    public Task<bool> RecordAidConfigurationAsync(Settings document, string source, CancellationToken cancellationToken = default)
    {
        AidConfigurations.Add(document);
        return Task.FromResult(!FailAidConfigurations);
    }

    public Task<bool> RedateDeviceEventsAsync(IEnumerable<DeviceEvent> records, string source, CancellationToken cancellationToken = default) => Redate(records);
    public Task<bool> RedateBolusCalculationsAsync(IEnumerable<BolusCalculation> records, string source, CancellationToken cancellationToken = default) => Redate(records);
    public Task<DateTime?> GetLatestTreatmentTimestampAsync(string source, DateTime notAfter, CancellationToken cancellationToken = default) => WatermarkBy(notAfter);
    public Task<DateTime?> GetLatestTreatmentTimestampAsync(SyncDataType type, string source, DateTime notAfter, CancellationToken cancellationToken = default)
    {
        if (type != SyncDataType.TempBasals)
            return WatermarkBy(notAfter);
        lock (_gate)
            return Task.FromResult(_stored.Values.OfType<TempBasal>().Select(span => (DateTime?)span.StartTimestamp).Where(at => at <= notAfter).Max());
    }

    public Task<DateTime?> GetMovedTreatmentPointAsync(SyncDataType? type, string source, CancellationToken cancellationToken = default) => Task.FromResult<DateTime?>(null);

    private Task<DateTime?> WatermarkBy(DateTime notAfter) => Task.FromResult(Watermark <= notAfter ? Watermark : null);
    public Task<IReadOnlyList<StoredTreatmentKey>> GetOpenSpanTreatmentsAsync(string source, StoredTreatmentKey? after, int limit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<StoredTreatmentKey>>([]);
    public Task<IReadOnlyList<StoredTreatmentKey>> GetClosedSpanTreatmentsAsync(string source, DateTime from, DateTime before, StoredTreatmentKey? after, int limit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<StoredTreatmentKey>>([]);
    public Task<IReadOnlyDictionary<string, DateTime>> GetStoredTreatmentIdsAsync(string source, DateTime from, DateTime to, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyDictionary<string, DateTime>>(_stored
                .Where(row => row.Value is Bolus or CarbIntake)
                .Select(row => (IV4Record)row.Value)
                .Where(record => record.LegacyId is not null && record.Timestamp >= from && record.Timestamp <= to)
                .DistinctBy(record => record.LegacyId)
                .ToDictionary(record => record.LegacyId!, record => record.Timestamp));
    }
    public Task<IReadOnlyDictionary<Treatment, StoredTreatmentKey>> GetKeptDosesAsync(string source, IReadOnlyCollection<Treatment> treatments, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyDictionary<Treatment, StoredTreatmentKey>>(new Dictionary<Treatment, StoredTreatmentKey>());
    public Task<IReadOnlyDictionary<string, CarbIntake>> GetStoredCarbIntakesAsync(IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default) => Held<CarbIntake>(legacyIds);

    /// <summary>The carb intakes that a person deleted, as the source gave them.</summary>
    public List<DeletedCarbs> DeletedCarbs { get; } = [];

    public Task<IReadOnlyList<DeletedCarbs>> GetDeletedCarbIntakesAsync(string source, DateTime from, DateTime to, TimeSpan sameMeal, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DeletedCarbs>>([.. DeletedCarbs.Where(row => row.Carbs.Timestamp >= from && row.Carbs.Timestamp <= to)]);

    public Task<int> ReturnFoodsAsync(string source, bool complete, CancellationToken cancellationToken = default) => Task.FromResult(0);

    public async Task<HeldLegacyIds> GetHeldCarbIntakeIdsAsync(IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default) =>
        HeldLegacyIds.None with { Held = (await Held<CarbIntake>(legacyIds)).Keys.ToHashSet() };
    public Task<IReadOnlyDictionary<string, Bolus>> GetStoredBolusesAsync(string source, IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default) => Held<Bolus>(legacyIds);
    public Task<IReadOnlyDictionary<string, BasalInjection>> GetStoredBasalInjectionsAsync(string source, IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default) => Held<BasalInjection>(legacyIds);

    /// <summary>Whether a read of the stored boluses and carb intakes, or a replacement of them, fails as a store that is down does.</summary>
    public bool FailReplacements { get; set; }

    /// <summary>As <see cref="FailReplacements"/>, for the replacement of boluses alone.</summary>
    public bool FailBolusReplacements { get; set; }

    public Task<IReadOnlyList<Bolus>> GetStoredBolusesAsync(string source, DateTime from, DateTime to, CancellationToken cancellationToken = default) => StoredBetween<Bolus>(from, to);
    public Task<IReadOnlyList<BasalInjection>> GetStoredBasalInjectionsAsync(string source, DateTime from, DateTime to, CancellationToken cancellationToken = default) => StoredBetween<BasalInjection>(from, to);
    public Task<IReadOnlyList<CarbIntake>> GetStoredCarbIntakesAsync(string source, DateTime from, DateTime to, CancellationToken cancellationToken = default) => StoredBetween<CarbIntake>(from, to);
    public Task<int> ReplaceChangedBolusesAsync(IReadOnlyList<ChangedRecord<Bolus>> changes, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => FailBolusReplacements ? Down<int>() : Replace(changes, bolus => bolus.Insulin);
    public Task<int> ReplaceChangedBasalInjectionsAsync(IReadOnlyList<ChangedRecord<BasalInjection>> changes, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Replace(changes, basal => basal.Units);
    public Task<int> ReplaceChangedCarbIntakesAsync(IReadOnlyList<ChangedRecord<CarbIntake>> changes, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Replace(changes, intake => intake.Carbs);

    private Task<IReadOnlyList<T>> StoredBetween<T>(DateTime from, DateTime to) where T : IV4Record
    {
        if (FailReplacements)
            return Down<IReadOnlyList<T>>();
        return Task.FromResult<IReadOnlyList<T>>(
            [.. Stored.Values.OfType<T>().Where(record => record.Timestamp >= from && record.Timestamp <= to)]);
    }

    /// <summary>
    ///     Writes each change onto the stored record it names, as the store does: the record keeps its legacy id and
    ///     is held under the key it was stored with. A change whose record holds another amount by now, whose new
    ///     sync key is held, or that names the same record as another change is left out.
    /// </summary>
    private Task<int> Replace<T>(IReadOnlyList<ChangedRecord<T>> changes, Func<T, double> amountOf)
        where T : class, IV4Record, ISyncIdentified
    {
        if (FailReplacements)
            return Down<int>();
        var replaced = 0;
        lock (_gate)
        {
            var matched = changes
                .Select(change => (Change: change, Rows: _stored
                    .Where(held => held.Value is T row && change.StoredKeys.Contains(row.SyncIdentifier ?? row.LegacyId!))
                    .ToList()))
                .Where(match => match.Rows.Count == 1
                    && amountOf((T)match.Rows[0].Value) == match.Change.StoredAmount
                    && HolderOf<T>(match.Change.Record.SyncIdentifier) is null)
                .ToList();
            foreach (var claims in matched.GroupBy(match => match.Rows[0].Key).Where(claims => claims.Count() == 1))
            {
                var (change, rows) = claims.Single();
                var written = (T)Copy.Invoke(change.Record, null)!;
                written.LegacyId = ((T)rows[0].Value).LegacyId;
                _stored[rows[0].Key] = written;
                replaced++;
            }
        }

        return Task.FromResult(replaced);
    }

    private static readonly System.Reflection.MethodInfo Copy =
        typeof(object).GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

    /// <summary>The key of the stored <typeparamref name="T"/> with a sync key, which a changed record no longer shares with its legacy id.</summary>
    private string? HolderOf<T>(string? syncIdentifier) =>
        syncIdentifier is null
            ? null
            : _stored
                .Where(held => held.Key.Type == typeof(T).Name
                    && held.Value is ISyncIdentified row && row.SyncIdentifier == syncIdentifier)
                .Select(held => held.Key.Key)
                .FirstOrDefault();

    private static Task<T> Down<T>() =>
        Task.FromException<T>(new ConnectorStoreUnavailableException("The store is down.", new TimeoutException()));

    /// <summary>The stored records by legacy id, which is not always the key one is held under (<see cref="Replace{T}"/>).</summary>
    private Task<IReadOnlyDictionary<string, T>> Held<T>(IReadOnlyCollection<string> legacyIds) where T : class, IV4Record =>
        FailReplacements
            ? Down<IReadOnlyDictionary<string, T>>()
            : Task.FromResult<IReadOnlyDictionary<string, T>>(
                Stored.Values.OfType<T>().Where(record => record.LegacyId is { } id && legacyIds.Contains(id)).ToDictionary(record => record.LegacyId!));

    public Task<int?> PublishRecentTreatmentsAsync(IEnumerable<Treatment> treatments, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => KeepCounting(treatments);
    public Task<int> DeleteTreatmentsAsync(string source, IReadOnlySet<string> legacyIds, CancellationToken cancellationToken = default) => Remove(key =>
        key.Type != nameof(SensorGlucose) && legacyIds.Contains(key.Key) && SwitchedOffRecords.Types.All(type => type.Name != key.Type));

    public Task<bool> PublishDeviceStatusAsync(IEnumerable<DeviceStatus> deviceStatuses, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Task.FromResult(AddStatuses(deviceStatuses, replaceHeld: true) >= 0);
    public Task<int?> PublishRecentDeviceStatusAsync(IEnumerable<DeviceStatus> deviceStatuses, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Task.FromResult<int?>(AddStatuses(deviceStatuses, replaceHeld: false));
    public Task<bool> PublishDeviceEventsAsync(IEnumerable<DeviceEvent> records, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Keep(records);
    public Task<bool> PublishPatientDevicesAsync(IEnumerable<PatientDevice> devices, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Keep(devices);

    /// <summary>Whether the tenant has patient devices and insulins of its own, so it copies none.</summary>
    public bool HasOwnPatientRows { get; set; }

    /// <summary>Whether a publish of patient devices reports that the store failed.</summary>
    public bool FailDevices { get; set; }

    /// <summary>The <c>copiedBefore</c> argument of each publish of patient devices that sent any.</summary>
    public List<IReadOnlyCollection<Guid>> DevicesCopiedBefore { get; } = [];

    /// <summary>Whether a publish of patient insulins reports that the store failed.</summary>
    public bool FailInsulins { get; set; }

    /// <summary>The copied insulins, each under the id <see cref="CopyIdOf"/> gives it.</summary>
    public Dictionary<Guid, PatientInsulin> CopiedInsulins { get; } = [];

    /// <summary>The copied devices, each under the id <see cref="CopyIdOf"/> gives it.</summary>
    public Dictionary<Guid, PatientDevice> CopiedDevices { get; } = [];

    /// <summary>The id of the copy of the row another instance names <paramref name="id"/>.</summary>
    public static Guid CopyIdOf(Guid id)
    {
        var bytes = id.ToByteArray();
        bytes[^1] ^= 0xFF;
        return new Guid(bytes);
    }

    public Task<MirroredRows?> MirrorPatientDevicesAsync(IReadOnlyList<PatientDevice> devices, IReadOnlyCollection<Guid> copiedBefore, string source, CancellationToken cancellationToken = default)
    {
        if (devices.Count > 0)
            DevicesCopiedBefore.Add(copiedBefore);
        return FailDevices && devices.Count > 0 ? Task.FromResult<MirroredRows?>(null) : Mirror(devices, copiedBefore, CopiedDevices, device => device.Id);
    }

    public Task<MirroredRows?> MirrorPatientInsulinsAsync(IReadOnlyList<PatientInsulin> insulins, IReadOnlyCollection<Guid> copiedBefore, string source, CancellationToken cancellationToken = default) =>
        FailInsulins ? Task.FromResult<MirroredRows?>(null) : Mirror(insulins, copiedBefore, CopiedInsulins, insulin => insulin.Id);
    public Task<bool> HasPatientDevicesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(HasOwnPatientRows || CopiedDevices.Count > 0);
    public Task<bool> HasPatientInsulinsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(HasOwnPatientRows || CopiedInsulins.Count > 0);

    private Task<MirroredRows?> Mirror<T>(
        IReadOnlyList<T> rows, IReadOnlyCollection<Guid> copiedBefore, Dictionary<Guid, T> copies, Func<T, Guid> idOf) where T : class
    {
        lock (_gate)
        {
            _offered[typeof(T).Name] = _offered.GetValueOrDefault(typeof(T).Name) + rows.Count;
            if (copiedBefore.Count == 0 && (rows.Count == 0 || HasOwnPatientRows))
                return Task.FromResult<MirroredRows?>(MirroredRows.None);

            foreach (var row in rows)
                copies[CopyIdOf(idOf(row))] = row;
            return Task.FromResult<MirroredRows?>(new MirroredRows(CopyIdOf, copies.Keys.ToHashSet()));
        }
    }

    public Task<IReadOnlyDictionary<string, DateTime>> GetStoredDeviceStatusIdsAsync(string source, DateTime from, DateTime to, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyDictionary<string, DateTime>>(new Dictionary<string, DateTime>());
    public Task<int> DeleteDeviceStatusesAsync(string source, IReadOnlySet<string> ids, CancellationToken cancellationToken = default) => Task.FromResult(0);
    public Task<DateTime?> GetLatestDeviceStatusTimestampAsync(string source, DateTime notAfter, CancellationToken cancellationToken = default) => Task.FromResult<DateTime?>(null);

    public Task<bool> PublishProfilesAsync(IEnumerable<Profile> profiles, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Keep(profiles);
    public Task<bool> PublishFoodAsync(IEnumerable<Food> foods, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Keep(foods);
    public Task<IReadOnlyList<ConnectorFoodEntry>?> PublishConnectorFoodEntriesAsync(IEnumerable<ConnectorFoodEntryImport> entries, string source, WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        Add(entries);
        return Task.FromResult<IReadOnlyList<ConnectorFoodEntry>?>([]);
    }

    /// <summary>Whether the store says that it holds a profile of the source.</summary>
    public bool HoldsProfile { get; set; }

    public Task<bool> HoldsProfileAsync(string source, CancellationToken cancellationToken = default) => Task.FromResult(HoldsProfile);
    public Task<IReadOnlyList<BasalSchedule>> GetStoredBasalSchedulesAsync(string source, IReadOnlyCollection<string> profileNames, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<BasalSchedule>>([]);

    public Task<IReadOnlyDictionary<string, StoredFoodEntry>> GetStoredFoodEntriesAsync(string source, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyDictionary<string, StoredFoodEntry>>(new Dictionary<string, StoredFoodEntry>());
    public Task<IReadOnlyDictionary<string, string?>> GetLinkedCarbIntakesAsync(IReadOnlyCollection<string> externalEntryIds, string source, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyDictionary<string, string?>>(new Dictionary<string, string?>());

    /// <summary>The entries under <paramref name="externalEntryIds"/> by meal name, as an entry has it.</summary>
    public Task<IReadOnlyDictionary<string, string?>> GetTakenFoodEntryIdsAsync(string source, IReadOnlyCollection<string> externalEntryIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<string, string?>>(Stored.Values.OfType<ConnectorFoodEntryImport>()
            .Where(entry => externalEntryIds.Contains(entry.ExternalEntryId))
            .ToDictionary(entry => entry.ExternalEntryId, entry => entry.MealName));

    public Task<IReadOnlyDictionary<string, string>> GetMealNamesAsStoredAsync(IReadOnlyCollection<string> mealNames, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(mealNames.Distinct().ToDictionary(name => name));
    public Task<IReadOnlyList<ConnectorFoodEntry>> GetFoodEntriesByIdAsync(IReadOnlyCollection<string> externalEntryIds, string source, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ConnectorFoodEntry>>([]);
    public Task<IReadOnlyList<string>?> FindMissingConnectorFoodEntriesAsync(IEnumerable<string> presentExternalEntryIds, DateTimeOffset from, DateTimeOffset to, string source, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>?>([]);
    public Task<int?> ReconcileConnectorFoodEntriesAsync(IEnumerable<string> presentExternalEntryIds, DateTimeOffset from, DateTimeOffset to, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Task.FromResult<int?>(0);
    public Task<int> WithdrawConnectorFoodEntriesAsync(string source, IReadOnlySet<string> externalEntryIds, CancellationToken cancellationToken = default) => Remove(key => key.Type == nameof(ConnectorFoodEntryImport) && externalEntryIds.Contains(key.Key));
    public Task<bool> PublishActivityAsync(IEnumerable<Activity> activities, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Keep(activities);
    public Task<int?> PublishRecentActivityAsync(IEnumerable<Activity> activities, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => KeepCounting(activities);
    public Task<IReadOnlyDictionary<string, DateTime>> GetStoredActivityIdsAsync(string source, DateTime from, DateTime to, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyDictionary<string, DateTime>>(new Dictionary<string, DateTime>());
    public Task<int> DeleteActivityAsync(string source, IReadOnlySet<string> ids, CancellationToken cancellationToken = default) => Task.FromResult(0);
    public Task<bool> PublishStateSpansAsync(IEnumerable<StateSpan> stateSpans, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Task.FromResult(Add(stateSpans, replaceHeld: true) >= 0);

    public Task<IReadOnlyDictionary<string, DateTime>> GetOpenStateSpansAsync(string source, StateSpanCategory category, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyDictionary<string, DateTime>>(_stored
                .Where(held => held.Key.Type == nameof(StateSpan)
                    && held.Value is StateSpan { EndTimestamp: null } span && span.Category == category)
                .ToDictionary(held => held.Key.Key, held => ((StateSpan)held.Value).StartTimestamp));
    }

    public Task<int> WithdrawActivitiesAsync(string source, IReadOnlySet<string> ids, CancellationToken cancellationToken = default) => Remove(key => key.Type == nameof(Activity) && ids.Contains(key.Key));
    public Task<int> WithdrawBodyWeightsAsync(string source, IReadOnlySet<string> ids, CancellationToken cancellationToken = default) => Remove(key => key.Type == nameof(BodyWeight) && ids.Contains(key.Key));
    public Task<int> WithdrawStepCountsAsync(string source, IReadOnlySet<string> ids, CancellationToken cancellationToken = default) => Remove(key => key.Type == nameof(StepCount) && ids.Contains(key.Key));
    public Task<int> WithdrawHeartRatesAsync(string source, IReadOnlySet<string> ids, CancellationToken cancellationToken = default) => Remove(key => key.Type == nameof(HeartRate) && ids.Contains(key.Key));
    public Task<int> WithdrawSystemEventsAsync(string source, IReadOnlySet<string> ids, CancellationToken cancellationToken = default) => Remove(key => key.Type == nameof(SystemEvent) && ids.Contains(key.Key));
    public Task<int> WithdrawStateSpansAsync(string source, StateSpanCategory category, IReadOnlySet<string> originalIds, CancellationToken cancellationToken = default) =>
        Remove(key => key.Type == nameof(StateSpan) && originalIds.Contains(key.Key)
            && ((StateSpan)_stored[key]).Category == category);

    public Task<IReadOnlyList<StateSpan>> GetStateSpansKeyedAsync(IReadOnlyCollection<string> originalIds, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<StateSpan>>([.. originalIds
                .Select(id => _stored.GetValueOrDefault((nameof(StateSpan), id)))
                .OfType<StateSpan>()]);
    }

    /// <summary>The original ids of the state spans a person deleted, which the store does not write again.</summary>
    public HashSet<string> DeletedStateSpanKeys { get; } = [];

    public Task<IReadOnlySet<string>> GetTakenStateSpanKeysAsync(IReadOnlyCollection<string> originalIds, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlySet<string>>(originalIds
                .Where(id => DeletedStateSpanKeys.Contains(id) || _stored.ContainsKey((nameof(StateSpan), id)))
                .ToHashSet());
    }
    public Task<bool> PublishProfileActivationsAsync(IEnumerable<ProfileActivation> activations, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Keep(activations);
    public Task<bool> PublishSystemEventsAsync(IEnumerable<SystemEvent> systemEvents, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Keep(systemEvents);
    public Task<bool> PublishNotesAsync(IEnumerable<Note> records, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Keep(records);
    public Task<bool> PublishBodyWeightsAsync(IEnumerable<BodyWeight> records, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Keep(records);
    public Task<bool> PublishStepCountsAsync(IEnumerable<StepCount> records, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Keep(records);
    public Task<bool> PublishHeartRatesAsync(IEnumerable<HeartRate> records, string source, WriteOrigin origin, CancellationToken cancellationToken = default) => Keep(records);
    public Task<bool> PublishSleepSessionsAsync(IEnumerable<SleepSession> records, string source, CancellationToken cancellationToken = default) => Keep(records);
    public Task<DateTime?> GetLatestActivityTimestampAsync(string source, DateTime notAfter, CancellationToken cancellationToken = default) => Task.FromResult<DateTime?>(null);
    public Task<DateTime?> GetLatestStateSpanTimestampAsync(string source, DateTime notAfter, CancellationToken cancellationToken = default) => Task.FromResult(StateSpanWatermark <= notAfter ? StateSpanWatermark : null);
}
