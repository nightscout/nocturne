using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Projections;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Oref;
using Nocturne.Infrastructure.Data;
using OrefModels = Nocturne.Core.Oref.Models;

namespace Nocturne.API.Services.Glucose;

/// <summary>
/// <see cref="IPredictionService"/> implementation that calculates glucose predictions using oref
/// algorithms. Fetches current CGM readings, treatments, and profile data, then invokes the oref
/// IOB, COB, and determine-basal pipeline to produce prediction curves.
/// </summary>
/// <seealso cref="IPredictionService"/>
public class PredictionService : IPredictionService
{
    /// <summary>The highest minimum insulin action time of oref's curves, in hours. oref raises a shorter time to the minimum of its curve.</summary>
    private const double OrefMinimumDiaHours = 5.0;

    /// <summary>How long after they are eaten oref counts carbs.</summary>
    private static readonly TimeSpan OrefCarbWindow = TimeSpan.FromHours(6);

    /// <summary>The smallest carb entry oref counts, in grams.</summary>
    private const double OrefLeastCarbs = 1;

    /// <summary>With fewer readings, how much of the carbs was absorbed is not known.</summary>
    private const int LeastReadingsForCob = 5;

    /// <summary>
    /// How long ago the newest reading may have been measured. Longer than <see cref="MaxSinceArrival"/>, since some
    /// sources deliver a reading 20 minutes late; a limit all the same, so that an import of old readings gives no forecast.
    /// </summary>
    private static readonly TimeSpan MaxSinceMeasured = TimeSpan.FromMinutes(30);

    /// <summary>How long ago the newest reading may have arrived: the alert engine's default glucose freshness.</summary>
    private static readonly TimeSpan MaxSinceArrival = AlertRuleGlucoseFreshness.Default;

    /// <summary>The minutes to the peak of oref's ultra-rapid curve.</summary>
    private const int UltraRapidPeak = 55;

    /// <summary>Above a reading each minute for <see cref="OrefCarbWindow"/> and <see cref="OrefGlucose.StatusWindow"/>.</summary>
    private const int MaxReadings = 1000;

    private readonly IEntryService _entries;
    private readonly ICanonicalGlucoseService _canonical;
    private readonly IPrimaryCgm _primaryCgm;
    private readonly ITreatmentService _treatments;
    private readonly IIobCobReader _iobCob;
    private readonly IIobCalculator _iobCalculator;
    private readonly IBasalRateResolver _basalRate;
    private readonly ISensitivityResolver _sensitivity;
    private readonly ICarbRatioResolver _carbRatio;
    private readonly ITargetRangeResolver _targetRange;
    private readonly ITherapySettingsResolver _therapySettings;
    private readonly IPatientInsulinRepository _insulins;
    private readonly TimeProvider _time;
    private readonly ILogger<PredictionService> _logger;

