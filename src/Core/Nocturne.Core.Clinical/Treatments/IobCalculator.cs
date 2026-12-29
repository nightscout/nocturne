using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Treatments;

/// <summary>
/// V4-native IOB calculator operating on <see cref="Bolus"/> and <see cref="TempBasal"/> records.
/// A record's own <see cref="TreatmentInsulinContext"/> overrides the profile DIA and chooses its
/// insulin curve (<see cref="CalcInsulin"/>). Insulin with no curve of its own, read while no DIA is
/// set, has no IOB to give, so every part and total it reaches is unknown (null). How long it acts is unknown
/// too, so it reaches only a reading in the <see cref="DailyProfileCalculator.ActingMs"/> after it was given.
/// </summary>
/// <seealso cref="IIobCalculator"/>
public class IobCalculator(
    ITherapySettingsResolver therapySettings,
    ISensitivityResolver sensitivity,
    IBasalSegmentService basalSegments,
    IApsSnapshotRepository apsSnapshotRepo,
    IPumpSnapshotRepository pumpSnapshotRepo,
    IStateSpanRepository stateSpans
) : IIobCalculator
{
    // Constants from legacy implementation (identical to IobService)
    private const double SCALE_FACTOR_BASE = 3.0;
    private const double MAX_IOB_MINUTES = 180.0;
    private const double IOB_JS_PEAK_MINUTES = 75.0;

    /// <summary>Insulin given over time, net basal and the extended part of a bolus alike, is read in chunks of this length.</summary>
    internal const long DELIVERY_CHUNK_MS = 5 * 60 * 1000;

    // oref0's custom peak limits, 50-120 minutes rapid-acting and 35-100 ultra-rapid, joined because a
    // record's Curve is not reliable: AAPS records are all stamped rapid-acting.
    private const int MIN_RECORD_PEAK_MINUTES = 35;
    private const int MAX_RECORD_PEAK_MINUTES = 120;

    // oref0's minimum DIA for the exponential curves, also used by AAPS and Trio. The curve needs a peak
    // under half the DIA, so some floor is required.
    private const double MIN_EXPONENTIAL_DIA_HOURS = 5.0;

    // COB asks for the total at several instants over the same temps and cutoff, so the schedule
    // they read is the same and is read once.
    private (long From, long To, ScheduledBasal Scheduled)? _scheduled;

    /// <inheritdoc />
    public async Task<IobResult> CalculateTotalAsync(
        List<Bolus> boluses,
        List<TempBasal>? tempBasals,
        PumpSuspensions suspensions,
        long time,
        long? deliveredUntil = null,
        bool live = false,
        CancellationToken ct = default
    )
    {
        // A reported IOB of zero (or negative, after a long low temp) is a real device value.
        var deviceResult = await GetDeviceIobAsync(time, live, ct);

        var bolusResult = boluses?.Any() == true ? FromBoluses(boluses, time, deliveredUntil ?? time) : null;

        if (deviceResult is not null)
        {
            // Nightscout reports the IOB its treatments give beside a device's own.
            if (bolusResult?.Iob > 0)
            {
                deviceResult.TreatmentIob = bolusResult.Iob;
            }

            return deviceResult;
        }

        return await LocalTotalAsync(bolusResult, tempBasals, suspensions, time, deliveredUntil, ct);
    }

    /// <inheritdoc />
    public Task<IobResult> CalculateFromTreatmentsAsync(
        List<Bolus> boluses, List<TempBasal>? tempBasals, PumpSuspensions suspensions, long time, CancellationToken ct = default) =>
        LocalTotalAsync(boluses?.Any() == true ? FromBoluses(boluses, time) : null, tempBasals, suspensions, time, null, ct);

    private async Task<IobResult> LocalTotalAsync(
        IobResult? bolusResult,
        List<TempBasal>? tempBasals,
        PumpSuspensions suspensions,
        long time,
        long? deliveredUntil,
        CancellationToken ct)
    {
        var cutoff = Math.Min(deliveredUntil ?? time, time);
        var basalResult = tempBasals?.Any() == true || suspensions.Until(cutoff).Any()
            ? await FromTempBasalsAsync(tempBasals ?? [], suspensions, time, deliveredUntil ?? time, ct)
            : null;

        return Total(bolusResult, basalResult);
    }

    /// <inheritdoc />
    public IobContribution? CalcBolus(Bolus bolus, long currentTime)
    {
        if (bolus.Insulin <= 0)
        {
            return new IobContribution { IobContrib = 0, ActivityContrib = 0 };
        }

        var profileDia = HasOwnCurve(bolus.InsulinContext)
            ? null
            : therapySettings.GetDIAAsync(currentTime, null).GetAwaiter().GetResult();
        var sens = sensitivity.FindSensitivityAsync(currentTime, null).GetAwaiter().GetResult();

        return CalcDelivery(BolusDelivery.Of(bolus), bolus.InsulinContext, profileDia, sens, currentTime, currentTime);
    }

    /// <inheritdoc />
    public IobContribution? CalcBolus(Bolus bolus, TherapySnapshot snapshot, long time) =>
        CalcDelivery(BolusDelivery.Of(bolus), bolus.InsulinContext, snapshot.Dia, snapshot.FindSensitivityAt(time), time, time);

    /// <summary>
    /// What remains at <paramref name="time"/> of what <paramref name="delivery"/> gave up to
    /// <paramref name="deliveredUntil"/>, each step on the curve from its own start (<see cref="CalcInsulin"/>).
    /// </summary>
    private static IobContribution? CalcDelivery(
        BolusDelivery delivery, TreatmentInsulinContext? context, double? profileDia, double? sens, long time, long deliveredUntil)
    {
        var iob = 0.0;
        double? activity = 0.0;
        var hasCurve = CurveDia(context, profileDia) is not null;
        foreach (var (mills, units) in delivery.Steps(Math.Min(deliveredUntil, time)))
        {
            if (!hasCurve && mills < NoCurveReadStart(deliveredUntil))
                continue;
            if (CalcInsulin(units, mills, context, profileDia, sens, time) is not { } contribution)
                return null;
            iob += contribution.IobContrib;
            activity += contribution.ActivityContrib;
        }

        return new IobContribution { IobContrib = iob, ActivityContrib = activity };
    }

    /// <summary>
    /// The DIA the curve of insulin carrying <paramref name="context"/> runs for: the record's own
    /// when it sets one above zero, raised to <see cref="MIN_EXPONENTIAL_DIA_HOURS"/> on the exponential curve, else the profile's,
    /// which is null when none is set. One past <see cref="ValueLimits.InsulinActionHours"/> counts as not set.
    /// </summary>
    internal static double? CurveDia(TreatmentInsulinContext? context, double? profileDia) =>
        OwnDia(context) ?? profileDia.OrUnknown(ValueLimits.InsulinActionHours);

    private static double? OwnDia(TreatmentInsulinContext? context) =>
        context is null || !ValueLimits.IsWithin(context.Dia, ValueLimits.InsulinActionHours) ? null
        : context.Peak > 0 ? Math.Max(context.Dia, MIN_EXPONENTIAL_DIA_HOURS)
        : context.Dia > 0 ? context.Dia
        : null;

    /// <summary>
    /// The start of the time in which insulin with no curve leaves a reading unknown. It is counted from
    /// <paramref name="deliveredUntil"/>, the reading's own time, because COB asks for the activity at other instants.
    /// </summary>
    private static long NoCurveReadStart(long deliveredUntil) => deliveredUntil - DailyProfileCalculator.ActingMs;

    /// <summary>Whether insulin carrying <paramref name="context"/> runs on a curve of its own, so <see cref="CurveDia"/> never reads the profile's.</summary>
    private static bool HasOwnCurve(TreatmentInsulinContext? context) => OwnDia(context) is not null;

    /// <summary>
    /// What remains of <paramref name="units"/> delivered at <paramref name="deliveredMills"/>, and
    /// how fast it is acting, in sensitivity units per minute (null activity when no sensitivity is set). Insulin whose record has its own peak
    /// follows <see cref="ExponentialInsulinCurve"/>, as AAPS and Trio do; other insulin follows the
    /// iob.js curve (<see cref="CalcLegacyInsulin"/>). Negative units give negative IOB and activity.
    /// Null when the insulin has no curve DIA (<see cref="CurveDia"/>).
    /// </summary>
    private static IobContribution? CalcInsulin(
        double units, long deliveredMills, TreatmentInsulinContext? context, double? profileDia, double? sens, long currentTime)
    {
        if (CurveDia(context, profileDia) is not { } dia)
            return null;
        if (context is not { Peak: > 0 })
            return CalcLegacyInsulin(units, deliveredMills, dia, sens, currentTime);

        var minutes = (currentTime - deliveredMills) / 60_000.0;
        var peak = Math.Clamp(context.Peak, MIN_RECORD_PEAK_MINUTES, MAX_RECORD_PEAK_MINUTES);
        return new IobContribution
        {
            IobContrib = units * ExponentialInsulinCurve.IobFraction(minutes, peak, dia * 60),
            ActivityContrib = sens * units * ExponentialInsulinCurve.ActivityFraction(minutes, peak, dia * 60),
        };
    }

    /// <summary>
    /// The iob.js curve: two fitted polynomials meeting at a fixed 75-minute peak, on a time scaled
    /// by <c>3 / DIA</c> so that it ends at DIA.
    /// </summary>
    private static IobContribution CalcLegacyInsulin(
        double units, long deliveredMills, double dia, double? sens, long currentTime)
    {
        const double peak = IOB_JS_PEAK_MINUTES;
        var scaleFactor = SCALE_FACTOR_BASE / dia;

        var minAgo = (scaleFactor * (currentTime - deliveredMills)) / 1000.0 / 60.0;

        // Before peak (0-75 minutes): curved rise
        if (minAgo < peak)
        {
            var x1 = minAgo / 5.0 + 1.0;
            var iobContrib = units * Math.Max(0.0, 1.0 - 0.001852 * x1 * x1 + 0.001852 * x1);
            var activityContrib =
                sens * units * (2.0 / dia / 60.0 / peak) * minAgo;

            return new IobContribution
            {
                IobContrib = iobContrib,
                ActivityContrib = activityContrib,
            };
        }

        // After peak (75-180 minutes): curved decline
        if (minAgo < MAX_IOB_MINUTES)
        {
            var x2 = (minAgo - peak) / 5.0;
            var iobContrib =
                units * Math.Max(0.0, 0.001323 * x2 * x2 - 0.054233 * x2 + 0.55556);
            var activityContrib =
                sens
                * units
                * (2.0 / dia / 60.0 - ((minAgo - peak) * 2.0) / dia / 60.0 / (60.0 * 3.0 - peak));

            return new IobContribution
            {
                IobContrib = iobContrib,
                ActivityContrib = activityContrib,
            };
        }

        // After 180 minutes: no IOB remaining
        return new IobContribution { IobContrib = 0, ActivityContrib = 0 };
    }

    /// <inheritdoc />
    public IobResult FromBoluses(List<Bolus> boluses, long currentTime) =>
        FromBoluses(boluses, currentTime, currentTime);

    private IobResult FromBoluses(List<Bolus> boluses, long currentTime, long deliveredUntil)
    {
        // Every bolus reads DIA and sensitivity at currentTime, so each is resolved once for the
        // batch rather than per bolus: a resolver call is several database round-trips, and an
        // automated-bolus history holds dozens of boluses inside one DIA window. Lazy, so a batch
        // whose boluses all carry their own insulin context never asks for the profile DIA.
        var profileDia = new Lazy<double?>(
            () => therapySettings.GetDIAAsync(currentTime, null).GetAwaiter().GetResult());
        var sens = new Lazy<double?>(
            () => sensitivity.FindSensitivityAsync(currentTime, null).GetAwaiter().GetResult());

        return FromBolusesCore(
            boluses,
            currentTime,
            deliveredUntil,
            context => HasOwnCurve(context) ? null : profileDia.Value,
            () => sens.Value);
    }

    /// <inheritdoc />
    public IobResult FromBoluses(List<Bolus> boluses, TherapySnapshot snapshot, long time, long deliveredUntil)
    {
        // Resolved once for the batch: a series reads a day of boluses at each tick, and the lookup is a time zone conversion.
        var sens = new Lazy<double?>(() => snapshot.FindSensitivityAt(time));
        return FromBolusesCore(boluses, time, deliveredUntil, _ => snapshot.Dia, () => sens.Value);
    }

    private static IobResult FromBolusesCore(
        List<Bolus> boluses,
        long currentTime,
        long deliveredUntil,
        Func<TreatmentInsulinContext?, double?> profileDia,
        Func<double?> sens)
    {
        if (boluses?.Any() != true)
        {
            return new IobResult
            {
                Iob = 0.0,
                BolusIob = 0.0,
                Activity = 0.0,
                Source = "Care Portal",
            };
        }

        double? totalIob = 0.0;
        double? totalActivity = 0.0;
        Bolus? lastBolus = null;
        var shapeUnknown = false;

        foreach (var bolus in boluses.Where(b => b.Mills <= currentTime && b.Insulin > 0))
        {
            var delivery = BolusDelivery.Of(bolus);
            var dia = profileDia(bolus.InsulinContext);
            var actsUntil = BolusDelivery.LatestEnd(bolus) + CurveDia(bolus.InsulinContext, dia) * 3_600_000.0;
            var doseKnown = ValueLimits.IsWithin(bolus.Insulin, ValueLimits.InsulinUnits);
            if (!doseKnown && currentTime >= actsUntil)
                continue;

            var contribution = doseKnown
                ? CalcDelivery(delivery, bolus.InsulinContext, dia, sens(), currentTime, deliveredUntil)
                : null;
            // Said for as long as it can act, which is past the point where the sum has none of it left.
            shapeUnknown |= delivery.ShapeUnknown && currentTime < actsUntil;

            totalIob += contribution?.IobContrib;
            totalActivity += contribution?.ActivityContrib;

            if (contribution is null or { IobContrib: > 0 } && (lastBolus == null || bolus.Mills > lastBolus.Mills))
            {
                lastBolus = bolus;
            }
        }

        var bolusIob = totalIob is { } sum ? RoundToThreeDecimals(sum) : (double?)null;
        return new IobResult
        {
            Iob = bolusIob,
            BolusIob = bolusIob,
            Activity = totalActivity,
            LastBolus = lastBolus,
            ExtendedBolusCountedWhole = shapeUnknown,
            Source = "Care Portal",
        };
    }

    /// <inheritdoc />
    public IobResult FromTempBasals(
        List<TempBasal> pieces,
        TherapySnapshot snapshot,
        Func<TempBasal, long, double?> scheduledUnder,
        long time,
        long deliveredUntil)
    {
        return FromTempBasalsCore(
            pieces,
            time,
            deliveredUntil,
            snapshot.Dia,
            snapshot.FindSensitivityAt(time),
            scheduledUnder);
    }

    private async Task<IobResult> FromTempBasalsAsync(
        List<TempBasal> tempBasals, PumpSuspensions suspensions, long time, long readAt, CancellationToken ct)
    {
        var cutoff = Math.Min(readAt, time);
        var pieces = StatisticsService.ClipOverlappingTempBasals(tempBasals, suspensions, cutoff);
        if (pieces.Count == 0 || pieces[0].StartMills >= cutoff)
        {
            return FromTempBasalsCore([], time, readAt, null, null, (_, _) => 0);
        }

        var scheduled = await ScheduledAsync(ScheduledBasal.ReadStart(pieces, pieces[0].StartMills), cutoff, ct);
        var dia = await therapySettings.GetDIAAsync(time, null, ct);
        var sens = await sensitivity.FindSensitivityAsync(time, null, ct);

        return FromTempBasalsCore(pieces, time, readAt, dia, sens, scheduled.Under);
    }

    private async Task<ScheduledBasal> ScheduledAsync(long from, long to, CancellationToken ct)
    {
        if (_scheduled is { } held && held.From == from && held.To == to)
            return held.Scheduled;

        var profile = new List<BasalSegment>();
        await foreach (var segment in basalSegments.GetSegmentsAsync(from, to + 1, ct))
            profile.Add(segment);
        var scheduled = new ScheduledBasal(profile, await ScheduledBasal.OverridesAsync(stateSpans, from, to, ct));
        _scheduled = (from, to, scheduled);
        return scheduled;
    }

    /// <param name="pieces">As <see cref="StatisticsService.ClipOverlappingTempBasals"/> returns them: ordered by start, each with an end.</param>
    /// <param name="time">The instant the IOB is read at; the insulin curve is evaluated here.</param>
    /// <param name="deliveredUntil">When delivery stops, in Unix milliseconds, if that is before <paramref name="time"/>.</param>
    /// <param name="profileDia">The profile DIA in hours, which a piece with a curve of its own overrides; null when none is set.</param>
    /// <param name="sens">The insulin sensitivity the net basal converts to glucose by; null when none is set, which leaves the activity unknown.</param>
    /// <param name="scheduledUnder">The scheduled rate under a piece at an instant.</param>
    private static IobResult FromTempBasalsCore(
        List<TempBasal> pieces,
        long time,
        long deliveredUntil,
        double? profileDia,
        double? sens,
        Func<TempBasal, long, double?> scheduledUnder)
    {
        var cutoff = Math.Min(deliveredUntil, time);
        double? basalIob = null;
        double? activity = 0.0;

        foreach (var piece in pieces)
        {
            if (piece.StartMills >= cutoff)
                break;

            if (HasUnknownRate(piece) && !(time >= piece.EndMills!.Value + CurveDia(piece.InsulinContext, profileDia) * 3_600_000.0))
                return new IobResult { Source = "Care Portal" };

            var contribution = CalcNetBasal(
                piece,
                Math.Min(piece.EndMills!.Value, cutoff),
                profileDia,
                sens,
                scheduledUnder,
                time,
                deliveredUntil);

            if (contribution is null)
                return new IobResult { Source = "Care Portal" };

            basalIob = (basalIob ?? 0) + contribution.IobContrib;
            activity += contribution.ActivityContrib;
        }

        var rounded = basalIob is { } sum ? RoundToThreeDecimals(sum) : (double?)null;
        return new IobResult
        {
            Iob = rounded ?? 0.0,
            BasalIob = rounded,
            Activity = activity,
            Source = "Care Portal",
        };
    }

    /// <summary>Whether <paramref name="piece"/> holds a rate that no pump gives.</summary>
    private static bool HasUnknownRate(TempBasal piece) => piece.Rate is not null && piece.DeliveredRate() is null;

    /// <summary>
    /// Net basal insulin on board from one delivered temp basal piece, on the model oref0, Loop,
    /// AAPS and Trio share. The piece's rate less the scheduled rate under it
    /// (<see cref="ScheduledBasal.Under"/>) is delivered in <see cref="DELIVERY_CHUNK_MS"/> chunks
    /// from its start, the last one partial, and each chunk decays from its own start on the same
    /// insulin curve as a bolus (<see cref="CalcInsulin"/>).
    /// A temp below the schedule, or a suspend, withholds insulin, so its chunks are negative and so
    /// are the IOB and activity they give. A chunk with no scheduled rate under it gives none
    /// (<see cref="IBasalSegmentService"/>). Delivery stops at <paramref name="deliveryEnd"/>, the
    /// caller's cutoff at the latest; the curve is read at <paramref name="time"/>, which can be
    /// later. Null when a chunk delivers net insulin that has no curve DIA.
    /// </summary>
    private static IobContribution? CalcNetBasal(
        TempBasal piece,
        long deliveryEnd,
        double? profileDia,
        double? sens,
        Func<TempBasal, long, double?> scheduledUnder,
        long time,
        long deliveredUntil)
    {
        var iob = 0.0;
        double? activity = 0.0;

        // Chunks delivered a full DIA ago have left the curve, so the walk starts at the first that has not.
        var firstChunkStart = FirstChunkAfter(
            piece.StartMills,
            time - CurveDia(piece.InsulinContext, profileDia) * 3_600_000.0 ?? NoCurveReadStart(deliveredUntil));

        for (var chunkStart = firstChunkStart; chunkStart < deliveryEnd; chunkStart += DELIVERY_CHUNK_MS)
        {
            if (NetBasalChunk(piece, chunkStart, deliveryEnd, scheduledUnder) is not { Units: not 0 and var units })
                continue;

            if (CalcInsulin(units, chunkStart, piece.InsulinContext, profileDia, sens, time) is not { } contribution)
                return null;
            iob += contribution.IobContrib;
            activity += contribution.ActivityContrib;
        }

        return new IobContribution { IobContrib = iob, ActivityContrib = activity };
    }

    /// <summary>
    /// The chunk of <paramref name="piece"/> that starts at <paramref name="start"/>, against the schedule under it;
    /// null when either rate is unknown.
    /// </summary>
    /// <remarks>
    /// A percent temp's Rate was resolved against the schedule at its start, so one that crosses a schedule boundary
    /// keeps that rate after it.
    /// </remarks>
    private static NetBasalStep? NetBasalChunk(
        TempBasal piece, long start, long deliveryEnd, Func<TempBasal, long, double?> scheduledUnder) =>
        piece.DeliveredRate() is { } rate && scheduledUnder(piece, start) is { } scheduled
            ? new NetBasalStep(start, Math.Min(start + DELIVERY_CHUNK_MS, deliveryEnd), rate - scheduled)
            : null;

    /// <summary>
    /// The insulin <see cref="FromBoluses(List{Bolus}, TherapySnapshot, long, long)"/> and
    /// <see cref="FromTempBasals"/> read up to <paramref name="deliveredUntil"/>, as single doses: each step of a
    /// bolus and each chunk of net basal, with the length and peak of its curve. The length is null when none is set.
    /// Net basal that has stopped acting by <paramref name="actingAfter"/> is left out, and so is insulin with no
    /// curve from before <see cref="NoCurveReadStart"/>.
    /// </summary>
    internal static IEnumerable<ActingDose> Doses(
        IEnumerable<Bolus> boluses,
        IEnumerable<TempBasal> pieces,
        double? profileDia,
        Func<TempBasal, long, double?> scheduledUnder,
        long actingAfter,
        long deliveredUntil)
    {
        foreach (var bolus in boluses)
        {
            if (!(bolus.Insulin > 0) || bolus.Mills > deliveredUntil)
                continue;
            var dia = CurveDia(bolus.InsulinContext, profileDia);
            if (!ValueLimits.IsWithin(bolus.Insulin, ValueLimits.InsulinUnits))
            {
                yield return ActingDose.OfUnknownUnits(bolus.Mills, BolusDelivery.LatestEnd(bolus) + dia * 3_600_000.0);
                continue;
            }

            foreach (var (mills, units) in BolusDelivery.Of(bolus).Steps(deliveredUntil))
            {
                if (dia is not null || mills >= NoCurveReadStart(deliveredUntil))
                    yield return new ActingDose(mills, units, dia, bolus.InsulinContext?.Peak ?? 0);
            }
        }

        foreach (var piece in pieces)
        {
            var dia = CurveDia(piece.InsulinContext, profileDia);
            var end = Math.Min(piece.EndMills!.Value, deliveredUntil);
            if (HasUnknownRate(piece))
            {
                if (piece.StartMills < deliveredUntil)
                    yield return ActingDose.OfUnknownUnits(piece.StartMills, piece.EndMills.Value + dia * 3_600_000.0);
                continue;
            }

            var first = FirstChunkAfter(
                piece.StartMills, actingAfter - dia * 3_600_000.0 ?? NoCurveReadStart(deliveredUntil));
            for (var start = first; start < end; start += DELIVERY_CHUNK_MS)
            {
                if (NetBasalChunk(piece, start, end, scheduledUnder) is { Units: not 0 and var units })
                    yield return new ActingDose(start, units, dia, piece.InsulinContext?.Peak ?? 0);
            }
        }
    }

    /// <summary>How fast <paramref name="dose"/> acts at <paramref name="time"/>, in units per minute.</summary>
    internal static double UnitActivity(ActingDose dose, long time) =>
        CalcInsulin(
            dose.Units, dose.Mills,
            dose.Peak > 0 ? new TreatmentInsulinContext { Dia = dose.Dia!.Value, Peak = dose.Peak } : null,
            dose.Dia, 1, time)!.ActivityContrib!.Value;

    /// <summary>The start of the first chunk of a piece that starts later than <paramref name="after"/>.</summary>
    private static long FirstChunkAfter(long pieceStart, double after)
    {
        var passed = after - pieceStart;
        return passed >= 0
            ? pieceStart + ((long)Math.Floor(passed / DELIVERY_CHUNK_MS) + 1) * DELIVERY_CHUNK_MS
            : pieceStart;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<NetBasalStep>> NetBasalStepsAsync(
        List<TempBasal> tempBasals, PumpSuspensions suspensions, long time, long since, CancellationToken ct = default)
    {
        var pieces = StatisticsService.ClipOverlappingTempBasals(tempBasals, suspensions, time);
        if (pieces.Count == 0 || pieces[0].StartMills >= time)
            return [];

        var scheduled = await ScheduledAsync(pieces[0].StartMills, time, ct);
        var steps = new List<NetBasalStep>();
        foreach (var piece in pieces)
        {
            var deliveryEnd = Math.Min(piece.EndMills!.Value, time);
            for (var start = FirstChunkAfter(piece.StartMills, since - 1); start < deliveryEnd; start += DELIVERY_CHUNK_MS)
            {
                if (NetBasalChunk(piece, start, deliveryEnd, scheduled.Under) is { } step)
                    steps.Add(step);
            }
        }

        return steps;
    }

    /// <summary>
    /// The local total, whose bolus and net basal parts, each rounded as reported, add up to its
    /// <see cref="IobResult.Iob"/>. Either part unknown makes the total and both parts unknown.
    /// </summary>
    private static IobResult Total(IobResult? bolus, IobResult? basal)
    {
        if (bolus is { Iob: null } || basal is { Iob: null })
            return new IobResult { LastBolus = bolus?.LastBolus, Source = "Care Portal" };

        var bolusIob = bolus is null ? 0.0 : bolus.BolusIob!.Value;
        var basalIob = basal?.BasalIob;
        return new IobResult
        {
            Iob = RoundToThreeDecimals(bolusIob + (basalIob ?? 0.0)),
            BolusIob = bolusIob,
            BasalIob = basalIob,
            Activity = (bolus is null ? 0.0 : bolus.Activity) + (basal is null ? 0.0 : basal.Activity),
            LastBolus = bolus?.LastBolus,
            ExtendedBolusCountedWhole = bolus?.ExtendedBolusCountedWhole == true,
            Source = "Care Portal",
        };
    }

    /// <summary>
    /// The device IOB that holds at <paramref name="time"/> by <see cref="DeviceReadings.At"/>; null where
    /// the calculation holds.
    /// </summary>
    public async Task<IobResult?> GetDeviceIobAsync(long time, bool live, CancellationToken ct = default)
    {
        if ((await DeviceReadings.ReadAtAsync(apsSnapshotRepo, pumpSnapshotRepo, time, live, ct)).Iob is not { } reading)
            return null;

        return new IobResult
        {
            Iob = RoundToThreeDecimals(reading.Iob!.Value),
            BolusIob = reading.BolusIob,
            BasalIob = reading.BasalIob,
            DeviceActivity = reading.Activity,
            DeviceBasaliob = reading.Name == DeviceReading.OpenApsName ? reading.BasalIob : null,
            Source = reading.Name,
            Device = reading.Device,
            Mills = reading.IobTime,
            ReportedByDevice = true,
            DeviceAlgorithm = reading.Algorithm,
            DeviceHoldsUntil = reading.IobHoldsUntil,
            DeviceCorrelationId = reading.CorrelationId,
        };
    }

    #region Helper Methods

    /// <summary>Nightscout's <c>roundToThreeDecimals</c>, which rounds a midpoint up; Nightscout's IOB is never negative.</summary>
    private static double RoundToThreeDecimals(double num) => ScaledRounding.Round(num, 3, MidpointRounding.AwayFromZero);

    #endregion
}
