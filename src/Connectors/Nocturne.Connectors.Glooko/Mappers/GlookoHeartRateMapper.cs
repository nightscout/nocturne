using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models;
using Nocturne.Connectors.Core.Utilities;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>
///     Maps the SSV2 <c>validic/biometric_measurements</c> feed to <see cref="HeartRate"/> records. Glooko
///     exposes heart rate <b>only</b> as the <c>restingHeartrate</c> field on this third-party biometric panel
///     (alongside cholesterol, blood pressure, SpO2, …); there is no continuous/time-series HR stream anywhere
///     in the SSV2 protocol. Records that carry no resting heart rate are skipped (the panel is mostly other
///     vitals). Keyed on the stable Glooko guid via a deterministic GUID <see cref="HeartRate.Id"/> so re-syncs
///     upsert in place; soft-delete aware.
/// </summary>
public class GlookoHeartRateMapper(string connectorSource, GlookoTimeMapper timeMapper, ILogger logger)
{
    private readonly string _connectorSource = connectorSource ?? throw new ArgumentNullException(nameof(connectorSource));
    private readonly GlookoTimeMapper _timeMapper = timeMapper ?? throw new ArgumentNullException(nameof(timeMapper));
    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    public List<HeartRate> MapSsv2BiometricMeasurements(IReadOnlyList<GlookoSsv2BiometricMeasurement> measurements)
    {
        var results = new List<HeartRate>();

        foreach (var m in ConnectorFaults.NonNullRecords(measurements, _logger, _connectorSource, "SSV2 biometric measurement"))
        {
            try
            {
                if (m.SoftDeleted || m.RestingHeartrate is not > 0) continue;

                var correctedTimestamp = _timeMapper.GetCorrectedGlookoTime(RawTime(m));

                var bpm = Whole(m);
                if (bpm <= 0) continue;

                results.Add(new HeartRate
                {
                    Id = IdOf(m),
                    Timestamp = correctedTimestamp,
                    Bpm = bpm,
                    Accuracy = 0,
                    Device = _connectorSource,
                    EnteredBy = _connectorSource,
                });
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Skipped malformed SSV2 biometric measurement {Guid}", _connectorSource, m.Guid);
            }
        }

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} heart rates from SSV2 validic/biometric_measurements feed",
            _connectorSource, results.Count);

        return results;
    }

    /// <summary>The ids of the heart rates whose measurements Glooko deleted.</summary>
    public IReadOnlySet<string> DeletedIds(IReadOnlyList<GlookoSsv2BiometricMeasurement> measurements) => GlookoDeletions.RowIds(measurements, IdOf);

    /// <inheritdoc cref="GlookoDeletions.UnsettledFrom{T}"/>
    public DateTime? UnsettledFrom(IEnumerable<GlookoSsv2BiometricMeasurement?> measurements) => GlookoDeletions.UnsettledFrom(measurements, RawTime);

    private DateTime RawTime(GlookoSsv2BiometricMeasurement measurement) => _timeMapper.GetRawGlookoDate(measurement.Timestamp ?? string.Empty, null);

    private static int Whole(GlookoSsv2BiometricMeasurement measurement) => (int)Math.Round(measurement.RestingHeartrate ?? 0, MidpointRounding.AwayFromZero);

    private string IdOf(GlookoSsv2BiometricMeasurement measurement) =>
        GlookoHealthIds.Derive(
            "ssv2_biometric",
            !string.IsNullOrEmpty(measurement.Guid) ? measurement.Guid : $"ssv2_biometric:{RawTime(measurement).Ticks}:{Whole(measurement)}").ToString();
}
