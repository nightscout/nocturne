using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository for <see cref="UploaderSnapshot"/> records that capture the state reported by an uploader
/// application (e.g., xDrip+, Nightscout Uploader) at a point in time.
/// </summary>
/// <remarks>
/// Uploader snapshots include battery level, network status, and version information reported by
/// the phone or device running the CGM uploader. They are distinct from <see cref="PumpSnapshot"/>
/// records, which capture pump hardware state.
/// </remarks>
/// <seealso cref="UploaderSnapshot"/>
/// <seealso cref="IPumpSnapshotRepository"/>
/// <seealso cref="IV4Repository{T}"/>
public interface IUploaderSnapshotRepository : ILegacyKeyedRepository<UploaderSnapshot>
{
    /// <inheritdoc cref="IV4Repository{T}.GetAsync"/>
    new Task<IEnumerable<UploaderSnapshot>> GetAsync(DateTime? from, DateTime? to, string? device, string? source, int limit = 100, int offset = 0, bool descending = true, CancellationToken ct = default);

    /// <summary>Retrieve <see cref="UploaderSnapshot"/> records matching any of the given correlation IDs.</summary>
    Task<IEnumerable<UploaderSnapshot>> GetByCorrelationIdsAsync(IEnumerable<Guid> correlationIds, CancellationToken ct = default);

    /// <summary>
    /// Returns the timestamp of the most recent <see cref="UploaderSnapshot"/> for the current
    /// tenant, optionally scoped to a single connector data source, or <c>null</c> if none is at or
    /// before <paramref name="notAfter"/>.
    /// When <paramref name="source"/> is non-null, only snapshots with a matching
    /// <c>DataSource</c> are considered.
    /// </summary>
    /// <param name="source">Optional connector data source filter.</param>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="ct">Cancels the read.</param>
    Task<DateTime?> GetLatestTimestampAsync(string? source, DateTime notAfter, CancellationToken ct = default);

    /// <summary>
    /// Returns the <see cref="UploaderSnapshot"/> representing the weakest uploader for the
    /// current tenant — i.e. the row with the lowest <see cref="UploaderSnapshot.Battery"/>
    /// among the most recent telemetry — or <c>null</c> if none exists.
    /// When <paramref name="asOf"/> is given, only snapshots with <c>Timestamp &lt;= asOf</c> count.
    /// </summary>
    /// <remarks>
    /// When multiple uploaders report telemetry, returns the one with the lowest battery so
    /// alerts reflect the weakest device. Rows with <c>Battery = null</c> sort last; ties
    /// break by most-recent <c>Timestamp</c>.
    /// </remarks>
    Task<UploaderSnapshot?> GetLatestAsync(DateTime? asOf, CancellationToken ct = default);

    /// <summary>
    /// Returns the newest <see cref="UploaderSnapshot"/> at or after <paramref name="from"/> that Nightscout
    /// holds with an <c>uploader</c> object, or <c>null</c> if none is: one whose legacy status carried the
    /// object (<see cref="UploaderSnapshot.HasUploaderBlock"/>) or a top-level <c>uploaderBattery</c>, which
    /// Nightscout 15.0.9 turns into the object when it loads the status (<c>lib/data/dataloader.js</c>).
    /// Of a status with both, Nightscout takes <c>uploaderBattery</c>; the snapshot holds <c>uploader.battery</c>.
    /// </summary>
    Task<UploaderSnapshot?> GetLatestWithUploaderAsync(DateTime from, CancellationToken ct = default);

    /// <summary>
    /// Returns the most recent <see cref="UploaderSnapshot"/> of one <see cref="UploaderSnapshot.Type"/>,
    /// however old, or <c>null</c> if none exists. When <paramref name="asOf"/> is given, only snapshots with
    /// <c>Timestamp &lt;= asOf</c> count.
    /// </summary>
    Task<UploaderSnapshot?> GetLatestOfTypeAsync(string type, DateTime? asOf, CancellationToken ct = default);

    /// <summary>
    /// Returns the newest <see cref="UploaderSnapshot"/> about the uploading device itself, however old, or
    /// <c>null</c> if none is at or before <paramref name="notAfter"/>. A transmitter's status
    /// (<see cref="TransmitterStatus.UploaderType"/>) is left out.
    /// </summary>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="ct">Cancels the read.</param>
    Task<UploaderSnapshot?> GetNewestOfDeviceAsync(DateTime notAfter, CancellationToken ct = default);
}
