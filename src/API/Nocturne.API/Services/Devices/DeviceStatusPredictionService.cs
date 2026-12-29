using System.Text.Json;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Clinical.Treatments;

namespace Nocturne.API.Services.Devices;

/// <summary>
/// <see cref="IPredictionService"/> implementation that reads glucose predictions from the most recent
/// <see cref="ApsSnapshot"/> record. Predictions are calculated on the phone by the AID system
/// (AAPS, Trio, or Loop) and uploaded as part of the device status payload, then decomposed
/// into normalized <see cref="ApsSnapshot"/> columns.
/// </summary>
/// <seealso cref="IPredictionService"/>
public class DeviceStatusPredictionService : IPredictionService
{
    private readonly IApsSnapshotRepository _apsSnapshots;
    private readonly IEntryService _entries;
    private readonly TimeProvider _time;
    private readonly ILogger<DeviceStatusPredictionService> _logger;

    public DeviceStatusPredictionService(
        IApsSnapshotRepository apsSnapshots,
        IEntryService entries,
        TimeProvider timeProvider,
        ILogger<DeviceStatusPredictionService> logger)
    {
        _apsSnapshots = apsSnapshots;
        _entries = entries;
        _time = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    /// <remarks>The forecast is the AID system's own, so no setting here refuses it.</remarks>
    public Task<MissingTherapySetting?> MissingSettingAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<MissingTherapySetting?>(null);

    /// <inheritdoc />
    public async Task MarkEstimateAsync(GlucosePredictionResponse forecast, CancellationToken cancellationToken = default) =>
        forecast.IsEstimate = await ForecastEstimate.OfLoopAsync(
            _entries, forecast.Timestamp.ToUnixTimeMilliseconds(), _logger, cancellationToken);

    public async Task<GlucosePredictionResponse> GetPredictionsAsync(
        string? profileId = null,
        DateTimeOffset? asOf = null,
        SensorGlucose? latest = null,
        CancellationToken cancellationToken = default)
    {
        // For replay we want the snapshot active at-or-before the anchor — the AID system
        // already wrote forward predictions historically, so picking the most recent snapshot
        // before `asOf` gives us the forecast the user actually had at that tick. The lower
        // bound rejects stale snapshots: consumers anchor the curve at the anchor instant
        // (alert evaluation measures offsets from "now"), so a forecast from an uploader that
        // stopped hours ago must read as "no predictions", not as a current one. Live, the upper
        // bound rejects a snapshot dated further ahead than a wrong clock explains, which would
        // stay the most recent one until its date.
        var anchor = asOf ?? _time.GetUtcNow();
        var snapshots = await _apsSnapshots.GetAsync(
            from: anchor.UtcDateTime.AddMilliseconds(-DeviceReportedValues.RecencyThresholdMs),
            to: asOf?.UtcDateTime ?? DeviceClockSkew.LatestCredible(anchor.UtcDateTime),
            device: null,
            source: null,
            limit: 1,
            offset: 0,
            descending: true,
            ct: cancellationToken);

        var snapshot = snapshots.FirstOrDefault();
        if (snapshot == null)
        {
            throw new NoForecastToGiveException("No device status data available for predictions");
        }

        // OpenAPS / AAPS / Trio all use the same prediction column layout
        return snapshot.AidAlgorithm == AidAlgorithm.Loop
            ? ExtractFromLoopSnapshot(snapshot)
            : ExtractFromOpenApsSnapshot(snapshot);
    }

    private GlucosePredictionResponse ExtractFromOpenApsSnapshot(ApsSnapshot snapshot)
    {
        var iobCurve = DeserializeCurve(snapshot.PredictedIobJson);
        var ztCurve = DeserializeCurve(snapshot.PredictedZtJson);
        var cobCurve = DeserializeCurve(snapshot.PredictedCobJson);
        var uamCurve = DeserializeCurve(snapshot.PredictedUamJson);
        // The first curve sent is the default. When its values cannot be glucose there is none, rather than another curve
        // in its place.
        var defaultCurve = new[]
            {
                snapshot.PredictedDefaultJson, snapshot.PredictedIobJson, snapshot.PredictedCobJson,
                snapshot.PredictedZtJson, snapshot.PredictedUamJson,
            }
            .Select(ReadCurve).FirstOrDefault(curve => curve is not null) is { } sent && IsGlucose(sent) ? sent : null;

        if (defaultCurve == null)
        {
            throw new NoForecastToGiveException(
                "No prediction data found in the most recent APS snapshot. " +
                "Ensure your AID system (AAPS, Trio, Loop) is uploading device status with prediction data.");
        }

        var timestamp = snapshot.PredictedStartTimestamp.HasValue
            ? new DateTimeOffset(snapshot.PredictedStartTimestamp.Value, TimeSpan.Zero)
            : new DateTimeOffset(snapshot.Timestamp, TimeSpan.Zero);

        _logger.LogInformation(
            "[Predictions] Extracted from APS snapshot ({Algorithm}): bg={Bg}, eventualBG={EventualBG}, " +
            "IOB curve={IobLen}, ZT curve={ZtLen}, COB curve={CobLen}, UAM curve={UamLen}",
            snapshot.AidAlgorithm, snapshot.CurrentBg, snapshot.EventualBg,
            iobCurve?.Count ?? 0, ztCurve?.Count ?? 0,
            cobCurve?.Count ?? 0, uamCurve?.Count ?? 0);

        return new GlucosePredictionResponse
        {
            Timestamp = timestamp,
            CurrentBg = snapshot.CurrentBg,
            Delta = null,
            EventualBg = snapshot.EventualBg,
            Iob = snapshot.Iob,
            Cob = snapshot.Cob,
            SensitivityRatio = snapshot.SensitivityRatio,
            IntervalMinutes = 5,
            Algorithm = snapshot.AidAlgorithm,
            Predictions = new PredictionCurves
            {
                Default = defaultCurve,
                IobOnly = iobCurve,
                ZeroTemp = ztCurve,
                Cob = cobCurve,
                Uam = uamCurve,
            },
        };
    }

    private GlucosePredictionResponse ExtractFromLoopSnapshot(ApsSnapshot snapshot)
    {
        var values = DeserializeCurve(snapshot.PredictedDefaultJson);
        if (values == null || values.Count == 0)
        {
            throw new NoForecastToGiveException(
                "No prediction data found in the most recent APS snapshot. " +
                "Ensure your AID system (AAPS, Trio, Loop) is uploading device status with prediction data.");
        }

        var currentBg = values.FirstOrDefault();

        var timestamp = snapshot.PredictedStartTimestamp.HasValue
            ? new DateTimeOffset(snapshot.PredictedStartTimestamp.Value, TimeSpan.Zero)
            : new DateTimeOffset(snapshot.Timestamp, TimeSpan.Zero);

        _logger.LogInformation(
            "[Predictions] Extracted from APS snapshot (Loop): bg={Bg}, points={PointCount}, iob={Iob}, cob={Cob}",
            currentBg, values.Count, snapshot.Iob, snapshot.Cob);

        return new GlucosePredictionResponse
        {
            Timestamp = timestamp,
            CurrentBg = currentBg,
            Delta = null,
            EventualBg = values.LastOrDefault(),
            Iob = snapshot.Iob,
            Cob = snapshot.Cob,
            SensitivityRatio = snapshot.SensitivityRatio,
            IntervalMinutes = 5,
            Algorithm = snapshot.AidAlgorithm,
            Predictions = new PredictionCurves
            {
                Default = values,
                IobOnly = null,
                ZeroTemp = null,
                Cob = null,
                Uam = null,
            },
        };
    }

    /// <summary>The curve <paramref name="json"/> holds, or null when it holds none or a value that cannot be glucose.</summary>
    private static List<double>? DeserializeCurve(string? json) => ReadCurve(json) is { } curve && IsGlucose(curve) ? curve : null;

    private static bool IsGlucose(List<double> curve) => curve.All(v => ValueLimits.IsWithin(v, ValueLimits.GlucoseMgdl));

    private static List<double>? ReadCurve(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<List<double?>>(json)?.Where(v => v.HasValue).Select(v => v!.Value).ToList();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
