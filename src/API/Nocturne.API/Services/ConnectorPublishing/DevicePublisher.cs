using Nocturne.API.Services.Realtime;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Logging;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.ConnectorPublishing;

/// <summary>
/// Publishes device status and device event data received from connectors into
/// the Nocturne domain via <see cref="IDeviceStatusService"/> and <see cref="IDeviceEventRepository"/>.
/// </summary>
/// <seealso cref="IDevicePublisher"/>
internal sealed class DevicePublisher : ConnectorPublisherBase, IDevicePublisher
{
    private readonly IDeviceStatusService _deviceStatuses;
    private readonly IDeviceEventRepository _deviceEventRepository;
    private readonly IPatientDeviceStamper _patientDeviceStamper;
    private readonly IPatientDeviceHistory _patientDeviceHistory;
    private readonly IPrimaryCgm _primaryCgm;
    private readonly IApsSnapshotRepository _apsSnapshotRepository;
    private readonly IPatientDeviceRepository _patientDeviceRepository;
    private readonly IPumpSnapshotRepository _pumpSnapshotRepository;
    private readonly IUploaderSnapshotRepository _uploaderSnapshotRepository;
    private readonly ITreatmentService _treatments;
    private readonly IDecomposedDeviceStatusKeys _statusKeys;
    private readonly TimeProvider _time;
    private readonly IConnectorStateStore _connectorState;

    public DevicePublisher(
        IDeviceStatusService deviceStatuses,
        IDeviceEventRepository deviceEventRepository,
        IPatientDeviceStamper patientDeviceStamper,
        IPatientDeviceHistory patientDeviceHistory,
        IPrimaryCgm primaryCgm,
        IAuditContext auditContext,
        IApsSnapshotRepository apsSnapshotRepository,
        IPatientDeviceRepository patientDeviceRepository,
        IPumpSnapshotRepository pumpSnapshotRepository,
        IUploaderSnapshotRepository uploaderSnapshotRepository,
        ITreatmentService treatments,
        IDecomposedDeviceStatusKeys statusKeys,
        TimeProvider time,
        IConnectorStateStore connectorState,
        PublishSkipTally skips,
        ITenantAccessor tenantAccessor,
        IDocumentProcessingService processing,
        ILogger<DevicePublisher> logger,
        IRejectedUploadRecorder? rejected = null,
        TreatmentTelling? telling = null)
        : base(auditContext, skips, tenantAccessor, processing, logger, rejected, telling)
    {
        _deviceStatuses = deviceStatuses ?? throw new ArgumentNullException(nameof(deviceStatuses));
        _deviceEventRepository = deviceEventRepository ?? throw new ArgumentNullException(nameof(deviceEventRepository));
        _patientDeviceStamper = patientDeviceStamper ?? throw new ArgumentNullException(nameof(patientDeviceStamper));
        _patientDeviceHistory = patientDeviceHistory ?? throw new ArgumentNullException(nameof(patientDeviceHistory));
        _primaryCgm = primaryCgm ?? throw new ArgumentNullException(nameof(primaryCgm));
        _apsSnapshotRepository = apsSnapshotRepository ?? throw new ArgumentNullException(nameof(apsSnapshotRepository));
        _patientDeviceRepository = patientDeviceRepository ?? throw new ArgumentNullException(nameof(patientDeviceRepository));
        _pumpSnapshotRepository = pumpSnapshotRepository ?? throw new ArgumentNullException(nameof(pumpSnapshotRepository));
        _uploaderSnapshotRepository = uploaderSnapshotRepository ?? throw new ArgumentNullException(nameof(uploaderSnapshotRepository));
        _treatments = treatments ?? throw new ArgumentNullException(nameof(treatments));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _connectorState = connectorState ?? throw new ArgumentNullException(nameof(connectorState));
        _statusKeys = statusKeys ?? throw new ArgumentNullException(nameof(statusKeys));
    }

    /// <summary>The vendor state key of the stored devices whose records were not all given to them.</summary>
    internal const string UnfinishedDevicesKey = "unfinishedDevices";

