using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Treatments;

/// <summary>
/// V4-native COB calculator operating on <see cref="CarbIntake"/> records.
/// Implements the decay algorithm on V4 domain types directly.
/// </summary>
/// <seealso cref="ICobCalculator"/>
public class CobCalculator(
    ILogger<CobCalculator> logger,
    IIobCalculator iobCalculator,
    ISensitivityResolver sensitivityResolver,
    ICarbRatioResolver carbRatioResolver,
    ITherapySettingsResolver therapySettingsResolver,
    IApsSnapshotRepository apsSnapshotRepo
) : ICobCalculator
{
    private const double LIVER_SENS_RATIO = 8.0;
    private const int DELAY_MINUTES = 20;

    private const double DEFAULT_SENSITIVITY = 95.0;

    /// <inheritdoc />
    public async Task<CobResult?> CalculateTotalAsync(
        List<CarbIntake> carbIntakes,
        List<Bolus>? boluses,
        List<TempBasal>? tempBasals,
        PumpSuspensions suspensions,
        long time,
        bool live = false,
        Action<IReadOnlyList<MissingTherapySetting>>? onUnknown = null,
        CancellationToken ct = default
    )
    {
        // A reported COB of exactly zero is a real value ("no carbs on board"), not a missing one.
        if (await GetDeviceCobAsync(time, live, ct) is { } deviceCob)
        {
            return deviceCob;
        }

        var treatmentCOB =
            carbIntakes?.Any() == true
                ? await FromCarbIntakesAsync(carbIntakes, boluses, tempBasals, suspensions, time, onUnknown, ct)
                : new CobResult { DecayedBy = 0, IsDecaying = 0, RawCarbImpact = 0 };
        if (treatmentCOB is null)
            return null;

        var result = new CobResult
        {
            Cob = treatmentCOB.Cob,
            Activity = treatmentCOB.Activity,
            DecayedBy = treatmentCOB.DecayedBy,
            IsDecaying = treatmentCOB.IsDecaying,
            CarbsHr = treatmentCOB.CarbsHr,
            RawCarbImpact = treatmentCOB.RawCarbImpact,
            LastCarbs = treatmentCOB.LastCarbs,
            Source = "Care Portal",
            TreatmentCOB = treatmentCOB,
        };

        return result;
    }

    internal async Task<CobResult?> FromCarbIntakesAsync(
        List<CarbIntake> carbIntakes,
        List<Bolus>? boluses,
        List<TempBasal>? tempBasals,
        PumpSuspensions suspensions,
        long time,
        Action<IReadOnlyList<MissingTherapySetting>>? onUnknown = null,
        CancellationToken ct = default
    )
    {
        // Insulin activity for the dynamic carb-delay calc comes from the full IOB total
        // (boluses + temp basals + device snapshots). Carbs still absorbing ask for times after the
        // requested one, and a temp still running has delivered nothing past it.
        async Task<double?> ActivityAt(long t) =>
            ActivityOf(
                await iobCalculator.CalculateTotalAsync(
                    boluses ?? [],
                    tempBasals,
                    suspensions,
                    t,
                    deliveredUntil: time,
                    ct: ct
                )
            );

        var acc = new Accumulator();
        var missing = new SortedSet<MissingTherapySetting>();
        foreach (var carbIntake in SortedByTime(carbIntakes))
        {
            if (!IsOnBoard(carbIntake, time))
                continue;
            var rate = await therapySettingsResolver.GetCarbAbsorptionRateAsync(carbIntake.Mills, null, ct);
            if (rate is not { } profileRate || missing.Count > 0)
            {
                if (rate is null)
                    missing.Add(MissingTherapySetting.AbsorptionRate);
                if (await carbRatioResolver.GetCarbRatioAsync(carbIntake.Mills, null, ct) is null)
                    missing.Add(MissingTherapySetting.CarbRatio);
                if (await ActivityAt(carbIntake.Mills) is null)
                    missing.Add(MissingTherapySetting.InsulinActionTime);
                continue;
            }
            if (Begin(acc, carbIntake, time, profileRate) is not { } step)
                continue;

            var (cCalc, decaysInHr) = step;
            if (decaysInHr > -10)
            {
                var carbRatio = await carbRatioResolver.GetCarbRatioAsync(carbIntake.Mills, null, ct);
                var actStart = await ActivityAt(acc.LastDecayedBy);
                var actEnd = await ActivityAt(cCalc.DecayedBy.ToUnixTimeMilliseconds());
                if (!Known(missing, carbRatio, actStart, actEnd))
                    continue;
                decaysInHr = ApplyDelay(
                    cCalc,
                    decaysInHr,
                    (actStart!.Value + actEnd!.Value) / 2.0,
                    await GetSensitivityOrDefaultAsync(carbIntake.Mills, ct),
                    carbRatio!.Value,
                    profileRate,
                    time
                );
            }

            Finish(acc, carbIntake, cCalc, decaysInHr, profileRate);
        }

        if (missing.Count > 0)
            return Unknown(onUnknown, missing);

        return ToResult(
            acc,
            await GetSensitivityOrDefaultAsync(time, ct),
            await carbRatioResolver.GetCarbRatioAsync(time, null, ct),
            await therapySettingsResolver.GetCarbAbsorptionRateAsync(time, null, ct)
        );
    }

    /// <inheritdoc />
    public CobResult? FromCarbIntakes(
        List<CarbIntake> carbIntakes,
        List<Bolus>? boluses,
        List<TempBasal>? tempBasals,
        TherapySnapshot snapshot,
        Func<TempBasal, long, double?> scheduledUnder,
        long time,
        Action<IReadOnlyList<MissingTherapySetting>>? onUnknown = null
    )
    {
        // Every value comes from the in-memory snapshot, so the tick loop makes no DB round trips.
        double SensitivityAt(long t) =>
            snapshot.SensitivityAt(t) is var s && s > 0 ? s : DEFAULT_SENSITIVITY;

        // The bolus plus net basal activity the async IOB total gives, computed in-memory.
        double? ActivityAt(long t) =>
            ActivityOf(iobCalculator.FromBoluses(boluses ?? [], snapshot, t))
            + ActivityOf(iobCalculator.FromTempBasals(tempBasals ?? [], snapshot, scheduledUnder, t, deliveredUntil: time));

        var acc = new Accumulator();
        var missing = new SortedSet<MissingTherapySetting>();
        foreach (var carbIntake in SortedByTime(carbIntakes))
        {
            if (!IsOnBoard(carbIntake, time))
                continue;
            if (snapshot.CarbsPerHour is not { } profileRate || missing.Count > 0)
            {
                if (snapshot.CarbsPerHour is null)
                    missing.Add(MissingTherapySetting.AbsorptionRate);
                if (snapshot.CarbRatioAt(carbIntake.Mills) is null)
                    missing.Add(MissingTherapySetting.CarbRatio);
                if (ActivityAt(carbIntake.Mills) is null)
                    missing.Add(MissingTherapySetting.InsulinActionTime);
                continue;
            }
            if (Begin(acc, carbIntake, time, profileRate) is not { } step)
                continue;

            var (cCalc, decaysInHr) = step;
            if (decaysInHr > -10)
            {
                var carbRatio = snapshot.CarbRatioAt(carbIntake.Mills);
                var actStart = ActivityAt(acc.LastDecayedBy);
                var actEnd = ActivityAt(cCalc.DecayedBy.ToUnixTimeMilliseconds());
                if (!Known(missing, carbRatio, actStart, actEnd))
                    continue;
                decaysInHr = ApplyDelay(
                    cCalc,
                    decaysInHr,
                    (actStart!.Value + actEnd!.Value) / 2.0,
                    SensitivityAt(carbIntake.Mills),
                    carbRatio!.Value,
                    profileRate,
                    time
                );
            }

            Finish(acc, carbIntake, cCalc, decaysInHr, profileRate);
        }

        if (missing.Count > 0)
            return Unknown(onUnknown, missing);

        return ToResult(acc, SensitivityAt(time), snapshot.CarbRatioAt(time), snapshot.CarbsPerHour);
    }

    #region Private Helpers

    private static CobResult? Unknown(
        Action<IReadOnlyList<MissingTherapySetting>>? onUnknown, SortedSet<MissingTherapySetting> missing)
    {
        onUnknown?.Invoke([.. missing]);
        return null;
    }

    /// <summary>
    /// Whether the carb delay has what it needs; adds what it lacks to <paramref name="missing"/>. An
    /// unknown insulin activity means no insulin action time is set.
    /// </summary>
    private static bool Known(
        SortedSet<MissingTherapySetting> missing, double? carbRatio, double? actStart, double? actEnd)
    {
        if (carbRatio is null)
            missing.Add(MissingTherapySetting.CarbRatio);
        if (actStart is null || actEnd is null)
            missing.Add(MissingTherapySetting.InsulinActionTime);
        return carbRatio is not null && actStart is not null && actEnd is not null;
    }

    /// <summary>
    /// The insulin activity behind the carb delay; null while the IOB is unknown. A device total
    /// carries no activity, which counts as none.
    /// </summary>
    private static double? ActivityOf(IobResult iob) => iob.Iob is null ? null : iob.Activity ?? 0.0;

    private sealed class Accumulator
    {
        public double TotalCob;
        public CarbIntake? LastCarbs;
        public double IsDecaying;
        public long LastDecayedBy;
    }

    private static List<CarbIntake> SortedByTime(List<CarbIntake>? carbIntakes) =>
        (carbIntakes ?? []).OrderBy(c => c.Mills).ToList();

    private static bool IsOnBoard(CarbIntake carbIntake, long time) =>
        carbIntake.Carbs > 0 && carbIntake.Mills < time;

    private static double HoursUntil(long mills, long time) =>
        (mills - time) / 1000.0 / 60.0 / 60.0;

    private static double CarbsPerHour(CarbIntake carbIntake, double profileRate) =>
        carbIntake.AbsorptionTime.HasValue
            ? carbIntake.Carbs / (carbIntake.AbsorptionTime.Value / 60.0)
            : profileRate;

    private static (CobCalcResult Calc, double DecaysInHr)? Begin(
        Accumulator acc,
        CarbIntake carbIntake,
        long currentTime,
        double profileRate
    )
    {
        acc.LastCarbs = carbIntake;
        var cCalc = CobCalc(carbIntake, acc.LastDecayedBy, currentTime, profileRate);
        return cCalc is null
            ? null
            : (cCalc, HoursUntil(cCalc.DecayedBy.ToUnixTimeMilliseconds(), currentTime));
    }

    private static double ApplyDelay(
        CobCalcResult cCalc,
        double decaysInHr,
        double avgActivity,
        double sens,
        double carbRatio,
        double profileRate,
        long currentTime
    )
    {
        var delayedCarbs = carbRatio * ((avgActivity * LIVER_SENS_RATIO) / sens);
        var delayMinutes = Math.Round((delayedCarbs / profileRate) * 60);
        if (delayMinutes <= 0)
            return decaysInHr;

        cCalc.DecayedBy = cCalc.DecayedBy.AddMinutes(delayMinutes);
        return HoursUntil(cCalc.DecayedBy.ToUnixTimeMilliseconds(), currentTime);
    }

    private static void Finish(
        Accumulator acc,
        CarbIntake carbIntake,
        CobCalcResult cCalc,
        double decaysInHr,
        double profileRate
    )
    {
        acc.LastDecayedBy = cCalc.DecayedBy.ToUnixTimeMilliseconds();

        if (decaysInHr > 0)
        {
            acc.TotalCob += Math.Min(carbIntake.Carbs, decaysInHr * profileRate);
            acc.IsDecaying = cCalc.IsDecaying;
        }
        else
        {
            acc.TotalCob = 0;
        }
    }

    /// <summary>
    /// The carb impact is null when the carb ratio or absorption rate at the read time is not set,
    /// where Nightscout's arithmetic on the missing value gives NaN, which it sends as null.
    /// </summary>
    private static CobResult ToResult(
        Accumulator acc,
        double sens,
        double? carbRatio,
        double? carbAbsorptionRate
    ) =>
        new()
        {
            DecayedBy = acc.LastDecayedBy,
            IsDecaying = acc.IsDecaying,
            CarbsHr = carbAbsorptionRate,
            RawCarbImpact = carbRatio is { } ratio && carbAbsorptionRate is { } rate
                ? (((acc.IsDecaying * sens) / ratio) * rate) / 60.0
                : null,
            Cob = acc.TotalCob,
            LastCarbs = acc.LastCarbs,
        };

    private static CobCalcResult? CobCalc(
        CarbIntake carbIntake,
        long lastDecayedBy,
        long time,
        double profileRate
    )
    {
        if (carbIntake.Carbs <= 0)
        {
            return null;
        }

        const int delay = DELAY_MINUTES;
        var carbTime = DateTimeOffset.FromUnixTimeMilliseconds(carbIntake.Mills);

        var carbsMin = CarbsPerHour(carbIntake, profileRate) / 60.0;
        var decayedBy = carbTime;
        var minutesleft =
            lastDecayedBy > 0 ? (lastDecayedBy - carbIntake.Mills) / 1000.0 / 60.0 : 0.0;

        var additionalMinutes = Math.Max(delay, minutesleft) + (carbIntake.Carbs / carbsMin);
        decayedBy = decayedBy.AddMinutes(additionalMinutes);

        var initialCarbs =
            delay > minutesleft
                ? Convert.ToInt32(carbIntake.Carbs)
                : Convert.ToInt32(carbIntake.Carbs) + (minutesleft * carbsMin);

        var startDecay = carbTime.AddMinutes(delay);
        var isDecaying =
            time < lastDecayedBy || time > startDecay.ToUnixTimeMilliseconds() ? 1.0 : 0.0;

        return new CobCalcResult
        {
            InitialCarbs = initialCarbs,
            DecayedBy = decayedBy,
            IsDecaying = isDecaying,
            CarbTime = carbTime,
        };
    }

    /// <summary>
    /// The device COB that holds at <paramref name="time"/> by <see cref="DeviceReadings.At"/>, read
    /// from the newest APS snapshot in its window; a pump reports no COB. Null where the calculation holds.
    /// </summary>
    internal async Task<CobResult?> GetDeviceCobAsync(long time, bool live, CancellationToken ct = default)
    {
        var (from, to) = DeviceReportedValues.Window(time, live);
        var aps = (await apsSnapshotRepo.GetAsync(
            from: from.ToUtcDateTime(),
            to: to.ToUtcDateTime(),
            device: null, source: null, limit: 1, offset: 0, descending: true, ct: ct))
            .Select(s => new DeviceReading(
                s.Timestamp.ToMills(), DeviceSource.Aps, s.Iob, s.Cob,
                Name: s.AidAlgorithm == AidAlgorithm.Loop ? "Loop" : "OpenAPS", Device: s.Device));

        if (new DeviceReadings(aps, []).At(time, live).Cob is not { } reading)
            return null;

        return new CobResult
        {
            Cob = reading.Cob!.Value,
            Source = reading.Name,
            Device = reading.Device,
            Mills = reading.Mills,
            ReportedByDevice = true,
        };
    }

    private async Task<double> GetSensitivityOrDefaultAsync(long time, CancellationToken ct)
    {
        try
        {
            var value = await sensitivityResolver.GetSensitivityAsync(time, null, ct);
            return value > 0 ? value : DEFAULT_SENSITIVITY;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to resolve sensitivity at {Time}; using default.", time);
            return DEFAULT_SENSITIVITY;
        }
    }

    #endregion
}