    public PredictionService(
        IEntryService entries,
        ICanonicalGlucoseService canonical,
        IPrimaryCgm primaryCgm,
        ITreatmentService treatments,
        IIobCobReader iobCob,
        IIobCalculator iobCalculator,
        IBasalRateResolver basalRate,
        ISensitivityResolver sensitivity,
        ICarbRatioResolver carbRatio,
        ITargetRangeResolver targetRange,
        ITherapySettingsResolver therapySettings,
        IPatientInsulinRepository insulins,
        TimeProvider timeProvider,
        ILogger<PredictionService> logger)
    {
        _entries = entries;
        _canonical = canonical;
        _primaryCgm = primaryCgm;
        _treatments = treatments;
        _iobCob = iobCob;
        _iobCalculator = iobCalculator;
        _basalRate = basalRate;
        _sensitivity = sensitivity;
        _carbRatio = carbRatio;
        _targetRange = targetRange;
        _therapySettings = therapySettings;
        _insulins = insulins;
        _time = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<GlucosePredictionResponse> GetPredictionsAsync(
        string? profileId = null,
        DateTimeOffset? asOf = null,
        SensorGlucose? latest = null,
        CancellationToken cancellationToken = default)
    {
        var now = asOf ?? _time.GetUtcNow();
        var nowMills = now.ToUnixTimeMilliseconds();

        var orefVersion = OrefVersion();
        _logger.LogInformation("[Predictions] Oref library version: {Version}", orefVersion ?? "unavailable");

        if (orefVersion is null)
        {
            throw new NoForecastToGiveException("The oref library is not available");
        }

        var primary = await PrimaryAsync(now.UtcDateTime, asOf is not null, latest, cancellationToken);
        var newest = (await ReadGlucoseAsync(primary, nowMills - (long)MaxSinceMeasured.TotalMilliseconds, nowMills, cancellationToken))
            .MaxBy(e => e.Mills)
            ?? throw new NoForecastToGiveException("No glucose was measured recently enough for a forecast");
        if (nowMills - ArrivedAt(newest, asOf) > (long)MaxSinceArrival.TotalMilliseconds)
            throw new NoForecastToGiveException("No new glucose arrived recently enough for a forecast");

        // Fetch treatments in the 24h window ending at the anchor. 24h matches what
        // SensorContextEnricher uses; oref discards entries beyond the insulin/carb tails
        // internally, so the wider window is safe and keeps the as-of and live paths
        // identically scoped.
        // Newest first, so that the sums of oref do not depend on how the doses were read.
        var treatments = (await _treatments.GetDosesByRangeAsync(
                fromMills: now.AddHours(-24).ToUnixTimeMilliseconds(),
                toMills: nowMills,
                cancellationToken))
            .OrderByDescending(t => t.Mills)
            .ToList();

        var oldestNeeded = treatments
            .Where(t => CarbsCount(t.Carbs, t.Mills, nowMills))
            .Select(t => t.Mills)
            .Append(newest.Mills)
            .Min();
        var glucoseEntries = await ReadGlucoseAsync(
            primary, oldestNeeded - (long)OrefGlucose.StatusWindow.TotalMilliseconds, nowMills, cancellationToken);

        var orefGlucose = OrefGlucose.EveryFiveMinutes(glucoseEntries
            .Select(e => new OrefModels.GlucoseReading
            {
                Sgv = e.GlucoseMgdl(),
                Date = e.Mills,
                Direction = e.Direction
            }));

        var glucoseStatus = OrefGlucose.StatusOf(orefGlucose)
            ?? throw new NoForecastToGiveException("No reading shortly before the newest one to compare it with");
        _logger.LogInformation("[Predictions] GlucoseStatus: glucose={Glucose}, delta={Delta}",
            glucoseStatus.Glucose, glucoseStatus.Delta);

        var profile = await GetProfileAsync(profileId, nowMills, cancellationToken);
        var hasCarbRatio = profile.CarbRatio is not null;

        var insulin = await _iobCob.ReadInputsAsync(nowMills, cancellationToken);
        // Carbs on board come from the insulin that acted since each meal. A forecast without them, but with the insulin
        // given for them, would show a low that is not coming.
        if (insulin.LacksHiddenInsulin || (hasCarbRatio && insulin.LacksHiddenCarbs))
            throw new NoForecastToGiveException("Insulin older than the history this reader may see can still act");
        var extended = insulin.Boluses
            .Select(b => (b.Id, Delivery: BolusDelivery.Of(b)))
            .Where(b => b.Delivery.ExtendedMs > 0)
            .ToDictionary(b => b.Id, b => b.Delivery);

        var orefTreatments = treatments
            .Where(t => t.EventType != TreatmentTypes.TempBasal)
            .Select(t => new OrefModels.OrefTreatment
            {
                EventType = t.EventType ?? "",
                Mills = t.Mills,
                Insulin = t.RecordId is { } id && extended.ContainsKey(id) ? null : t.Insulin,
                Carbs = hasCarbRatio ? t.Carbs : null,
                // No rate and no length: Treatment.Rate of a bolus with a length is its insulin over that length, which
                // oref would count as basal beside the insulin.
                Duration = 0,
            })
            .ToList();
        // oref reads a bolus as one dose at its time, so an extended one is handed over in the parts it was given in.
        orefTreatments.AddRange(extended.Values.SelectMany(delivery => delivery.Steps(nowMills)).Select(step =>
            new OrefModels.OrefTreatment { EventType = TreatmentTypes.CorrectionBolus, Mills = step.Mills, Insulin = step.Units, Duration = 0 }));
        orefTreatments.AddRange(await DeliveredBasalAsync(profile, insulin, nowMills, cancellationToken));

        var iobData = CalculateIob(profile, orefTreatments, now)
            ?? throw new NoForecastToGiveException("oref could not calculate IOB, so there is no forecast");

        var cob = hasCarbRatio ? CobOfEveryMeal(profile, orefGlucose, orefTreatments, now) : null;

        // Current temp basal (simplified - no active temp)
        var currentTemp = new OrefModels.CurrentTemp { Rate = profile.CurrentBasal, Duration = 0 };

        // Get predictions — `now` anchors oref's determine-basal time reference so an
        // as-of replay produces the forecast the user would have seen at that tick.
        var predictions = GetPredictions(profile, glucoseStatus, iobData, currentTemp, now, cob ?? 0);

        _logger.LogInformation(
            "[Predictions] Result: HasPredictions={HasPredictions}, MainCurve={MainLength}, IobCurve={IobLength}, UamCurve={UamLength}, CobCurve={CobLength}, ZtCurve={ZtLength}",
            predictions != null,
            predictions?.PredictedBg?.Count ?? 0,
            predictions?.PredBgsIob?.Count ?? 0,
            predictions?.PredBgsUam?.Count ?? 0,
            predictions?.PredBgsCob?.Count ?? 0,
            predictions?.PredBgsZt?.Count ?? 0);

        return new GlucosePredictionResponse
        {
            Timestamp = now,
            CurrentBg = glucoseStatus.Glucose,
            Delta = glucoseStatus.Delta,
            EventualBg = predictions is null ? null : OrefGlucose.Eventual(glucoseStatus, iobData, profile.Sens),
            Iob = predictions?.Iob ?? iobData.Iob,
            Cob = cob is null ? null : predictions?.Cob ?? cob,
            CarbsNotCounted = cob is null && treatments.Any(t => t.Carbs > 0),
            IsEstimate = ForecastEstimate.Of(glucoseEntries),
            SensitivityRatio = predictions?.SensitivityRatio,
            IntervalMinutes = 5,
            Algorithm = Nocturne.Core.Models.V4.AidAlgorithm.OpenAps,
            Predictions = new PredictionCurves
            {
                Default = predictions?.PredictedBg,
                IobOnly = predictions?.PredBgsIob,
                Uam = predictions?.PredBgsUam,
                Cob = cob is null ? null : predictions?.PredBgsCob,
                ZeroTemp = predictions?.PredBgsZt
            }
        };
    }

    /// <summary>
    /// The primary CGM when the forecast is made from it: when <paramref name="latest"/> is its reading, or with none
    /// given, when it sends at <paramref name="now"/>.
    /// </summary>
    private async Task<Guid?> PrimaryAsync(DateTime now, bool isPast, SensorGlucose? latest, CancellationToken ct)
    {
        if (latest is not null)
            return await _primaryCgm.InUseAsync(ct) is { } inUse && inUse == latest.PatientDeviceId ? inUse : null;

        // As of a past time, a reading sent just after it does not show that the CGM was sending.
        var notAfter = isPast ? now : DeviceClockSkew.LatestCredible(now);
        return (await _canonical.GetPrimaryAsync(now, notAfter, ct))?.PatientDeviceId;
    }

    /// <summary>
    /// The readings of a span that measured glucose: those of the CGM <paramref name="primary"/>, and without one the
    /// canonical ones. The upper bound is the anchor, so an as-of replay sees only readings dated by then.
    /// </summary>
    /// <remarks>
    /// The step from one sensor to another is not a change of glucose, so a forecast from the primary CGM takes no
    /// reading of another, not even where the primary sent none.
    /// </remarks>
    private async Task<List<Entry>> ReadGlucoseAsync(
        Guid? primary, long fromMills, long nowMills, CancellationToken ct)
    {
        var readings = primary is { } device
            ? (await _canonical.GetUsableOfDeviceAsync(device, fromMills.ToUtcDateTime(), nowMills.ToUtcDateTime(), ct))
                .Select(EntryProjection.FromSensorGlucose)
            : await _entries.QueryEntriesAsync(
                new EntryQuery { Type = "sgv", Count = MaxReadings, FromMills = fromMills, ToMills = nowMills }, ct);
        return readings.Where(OrefGlucose.IsMeasurement).ToList();
    }

    /// <summary>
    /// When the server stored <paramref name="reading"/>. As of a time before that, its own time: replay ages imported
    /// history from there (docs/alerts/engine-semantics.md §8).
    /// </summary>
    private static long ArrivedAt(Entry reading, DateTimeOffset? asOf) =>
        reading.SrvCreated is { } stored && (asOf is not { } at || stored <= at.ToUnixTimeMilliseconds())
            ? stored
            : reading.Mills;

    private static bool CarbsCount(double? carbs, long mills, long nowMills) =>
        carbs >= OrefLeastCarbs && mills >= nowMills - (long)OrefCarbWindow.TotalMilliseconds;

    /// <summary>
    /// Carbs on board from every carb entry that still counts, or null when the readings do not show how much
    /// of them was absorbed.
    /// </summary>
    /// <remarks>
    /// The library counts only the newest carb entry. As in oref0's <c>lib/meal/total.js</c>, each entry is taken
    /// in turn as the meal, with all the carbs since it, and the highest answer holds. An answer for a meal from
    /// before the first reading can only be too high, so it matters only when it is the highest.
    /// </remarks>
    private double? CobOfEveryMeal(
        OrefModels.OrefProfile profile, List<OrefModels.GlucoseReading> readings,
        List<OrefModels.OrefTreatment> treatments, DateTimeOffset now)
    {
        var nowMills = now.ToUnixTimeMilliseconds();
        var meals = treatments
            .Where(t => t.Mills is { } mills && CarbsCount(t.Carbs, mills, nowMills))
            .OrderByDescending(t => t.Mills)
            .ToList();
        if (meals.Count == 0)
            return 0;
        if (readings.Count < LeastReadingsForCob)
            return null;

        var insulin = treatments.Where(t => t.Insulin is not null)
            .Select(t => new OrefModels.OrefTreatment { EventType = t.EventType, Mills = t.Mills, Insulin = t.Insulin })
            .ToList();
        var carbs = 0.0;
        var highest = 0.0;
        var highestUnseen = 0.0;
        foreach (var meal in meals)
        {
            carbs += meal.Carbs!.Value;
            var sinceMeal = new OrefModels.OrefTreatment { EventType = meal.EventType, Mills = meal.Mills, Carbs = carbs };
            if (CalculateCob(profile, readings, [.. insulin, sinceMeal], now)?.Cob is not { } cob)
                return null;
            if (readings[^1].Date <= meal.Mills)
                highest = Math.Max(highest, cob);
            else
                highestUnseen = Math.Max(highestUnseen, cob);
        }

        return highestUnseen > highest ? null : highest;
    }

    /// <summary>
    /// The basal delivered up to <paramref name="nowMills"/>, as the steps basal IOB is worked out from. The window
    /// decides which of two overlapping sources ranks first, so <paramref name="inputs"/> are the ones
    /// <see cref="IIobCobReader.ReadInputsAsync"/> reads.
    /// </summary>
    /// <remarks>
    /// oref skips a record that started longer ago than its insulin action time, even one still running, so a long
    /// piece handed over whole would lose the part that still acts.
    /// </remarks>
    private async Task<IEnumerable<OrefModels.OrefTreatment>> DeliveredBasalAsync(
        OrefModels.OrefProfile profile, IobCobInputs inputs, long nowMills, CancellationToken ct)
    {
        var actingFrom = nowMills - (long)Math.Ceiling(Math.Max(profile.Dia, OrefMinimumDiaHours) * 3_600_000);
        var steps = await _iobCalculator.NetBasalStepsAsync(
            inputs.TempBasals, inputs.Suspensions, nowMills, actingFrom, ct);
        return steps
            .Select(step => new OrefModels.OrefTreatment
            {
                EventType = TreatmentTypes.TempBasal,
                Mills = step.Start,
                // Not the rate the pump ran at: oref subtracts CurrentBasal, the rate scheduled now, from every
                // step, so this is the rate that leaves what was delivered above the schedule of its own time.
                // It is below zero where more was withheld than is scheduled now.
                Rate = profile.CurrentBasal + step.AboveSchedule,
                Duration = step.Minutes,
            });
    }

    /// <inheritdoc />
    /// <remarks>Already marked, from the readings the forecast was made from.</remarks>
    public Task MarkEstimateAsync(GlucosePredictionResponse forecast, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    /// <inheritdoc />
    public async Task<MissingTherapySetting?> MissingSettingAsync(CancellationToken cancellationToken = default) =>
        (await ReadForecastSettingsAsync(null, _time.GetUtcNow().ToUnixTimeMilliseconds(), cancellationToken)).Missing;

    /// <summary>The settings every forecast needs, in force at the time it is made for.</summary>
    private readonly record struct ForecastSettings(
        double Dia, double Sensitivity, double LowTarget, double HighTarget, MissingTherapySetting? Missing);

    /// <summary>
    /// The insulin action time, sensitivity and target range in force at <paramref name="nowMills"/>, or the
    /// first of them that is not set. The one rule for which settings refuse a forecast, for
    /// <see cref="GetProfileAsync"/> and <see cref="MissingSettingAsync"/> alike.
    /// </summary>
    private async Task<ForecastSettings> ReadForecastSettingsAsync(string? profileId, long nowMills, CancellationToken ct)
    {
        if (await _therapySettings.GetDIAAsync(nowMills, profileId, ct) is not { } dia)
            return new ForecastSettings(0, 0, 0, 0, MissingTherapySetting.InsulinActionTime);
        if (await _sensitivity.FindSensitivityAsync(nowMills, profileId, ct) is not { } sensitivity)
            return new ForecastSettings(dia, 0, 0, 0, MissingTherapySetting.Sensitivity);
        if (await _targetRange.FindBGTargetRangeAsync(nowMills, profileId, ct) is not { } target)
            return new ForecastSettings(dia, sensitivity, 0, 0, MissingTherapySetting.Targets);
        return new ForecastSettings(dia, sensitivity, target.Low, target.High, null);
    }

    /// <summary>
    /// Build an oref profile from V4 resolvers, anchored at <paramref name="nowMills"/> so
    /// schedule-driven settings (basal, sensitivity, carb ratio, target) reflect the
    /// active segment at that instant rather than at wall-clock now. The basal schedule is read whether
    /// or not therapy settings exist, as live IOB reads it. Where no basal
    /// schedule is in force the current basal is 0, so a zero temp withholds nothing and the zero-temp
    /// curve follows the IOB curve. With no insulin action time, sensitivity or target range set there is no
    /// forecast, so it throws <see cref="NoForecastException"/>. With no carb ratio the profile carries
    /// none. A store failure reading the profile throws a plain <see cref="InvalidOperationException"/>,
    /// which is a defect and not a "no forecast" refusal: the controller does not answer it as a 404.
    /// </summary>
    private async Task<OrefModels.OrefProfile> GetProfileAsync(
        string? profileId, long nowMills, CancellationToken cancellationToken)
    {
        // Resolve insulin pharmacokinetics from active bolus insulin
        var bolusInsulin = await ResolveBolusInsulinAsync();
        var peak = bolusInsulin is { Peak: > 0 } ? bolusInsulin.Peak : (int?)null;
        var curve = bolusInsulin?.Curve;

        try
        {
            var carbRatio = await _carbRatio.GetCarbRatioAsync(nowMills, profileId, cancellationToken);
            var settings = await ReadForecastSettingsAsync(profileId, nowMills, cancellationToken);
            if (settings.Missing is { } missing)
            {
                throw new NoForecastException(
                    missing, $"No forecast: {EnumWireNames<MissingTherapySetting>.Of(missing)} is not set.");
            }

            var basal = await _basalRate.GetBasalRateAsync(nowMills, profileId, cancellationToken);

            var orefProfile = new OrefModels.OrefProfile
            {
                Dia = settings.Dia,
                CurrentBasal = basal ?? 0,
                Sens = settings.Sensitivity,
                CarbRatio = carbRatio,
                MinBg = settings.LowTarget,
                MaxBg = settings.HighTarget,
                MaxIob = 10.0,
                MaxBasal = 4.0,
                MaxDailyBasal = 2.0
            };

            if (curve != null) orefProfile.Curve = curve;
            // Without a peak the library works out COB with the rapid-acting one, whatever the curve.
            orefProfile.Peak = peak ?? (curve == "ultra-rapid" ? UltraRapidPeak : null);

            return orefProfile;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            LogProfileFailure(ex);
            throw new InvalidOperationException("The profile could not be read, so there is no forecast.", ex);
        }
    }

    private void LogProfileFailure(Exception ex) =>
        _logger.LogWarning(ex, "Failed to resolve profile from V4 resolvers, so there is no forecast");

    private async Task<Core.Models.V4.PatientInsulin?> ResolveBolusInsulinAsync()
    {
        try
        {
            return await _insulins.GetPrimaryBolusInsulinAsync();
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            LogInsulinFallback(ex);
        }

        return null;
    }

    private void LogInsulinFallback(Exception ex) =>
        _logger.LogWarning(ex, "Failed to resolve primary bolus insulin, falling back to defaults");

    /// <summary>
    /// The loaded oref library's version, or null when it is not loaded. A seam over the static
    /// native calls, so tests hold whether or not the library is present.
    /// </summary>
    internal virtual string? OrefVersion() => OrefService.IsAvailable() ? OrefService.GetVersion() : null;

    internal virtual OrefModels.IobData? CalculateIob(
        OrefModels.OrefProfile profile, List<OrefModels.OrefTreatment> treatments, DateTimeOffset now) =>
        OrefService.CalculateIob(profile, treatments, now);

    internal virtual OrefModels.CobResult? CalculateCob(
        OrefModels.OrefProfile profile, List<OrefModels.GlucoseReading> glucose,
        List<OrefModels.OrefTreatment> treatments, DateTimeOffset now) =>
        OrefService.CalculateCob(profile, glucose, treatments, now);

    internal virtual GlucosePredictions? GetPredictions(
        OrefModels.OrefProfile profile, OrefModels.GlucoseStatus glucoseStatus, OrefModels.IobData iobData,
        OrefModels.CurrentTemp currentTemp, DateTimeOffset now, double cob) =>
        OrefService.GetPredictions(profile, glucoseStatus, iobData, currentTemp, now, autosensRatio: 1.0, cob: cob);
}
