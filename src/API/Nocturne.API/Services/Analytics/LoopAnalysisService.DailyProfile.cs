using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Schedules;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Analytics;

internal sealed partial class LoopAnalysisService
{
    public async Task<DailyProfileResponse> GetDailyProfileAsync(
        LoopAnalysisFilter filter, TimeZoneInfo zone, CancellationToken ct = default)
    {
        var (primary, comparison, names) = await ForRangesAsync(
            filter,
            window => LoadDailyProfileAsync(window, zone, filter, ct),
            (loaded, window) => DailyProfileCalculator.Calculate(
                loaded.Inputs, Mask(filter, window, zone, loaded.Sources), window.From, window.To));
        return new DailyProfileResponse { Primary = primary, Comparison = comparison, ProfileNames = names };
    }

    public async Task<DailyProfileResponse> GetDailyProfileForDaysAsync(
        LoopAnalysisFilter filter, TimeZoneInfo zone, DayCondition days, CancellationToken ct = default)
    {
        var (primary, comparison, names) = await ForRangesAsync(
            filter,
            window => LoadDailyProfileAsync(window, zone, filter, ct),
            (loaded, window) =>
            {
                var mask = Mask(filter, window, zone, loaded.Sources);
                var (firstDay, starts) = LocalSlotBinning.DayStarts(window.From, window.To, zone);
                var exclusions = IntervalSet.Of(loaded.Sources.DataExclusions);
                var selection = DayConditions.Select(
                    days, firstDay, starts, zone,
                    [.. loaded.Inputs.Glucose.Where(g => !exclusions.Contains(g.Mills)).OrderBy(g => g.Mills)],
                    loaded.Inputs.Carbs, loaded.Sources.Exercise, loaded.Sources.Illness, loaded.Inputs.HistoryVisibleFrom,
                    new MillsInterval(window.From, window.To));
                var kept = DayConditions.Instants(selection, firstDay, starts);
                var range = DailyProfileCalculator.Calculate(
                    loaded.Inputs, mask with { Analysed = mask.Analysed.Intersect(kept), Glucose = mask.Glucose.Intersect(kept) },
                    window.From, window.To);
                range.DaySelection = selection;
                return range;
            });
        return new DailyProfileResponse { Primary = primary, Comparison = comparison, ProfileNames = names };
    }

    /// <param name="Inputs">What <see cref="DailyProfileCalculator"/> computes the window's daily profile from.</param>
    /// <param name="Sources">The records the filter's mask is built from.</param>
    /// <param name="Timeline">The therapy settings in force over the window, which the IOB/COB was computed against.</param>
    /// <param name="CarbIntakes">The carb entries read, from before the window for the carbs still acting.</param>
    /// <param name="Common">The records read for the window, which the pages built on this one read beyond its inputs.</param>
    private sealed record DailyProfileLoaded(
        DailyProfileInputs Inputs, LoopAnalysisMaskSources Sources, TherapyTimeline Timeline, List<CarbIntake> CarbIntakes, Common Common) : ILoaded;

