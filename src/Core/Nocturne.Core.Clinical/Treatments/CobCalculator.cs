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
    IIobCalculator iobCalculator,
    ISensitivityResolver sensitivityResolver,
    ICarbRatioResolver carbRatioResolver,
    ITherapySettingsResolver therapySettingsResolver,
    IApsSnapshotRepository apsSnapshotRepo
) : ICobCalculator
{
    private const double LIVER_SENS_RATIO = 8.0;
    private const int DELAY_MINUTES = 20;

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

        var treatmentCOB = await CalculateFromTreatmentsAsync(
            carbIntakes, boluses, tempBasals, suspensions, time, onUnknown, ct);
        if (treatmentCOB is null)
            return null;

        var result = new CobResult
        {
            Cob = treatmentCOB.Cob,
            DecayedBy = treatmentCOB.DecayedBy,
            IsDecaying = treatmentCOB.IsDecaying,
            CarbsHr = treatmentCOB.CarbsHr,
            RawCarbImpact = treatmentCOB.RawCarbImpact,
            LastCarbs = treatmentCOB.LastCarbs,
            Source = "Care Portal",
        };

        return result;
    }

    /// <inheritdoc />
    public async Task<CobResult?> CalculateFromTreatmentsAsync(
        List<CarbIntake> carbIntakes,
        List<Bolus>? boluses,
        List<TempBasal>? tempBasals,
        PumpSuspensions suspensions,
        long time,
        Action<IReadOnlyList<MissingTherapySetting>>? onUnknown = null,
        CancellationToken ct = default
    ) =>
        carbIntakes?.Any() == true
            ? await FromCarbIntakesAsync(carbIntakes, boluses, tempBasals, suspensions, time, onUnknown, ct)
            : new CobResult { DecayedBy = 0, IsDecaying = 0, RawCarbImpact = 0 };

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
        async Task<InsulinActivity> TotalActivityAt(long t) =>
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

        if (carbIntakes.Any(c => IsOnBoard(c, time) && !ValueLimits.IsWithin(c.Carbs, ValueLimits.Grams)))
            return null;

        var steps = InsulinActivitySteps.AreNeeded(carbIntakes.Count, boluses?.Count, tempBasals?.Count)
            ? new InsulinActivitySteps(time)
            : null;
        async Task<InsulinActivity> ActivityAt(long t) =>
            steps is null ? await TotalActivityAt(t) : await steps.AtAsync(t, TotalActivityAt);

        var acc = new Accumulator();
        var missing = new SortedSet<MissingTherapySetting>();
        foreach (var carbIntake in SortedByTime(carbIntakes))
        {
            if (!IsOnBoard(carbIntake, time))
                continue;
            var recent = IsRecent(carbIntake, time);
            var rate = await therapySettingsResolver.GetCarbAbsorptionRateAsync(carbIntake.Mills, null, ct);
            if (rate is not { } profileRate || missing.Count > 0)
            {
                if (!recent)
                    continue;
                if (rate is null)
                    missing.Add(MissingTherapySetting.AbsorptionRate);
                if (await carbRatioResolver.GetCarbRatioAsync(carbIntake.Mills, null, ct) is null
                    && !await therapySettingsResolver.TakesNoInsulinAsync(ct))
                    missing.Add(MissingTherapySetting.CarbRatio);
                if (await sensitivityResolver.FindSensitivityAsync(carbIntake.Mills, null, ct) is not null
                    && !(await ActivityAt(carbIntake.Mills)).IobKnown)
                    missing.Add(MissingTherapySetting.InsulinActionTime);
                continue;
            }
            if (Begin(acc, carbIntake, time, profileRate) is not { } step)
                continue;

            var (cCalc, decaysInHr) = step;
            if (decaysInHr > -10)
            {
                var carbRatio = await carbRatioResolver.GetCarbRatioAsync(carbIntake.Mills, null, ct);
                var takesNoInsulin = carbRatio is null && await therapySettingsResolver.TakesNoInsulinAsync(ct);
                var sens = await sensitivityResolver.FindSensitivityAsync(carbIntake.Mills, null, ct);
                InsulinActivity? actStart = sens is null ? null : await ActivityAt(acc.LastDecayedBy);
                InsulinActivity? actEnd = sens is null ? null : await ActivityAt(cCalc.DecayedBy.ToUnixTimeMilliseconds());
                if (!Known(recent || decaysInHr > 0 ? missing : [], carbRatio, takesNoInsulin, actStart, actEnd))
                    continue;
                if (sens is { } sensitivity && carbRatio is { } ratio
                    && actStart?.Value is { } startActivity && actEnd?.Value is { } endActivity)
                    decaysInHr = ApplyDelay(
                        cCalc,
                        decaysInHr,
                        (startActivity + endActivity) / 2.0,
                        sensitivity,
                        ratio,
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
            await sensitivityResolver.FindSensitivityAsync(time, null, ct),
            await carbRatioResolver.GetCarbRatioAsync(time, null, ct),
            await therapySettingsResolver.GetCarbAbsorptionRateAsync(time, null, ct)
        );
    }

    /// <inheritdoc />
    public CobResult? FromCarbIntakes(
        List<CarbIntake> carbIntakes,
        List<Bolus>? boluses,
        List<TempBasal>? tempBasals,
        TherapyTimeline timeline,
        Func<TempBasal, long, double?> scheduledUnder,
        long time,
        Action<IReadOnlyList<MissingTherapySetting>>? onUnknown = null,
        SettledInsulinActivity? settled = null
    )
    {
        // Every value comes from the in-memory timeline, so the tick loop makes no DB round trips.
        // The bolus plus net basal activity the async IOB total gives, computed in-memory.
        InsulinActivity TotalActivityAt(long t)
        {
            var therapy = timeline.SnapshotAt(t);
            if (settled is null)
                return Calculated(t, therapy);
            var (known, value) = settled.At(t, time, therapy, () => Calculated(t, therapy) is var a ? (a.IobKnown, a.Value) : default);
            return new InsulinActivity(known, value);
        }

        InsulinActivity Calculated(long t, TherapySnapshot therapy) =>
            ActivityOf(iobCalculator.FromBoluses(boluses ?? [], therapy, t, deliveredUntil: time))
            + ActivityOf(iobCalculator.FromTempBasals(tempBasals ?? [], therapy, scheduledUnder, t, deliveredUntil: time));

        if (carbIntakes.Any(c => IsOnBoard(c, time) && !ValueLimits.IsWithin(c.Carbs, ValueLimits.Grams)))
            return null;

        var steps = InsulinActivitySteps.AreNeeded(carbIntakes.Count, boluses?.Count, tempBasals?.Count)
            ? new InsulinActivitySteps(time)
            : null;
        InsulinActivity ActivityAt(long t) =>
            steps is null ? TotalActivityAt(t) : steps.At(t, at =>
            {
                var therapy = timeline.SnapshotAt(at);
                return ActivityOf(DosesFor(therapy.Dia), therapy.FindSensitivityAt(at), at);
            });

        // The profiles in force over the window can set different insulin action times.
        var dosesByDia = new List<(double? Dia, List<ActingDose> Doses)>();
        List<ActingDose> DosesFor(double? dia)
        {
            var held = dosesByDia.FindIndex(d => d.Dia == dia);
            if (held >= 0)
                return dosesByDia[held].Doses;
            var doses = ActingDose.Joined(IobCalculator.Doses(
                boluses ?? [], tempBasals ?? [], dia, scheduledUnder, carbIntakes.Min(c => c.Mills), time));
            dosesByDia.Add((dia, doses));
            return doses;
        }

        var acc = new Accumulator();
        var missing = new SortedSet<MissingTherapySetting>();
        foreach (var carbIntake in SortedByTime(carbIntakes))
        {
            if (!IsOnBoard(carbIntake, time))
                continue;
            var recent = IsRecent(carbIntake, time);
            var atCarbs = timeline.SnapshotAt(carbIntake.Mills);
            if (atCarbs.CarbsPerHour is not { } profileRate || missing.Count > 0)
            {
                if (!recent)
                    continue;
                if (atCarbs.CarbsPerHour is null)
                    missing.Add(MissingTherapySetting.AbsorptionRate);
                if (atCarbs.CarbRatioAt(carbIntake.Mills) is null && !atCarbs.TakesNoInsulin)
                    missing.Add(MissingTherapySetting.CarbRatio);
                if (atCarbs.FindSensitivityAt(carbIntake.Mills) is not null && !ActivityAt(carbIntake.Mills).IobKnown)
                    missing.Add(MissingTherapySetting.InsulinActionTime);
                continue;
            }
            if (Begin(acc, carbIntake, time, profileRate) is not { } step)
                continue;

            var (cCalc, decaysInHr) = step;
            if (decaysInHr > -10)
            {
                var carbRatio = atCarbs.CarbRatioAt(carbIntake.Mills);
                var sens = atCarbs.FindSensitivityAt(carbIntake.Mills);
                InsulinActivity? actStart = sens is null ? null : ActivityAt(acc.LastDecayedBy);
                InsulinActivity? actEnd = sens is null ? null : ActivityAt(cCalc.DecayedBy.ToUnixTimeMilliseconds());
                if (!Known(recent || decaysInHr > 0 ? missing : [], carbRatio, atCarbs.TakesNoInsulin, actStart, actEnd))
                    continue;
                if (sens is { } sensitivity && carbRatio is { } ratio
                    && actStart?.Value is { } startActivity && actEnd?.Value is { } endActivity)
                    decaysInHr = ApplyDelay(
                        cCalc,
                        decaysInHr,
                        (startActivity + endActivity) / 2.0,
                        sensitivity,
                        ratio,
                        profileRate,
                        time
                    );
            }

            Finish(acc, carbIntake, cCalc, decaysInHr, profileRate);
        }

        if (missing.Count > 0)
            return Unknown(onUnknown, missing);

        var now = timeline.SnapshotAt(time);
        return ToResult(acc, now.FindSensitivityAt(time), now.CarbRatioAt(time), now.CarbsPerHour);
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
    /// unknown IOB means no insulin action time is set. A null activity or none asked for (no
    /// sensitivity) skips the delay and is not a missing setting. Only insulin delays carbs, so a person
    /// who takes none needs no carb ratio: their carbs absorb at the absorption rate alone.
    /// </summary>
    private static bool Known(
        SortedSet<MissingTherapySetting> missing,
        double? carbRatio,
        bool takesNoInsulin,
        InsulinActivity? actStart,
        InsulinActivity? actEnd)
    {
        var ratioKnown = carbRatio is not null || takesNoInsulin;
        if (!ratioKnown)
            missing.Add(MissingTherapySetting.CarbRatio);
        var iobKnown = actStart?.IobKnown != false && actEnd?.IobKnown != false;
        if (!iobKnown)
            missing.Add(MissingTherapySetting.InsulinActionTime);
        return ratioKnown && iobKnown;
    }

    /// <param name="IobKnown">The IOB the activity belongs to is known; false means no insulin action time is set.</param>
    /// <param name="Value">The insulin activity; null when the IOB is unknown or no sensitivity is set at that instant.</param>
    internal readonly record struct InsulinActivity(bool IobKnown, double? Value)
    {
        public static InsulinActivity operator +(InsulinActivity a, InsulinActivity b) =>
            new(a.IobKnown && b.IobKnown, a.Value + b.Value);
    }

    /// <summary>
    /// The insulin activity behind the carb delay. A device total carries no activity, which counts
    /// as none; a calculated total with no activity has no sensitivity to scale it by.
    /// </summary>
    private static InsulinActivity ActivityOf(IobResult iob) =>
        new(iob.Iob is not null, iob.ReportedByDevice ? 0.0 : iob.Activity);

    /// <summary>The activity <see cref="ActivityOf(IobResult)"/> gives, of insulin held as <paramref name="doses"/>.</summary>
    private static InsulinActivity ActivityOf(List<ActingDose> doses, double? sensitivity, long time)
    {
        var activity = 0.0;
        foreach (var dose in doses)
        {
            if (dose.Mills > time)
                continue;
            if (dose.Dia is null || dose.IsUnknownAt(time))
                return new InsulinActivity(false, null);
            if (double.IsNaN(dose.Units))
                continue;
            activity += IobCalculator.UnitActivity(dose, time);
        }

        return new InsulinActivity(true, sensitivity * activity);
    }

    private sealed class Accumulator
    {
        public double TotalCob;
        public CarbIntake? LastCarbs;
        public double IsDecaying;
        public long LastDecayedBy;
    }

    private static List<CarbIntake> SortedByTime(List<CarbIntake>? carbIntakes) =>
        (carbIntakes ?? []).OrderBy(c => c.Mills).ToList();

    /// <summary>A decay slower than <see cref="ValueLimits.Minutes"/> is one that does not end, and its end may be no date.</summary>
    private static DateTimeOffset Later(DateTimeOffset time, double minutes) =>
        time.AddMinutes(double.IsNaN(minutes) ? 0 : Math.Clamp(minutes, -ValueLimits.Minutes, ValueLimits.Minutes));

    private static bool IsOnBoard(CarbIntake carbIntake, long time) =>
        carbIntake.Carbs > 0 && carbIntake.Mills < time;

    /// <summary>
    /// Whether a setting <paramref name="carbIntake"/> lacks makes the COB unknown even where the carbs may be absorbed.
    /// For an older one that needs an absorption rate that leaves them on board even without the carb delay.
    /// </summary>
    private static bool IsRecent(CarbIntake carbIntake, long time) =>
        HoursUntil(carbIntake.Mills, time) >= -IIobCobReader.RecentCarbHours;

    private static double HoursUntil(long mills, long time) =>
        (mills - time) / 1000.0 / 60.0 / 60.0;

    private static double CarbsPerHour(CarbIntake carbIntake, double profileRate) =>
        carbIntake.AbsorptionTime is >= 0 and <= ValueLimits.AbsorptionMinutes and var minutes
            ? carbIntake.Carbs / (minutes / 60.0)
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

        cCalc.DecayedBy = Later(cCalc.DecayedBy, delayMinutes);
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
    /// The carb impact is null when the carb ratio, absorption rate or sensitivity at the read time is
    /// not set, where Nightscout's arithmetic on the missing value gives NaN, which it sends as null.
    /// </summary>
    private static CobResult ToResult(
        Accumulator acc,
        double? sens,
        double? carbRatio,
        double? carbAbsorptionRate
    ) =>
        new()
        {
            DecayedBy = acc.LastDecayedBy,
            IsDecaying = acc.IsDecaying,
            CarbsHr = carbAbsorptionRate,
            RawCarbImpact = sens is { } sensitivity && carbRatio is { } ratio && carbAbsorptionRate is { } rate
                ? (((acc.IsDecaying * sensitivity) / ratio) * rate) / 60.0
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
        decayedBy = Later(decayedBy, additionalMinutes);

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
    /// The device COB that holds at <paramref name="time"/> by <see cref="DeviceReadings.At"/>; a pump
    /// reports no COB. Null where the calculation holds.
    /// </summary>
    public async Task<CobResult?> GetDeviceCobAsync(long time, bool live, CancellationToken ct = default)
    {
        if ((await DeviceReadings.ReadAtAsync(apsSnapshotRepo, null, time, live, ct)).Cob is not { } reading)
            return null;

        return new CobResult
        {
            Cob = reading.Cob!.Value,
            Source = reading.Name,
            Device = reading.Device,
            Mills = reading.CobTime,
            ReportedByDevice = true,
            DeviceAlgorithm = reading.Algorithm,
            DeviceHoldsUntil = reading.CobHoldsUntil,
        };
    }

    #endregion
}
