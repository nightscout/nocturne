using System.Globalization;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;
using Nocturne.Connectors.Core.Utilities;

namespace Nocturne.Connectors.Glooko.Mappers;

public class GlookoSensorGlucoseMapper
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<GlookoConnectorConfiguration>();

    private readonly GlookoConnectorConfiguration _config;
    private readonly string _connectorSource;
    private readonly ILogger _logger;
    private readonly GlookoTimeMapper _timeMapper;
    private readonly HashSet<string> _unrecognisedTrends = new(StringComparer.OrdinalIgnoreCase);

    public GlookoSensorGlucoseMapper(
        GlookoConnectorConfiguration config,
        string connectorSource,
        GlookoTimeMapper timeMapper,
        ILogger logger)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _connectorSource = connectorSource ?? throw new ArgumentNullException(nameof(connectorSource));
        _timeMapper = timeMapper ?? throw new ArgumentNullException(nameof(timeMapper));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private IReadOnlyList<T> Records<T>(IEnumerable<T?>? records, string recordType) where T : class =>
        ConnectorFaults.NonNullRecords(records, _logger, _connectorSource, recordType);

    public IEnumerable<SensorGlucose> TransformBatchDataToSensorGlucose(GlookoBatchData batchData)
    {
        var results = new List<SensorGlucose>();
        if (batchData?.Readings == null) return results;

        foreach (var reading in Records(batchData.Readings, "V2 CGM reading"))
        {
            var sg = ParseSensorGlucose(reading);
            if (sg != null) results.Add(sg);
        }

        return results;
    }

    /// <summary>
    /// Maps SSV2 <c>cgm/egvs</c> records to SensorGlucose. Values are mg/dL × 100 (always mg/dL,
    /// independent of account units); <c>calculated</c> (interpolated) and <c>softDeleted</c> records
    /// are skipped. Keyed on Glooko's per-reading guid so re-imports upsert in place.
    /// </summary>
    public IEnumerable<SensorGlucose> TransformEgvsToSensorGlucose(IEnumerable<GlookoEgv>? egvs)
    {
        var results = new List<SensorGlucose>();
        if (egvs == null) return results;

        foreach (var egv in Records(egvs, "SSV2 egv"))
        {
            try
            {
                if (egv.Calculated || egv.SoftDeleted || egv.GlucoseValue is not > 0) continue;

                var date = ParseV2Timestamp(egv.DisplayTime);
                if (date == null) continue;

                // mg/dL × 100, same integer encoding as the v2 cgm/readings feed.
                var mgdl = egv.GlucoseValue.Value / 100.0;

                var key = IdOf(egv);

                results.Add(new SensorGlucose
                {
                    Timestamp = date.Value,
                    LegacyId = key,
                    SyncIdentifier = key,
                    Device = _connectorSource,
                    Mgdl = mgdl,
                    Direction = ParseTrendToDirection(egv.TrendArrow),
                });
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Skipped malformed SSV2 egv {Guid}", _connectorSource, egv.Guid);
            }
        }

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} SensorGlucose records from SSV2 egvs",
            _connectorSource, results.Count);

        return results;
    }

    /// <summary>
    /// Maps the V3 CGM series to SensorGlucose. Y is in the account's units. Without a readable unit, the
    /// readings name it for the whole answer (<see cref="UnitOfAnswer"/>), and one that proves the other unit is
    /// left out; when they name none, no reading is mapped. The graph sends no trend, so none has a direction.
    /// </summary>
    public GlookoV3Cgm TransformV3ToSensorGlucose(GlookoV3GraphResponse graphData, string? meterUnits)
    {
        if (graphData?.Series is not { } series)
            return new GlookoV3Cgm([], 0);

        var measured = Records(series.CgmHigh, "V3 cgmHigh")
            .Concat(Records(series.CgmNormal, "V3 cgmNormal"))
            .Concat(Records(series.CgmLow, "V3 cgmLow"))
            .Where(reading => reading is { Calculated: false, Y: > 0 })
            .OrderBy(reading => reading.X)
            .ToList();

        var accountUnit = GlucoseUnits.Parse(meterUnits);
        if ((accountUnit ?? UnitOfAnswer(measured)) is not { } unit)
            return new GlookoV3Cgm([], measured.Count);

        if (accountUnit is null)
        {
            var disagreeing = measured.RemoveAll(reading => UnitProvenBy(reading) is { } proven && proven != unit);
            if (disagreeing > 0)
                _logger.LogWarning(
                    "[{ConnectorSource}] Left out {Count} v3 CGM readings that are not in {Unit}, the unit of the readings beside them",
                    _connectorSource, disagreeing, unit);
        }

        var results = measured.Select(reading => new SensorGlucose
        {
            Timestamp = _timeMapper.GetCorrectedGlookoTime(reading.X),
            LegacyId = LegacyIds.Of("v3", reading.X),
            // Keyed on the raw fake-UTC unix (stable across timezone re-correction), so re-imports
            // update the row in place rather than duplicating it.
            SyncIdentifier = LegacyIds.Of("v3", reading.X),
            Device = _connectorSource,
            Mgdl = GlucoseUnits.ToMgdl(reading.Y, unit),
        }).ToList();

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} CGM sensor glucose records from v3 data",
            _connectorSource, results.Count);

        return new GlookoV3Cgm(results, 0);
    }

    /// <summary>
    /// The unit of Y that most readings of one answer prove, or null when fewer than half of the readings prove it.
    /// </summary>
    /// <remarks>
    /// An answer covers up to 14 days, so an error code among its readings must neither name their unit nor keep
    /// them out.
    /// </remarks>
    private static GlucoseUnit? UnitOfAnswer(IReadOnlyList<GlookoV3GlucoseDataPoint> readings)
    {
        var proven = readings.Select(UnitProvenBy).ToList();
        var mgdl = proven.Count(unit => unit == GlucoseUnit.MgDl);
        var mmol = proven.Count(unit => unit == GlucoseUnit.Mmol);
        if (mgdl == mmol || Math.Max(mgdl, mmol) * 2 < readings.Count)
            return null;

        return mgdl > mmol ? GlucoseUnit.MgDl : GlucoseUnit.Mmol;
    }

    /// <summary>
    /// mg/dL when Value ÷ 100 is Y within rounding to a whole number, mmol/L when it is Y in mg/dL within rounding
    /// to one decimal; else null.
    /// </summary>
    /// <remarks>
    /// No captured answer confirms that Value is mg/dL × 100. Two equal figures low enough to be mmol/L name no
    /// unit, so they prove nothing.
    /// </remarks>
    private static GlucoseUnit? UnitProvenBy(GlookoV3GlucoseDataPoint reading)
    {
        const double rounding = 1e-9;
        const double halfOfAWhole = 0.5 + rounding;
        const double halfOfTheLastDecimal = 0.05 + rounding;
        const double highestMmol = GlucoseConstants.MaxPlausibleMgdl / GlucoseConstants.MgdlPerMmol;

        var mgdl = reading.Value / 100.0;
        if (Math.Min(mgdl, reading.Y) > highestMmol && Math.Abs(mgdl - reading.Y) <= halfOfAWhole)
            return GlucoseUnit.MgDl;

        return mgdl > 0 && Math.Abs(mgdl / GlucoseConstants.MgdlPerMmol - reading.Y) <= halfOfTheLastDecimal
            ? GlucoseUnit.Mmol
            : null;
    }

    /// <summary>
    /// Maps V3 BG meter series (bgHigh, bgNormal, bgLow) to BGCheck records.
    /// Values use the same encoding as CGM: Y is in display units, Value is mg/dL × 100.
    /// </summary>
    public IEnumerable<BGCheck> TransformV3ToBGChecks(GlookoV3GraphResponse graphData, string? meterUnits)
    {
        var results = new List<BGCheck>();
        if (graphData?.Series == null) return results;

        var series = graphData.Series;
        var allBg = Records(series.BgHigh, "V3 bgHigh")
            .Concat(Records(series.BgNormal, "V3 bgNormal"))
            .Concat(Records(series.BgLow, "V3 bgLow"))
            .OrderBy(p => p.X);

        foreach (var reading in allBg)
        {
            var timestamp = _timeMapper.GetCorrectedGlookoTime(reading.X);
            var mgdl = reading.Value / 100.0;
            if (mgdl <= 0) continue;

            var legacyId = !string.IsNullOrEmpty(reading.Id)
                ? LegacyIds.Of("v3_bg", reading.Id)
                : LegacyIds.Of("v3_bg", reading.X);

            results.Add(new BGCheck
            {
                Timestamp = timestamp,
                LegacyId = legacyId,
                Device = _connectorSource,
                Glucose = mgdl,
                Units = GlucoseUnit.MgDl,
                GlucoseType = GlucoseType.Finger,
            });
        }

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} BG checks from v3 data",
            _connectorSource, results.Count);

        return results;
    }

    /// <summary>
    /// Maps V2 meter readings to BGCheck records (finger stick / manual blood glucose).
    /// Values are always mg/dL × 100 from Glooko, regardless of account meter units.
    /// </summary>
    public IEnumerable<BGCheck> TransformBatchDataToBGChecks(GlookoBatchData batchData)
    {
        var results = new List<BGCheck>();
        if (batchData?.MeterReadings == null) return results;

        foreach (var reading in Records(batchData.MeterReadings, "V2 meter reading"))
        {
            var bgCheck = ParseBGCheck(reading);
            if (bgCheck != null) results.Add(bgCheck);
        }

        return results;
    }

    /// <summary>
    /// Parses and timezone-corrects a Glooko V2 timestamp string.
    /// Returns null if the timestamp is missing or unparseable.
    /// </summary>
    private DateTime? ParseV2Timestamp(string? timestamp) =>
        ParseRawV2Timestamp(timestamp) is { } raw ? _timeMapper.GetCorrectedGlookoTime(raw) : null;

    /// <summary>As <see cref="ParseV2Timestamp"/>, as Glooko sent it: no time zone history edit moves it.</summary>
    private DateTime? ParseRawV2Timestamp(string? timestamp)
    {
        if (string.IsNullOrWhiteSpace(timestamp))
            return null;

        // RoundtripKind keeps Glooko's fake-UTC wall-clock intact (a trailing Z is the local clock, not
        // a real offset), so the time mapper can convert it via the timezone timeline (or the static
        // offset fallback) just like the treatment paths.
        if (!DateTime.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedDate))
        {
            _logger.LogWarning("Failed to parse Glooko timestamp: '{Timestamp}'", timestamp);
            return null;
        }

        return parsedDate;
    }

    private SensorGlucose? ParseSensorGlucose(GlookoCgmReading reading)
    {
        try
        {
            if (reading.Value <= 0 || reading.SoftDeleted == true) return null;

            var date = ParseV2Timestamp(reading.Timestamp);
            if (date == null) return null;

            // Glooko V2 CGM values are mg/dL × 100 (integer encoding for 2-decimal precision)
            var mgdl = reading.Value / 100.0;

            var key = IdOf(reading);

            return new SensorGlucose
            {
                Timestamp = date.Value,
                LegacyId = key,
                SyncIdentifier = key,
                Device = _connectorSource,
                Mgdl = mgdl,
                Direction = ParseTrendToDirection(reading.Trend),
            };
        }
        catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
        {
            _logger.LogWarning(ex, "[{ConnectorSource}] Skipped malformed CGM reading {Guid}", _connectorSource, reading.Guid);
            return null;
        }
    }

    private BGCheck? ParseBGCheck(GlookoMeterReading reading)
    {
        try
        {
            if (reading.Value <= 0 || reading.SoftDeleted == true) return null;

            if (ParseRawV2Timestamp(reading.Timestamp) is not { } rawTimestamp) return null;

            // Glooko meter values are mg/dL × 100 (integer encoding for 2-decimal precision)
            var mgdl = reading.Value / 100.0;

            return new BGCheck
            {
                Timestamp = _timeMapper.GetCorrectedGlookoTime(rawTimestamp),
                LegacyId = IdOf(reading),
                Device = _connectorSource,
                Glucose = mgdl,
                Units = GlucoseUnit.MgDl,
                GlucoseType = GlucoseType.Finger,
            };
        }
        catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
        {
            _logger.LogWarning(ex, "[{ConnectorSource}] Skipped malformed meter reading {Guid}", _connectorSource, reading.Guid);
            return null;
        }
    }

    /// <summary>
    /// The ids of the CGM readings that Glooko deleted. An egv without a guid is left out: the row can be that of a live
    /// one, and the feed ignores the start date by which other feeds are read again to tell.
    /// </summary>
    public IReadOnlySet<string> DeletedIds(IReadOnlyList<GlookoEgv> egvs) =>
        GlookoDeletions.RowIds([.. egvs.Where(egv => !string.IsNullOrEmpty(egv?.Guid))], IdOf);

    /// <summary>The ids of the CGM readings that Glooko deleted.</summary>
    public IReadOnlySet<string> DeletedIds(IReadOnlyList<GlookoCgmReading> readings) => GlookoDeletions.RowIds(readings, IdOf);

    /// <summary>The ids of the BG checks whose meter readings Glooko deleted.</summary>
    public IReadOnlySet<string> DeletedIds(IReadOnlyList<GlookoMeterReading> readings) => GlookoDeletions.RowIds(readings, IdOf);

    /// <inheritdoc cref="GlookoDeletions.UnsettledFrom{T}"/>
    public DateTime? UnsettledFrom(IEnumerable<GlookoMeterReading?> readings) => GlookoDeletions.UnsettledFrom(readings, RawTime);

    private DateTime RawTime(GlookoMeterReading reading) => _timeMapper.GetRawGlookoDate(reading.Timestamp, null);

    /// <remarks>
    /// Glooko's guid, else the RAW fake-UTC string, which is stable across timezone re-correction, unlike corrected
    /// ticks, so a re-sync upserts rather than duplicates.
    /// </remarks>
    private static string IdOf(GlookoEgv egv) =>
        !string.IsNullOrEmpty(egv.Guid) ? LegacyIds.Of("egv", egv.Guid) : LegacyIds.Of("egv_raw", egv.DisplayTime);

    /// <inheritdoc cref="IdOf(GlookoEgv)"/>
    private static string IdOf(GlookoCgmReading reading) =>
        !string.IsNullOrEmpty(reading.Guid) ? LegacyIds.Of("cgm", reading.Guid) : LegacyIds.Of("cgm_raw", reading.Timestamp);

    /// <remarks>
    /// Raw ticks have a kind of their own: they can equal the corrected ticks in an id stored as "meter", and a reading
    /// whose id is already stored is skipped.
    /// </remarks>
    private string IdOf(GlookoMeterReading reading) =>
        !string.IsNullOrEmpty(reading.Guid) ? LegacyIds.Of("meter", reading.Guid) : LegacyIds.Of("meter_raw", RawTime(reading).Ticks);

    private GlucoseDirection? ParseTrendToDirection(string? trend)
    {
        if (string.IsNullOrWhiteSpace(trend)) return null;

        var direction = trend.ToUpperInvariant() switch
        {
            "DOUBLEUP" or "DOUBLE_UP" => GlucoseDirection.DoubleUp,
            "SINGLEUP" or "SINGLE_UP" => GlucoseDirection.SingleUp,
            "FORTYFIVEUP" or "FORTY_FIVE_UP" => GlucoseDirection.FortyFiveUp,
            "FLAT" => GlucoseDirection.Flat,
            "FORTYFIVEDOWN" or "FORTY_FIVE_DOWN" => GlucoseDirection.FortyFiveDown,
            "SINGLEDOWN" or "SINGLE_DOWN" => GlucoseDirection.SingleDown,
            "DOUBLEDOWN" or "DOUBLE_DOWN" => GlucoseDirection.DoubleDown,
            "NOT COMPUTABLE" or "NOTCOMPUTABLE" => GlucoseDirection.NotComputable,
            "RATE OUT OF RANGE" or "RATEOUTOFRANGE" => GlucoseDirection.RateOutOfRange,
            _ => (GlucoseDirection?)null
        };

        if (direction == null && _unrecognisedTrends.Add(trend))
        {
            _logger.LogInformation(
                "[{ConnectorSource}] Unrecognised Glooko trend '{Trend}', storing no direction",
                _connectorSource, trend);
        }

        return direction;
    }
}
