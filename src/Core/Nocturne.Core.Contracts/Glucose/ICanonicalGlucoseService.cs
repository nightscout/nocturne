using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.Glucose;

/// <summary>
/// The newest readings of the canonical glucose stream (<see cref="CanonicalGlucoseStream"/>), under
/// the demo-mode source filtering single-stream clients are shown.
/// </summary>
/// <remarks>
/// The canonical view is what single-stream consumers see: v1/v3 REST, the legacy realtime
/// broadcast, alarms, and unfiltered statistics. Multi-stream access is a V4-only concern.
/// </remarks>
/// <seealso cref="CanonicalGlucoseStream"/>
public interface ICanonicalGlucoseService
{
    /// <summary>
    /// The most recent stored canonical reading, however old and however far ahead it is dated, so
    /// delayed-sync sources (hours-late connector backfills) still surface a latest value and a caller
    /// can see a reading a fast device clock stamped ahead. Null only when the tenant has no readings at all.
    /// Staleness judgement belongs to the caller, exactly as it did when consumers used the newest
    /// reading of a write batch.
    /// </summary>
    Task<SensorGlucose?> GetLatestAsync(CancellationToken ct = default);

    /// <summary>
    /// <see cref="GetLatestAsync(CancellationToken)"/> with the untrusted readings
    /// (<see cref="SensorGlucoseQualityRules.IsTrusted"/>) left out before the limit: the value a
    /// current-value display shows, ageing, and never an invalid one. Readings dated after
    /// <see cref="Nocturne.Core.Models.DeviceClockSkew.LatestCredible"/> are left out too. Alerts read
    /// <see cref="GetLatestAsync(CancellationToken)"/>, which treats an invalid newest reading as no value.
    /// </summary>
    Task<SensorGlucose?> GetLatestTrustedAsync(CancellationToken ct = default);

    /// <summary>
    /// The newest reading with a usable value (<see cref="SensorGlucoseQualityRules.HasUsableValue"/>) of the CGM a
    /// person named the primary, or null when none is named and in use, or it has sent no such reading in the
    /// <see cref="Nocturne.Core.Constants.GlucoseConstants.StaleAfterMinutes"/> before <paramref name="now"/>. While it
    /// is not null, alerts, the forecast Nocturne computes and the current glucose on Nocturne's own screens are this reading, even when another CGM
    /// has a newer one; when it is null they are what they are with no primary named.
    /// </summary>
    Task<SensorGlucose?> GetPrimaryAsync(DateTime now, CancellationToken ct = default);

    /// <summary>
    /// <see cref="GetPrimaryAsync(DateTime, CancellationToken)"/> among the readings timestamped at or before
    /// <paramref name="notAfter"/>.
    /// </summary>
    Task<SensorGlucose?> GetPrimaryAsync(DateTime now, DateTime notAfter, CancellationToken ct = default);

    /// <summary>
    /// The readings <see cref="GetPrimaryAsync(DateTime, CancellationToken)"/> chooses among for a device, timestamped in
    /// [<paramref name="since"/>, <paramref name="to"/>], newest first: every uploader's, with the copies of one reading.
    /// </summary>
    Task<IReadOnlyList<SensorGlucose>> GetUsableOfDeviceAsync(
        Guid patientDeviceId, DateTime since, DateTime to, CancellationToken ct = default);

    /// <summary>
    /// The most recent canonical reading timestamped at or before <paramref name="notAfter"/>, however
    /// old; null when there is none.
    /// </summary>
    Task<SensorGlucose?> GetLatestAsync(DateTime notAfter, CancellationToken ct = default);

    /// <summary>
    /// The newest canonical reading with a usable value
    /// (<see cref="SensorGlucoseQualityRules.HasUsableValue"/>) timestamped in
    /// [<paramref name="since"/>, <paramref name="notAfter"/>], or null.
    /// </summary>
    Task<SensorGlucose?> GetLatestUsableAsync(DateTime since, DateTime notAfter, CancellationToken ct = default);

    /// <summary>
    /// The oldest canonical reading, with a value or not, timestamped in [<paramref name="since"/>,
    /// <paramref name="notAfter"/>] and observed after <paramref name="after"/> when one is given, or null.
    /// </summary>
    Task<SensorGlucose?> GetEarliestAsync(
        DateTime since, DateTime notAfter, SensorGlucose? after = null, CancellationToken ct = default);

    /// <summary>
    /// Canonical readings timestamped at or after <paramref name="since"/> and no later than
    /// <see cref="Nocturne.Core.Models.DeviceClockSkew.LatestCredible"/>, newest first, under the
    /// same source filtering as <see cref="GetLatestAsync(DateTime, CancellationToken)"/>.
    /// </summary>
    Task<IReadOnlyList<SensorGlucose>> GetRecentAsync(DateTime since, CancellationToken ct = default);

    /// <summary>
    /// Every canonical reading timestamped in [<paramref name="since"/>, <paramref name="to"/>], newest first, under the
    /// same source filtering as <see cref="GetLatestAsync(DateTime, CancellationToken)"/>. Unlike <see cref="GetRecentAsync"/> it is
    /// not capped, so it serves windows of hours or days.
    /// </summary>
    Task<IReadOnlyList<SensorGlucose>> GetWindowAsync(DateTime since, DateTime to, CancellationToken ct = default);

    /// <summary>
    /// The newest reading of <paramref name="reading"/>'s stream and data source in [<paramref name="since"/>, the
    /// reading's timestamp], hidden copies included
    /// (<see cref="V4.Repositories.ISensorGlucoseRepository.GetStreamPredecessorAsync"/>).
    /// </summary>
    Task<SensorGlucose?> GetStreamPredecessorAsync(
        SensorGlucose reading, DateTime since, CancellationToken ct = default);

    /// <summary>
    /// The readings of <paramref name="newest"/>'s stream and data source in [<paramref name="since"/>,
    /// the newest reading's timestamp], hidden copies included
    /// (<see cref="V4.Repositories.ISensorGlucoseRepository.GetStreamSeriesAsync"/>).
    /// </summary>
    Task<IReadOnlyList<(SensorGlucose Reading, Guid? DuplicateOf)>> GetStreamSeriesAsync(
        SensorGlucose newest, DateTime since, CancellationToken ct = default);
}