    /// <param name="window">The range to load, read back further for carbs and device IOB/COB still acting at its start.</param>
    /// <param name="zone">The time zone the window is binned into days in, carried on the inputs.</param>
    /// <param name="filter">Gives now, which a temp basal still running stops at, and the history clamp's visible edge.</param>
    /// <param name="ct">Cancels the operation.</param>
    private async Task<DailyProfileLoaded> LoadDailyProfileAsync(
        Window window, TimeZoneInfo zone, LoopAnalysisFilter filter, CancellationToken ct)
    {
        var from = window.From;
        var to = window.To;
        var series = window.Series;
        var lookbackUtc = (series.FirstTick - DailyProfileCalculator.ActingMs).ToUtcDateTime();

        // Carbs are read to the window's end, past the series' last tick, because the calculable time
        // counts them. Snapshots are read from before the series' device read start, because the
        // open-loop mask reads them too.
        var carbTask = carbIntakeRepository.GetAsync(series.CarbReadStart.ToUtcDateTime(), to.ToUtcDateTime(), null, null, int.MaxValue, descending: false, ct: ct);
        var deviceReadUntil = series.DeviceReadEnd.ToUtcDateTime();
        var apsTask = apsSnapshotRepository.GetIobCobPointsAsync(lookbackUtc, deviceReadUntil, ct);
        var pumpTask = pumpSnapshotRepository.GetIobPointsAsync(lookbackUtc, deviceReadUntil, ct);
        var commonTask = LoadCommonAsync(window, filter, ct);
        await Task.WhenAll(carbTask, apsTask, pumpTask, commonTask);

        var carbs = (await carbTask).ToList();
        var apsPoints = await apsTask;
        var common = await commonTask;
        var now = filter.Now.ToMills();
        var delivery = await DeliveryAsync(common, window, now, ct);

        var iobCob = IobCobSeries.Build(
            iobCalculator, cobCalculator, common.Boluses, carbs, common.TempBasals, common.Suspensions, delivery.Timeline, delivery.Scheduled,
            DeviceReadings.Of(apsPoints, await pumpTask),
            series.FirstTick, series.LastTick, now, series.IntervalMs, ct);

        var visibleFrom = filter.HistoryVisibleFrom?.ToMills();
        var inputs = new DailyProfileInputs
        {
            Zone = zone,
            Glucose = [.. common.Glucose.Select(g => new GlucoseSample(g.Mills, g.Mgdl))],
            Insulin = delivery.Insulin,
            Carbs = [.. carbs.Where(c => c.Mills >= from && c.Mills < to).Select(c => new CarbEvent(c.Mills, c.Carbs, c.CorrelationId))],
            IobCob = iobCob,
            IobCobIntervalMs = TickMs,
            HistoryVisibleFrom = visibleFrom,
            LongestDiaMs = IobCobSeries.LongestDiaMs(
                common.Boluses.Where(b => b.Insulin > 0).Select(b => b.InsulinContext)
                    .Concat(common.TempBasals.Select(t => t.InsulinContext)),
                delivery.Timeline, Math.Max(series.FirstTick, visibleFrom ?? series.FirstTick), series.LastTick),
            CalculatedIobCobTime = DailyProfileCalculator.CalculableIobCobTime(
                delivery.Evidence,
                [.. common.Boluses.Where(b => b.Insulin > 0)
                    .SelectMany(b => BolusDelivery.Of(b).Steps(now).Select(s => (s.Mills, b.InsulinContext)))],
                carbs.Where(c => c.Carbs > 0).Select(c => c.Mills),
                delivery.Timeline),
            TargetAt = await TargetRangesAsync(
                common.Profiles, ActiveTemporaryTargets(common.Spans, to), to, ct),
        };

        return new DailyProfileLoaded(
            inputs, Sources(common, LoopStates(apsPoints.Where(p => p.Timestamp <= to.ToUtcDateTime())), to), delivery.Timeline, carbs, common);
    }

    /// <summary>
    /// The target range in force at an instant: a running temporary target, read in mg/dL as
    /// <see cref="TemporaryTargetUnits"/> reads it, else the schedule. The schedule is the
    /// activation's own targets when it carries them, else the profile's stored version in force, as
    /// <see cref="ActiveSchedule"/> reads it for one instant, in the
    /// time zone <see cref="ActiveSchedule.TimezoneAt"/> gives for that instant.
    /// </summary>
    internal async Task<Func<long, (double Low, double High)?>> TargetRangesAsync(
        IReadOnlyList<ProfileSpan> profiles,
        IEnumerable<(StateSpan Span, MillsInterval Interval)> temporaryTargets,
        long to,
        CancellationToken ct)
    {
        var versions = await profileVersions.GetVersionsByProfileAsync(targetRangeScheduleRepository, profiles, ct);
        var settings = await profileVersions.GetVersionsByProfileAsync(therapySettingsRepository, profiles, ct);
        var patientTimezone = await profileVersions.GetPatientTimezoneAsync(patientRecordRepository, ct);
        var zones = new ZoneCache();

        var temporary = StepTimeline<(double Low, double High)>.LatestStartedWins(temporaryTargets
            .Select(t => (t.Interval, Range: TemporaryTargetRange(t.Span)))
            .Where(t => t.Range is not null)
            .Select(t => new Step<(double Low, double High)>(t.Interval.Start, t.Interval.End, t.Range!.Value)));
        var scheduled = StepTimeline<ProfileSpan>.LatestStartedWins(
            profiles.Select(p => new Step<ProfileSpan>(p.StartMills, p.EndMills ?? to, p)));

        return mills =>
        {
            if (temporary.TryAt(mills, out var target))
                return target;
            if (!scheduled.TryAt(mills, out var span))
                return null;
            var entries = ActiveSchedule.EntriesOf(
                span.Schedules,
                ProfileVersionCache.ActiveAt(versions[span.ProfileName], mills.ToUtcDateTime()),
                stored => stored.Entries,
                snapshot => snapshot.Targets);
            if (entries is null)
                return null;
            var shifted = ActiveSchedule.ShiftedMills(mills, span.Adjustment);
            var timezone = ActiveSchedule.TimezoneAt(patientTimezone, span.Schedules?.Timezone, settings[span.ProfileName], mills);
            return ScheduleResolution.FindRangeAtTime(
                entries, ScheduleEntryTime.SecondsOfDay(shifted, zones.Of(timezone)));
        };
    }

    private static (double Low, double High)? TemporaryTargetRange(StateSpan span)
    {
        var (top, bottom) = TemporaryTargetUnits.ToMgdl(
            (double?)span.Metadata.TryReadDecimal("targetTop"),
            (double?)span.Metadata.TryReadDecimal("targetBottom"),
            span.Metadata.TryReadString("units"));
        return (bottom ?? top, top ?? bottom) is (double low, double high) ? (low, high) : null;
    }
}
