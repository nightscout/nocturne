using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Connectors.Core.Interfaces;

public interface IDevicePublisher
{
    Task<bool> PublishDeviceStatusAsync(
        IEnumerable<DeviceStatus> deviceStatuses,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes the device statuses a source may already have delivered that nothing stored holds yet
    /// under their id, and writes again those this source holds and has changed since they were written. A held
    /// status that did not change is left as it is stored, and one the user deleted does not come back.
    /// </summary>
    /// <returns>How many were written, or null when the write failed.</returns>
    Task<int?> PublishRecentDeviceStatusAsync(
        IEnumerable<DeviceStatus> deviceStatuses,
        string source,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The ids of the device statuses <paramref name="source"/> has stored with a time in
    /// [<paramref name="from"/>, <paramref name="to"/>], each with that time.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTime>> GetStoredDeviceStatusIdsAsync(
        string source,
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the device statuses <paramref name="source"/> stored under <paramref name="ids"/>, as the system,
    /// so one the source serves again is stored again.
    /// </summary>
    /// <returns>How many were deleted.</returns>
    Task<int> DeleteDeviceStatusesAsync(
        string source,
        IReadOnlySet<string> ids,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds the configuration in <paramref name="document"/>, the <c>aaps</c> settings document of a followed site, to the
    /// history of what the person's AID app ran. The document itself is not stored.
    /// </summary>
    /// <returns>Whether the history took it, or there was no configuration in it.</returns>
    Task<bool> RecordAidConfigurationAsync(Settings document, string source, CancellationToken cancellationToken = default);

    Task<bool> PublishDeviceEventsAsync(
        IEnumerable<DeviceEvent> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves each live device event of <paramref name="source"/> that a record names by legacy id to the
    /// record's time, where they differ. It only updates rows: for a source whose stored times it now
    /// reads otherwise, which a publish never overwrites.
    /// </summary>
    /// <returns>Whether the store took the moves.</returns>
    Task<bool> RedateDeviceEventsAsync(
        IEnumerable<DeviceEvent> records,
        string source,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// As <see cref="RedateDeviceEventsAsync"/>, for pump snapshots, which move to the time and the offset
    /// of the record and take its pump clock.
    /// </summary>
    /// <returns>Whether the store took the moves.</returns>
    Task<bool> RedatePumpSnapshotsAsync(
        IEnumerable<PumpSnapshot> records,
        string source,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Upserts the patient's hardware inventory (pumps, CGMs) as <see cref="PatientDevice"/> records,
    /// keyed by the deterministic <see cref="PatientDevice.Id"/> so re-syncs update in place rather
    /// than duplicating. Each is given the id the tenant stores it under
    /// (<see cref="Nocturne.Core.Contracts.V4.Repositories.IPatientDeviceRepository.StoredIdAsync"/>).
    /// </summary>
    Task<bool> PublishPatientDevicesAsync(
        IEnumerable<PatientDevice> devices,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// Copies every patient device of an instance this tenant mirrors
    /// (<see cref="Nocturne.Core.Contracts.V4.Repositories.IPatientDeviceRepository.MirrorAsync"/>) and gives the
    /// records already stored to the devices that now explain them.
    /// </summary>
    /// <param name="devices">The devices in priority order, each with the id it has on that instance.</param>
    /// <param name="copiedBefore">The ids an earlier publish copied.</param>
    /// <param name="source">The connector data source.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>What the tenant holds now, or null when the store failed.</returns>
    Task<MirroredRows?> MirrorPatientDevicesAsync(
        IReadOnlyList<PatientDevice> devices,
        IReadOnlyCollection<Guid> copiedBefore,
        string source,
        CancellationToken cancellationToken = default);

    /// <summary>Whether the tenant has any patient device.</summary>
    Task<bool> HasPatientDevicesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the timestamp of the most recent device-status record for the current tenant,
    /// used by connectors to resume catch-up from where they left off, or <c>null</c> if none is at
    /// or before <paramref name="notAfter"/>.
    /// </summary>
    /// <param name="source">The connector data source the records were written under.</param>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<DateTime?> GetLatestDeviceStatusTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default);
}
