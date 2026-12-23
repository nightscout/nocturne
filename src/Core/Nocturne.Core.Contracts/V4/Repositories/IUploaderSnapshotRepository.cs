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
    /// <summary>Retrieve a page of <see cref="UploaderSnapshot"/> records filtered by time range, device, and source.</summary>
    /// <param name="from">Inclusive start of the time window, or <c>null</c> for no lower bound.</param>
    /// <param name="to">Inclusive end of the time window, or <c>null</c> for no upper bound.</param>
    /// <param name="device">Optional device identifier filter.</param>
    /// <param name="source">Optional data source filter.</param>
    /// <param name="limit">Maximum number of records to return (default 100).</param>
    /// <param name="offset">Number of records to skip for pagination (default 0).</param>
    /// <param name="descending">When <c>true</c>, results are ordered newest-first (default).</param>
    new Task<IEnumerable<UploaderSnapshot>> GetAsync(DateTime? from, DateTime? to, string? device, string? source, int limit = 100, int offset = 0, bool descending = true, CancellationToken ct = default);

    /// <summary>Retrieve <see cref="UploaderSnapshot"/> records matching any of the given correlation IDs.</summary>
    /// <param name="correlationIds">Correlation IDs to match.</param>
    Task<IEnumerable<UploaderSnapshot>> GetByCorrelationIdsAsync(IEnumerable<Guid> correlationIds, CancellationToken ct = default);

    /// <summary>
    /// Returns the timestamp of the most recent <see cref="UploaderSnapshot"/> for the current
    /// tenant, optionally scoped to a single connector data source, or <c>null</c> if none is at or
    /// before <paramref name="notAfter"/>.
    /// When <paramref name="source"/> is non-null, only snapshots with a matching
    /// <see cref="UploaderSnapshot.DataSource"/> are considered.
    /// </summary>
    /// <param name="source">Optional connector data source filter.</param>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="ct">Cancels the read.</param>
    Task<DateTime?> GetLatestTimestampAsync(string? source, DateTime notAfter, CancellationToken ct = default);

    /// <summary>
    /// Returns the <see cref="UploaderSnapshot"/> representing the weakest uploader for the
    /// current tenant — i.e. the row with the lowest <see cref="UploaderSnapshot.Battery"/>
    /// among the most recent telemetry — or <c>null</c> if none exists.
    /// </summary>
    /// <remarks>
    /// When multiple uploaders report telemetry, returns the one with the lowest battery so
    /// alerts reflect the weakest device. Rows with <c>Battery = null</c> sort last; ties
    /// break by most-recent <c>Timestamp</c>.
    /// </remarks>
    /// <param name="asOf">When non-null, restricts to snapshots with <c>Timestamp &lt;= asOf</c>;
    /// when <c>null</c>, returns the absolute latest snapshot per the lowest-battery rule.</param>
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
    /// however old, or <c>null</c> if none exists.
    /// </summary>
    /// <param name="type">The uploader type to match exactly.</param>
    /// <param name="asOf">When non-null, restricts to snapshots with <c>Timestamp &lt;= asOf</c>.</param>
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