    /// <remarks>
    /// A device a person deleted stays deleted. A stored one keeps what the connector has no value for
    /// (<see cref="WithStoredValues"/>). A connector can send its devices after the records they explain, so a new or
    /// changed one is given those (<see cref="IPatientDeviceHistory.ExplainAsync"/>). Once a device is stored, the next
    /// publish sees no change in it, so those devices are listed under <see cref="UnfinishedDevicesKey"/> before the
    /// first is stored. The publish fails while one is left, so the connector sends them again, and the next one goes
    /// through the listed ones as if they were new. A device that is neither new nor changed is not listed: its old
    /// records stay as they are.
    /// </remarks>
    public async Task<bool> PublishPatientDevicesAsync(
        IEnumerable<PatientDevice> devices,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        try
        {
            var list = devices.ToList();
            if (list.Count == 0) return true;
            foreach (var device in list)
                device.Id = await _patientDeviceRepository.StoredIdAsync(device.Id, cancellationToken);

            Purify(list);

            var skippedDeleted = 0;
            using (PushSystemAudit())
            {
                var unfinished = await UnfinishedDevicesAsync(source, cancellationToken);
                var listed = unfinished.Union(await ToExplainAsync(list, cancellationToken)).ToList();
                if (listed.Count > unfinished.Count)
                    await ListUnfinishedDevicesAsync(source, listed, cancellationToken);

                List<(PatientDevice? Previous, PatientDevice Current)> written = [];
                foreach (var device in list)
                {
                    // Upsert on the connector's deterministic Id so re-syncs update the same row.
                    var existing = await _patientDeviceRepository.GetByIdAsync(device.Id, cancellationToken);
                    if (existing is null && await _patientDeviceRepository.IsDeletedAsync(device.Id, cancellationToken))
                        skippedDeleted++;
                    else
                        await WriteRefusingAsync(device, source, async () => written.Add((
                            unfinished.Contains(device.Id) ? null : existing,
                            existing is null
                                ? await _patientDeviceRepository.CreateAsync(device, origin, cancellationToken)
                                : await _patientDeviceRepository.UpdateAsync(
                                    device.Id, WithStoredValues(device, existing), origin, cancellationToken))));
                }

                foreach (var id in unfinished.Except(list.Select(device => device.Id)))
                {
                    if (await _patientDeviceRepository.GetByIdAsync(id, cancellationToken) is { } earlier)
                        written.Add((null, earlier));
                }

                // Nothing of a refused or deleted one was stored, so there is nothing to finish.
                var stored = listed.Intersect(written.Select(device => device.Current.Id)).ToList();
                if (stored.Count < listed.Count)
                    await ListUnfinishedDevicesAsync(source, stored, cancellationToken);

                Logger.LogSkippedDeleted(nameof(PatientDevice), skippedDeleted);
                RecordSkippedDeleted(skippedDeleted);

                var left = await UnexplainedAsync(written, source, cancellationToken);
                if (left.Count != stored.Count)
                    await ListUnfinishedDevicesAsync(source, left, cancellationToken);
                if (left.Count > 0)
                    return false;
            }

            Logger.LogDebug("Published {Count} PatientDevice records for {Source}", list.Count, source);
            return true;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            Logger.LogError(ex, "Failed to publish PatientDevice records for {Source}", source);
            return false;
        }
    }

    /// <summary>The ids of <paramref name="sent"/> whose publish changes which records a device explains.</summary>
    private async Task<List<Guid>> ToExplainAsync(IEnumerable<PatientDevice> sent, CancellationToken ct)
    {
        var ids = new List<Guid>();
        foreach (var device in sent)
        {
            if (await _patientDeviceRepository.GetByIdAsync(device.Id, ct) is { } stored
                    ? PatientDeviceHistory.ChangesWhatItExplains(stored, WithStoredValues(device, stored))
                    : !await _patientDeviceRepository.IsDeletedAsync(device.Id, ct))
                ids.Add(device.Id);
        }

        return ids;
    }

