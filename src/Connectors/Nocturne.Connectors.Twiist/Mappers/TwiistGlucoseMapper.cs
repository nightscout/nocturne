using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Twiist.Configurations;
using Nocturne.Connectors.Twiist.Models;
using Nocturne.Connectors.Twiist.Utilities;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Twiist.Mappers;

/// <summary>
/// Maps decoded Twiist glucose blob records to V4 SensorGlucose models.
/// </summary>
public class TwiistGlucoseMapper(ILogger logger)
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<TwiistConnectorConfiguration>();

    /// <summary>
    /// Maps Twiist glucose direction strings to GlucoseDirection enum values.
    /// Direction strings come from the summary's lastGlucoseTrend field.
    /// </summary>
    private static readonly Dictionary<string, GlucoseDirection> TrendDirections = new(StringComparer.OrdinalIgnoreCase)
    {
        { "Flat", GlucoseDirection.Flat },
        { "SingleUp", GlucoseDirection.SingleUp },
        { "SingleDown", GlucoseDirection.SingleDown },
        { "DoubleUp", GlucoseDirection.DoubleUp },
        { "DoubleDown", GlucoseDirection.DoubleDown },
        { "FortyFiveUp", GlucoseDirection.FortyFiveUp },
        { "FortyFiveDown", GlucoseDirection.FortyFiveDown },
        { "NotComputable", GlucoseDirection.NotComputable },
        { "RateOutOfRange", GlucoseDirection.RateOutOfRange },
        // Twiist also uses arrow Unicode names. The lookup is OrdinalIgnoreCase, so a name that
        // differs from one above only in case is the same key and must not be repeated here.
        { "UP", GlucoseDirection.SingleUp },
        { "DOWN", GlucoseDirection.SingleDown },
        { "DOUBLE_UP", GlucoseDirection.DoubleUp },
        { "DOUBLE_DOWN", GlucoseDirection.DoubleDown },
        { "FORTY_FIVE_UP", GlucoseDirection.FortyFiveUp },
        { "FORTY_FIVE_DOWN", GlucoseDirection.FortyFiveDown },
    };

    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>
    /// How far the time of the trend can be from the time of its reading. The blob holds whole seconds, and two
    /// readings are a minute apart or more.
    /// </summary>
    private static readonly TimeSpan TrendTolerance = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Maps decoded glucose blob records to SensorGlucose V4 models. The trend of <paramref name="summary"/> goes to
    /// the reading of <see cref="TwiistSummary.LastGlucoseDate"/> or, without that date, to the newest record. When
    /// that is not a reading, no other gets the trend.
    /// </summary>
    public IEnumerable<SensorGlucose> MapGlucoseRecords(
        IReadOnlyList<GlucoseRecord> records, TwiistSummary? summary = null)
    {
        if (records.Count == 0) return [];

        var readings = records
            .Where(r => r.Mgdl > 0)
            .Select(r => ConvertRecord(r))
            .Where(sg => sg != null)
            .Cast<SensorGlucose>()
            .OrderBy(sg => sg.Mills)
            .ToList();

        if (summary?.LastGlucoseTrend is { } trend)
        {
            var trendAt = summary.LastGlucoseDate?.ToUniversalTime() ?? records.Max(r => r.Timestamp);
            if (readings.MinBy(sg => (sg.Timestamp - trendAt).Duration()) is { } nearest
                && (nearest.Timestamp - trendAt).Duration() < TrendTolerance)
                nearest.Direction = ParseTrend(trend);
        }

        return readings;
    }

    private SensorGlucose? ConvertRecord(GlucoseRecord record)
    {
        try
        {
            var epochMs = record.Timestamp.ToMills();

            return new SensorGlucose
            {
                Timestamp = record.Timestamp,
                LegacyId = LegacyIds.Of("glucose", epochMs),
                Device = DataSources.TwiistConnector,
                Mgdl = record.Mgdl,
                Direction = GlucoseDirection.None,
            };
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Error converting Twiist glucose record at {Timestamp}", record.Timestamp);
            return null;
        }
    }

    /// <summary>
    /// Parses a Twiist trend string into a GlucoseDirection.
    /// </summary>
    public static GlucoseDirection ParseTrend(string? trend)
    {
        if (string.IsNullOrEmpty(trend))
            return GlucoseDirection.None;

        return TrendDirections.GetValueOrDefault(trend, GlucoseDirection.NotComputable);
    }
}
