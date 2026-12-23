using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.V4;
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
    private readonly IApsSnapshotRepository _apsSnapshotRepository;
    private readonly IPatientDeviceRepository _patientDeviceRepository;
    private readonly IPumpSnapshotRepository _pumpSnapshotRepository;
    private readonly IUploaderSnapshotRepository _uploaderSnapshotRepository;
    private readonly ITreatmentService _treatments;

    public DevicePublisher(
        IDeviceStatusService deviceStatuses,
        IDeviceEventRepository deviceEventRepository,
        IPatientDeviceStamper patientDeviceStamper,
        IAuditContext auditContext,
        IApsSnapshotRepository apsSnapshotRepository,
        IPatientDeviceRepository patientDeviceRepository,
        IPumpSnapshotRepository pumpSnapshotRepository,
        IUploaderSnapshotRepository uploaderSnapshotRepository,
        ITreatmentService treatments,
        PublishSkipTally skips,
        ITenantAccessor tenantAccessor,
        IDocumentProcessingService processing,
        ILogger<DevicePublisher> logger)
        : base(auditContext, skips, tenantAccessor, processing, logger)
    {
        _deviceStatuses = deviceStatuses ?? throw new ArgumentNullException(nameof(deviceStatuses));
        _deviceEventRepository = deviceEventRepository ?? throw new ArgumentNullException(nameof(deviceEventRepository));
        _patientDeviceStamper = patientDeviceStamper ?? throw new ArgumentNullException(nameof(patientDeviceStamper));
        _apsSnapshotRepository = apsSnapshotRepository ?? throw new ArgumentNullException(nameof(apsSnapshotRepository));
        _patientDeviceRepository = patientDeviceRepository ?? throw new ArgumentNullException(nameof(patientDeviceRepository));
        _pumpSnapshotRepository = pumpSnapshotRepository ?? throw new ArgumentNullException(nameof(pumpSnapshotRepository));
        _uploaderSnapshotRepository = uploaderSnapshotRepository ?? throw new ArgumentNullException(nameof(uploaderSnapshotRepository));
        _treatments = treatments ?? throw new ArgumentNullException(nameof(treatments));
    }

    public async Task<bool> PublishPatientDevicesAsync(
        IEnumerable<PatientDevice> devices,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        try
        {
            var list = devices.ToList();
            if (list.Count == 0) return true;

            Purify(list);

            using (PushSystemAudit())
            {
                foreach (var device in list)
                {
                    // Upsert on the connector's deterministic Id so re-syncs update the same row.
                    var existing = await _patientDeviceRepository.GetByIdAsync(device.Id, cancellationToken);
                    if (existing != null)
                        await _patientDeviceRepository.UpdateAsync(device.Id, device, origin, cancellationToken);
                    else
                        await _patientDeviceRepository.CreateAsync(device, origin, cancellationToken);
                }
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

    public async Task<bool> PublishDeviceStatusAsync(
        IEnumerable<DeviceStatus> deviceStatuses,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        try
        {
            using var publish = UpstreamFingerprintScope.OpenUnfingerprinted();
            var written = await _deviceStatuses.CreateDeviceStatusesAsync(
                [.. deviceStatuses], source, origin, cancellationToken);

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
    /// <remarks>A device status decomposes into APS, pump and uploader snapshots. One that yields none
    /// is never held, so it is skipped rather than re-decomposed on every sync.</remarks>
    public Task<int?> PublishRecentDeviceStatusAsync(
        IEnumerable<DeviceStatus> deviceStatuses,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
        => PublishUnheldAsync(
            deviceStatuses.Where(_deviceStatuses.HasLegacyKeyedSnapshot),
            unheld => PublishDeviceStatusAsync(unheld, source, origin, cancellationToken),
            source,
            ids => HeldAsync(_apsSnapshotRepository, ids, cancellationToken),
            ids => HeldAsync(_pumpSnapshotRepository, ids, cancellationToken),
            ids => HeldAsync(_uploaderSnapshotRepository, ids, cancellationToken));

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