    private async Task<HashSet<Guid>> UnfinishedDevicesAsync(string source, CancellationToken ct) =>
        await _connectorState.VendorAsync(source, UnfinishedDevicesKey, ct) is JsonArray ids
            ? [.. ids.Select(id => Guid.TryParse(id?.ToString(), out var parsed) ? parsed : Guid.Empty).Where(id => id != Guid.Empty)]
            : [];

    private Task ListUnfinishedDevicesAsync(string source, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        _connectorState.SetVendorAsync(
            source, UnfinishedDevicesKey, ids.Count == 0 ? null : JsonSerializer.SerializeToNode(ids), ct);

    /// <summary>
    /// <paramref name="sent"/> with the value of <paramref name="stored"/> in every field the connector has none for.
    /// An update writes every field, since a person's edit can empty one, and a connector's never does. The catalog
    /// entry is always the stored one: a connector gives one only to a device it adds, since a person can have chosen
    /// another, and one given later would redo the history of a device that is stored already.
    /// </summary>
    private static PatientDevice WithStoredValues(PatientDevice sent, PatientDevice stored) => new()
    {
        Id = sent.Id,
        DeviceCategory = sent.DeviceCategory,
        Manufacturer = string.IsNullOrWhiteSpace(sent.Manufacturer) ? stored.Manufacturer : sent.Manufacturer,
        Model = string.IsNullOrWhiteSpace(sent.Model) ? stored.Model : sent.Model,
        CatalogId = stored.CatalogId,
        AidAlgorithm = sent.AidAlgorithm ?? stored.AidAlgorithm,
        SerialNumber = sent.SerialNumber ?? stored.SerialNumber,
        DeviceId = sent.DeviceId ?? stored.DeviceId,
        StartDate = sent.StartDate ?? stored.StartDate,
        EndDate = sent.EndDate ?? stored.EndDate,
        IsCurrent = sent.IsCurrent,
        Rank = sent.Rank ?? stored.Rank,
        Notes = sent.Notes ?? stored.Notes,
        CreatedAt = stored.CreatedAt,
        ModifiedAt = sent.ModifiedAt,
    };

    /// <inheritdoc />
    /// <remarks>
    /// The rows are stored before the records they explain are given to them, so a publish that fails between the two
    /// leaves nothing for the next one to compare: a device it names as new or as unfinished is gone through again.
    /// </remarks>
    public async Task<MirroredRows?> MirrorPatientDevicesAsync(
        IReadOnlyList<PatientDevice> devices,
        IReadOnlyCollection<Guid> copiedBefore,
        IReadOnlyCollection<Guid> unfinished,
        string source,
        CancellationToken cancellationToken = default)
    {
        try
        {
            Purify(devices);
            using (PushSystemAudit())
            {
                var mirrored = await _patientDeviceRepository.MirrorAsync(devices, copiedBefore, cancellationToken);
                RecordSkippedDeleted(mirrored.SkippedDeleted);
                foreach (var copy in mirrored.Written.Select(written => written.Current).Where(copy => copy.DeviceId is null))
                {
                    if (await _patientDeviceHistory.ResolveDeviceIdAsync(copy, LastUsed(copy), cancellationToken) is not { } deviceId)
                        continue;
                    copy.DeviceId = deviceId;
                    await _patientDeviceRepository.UpdateAsync(copy.Id, copy, WriteOrigin.Backfill, cancellationToken);
                }

                // After the updates above, which write the rank a copy was sent with.
                await _primaryCgm.KeepFirstAsync(WriteOrigin.Backfill, cancellationToken);

                await ExplainAsync(
                    mirrored.Written.Select(written => (
                        copiedBefore.Contains(written.SourceId) && !unfinished.Contains(written.SourceId) ? written.Previous : null,
                        written.Current)),
                    cancellationToken);
                return mirrored.Rows;
            }
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            LogPublishFailure(ex, devices, source);
            return null;
        }
    }

    /// <summary>
    /// Gives each written device the records it explains. Called once all are stored: a record that two of them could
    /// have sent is given to neither.
    /// </summary>
    private async Task ExplainAsync(IEnumerable<(PatientDevice? Previous, PatientDevice Current)> written, CancellationToken ct)
    {
        foreach (var (previous, current) in written)
            await _patientDeviceHistory.ExplainAsync(previous, current, ct);
    }

    /// <summary>
    /// <see cref="ExplainAsync"/>, where one device that fails does not keep the ones after it from their records.
    /// </summary>
    /// <returns>The ids of those that are not finished.</returns>
    private async Task<IReadOnlyCollection<Guid>> UnexplainedAsync(
        IEnumerable<(PatientDevice? Previous, PatientDevice Current)> written, string source, CancellationToken ct)
    {
        var left = new HashSet<Guid>();
        foreach (var (previous, current) in written)
        {
            try
            {
                if (await _patientDeviceHistory.ExplainAsync(previous, current, ct))
                    continue;
            }
            catch (Exception ex) when (StoreFailure.Is(ex))
            {
                Logger.LogError(ex, "Failed to give device {DeviceId} from {Source} its records", current.Id, source);
            }

            left.Add(current.Id);
        }

        return left;
    }

    /// <inheritdoc />
    public async Task<bool> HasPatientDevicesAsync(CancellationToken cancellationToken = default) =>
        (await _patientDeviceRepository.GetAllAsync(cancellationToken)).Any();

    /// <summary>The end of a device no longer used, or now, so a device that ended long ago is not one seen today.</summary>
    private DateTimeOffset LastUsed(PatientDevice device)
    {
        var now = _time.GetUtcNow();
        var end = device.EndDate is { } date ? new DateTimeOffset(date, TimeOnly.MinValue, TimeSpan.Zero) : now;
        return end < now ? end : now;
    }

    /// <remarks>
    /// Each snapshot carries the fingerprint of the status it came from (<see cref="UpstreamFingerprintScope"/>),
    /// which <see cref="PublishRecentDeviceStatusAsync"/> compares against.
    /// </remarks>
    public Task<bool> PublishDeviceStatusAsync(
        IEnumerable<DeviceStatus> deviceStatuses,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        var list = deviceStatuses.ToList();
        return CreateAsync(list, FingerprintsOf(list, source, _ => null, FingerprintOf), source, origin, cancellationToken);
    }

    private async Task<bool> CreateAsync(
        List<DeviceStatus> list, IReadOnlyDictionary<(string? Source, string LegacyId), string?> fingerprints,
        string source, WriteOrigin origin, CancellationToken cancellationToken)
    {
        try
        {
            using var publish = UpstreamFingerprintScope.Open(fingerprints);
            using var telling = TellAsASync();
            var written = await _deviceStatuses.CreateDeviceStatusesAsync(list, source, origin, cancellationToken);

            Logger.LogSkippedDeleted(nameof(DeviceStatus), written.SkippedDeleted);
            RecordSkippedDeleted(written.SkippedDeleted);
            RecordRefused(written.Rejected.Count);
            return true;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            Logger.LogError(ex, "Failed to publish device status for {Source}", source);
            return false;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// A device status decomposes into APS, pump and uploader snapshots. One that yields none
    /// carries no fingerprint to compare, so it is skipped rather than re-decomposed on every sync. One the source changed replaces the
    /// stored status whole (<see cref="IDeviceStatusService.RewriteFromUpstreamAsync"/>), so a section it no longer
    /// has is removed, which a create would leave. One the source marked invalid goes the way of a create, which
    /// deletes it.
    /// </remarks>
    public async Task<int?> PublishRecentDeviceStatusAsync(
        IEnumerable<DeviceStatus> deviceStatuses,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        var candidates = deviceStatuses
            .Where(s => s.Id is { Length: > 0 } && _deviceStatuses.HasLegacyKeyedSnapshot(s))
            .ToList();
        if (candidates.Count == 0)
            return 0;

        var unheld = new HashSet<DeviceStatus>(ReferenceEqualityComparer.Instance);
        List<DeviceStatus> selected;
        try
        {
            using (PushSystemAudit())
                selected = await SelectByFingerprintAsync(
                    _statusKeys, source, candidates, new Dictionary<DeviceStatus, PulledCopy>(), [],
                    FingerprintOf,
                    (status, held) => (status.UpstreamIdentifier is not { Length: > 0 } identifier || !held.Contains(identifier))
                        && unheld.Add(status),
                    alwaysWrite: status => status.IsValid == false,
                    cancellationToken);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            Logger.LogError(ex, "Failed to compare recent device statuses with what is stored for {Source}", source);
            return null;
        }

        var byCreate = selected.ToLookup(s => unheld.Contains(s) || s.IsValid == false);
        if (byCreate[true].Any() && !await CreateLateAsync([.. byCreate[true]], source, origin, cancellationToken))
            return null;
        if (byCreate[false].Any() && !await RewriteAsync([.. byCreate[false]], source, origin, cancellationToken))
            return null;

        return selected.Count;
    }

    /// <summary>
    /// Creates <paramref name="late"/> in one batch, stamped with their fingerprints once all of it is written
    /// (<see cref="IDecomposedDeviceStatusKeys.WriteUnderWay"/>).
    /// </summary>
    private async Task<bool> CreateLateAsync(
        List<DeviceStatus> late, string source, WriteOrigin origin, CancellationToken cancellationToken)
    {
        // Before the write, which can change the ids of the documents.
        var fingerprints = late.GroupBy(s => s.Id!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => FingerprintOf(g.Last()), StringComparer.Ordinal);
        var underWay = FingerprintsOf(late, source, _ => null, _ => IDecomposedDeviceStatusKeys.WriteUnderWay);
        if (!await CreateAsync(late, underWay, source, origin, cancellationToken))
            return false;

        try
        {
            await _statusKeys.FinishWriteAsync(source, fingerprints, cancellationToken);
            return true;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            LogPublishFailure(ex, late, source);
            return false;
        }
    }

    /// <summary>
    /// Rewrites each status of <paramref name="changed"/>, stamped with its fingerprint once all of it is written
    /// (<see cref="IDecomposedDeviceStatusKeys.WriteUnderWay"/>).
    /// </summary>
    private async Task<bool> RewriteAsync(
        IReadOnlyList<DeviceStatus> changed, string source, WriteOrigin origin, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var status in changed)
            {
                var (id, fingerprint) = (status.Id!, FingerprintOf(status));
                using (PushSystemAudit())
                using (UpstreamFingerprintScope.Open(new Dictionary<(string? Source, string LegacyId), string?>
                {
                    [(source, id)] = IDecomposedDeviceStatusKeys.WriteUnderWay,
                }))
                {
                    try
                    {
                        await _deviceStatuses.RewriteFromUpstreamAsync([status], origin, cancellationToken);
                    }
                    catch (InputRefusedException)
                    {
                        // Refused before a row was marked as being written, so there is no mark to replace.
                        RecordRefused(1);
                        continue;
                    }
                }

                await _statusKeys.FinishWriteAsync(
                    source, new Dictionary<string, string> { [id] = fingerprint }, cancellationToken);
            }

            return true;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            LogPublishFailure(ex, changed, source);
            return false;
        }
    }

    /// <summary>The fields Nightscout, not the uploader, keeps in a document, and the mark of a deleted one.</summary>
    private static readonly string[] ServerFields =
        ["_id", "identifier", "srvCreated", "srvModified", "subject", "modifiedBy", "isReadOnly", "isValid"];

    /// <summary>
    /// The <see cref="DecomposerBase.Fingerprint"/> of an upstream status as the source serves it, less
    /// <see cref="ServerFields"/>. The whole document is hashed, its fields in name order and without those that are
    /// null, so most fields that move from the extension data to a property of their own keep the fingerprint. One that
    /// then reads otherwise (<c>100.0</c> as <c>100</c>) writes the statuses of the window again once.
    /// </summary>
    internal static string UpstreamFingerprint(DeviceStatus ds)
    {
        var document = JsonSerializer.SerializeToNode(ds)!.AsObject();
        foreach (var field in ServerFields)
            document.Remove(field);
        return DecomposerBase.Fingerprint([Ordered(document)]);

        static JsonNode? Ordered(JsonNode? node) => node switch
        {
            JsonObject fields => new JsonObject(fields.Where(f => f.Value is not null)
                .OrderBy(f => f.Key, StringComparer.Ordinal)
                .Select(f => KeyValuePair.Create(f.Key, Ordered(f.Value)))),
            JsonArray items => new JsonArray([.. items.Select(Ordered)]),
            _ => node?.DeepClone(),
        };
    }

    private readonly ConditionalWeakTable<DeviceStatus, string> _fingerprints = new();

    /// <summary>
    /// The fingerprint of <paramref name="status"/> as it was first handed over: a write changes the document in place,
    /// and a connector hands it over again when the page it was in was refused.
    /// </summary>
    private string FingerprintOf(DeviceStatus status) =>
        _fingerprints.GetValue(status, UpstreamFingerprint);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, DateTime>> GetStoredDeviceStatusIdsAsync(
        string source, DateTime from, DateTime to, CancellationToken cancellationToken = default)
        => _statusKeys.GetStoredFromSourceAsync(source, from, to, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// A status goes whole, with its extras and the override it opened, as a delete by id takes it
    /// (<see cref="IDeviceStatusService.DeleteDeviceStatusHereAsync"/>).
    /// </remarks>
    public async Task<int> DeleteDeviceStatusesAsync(
        string source, IReadOnlySet<string> ids, CancellationToken cancellationToken = default)
    {
        var stored = (await _statusKeys.GetFingerprintsFromSourceAsync(source, ids, cancellationToken)).Keys;
        var deleted = 0;
        using (PushSystemAudit())
        {
            foreach (var id in stored)
            {
                if (await _deviceStatuses.DeleteDeviceStatusHereAsync(id, cancellationToken))
                    deleted++;
            }
        }

        return deleted;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The suspends and resumes fold in the order the connector sent them, which is what orders two of one instant: a
    /// pump that resumed in the second it suspended would otherwise read as suspended still.
    /// </remarks>
    public Task<bool> PublishDeviceEventsAsync(
        IEnumerable<DeviceEvent> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        var sent = records.ToList();
        return PublishAsync(
            sent, _deviceEventRepository, source, origin, cancellationToken,
            beforeWrite: async recordList =>
            {
                await _patientDeviceStamper.StampDeviceEventsAsync(recordList, source, cancellationToken);
                await _treatments.MovePumpSuspensionsAsync(recordList, origin, cancellationToken);
            },
            afterWrite: written =>
            {
                var order = sent.Select((e, index) => (Id: LegacyIdCase.Stored(e.LegacyId), index)).Where(e => e.Id is not null)
                    .DistinctBy(e => e.Id).ToDictionary(e => e.Id!, e => e.index, StringComparer.Ordinal);
                return _treatments.FoldPumpSuspensionsAsync(
                    [.. written.OrderBy(e => LegacyIdCase.Stored(e.LegacyId) is { } id ? order.GetValueOrDefault(id, int.MaxValue) : int.MaxValue)],
                    origin, cancellationToken);
            });
    }

    public Task<bool> RedateDeviceEventsAsync(
        IEnumerable<DeviceEvent> records, string source, CancellationToken cancellationToken = default)
        => RedateAsync(records, _deviceEventRepository, source, StoredRedate.Record, cancellationToken,
            beforeWrite: (moved, ct) => _treatments.MovePumpSuspensionsAsync(moved, WriteOrigin.Backfill, ct));

    public Task<bool> RedatePumpSnapshotsAsync(
        IEnumerable<PumpSnapshot> records, string source, CancellationToken cancellationToken = default)
        => RedateAsync(records, _pumpSnapshotRepository, source, StoredRedate.Snapshot, cancellationToken);

    /// <inheritdoc cref="ConnectorPublisherBase.LatestTimestampAsync" />
    /// <remarks>A device-status sync stores APS, pump, and uploader snapshots.</remarks>
    public Task<DateTime?> GetLatestDeviceStatusTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default)
        => LatestTimestampAsync(
            () => _apsSnapshotRepository.GetLatestTimestampAsync(source, notAfter, cancellationToken),
            () => _pumpSnapshotRepository.GetLatestTimestampAsync(source, notAfter, cancellationToken),
            () => _uploaderSnapshotRepository.GetLatestTimestampAsync(source, notAfter, cancellationToken));
}
