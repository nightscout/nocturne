using Nocturne.Core.Constants;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// Selects the canonical glucose stream from readings that may span multiple concurrent CGMs.
/// </summary>
/// <remarks>
/// <para>
/// Multiple CGMs worn at once (sensor-overlap warmup, n=1 comparisons) produce overlapping
/// readings that double-count in statistics and jitter single-stream consumers (v1/v3 clients,
/// alarms). The canonical view resolves this per aligned 5-minute UTC bucket: a stream with at
/// least one reading that has a usable value (<see cref="SensorGlucoseQualityRules.HasUsableValue"/>)
/// beats every stream with none; among streams that both have a usable reading, the highest-priority
/// one wins; and <b>all</b> of that stream's readings in the bucket are emitted
/// (preserving 1-minute-cadence density), usable or not. A bucket where no stream has a usable
/// reading goes to the highest-priority stream, so an error episode is still shown, marked. No data
/// is discarded at rest: the outcome is stored on each reading as <c>is_secondary_stream</c>, which
/// canonical reads filter on.
/// </para>
/// <para>
/// Ephemeral sources (<see cref="DataSources.IsEphemeral"/>) compete only within their own source:
/// demo and test data are hidden from every non-demo read, so a demo stream winning a bucket would
/// otherwise leave the real reading hidden behind a reading nobody is shown.
/// </para>
/// <para>
/// A stream is a registered <see cref="PatientDevice"/> when the reading carries
/// <see cref="SensorGlucose.PatientDeviceId"/>, otherwise a pseudo-device keyed by
/// <c>(DataSource, Device)</c>. Registered devices order by <see cref="PatientDevice.Rank"/>
/// ascending (nulls last), then most recent <see cref="PatientDevice.StartDate"/>, then
/// <see cref="PatientDevice.CreatedAt"/> descending. Pseudo-devices rank below every registered
/// device, a relay's (<see cref="DataSources.IsGlucoseRelay"/>) below every other, then by key for
/// determinism. A user with a single stream, the common case, gets their readings back unchanged.
/// </para>
/// </remarks>
/// <seealso cref="PatientDevice"/>
/// <seealso cref="SensorGlucose"/>
public static class CanonicalGlucoseStream
{
    /// <summary>Bucket width for stream selection.</summary>
    public static readonly TimeSpan BucketSize = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Filters <paramref name="readings"/> to the canonical stream. Input order is preserved.
    /// </summary>
    /// <param name="readings">Readings fetched for the caller's window, any order.</param>
    /// <param name="devices">
    /// The patient's registered devices (any category; only CGM entries participate). Order is
    /// irrelevant — priority is computed here.
    /// </param>
    public static IReadOnlyList<SensorGlucose> Select(
        IReadOnlyList<SensorGlucose> readings,
        IReadOnlyList<PatientDevice> devices)
    {
        if (!HasMultipleStreams(readings))
            return readings;

        var priority = BuildPriorityMap(readings, devices);

        var bucketWinner = new Dictionary<(string, long), (int Unusable, int Priority, string Key)>();
        foreach (var reading in readings)
        {
            var bucket = BucketOf(reading);
            var key = StreamKey(reading);
            var unusable = reading.HasUsableValue() ? 0 : 1;
            var p = priority[key];
            if (!bucketWinner.TryGetValue(bucket, out var winner)
                || unusable < winner.Unusable
                || (unusable == winner.Unusable && p < winner.Priority))
                bucketWinner[bucket] = (unusable, p, key);
        }

        var result = new List<SensorGlucose>(readings.Count);
        foreach (var reading in readings)
        {
            if (bucketWinner[BucketOf(reading)].Key == StreamKey(reading))
                result.Add(reading);
        }
        return result;
    }

    /// <summary>
    /// The bucket a reading competes in: its aligned 5-minute slot, within its source when the source
    /// is ephemeral.
    /// </summary>
    private static (string Class, long Slot) BucketOf(SensorGlucose reading) =>
        (DataSources.IsEphemeral(reading.DataSource) ? reading.DataSource! : "", reading.Timestamp.Ticks / BucketSize.Ticks);

    public static bool HasMultipleStreams(IReadOnlyList<SensorGlucose> readings)
    {
        if (readings.Count < 2)
            return false;

        var first = readings[0];
        string? firstKey = null;
        for (var i = 1; i < readings.Count; i++)
        {
            var reading = readings[i];
            if (first.PatientDeviceId != reading.PatientDeviceId)
                return true;
            if (first.PatientDeviceId.HasValue)
                continue;

            if (string.Equals(first.DataSource ?? "", reading.DataSource ?? "", StringComparison.Ordinal)
                && string.Equals(first.Device ?? "", reading.Device ?? "", StringComparison.Ordinal))
                continue;

            // Delimiters in source fields can make different pairs share the same legacy key.
            firstKey ??= StreamKey(first);
            if (!string.Equals(firstKey, StreamKey(reading), StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The stream identity of a reading: the registered device id, or a pseudo-device key from
    /// its source fields.
    /// </summary>
    public static string StreamKey(SensorGlucose reading) =>
        reading.PatientDeviceId is { } id
            ? id.ToString()
            : $"~{reading.DataSource}|{reading.Device}";

    /// <summary>
    /// Priority per stream key present in the readings (lower wins). Registered CGM devices order
    /// by rank/recency; pseudo-devices follow, a relay's last, then by key. A reading whose PatientDeviceId is
    /// not in <paramref name="devices"/> (deleted/foreign) is treated as a pseudo-device.
    /// </summary>
    private static Dictionary<string, int> BuildPriorityMap(
        IReadOnlyList<SensorGlucose> readings,
        IReadOnlyList<PatientDevice> devices)
    {
        var rankedDeviceKeys = devices
            .Where(d => d.DeviceCategory == DeviceCategory.CGM)
            .OrderBy(d => d.Rank == null)
            .ThenBy(d => d.Rank)
            .ThenByDescending(d => d.StartDate.HasValue)
            .ThenByDescending(d => d.StartDate)
            .ThenByDescending(d => d.CreatedAt)
            .ThenBy(d => d.Id)
            .Select(d => d.Id.ToString())
            .ToList();

        var priority = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < rankedDeviceKeys.Count; i++)
            priority.TryAdd(rankedDeviceKeys[i], i);

        var unknown = readings
            .Select(r => (Key: StreamKey(r), Relay: DataSources.IsGlucoseRelay(r.DataSource)))
            .Where(s => !priority.ContainsKey(s.Key))
            .DistinctBy(s => s.Key, StringComparer.Ordinal)
            .OrderBy(s => s.Relay)
            .ThenBy(s => s.Key, StringComparer.Ordinal)
            .Select(s => s.Key);

        var next = rankedDeviceKeys.Count;
        foreach (var key in unknown)
            priority[key] = next++;

        return priority;
    }
}
