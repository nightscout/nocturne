using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.LoopAnalysis;

/// <summary>A carb entry with the fat and protein logged with it.</summary>
public readonly record struct LoggedCarbs(long Mills, double Grams, double? FatGrams = null, double? ProteinGrams = null);

/// <summary>Everything the Recurring events page is computed from, fetched once for every range it covers.</summary>
/// <remarks>
/// The series must reach past each end of the range by the longest look back and look ahead of
/// any rule (<see cref="RecurringEventsCalculator.LookbackMs"/>, <see cref="RecurringEventsCalculator.LookaheadMs"/>).
/// </remarks>
public sealed record RecurringEventsInputs
{
    /// <summary>The zone every rule's clock times are read in.</summary>
    public required TimeZoneInfo Zone { get; init; }

    public IReadOnlyList<GlucoseSample> Glucose { get; init; } = [];

    /// <summary>Manual and automatic boluses.</summary>
    public IReadOnlyList<InsulinDose> Doses { get; init; } = [];

    public IReadOnlyList<LoggedCarbs> Carbs { get; init; } = [];

    /// <summary>Where each unannounced rise starts (<see cref="UnannouncedRises"/>).</summary>
    public IReadOnlyList<long> Rises { get; init; } = [];

    /// <summary>The unannounced rises <see cref="Rises"/> is read from, for the meal announcement profile.</summary>
    public IReadOnlyList<EventAnchor> RiseAnchors { get; init; } = [];

    /// <summary><see cref="LoopAnalysisMaskSources.Exercise"/>.</summary>
    public IReadOnlyList<MillsInterval> Exercise { get; init; } = [];

    /// <summary>
    /// The time the active masks that can remove exercise take out: the exercise, override and
    /// temporary target masks (<see cref="ExerciseMaskTime"/>).
    /// </summary>
    public IReadOnlyList<MillsInterval> ExerciseMasks { get; init; } = [];

    /// <summary>Time whose readings are left out: compression lows, sensor errors.</summary>
    public IReadOnlyList<MillsInterval> DataExclusions { get; init; } = [];

    /// <summary>Site, cannula and pod changes and pod activations.</summary>
    public IReadOnlyList<long> SiteChanges { get; init; } = [];

    /// <summary>Insulin on board at an instant, U, where known.</summary>
    public Func<long, double?> IobAt { get; init; } = static _ => null;

    /// <inheritdoc cref="LoopAnalysisFilter.Now"/>
    /// <remarks>A rule whose look ahead ends after it is not checked for that event.</remarks>
    public long Now { get; init; } = long.MaxValue;

    /// <summary>
    /// The inputs over the Daily profile's series: its readings outside the data exclusions, its
    /// boluses, its IOB as Meals and events reads it (<see cref="EventSeries.IobAt"/>), and the
    /// unannounced rises in it, every climb no carb entry or carbs on board announced, answered by
    /// the loop or not.
    /// </summary>
    public static RecurringEventsInputs Of(
        DailyProfileInputs series,
        LoopAnalysisMaskSources sources,
        LoopAnalysisMasks masks,
        IEnumerable<LoggedCarbs> carbs,
        IEnumerable<long> siteChanges,
        long now)
    {
        var exclusions = IntervalSet.Of(sources.DataExclusions);
        var events = new EventSeries(series, exclusions);
        var rises = UnannouncedRises.Find(events.Readings, exclusions, series.Carbs, series.Insulin, requireCorroboration: false, events.CobAt).Anchors;
        return new RecurringEventsInputs
        {
            Zone = series.Zone,
            Glucose = events.Readings,
            Doses = series.Insulin.Doses,
            Carbs = [.. carbs],
            Rises = [.. rises.Select(a => a.Mills)],
            RiseAnchors = rises,
            Exercise = sources.Exercise,
            ExerciseMasks = ExerciseMaskTime(masks, sources),
            DataExclusions = sources.DataExclusions,
            SiteChanges = [.. siteChanges],
            IobAt = events.IobAt,
            Now = now,
        };
    }

    /// <summary>
    /// The time the active masks that can remove exercise take out. An exercise preset set as an
    /// override or a temporary target is exercise (<see cref="LoopAnalysisMaskSources.Exercise"/>), so
    /// those masks can remove it too.
    /// </summary>
    public static IReadOnlyList<MillsInterval> ExerciseMaskTime(LoopAnalysisMasks masks, LoopAnalysisMaskSources sources)
    {
        var time = new List<MillsInterval>();
        if (masks.ExcludeExercise) time.AddRange(sources.Exercise);
        if (masks.ExcludeOverrides) time.AddRange(sources.Overrides);
        if (masks.ExcludeTemporaryTargets) time.AddRange(sources.TemporaryTargets);
        return time;
    }
}

/// <summary>
/// The Recurring events page: each rule's occurrences one by one, counted, with the circumstance
/// they most often share. Every rule is fixed and stated by its detector's constants; the page
/// states what happened, never what it means for a setting.
/// </summary>
/// <remarks>
/// <para>
/// Lows and highs are the glucose statistics' episodes (<see cref="GlucoseEpisodes"/>) over the
/// consensus limits every report counts them by, so a low here is a low in every report. Clock
/// times are local to <see cref="RecurringEventsInputs.Zone"/>.
/// </para>
/// <para>
/// An occurrence counts when the instant it is dated by falls in the range's analysed time
/// (<see cref="LoopAnalysisMask.Analysed"/>), as an anchor does on Meals and events. What decides
/// it reads the data around it, masked or not, except readings under a data exclusion.
/// </para>
/// </remarks>
public static class RecurringEventsCalculator
{
    private const long DayMs = 24 * LocalSlotBinning.HourMs;

    /// <summary>The span <see cref="RecurringEventResult.PerWeek"/> is a rate over.</summary>
    private const long WeekMs = 7 * DayMs;

    /// <summary>The consensus low limit, as every report counts lows.</summary>
    public const double LowMgdl = GlucoseConstants.TargetBottomMgdl;

    /// <summary>The consensus high limit, as every report counts time above range.</summary>
    public const double HighMgdl = GlucoseConstants.TargetTopMgdl;

    /// <summary>Carb entries this close after a meal's first entry are part of the meal: a meal is often logged food by food.</summary>
    public const long MealMergeMs = 30 * LocalSlotBinning.MinuteMs;

    /// <summary>
    /// How long before an unannounced rise a manual bolus is its bolus: a pre-bolus for a meal not
    /// logged is commonly up to an hour ahead, as <see cref="EventAnchors.BolusBeforeMealMs"/> allows.
    /// </summary>
    public const long RiseBolusBeforeMs = EventAnchors.BolusBeforeMealMs;

    /// <summary>How long after a rise starts a manual bolus is still its bolus: one given once the climb shows.</summary>
    public const long RiseBolusAfterMs = 15 * LocalSlotBinning.MinuteMs;

    /// <summary>How long after a rise starts the loop's automatic boluses are counted as its answer to it.</summary>
    public const long RiseAutomaticBolusMs = 2 * LocalSlotBinning.HourMs;

    /// <summary>
    /// How far before the range a rule reads: the site change a long high is dated against, which
    /// reaches furthest back of any rule.
    /// </summary>
    public const long LookbackMs = LongHighDetector.SiteChangeLookbackMs;

    /// <summary>
    /// How far after the range a rule reads: a late rise's six hours after its meal, the longest
    /// look ahead of any rule.
    /// </summary>
    public const long LookaheadMs = LateRiseAfterMealDetector.ToMs;

    /// <summary>
    /// How far before an occurrence what decides it reads, the site day aside: a low is dated against a
    /// dose up to <see cref="LowAfterDoseDetector.LookbackMs"/> before it, and a rise's bolus comes up
    /// to <see cref="RiseBolusBeforeMs"/> before the rise. A rise that early is found only with the
    /// carbs, climb and stable stretch before it that <see cref="UnannouncedRises"/> reads.
    /// </summary>
    public const long HistoryLookbackMs =
        LowAfterDoseDetector.LookbackMs + RiseBolusBeforeMs
        + UnannouncedRises.CarbsBeforeMs + UnannouncedRises.MergeMs + UnannouncedRises.StableMs;

    /// <summary>
    /// <paramref name="mask"/> less the time a history-clamped caller cannot decide: before the visible
    /// edge and <see cref="HistoryLookbackMs"/> after it (<see cref="VisibleHistory.ReadableFrom"/>).
    /// </summary>
    /// <param name="historyVisibleFrom">See <see cref="LoopAnalysisFilter.HistoryVisibleFrom"/>.</param>
    public static LoopAnalysisMask Readable(LoopAnalysisMask mask, long? historyVisibleFrom)
    {
        var readableFrom = VisibleHistory.ReadableFrom(historyVisibleFrom, HistoryLookbackMs);
        if (readableFrom == long.MinValue)
            return mask;
        var readable = IntervalSet.Of(readableFrom, long.MaxValue);
        return new LoopAnalysisMask(mask.Analysed.Intersect(readable), mask.Glucose.Intersect(readable));
    }

    /// <param name="mask">The range's mask, <see cref="Readable"/> for a history-clamped caller.</param>
    /// <param name="mealAnnouncement">
    /// How meals were logged over the range, which decides whether the meal rules are checked. With
    /// no profile, or one with no style, the analysed time is too short to tell.
    /// </param>
    /// <param name="listOccurrences">Whether to list the occurrences; the comparison range's are not shown.</param>
    public static RecurringEventsRange Calculate(
        RecurringEventsInputs inputs,
        LoopAnalysisMask mask,
        long from,
        long to,
        MealAnnouncementProfile? mealAnnouncement,
        bool listOccurrences = true)
    {
        var mealStyle = mealAnnouncement?.Style;
        var context = new RecurringEventsContext(
            inputs, mask, from, to, mealRulesChecked: mealStyle is { } checkedStyle && checkedStyle != MealAnnouncementStyle.Unannounced);
        var analysedMs = mask.Analysed.TotalMs;
        var noGlucose = !context.Readings.Any(r => context.Counts(r.Mills));

        var detections = new Dictionary<RecurringEventKind, Func<Detection>>
        {
            [RecurringEventKind.LowAfterDose] = () => LowAfterDoseDetector.Detect(context),
            [RecurringEventKind.OvernightLow] = () => OvernightLowDetector.Detect(context),
            [RecurringEventKind.EarlyMorningRise] = () => EarlyMorningRiseDetector.Detect(context),
            [RecurringEventKind.LongHigh] = () => LongHighDetector.Detect(context),
            [RecurringEventKind.RiseAfterMeal] = () => RiseAfterMealDetector.Detect(context),
            [RecurringEventKind.LateRiseAfterMeal] = () => LateRiseAfterMealDetector.Detect(context),
            [RecurringEventKind.RiseWithoutCarbs] = () => RiseWithoutCarbsDetector.Detect(context),
            [RecurringEventKind.DropDuringExercise] = () => DropDuringExerciseDetector.Detect(context),
        };

        var events = new List<RecurringEventResult>();
        foreach (var kind in Enum.GetValues<RecurringEventKind>())
        {
            var result = new RecurringEventResult { Kind = kind, ByHour = [.. new int[24]] };
            events.Add(result);
            if (noGlucose)
            {
                result.NotCheckedReason = RecurringEventNotCheckedReason.NoGlucose;
                continue;
            }
            if (StartsFromLoggedMeals(kind))
            {
                if (mealStyle is not { } style)
                {
                    result.NotCheckedReason = RecurringEventNotCheckedReason.TooLittleAnalysedTime;
                    continue;
                }
                if (style == MealAnnouncementStyle.Unannounced)
                {
                    result.NotCheckedReason = RecurringEventNotCheckedReason.MealsNotLogged;
                    continue;
                }
                result.MealsPartlyLogged = style == MealAnnouncementStyle.Partial;
            }
            if (kind == RecurringEventKind.DropDuringExercise && context.ExerciseMasked)
            {
                result.NotCheckedReason = RecurringEventNotCheckedReason.ExerciseMasked;
                continue;
            }

            var detection = detections[kind]();
            var found = detection.Found.OrderByDescending(f => f.Mills).ToList();
            result.Count = found.Count;
            result.PerWeek = analysedMs > 0 ? SlotSummary.Round(found.Count * (double)WeekMs / analysedMs) : null;
            result.Breakdown = found.Count > 0 ? detection.Breakdown : null;
            foreach (var occurrence in found)
                result.ByHour[context.LocalHour(occurrence.Mills)]++;
            if (listOccurrences)
                result.Occurrences = [.. found.Select(f => f.Occurrence)];
        }

        return new RecurringEventsRange
        {
            From = from.ToUtcDateTime(),
            To = to.ToUtcDateTime(),
            GlucoseCoverage = analysedMs > 0 ? SlotSummary.Round(context.CoveredMs(mask.Analysed) / (double)analysedMs) : null,
            MealAnnouncement = mealAnnouncement,
            Events = events,
        };
    }

    /// <summary>The rules that start from a logged meal, and so need meals to be logged.</summary>
    public static bool StartsFromLoggedMeals(RecurringEventKind kind) =>
        kind is RecurringEventKind.RiseAfterMeal or RecurringEventKind.LateRiseAfterMeal;

    /// <summary>The thresholds every rule applies, for the copy that states it.</summary>
    public static RecurringEventsRules Rules() => new()
    {
        LowMgdl = LowMgdl,
        HighMgdl = HighMgdl,
        EpisodeMs = (long)GlucoseEpisodeDetector.EpisodeMinutes * LocalSlotBinning.MinuteMs,
        DoseLookbackMs = LowAfterDoseDetector.LookbackMs,
        BolusBeforeLowMs = LowAfterDoseDetector.BolusBeforeLowMs,
        RiseBeforeLowMs = LowAfterDoseDetector.RiseBeforeLowMs,
        RiseAutomaticBolusUnits = LowAfterDoseDetector.RiseAutomaticBolusUnits,
        RiseBolusBeforeMs = RiseBolusBeforeMs,
        RiseBolusAfterMs = RiseBolusAfterMs,
        RiseAutomaticBolusMs = RiseAutomaticBolusMs,
        CarbsAfterDoseMs = LowAfterDoseDetector.CarbsAfterDoseMs,
        MealBolusCarbsBeforeMs = LowAfterDoseDetector.MealBolusCarbsBeforeMs,
        MealBolusCarbsAfterMs = LowAfterDoseDetector.MealBolusCarbsAfterMs,
        OvernightFromHour = OvernightLowDetector.FromHour,
        OvernightToHour = OvernightLowDetector.ToHour,
        EarlyRiseFromHour = EarlyMorningRiseDetector.FromHour,
        EarlyRiseToHour = EarlyMorningRiseDetector.ToHour,
        EarlyRiseCutoffFromHour = EarlyMorningRiseDetector.CutoffFromHour,
        EarlyRiseMgdl = EarlyMorningRiseDetector.RiseMgdl,
        EarlyRiseFastMgdl = EarlyMorningRiseDetector.FastRiseMgdl,
        EarlyRiseFastWithinMs = EarlyMorningRiseDetector.FastRiseWithinMs,
        EarlyRiseMinimumWindowMs = EarlyMorningRiseDetector.MinimumWindowMs,
        EarlyRiseMinimumReadingShare = EarlyMorningRiseDetector.MinimumReadingShare,
        LongHighMs = LongHighDetector.MinimumMs,
        LongHighCarbFreeBeforeMs = LongHighDetector.CarbFreeBeforeMs,
        SiteChangeLookbackMs = LongHighDetector.SiteChangeLookbackMs,
        MealMergeMs = MealMergeMs,
        MealMinimumGrams = RiseAfterMealDetector.MinimumGrams,
        MealRiseMgdl = RiseAfterMealDetector.RiseMgdl,
        MealRiseWindowMs = RiseAfterMealDetector.WindowMs,
        MealStartReadingMs = RiseAfterMealDetector.StartReadingMs,
        LateRiseMinimumGrams = LateRiseAfterMealDetector.MinimumGrams,
        LateRiseInRangeAtMs = LateRiseAfterMealDetector.InRangeAtMs,
        LateRiseReadingToleranceMs = LateRiseAfterMealDetector.ReadingToleranceMs,
        LateRiseFromMs = LateRiseAfterMealDetector.FromMs,
        LateRiseToMs = LateRiseAfterMealDetector.ToMs,
        LateRiseCarbFreeFromMs = LateRiseAfterMealDetector.CarbFreeFromMs,
        RiseAboveRangeWithinMs = RiseWithoutCarbsDetector.AboveRangeWithinMs,
        ExerciseDropMgdl = DropDuringExerciseDetector.DropMgdl,
        ExerciseDropWithinMs = DropDuringExerciseDetector.DropWithinMs,
        ExerciseAfterMs = DropDuringExerciseDetector.AfterMs,
        ExerciseAfterLowMs = DropDuringExerciseDetector.AfterLowMs,
        ExerciseIobUnits = DropDuringExerciseDetector.IobUnits,
    };
}

/// <summary>One occurrence a detector found: the instant it is dated by and the values it records.</summary>
internal readonly record struct Found(long Mills, RecurringEventOccurrence Occurrence);

/// <summary>What a detector found in the range, and its breakdown of those.</summary>
internal sealed record Detection(List<Found> Found, RecurringEventBreakdown? Breakdown);

/// <summary>A low or a high, as <see cref="GlucoseEpisodes"/> finds it.</summary>
/// <param name="Extreme">The lowest reading of a low, or the highest of a high.</param>
internal readonly record struct GlucoseExcursion(long Start, long End, double Extreme)
{
    public double Minutes => (End - Start) / (double)LocalSlotBinning.MinuteMs;
}

/// <summary>Carb entries merged into one meal (<see cref="RecurringEventsCalculator.MealMergeMs"/>).</summary>
internal readonly record struct LoggedMeal(long Mills, double Grams, double? FatGrams, double? ProteinGrams);

/// <summary>The manual bolus and automatic boluses an unannounced rise had.</summary>
/// <param name="Bolus">The last manual bolus from <see cref="RecurringEventsCalculator.RiseBolusBeforeMs"/> before the rise to <see cref="RecurringEventsCalculator.RiseBolusAfterMs"/> after it.</param>
/// <param name="AutomaticUnits">Automatic boluses over <see cref="RecurringEventsCalculator.RiseAutomaticBolusMs"/> from the rise.</param>
internal readonly record struct RiseDoses(InsulinDose? Bolus, double AutomaticUnits);

/// <summary>What every detector reads, indexed once per range.</summary>
internal sealed class RecurringEventsContext
{
    private readonly long[] _carbMills;
    private readonly long[] _rises;
    private readonly InsulinDose[] _manual;
    private readonly InsulinDose[] _automatic;
    private readonly List<SensorGlucose> _sensor;

    /// <param name="mealRulesChecked">Whether the rules that start from a logged meal are checked for the range.</param>
    public RecurringEventsContext(RecurringEventsInputs inputs, LoopAnalysisMask mask, long from, long to, bool mealRulesChecked = true)
    {
        MealRulesChecked = mealRulesChecked;
        Zone = inputs.Zone;
        Mask = mask;
        From = from;
        To = to;
        Now = inputs.Now;
        IobAt = inputs.IobAt;

        var exclusions = IntervalSet.Of(inputs.DataExclusions);
        Readings =
        [
            .. inputs.Glucose
                .Where(g => GlucoseStatistics.IsPlausibleReading(g.Mgdl) && !exclusions.Contains(g.Mills))
                .OrderBy(g => g.Mills),
        ];
        _sensor = [.. Readings.Select(r => new SensorGlucose { Timestamp = r.Mills.ToUtcDateTime(), Mgdl = r.Mgdl })];

        var lows = new List<GlucoseExcursion>();
        var highs = new List<GlucoseExcursion>();
        foreach (var episode in GlucoseEpisodes.Find(_sensor, new GlycemicThresholds()))
        {
            var excursion = new GlucoseExcursion(episode.StartAt.ToMills(), episode.EndAt.ToMills(), episode.Extreme.Mgdl);
            (episode.BelowRange ? lows : highs).Add(excursion);
        }
        Lows = lows;
        Highs = highs;

        _manual = [.. inputs.Doses.Where(d => !d.Automatic && d.Units > 0).OrderBy(d => d.Mills)];
        _automatic = [.. inputs.Doses.Where(d => d.Automatic && d.Units > 0).OrderBy(d => d.Mills)];
        var carbs = inputs.Carbs.Where(c => c.Grams > 0).OrderBy(c => c.Mills).ToList();
        _carbMills = [.. carbs.Select(c => c.Mills)];
        Meals = MergeMeals(carbs);
        _rises = [.. inputs.Rises.Distinct().Order()];
        Exercise = [.. inputs.Exercise.Where(e => e.End > e.Start).OrderBy(e => e.Start)];
        var exerciseMasks = IntervalSet.Of(inputs.ExerciseMasks);
        ExerciseMasked = Exercise.Any(e => e.Start < to && e.End > from && exerciseMasks.Overlaps(e.Start, e.End));
        SiteChanges = [.. EventAnchors.Merged(inputs.SiteChanges, EventAnchorKind.SiteChange).Select(a => a.Mills)];
    }

    public bool MealRulesChecked { get; }

    public TimeZoneInfo Zone { get; }

    public LoopAnalysisMask Mask { get; }

    public long From { get; }

    public long To { get; }

    public long Now { get; }

    public Func<long, double?> IobAt { get; }

    /// <summary>Plausible readings outside the data exclusions, in time order.</summary>
    public GlucoseSample[] Readings { get; }

    public IReadOnlyList<GlucoseExcursion> Lows { get; }

    public IReadOnlyList<GlucoseExcursion> Highs { get; }

    /// <summary>Every logged meal, of any size, in time order.</summary>
    public IReadOnlyList<LoggedMeal> Meals { get; }

    public IReadOnlyList<long> Rises => _rises;

    /// <summary>The exercise intervals as recorded, by start; overlapping ones are not merged.</summary>
    public IReadOnlyList<MillsInterval> Exercise { get; }

    /// <summary>Whether an active mask removes part of an exercise interval that reaches into the range.</summary>
    public bool ExerciseMasked { get; }

    /// <summary>One instant per site change, its first record (<see cref="EventAnchors.Merged"/>).</summary>
    public long[] SiteChanges { get; }

    /// <summary>Whether an occurrence dated <paramref name="mills"/> counts: in the range and in its analysed time.</summary>
    public bool Counts(long mills) => mills >= From && mills < To && Mask.Analysed.Contains(mills);

    public int LocalHour(long mills) => LocalSlotBinning.LocalTime(mills, Zone).Hour;

    public int MinuteOfDay(long mills)
    {
        var local = LocalSlotBinning.LocalTime(mills, Zone);
        return local.Hour * 60 + local.Minute;
    }

    /// <summary>A new occurrence dated <paramref name="mills"/>, with the local date and time Day in review is linked by.</summary>
    public RecurringEventOccurrence Occurrence(long mills)
    {
        var (date, time) = LocalSlotBinning.DayInReview(mills, Zone);
        return new RecurringEventOccurrence { At = mills.ToUtcDateTime(), Date = date, Time = time };
    }

    /// <summary>Index of the first reading at or after <paramref name="mills"/>.</summary>
    public int FirstReadingFrom(long mills) => SortedSearch.FirstEndingAfter(Readings, mills - 1, static r => r.Mills);

    /// <summary>The readings in <c>[from, to]</c>.</summary>
    public IEnumerable<GlucoseSample> ReadingsBetween(long from, long to)
    {
        for (var i = FirstReadingFrom(from); i < Readings.Length && Readings[i].Mills <= to; i++)
            yield return Readings[i];
    }

    /// <summary>The last reading in <c>[from, to]</c>.</summary>
    public GlucoseSample? LastReading(long from, long to)
    {
        var i = SortedSearch.FirstEndingAfter(Readings, to, static r => r.Mills) - 1;
        return i >= 0 && Readings[i].Mills >= from ? Readings[i] : null;
    }

    /// <summary>The highest reading in <c>[from, to]</c>, the first of equals.</summary>
    public GlucoseSample? Peak(long from, long to)
    {
        GlucoseSample? peak = null;
        foreach (var reading in ReadingsBetween(from, to))
            if (peak is null || reading.Mgdl > peak.Value.Mgdl)
                peak = reading;
        return peak;
    }

    /// <summary>The reading nearest <paramref name="at"/> within <paramref name="toleranceMs"/>; the earlier on a tie.</summary>
    public GlucoseSample? Nearest(long at, long toleranceMs)
    {
        GlucoseSample? nearest = null;
        foreach (var reading in ReadingsBetween(at - toleranceMs, at + toleranceMs))
            if (nearest is null || Math.Abs(reading.Mills - at) < Math.Abs(nearest.Value.Mills - at))
                nearest = reading;
        return nearest;
    }

    public bool AnyCarbs(long from, long to) => EventAnchors.AnyWithin(_carbMills, from, to);

    public bool AnyRise(long from, long to) => EventAnchors.AnyWithin(_rises, from, to);

    /// <summary>The last manual bolus in <c>[from, to]</c>.</summary>
    public InsulinDose? LastManualBolus(long from, long to)
    {
        var i = SortedSearch.FirstEndingAfter(_manual, to, static d => d.Mills) - 1;
        return i >= 0 && _manual[i].Mills >= from ? _manual[i] : null;
    }

    /// <summary>The first manual bolus in <c>[from, to]</c>.</summary>
    public InsulinDose? FirstManualBolus(long from, long to)
    {
        var i = SortedSearch.FirstEndingAfter(_manual, from - 1, static d => d.Mills);
        return i < _manual.Length && _manual[i].Mills <= to ? _manual[i] : null;
    }

    /// <summary>The automatic boluses in <c>[from, to]</c>, U.</summary>
    public double AutomaticUnits(long from, long to)
    {
        double units = 0;
        for (var i = SortedSearch.FirstEndingAfter(_automatic, from - 1, static d => d.Mills); i < _automatic.Length && _automatic[i].Mills <= to; i++)
            units += _automatic[i].Units;
        return units;
    }

    /// <summary>
    /// The manual bolus and automatic boluses the rise at <paramref name="rise"/> had, the automatic
    /// ones counted up to <paramref name="until"/> at most.
    /// </summary>
    public RiseDoses DosesOf(long rise, long until = long.MaxValue) => new(
        LastManualBolus(rise - RecurringEventsCalculator.RiseBolusBeforeMs, rise + RecurringEventsCalculator.RiseBolusAfterMs),
        AutomaticUnits(rise, Math.Min(rise + RecurringEventsCalculator.RiseAutomaticBolusMs, until)));

    /// <summary>The first carb entry, manual bolus, or rise that <paramref name="riseEnds"/> accepts, in <c>[from, to]</c>.</summary>
    public long? FirstCarbsBolusOrRise(long from, long to, Func<long, bool> riseEnds)
    {
        long? first = null;
        void Consider(long? at)
        {
            if (at is { } m && (first is null || m < first))
                first = m;
        }
        var c = SortedSearch.FirstEndingAfter(_carbMills, from - 1, static m => m);
        Consider(c < _carbMills.Length && _carbMills[c] <= to ? _carbMills[c] : null);
        for (var r = SortedSearch.FirstEndingAfter(_rises, from - 1, static m => m); r < _rises.Length && _rises[r] <= to; r++)
        {
            if (riseEnds(_rises[r]))
            {
                Consider(_rises[r]);
                break;
            }
        }
        Consider(FirstManualBolus(from, to)?.Mills);
        return first;
    }

    /// <summary>The last site change at or before <paramref name="mills"/>.</summary>
    public long? LastSiteChange(long mills)
    {
        var i = SortedSearch.FirstEndingAfter(SiteChanges, mills, static m => m) - 1;
        return i >= 0 ? SiteChanges[i] : null;
    }

    /// <summary>
    /// The minutes between readings the series reports about itself
    /// (<see cref="GlucoseCadence.SeriesCadenceMinutes"/>), for the readings a window should hold.
    /// </summary>
    public double CadenceMinutes => _cadence ??= GlucoseCadence.SeriesCadenceMinutes(GlucoseCadence.ReadingIntervals(_sensor));

    private double? _cadence;

    /// <summary>
    /// The time in <paramref name="within"/> the readings stand for, as the glucose statistics credit
    /// each one (<see cref="GlucoseCadence.ReadingMinutes"/>).
    /// </summary>
    public long CoveredMs(IntervalSet within)
    {
        var (minutes, _) = GlucoseCadence.ReadingMinutes(_sensor);
        var credited = IntervalSet.Of(Readings.Select((r, i) => new MillsInterval(r.Mills, r.Mills + (long)(minutes[i] * LocalSlotBinning.MinuteMs))));
        return credited.Intersect(within).TotalMs;
    }

    /// <summary>
    /// Carb entries merged into meals: each entry within <see cref="RecurringEventsCalculator.MealMergeMs"/> of a meal's first
    /// entry adds to it. Fat and protein are summed over the entries that log them, and null where none does.
    /// </summary>
    // COORDINATOR: reuse MealAnnouncement.Meals
    private static List<LoggedMeal> MergeMeals(List<LoggedCarbs> carbs)
    {
        var meals = new List<LoggedMeal>();
        foreach (var entry in carbs)
        {
            if (meals.Count > 0 && entry.Mills - meals[^1].Mills <= RecurringEventsCalculator.MealMergeMs)
            {
                var meal = meals[^1];
                meals[^1] = meal with
                {
                    Grams = meal.Grams + entry.Grams,
                    FatGrams = Sum(meal.FatGrams, entry.FatGrams),
                    ProteinGrams = Sum(meal.ProteinGrams, entry.ProteinGrams),
                };
            }
            else
            {
                meals.Add(new LoggedMeal(entry.Mills, entry.Grams, entry.FatGrams, entry.ProteinGrams));
            }
        }
        return meals;

        static double? Sum(double? a, double? b) => a is null && b is null ? null : (a ?? 0) + (b ?? 0);
    }
}

/// <summary>Builds the breakdowns the detectors share.</summary>
internal static class RecurringEventBreakdowns
{
    /// <summary>
    /// Occurrences grouped by <paramref name="keyOf"/>, the most common first and, on a tie, the
    /// lower key; each share is of <paramref name="of"/>.
    /// </summary>
    public static RecurringEventBreakdown ByKey<TKey>(
        RecurringEventBreakdownKind kind,
        IEnumerable<TKey> keys,
        int of,
        Action<RecurringEventBucket, TKey> label)
        where TKey : notnull =>
        new()
        {
            Kind = kind,
            Of = of,
            Buckets =
            [
                .. keys.GroupBy(k => k)
                    .OrderByDescending(g => g.Count())
                    .ThenBy(g => g.Key, Comparer<TKey>.Default)
                    .Select(g =>
                    {
                        var bucket = Bucket(g.Count(), of);
                        label(bucket, g.Key);
                        return bucket;
                    }),
            ],
        };

    /// <summary>One bucket of <paramref name="count"/> over <paramref name="of"/>.</summary>
    public static RecurringEventBreakdown Single(RecurringEventBreakdownKind kind, int count, int of, Action<RecurringEventBucket>? label = null)
    {
        var bucket = Bucket(count, of);
        label?.Invoke(bucket);
        return new RecurringEventBreakdown { Kind = kind, Of = of, Buckets = [bucket] };
    }

    public static RecurringEventBreakdown TimeOfDay(RecurringEventsContext context, IReadOnlyList<Found> found) =>
        ByKey(RecurringEventBreakdownKind.TimeOfDay, found.Select(f => TimeOfDayOf(context.LocalHour(f.Mills))), found.Count,
            static (b, k) => b.TimeOfDay = k);

    public static RecurringEventBreakdown MealSlot(RecurringEventsContext context, IReadOnlyList<Found> found) =>
        ByKey(RecurringEventBreakdownKind.MealSlot, found.Select(f => MealSlotOf(context.LocalHour(f.Mills))), found.Count,
            static (b, k) => b.MealSlot = k);

    public static RecurringEventTimeOfDay TimeOfDayOf(int hour) => hour switch
    {
        < 6 => RecurringEventTimeOfDay.Night,
        < 11 => RecurringEventTimeOfDay.Morning,
        < 15 => RecurringEventTimeOfDay.Midday,
        < 18 => RecurringEventTimeOfDay.Afternoon,
        _ => RecurringEventTimeOfDay.Evening,
    };

    public static RecurringEventMealSlot MealSlotOf(int hour) => hour switch
    {
        >= 4 and < 10 => RecurringEventMealSlot.Breakfast,
        >= 10 and < 15 => RecurringEventMealSlot.Lunch,
        >= 17 and < 22 => RecurringEventMealSlot.Dinner,
        _ => RecurringEventMealSlot.Other,
    };

    private static RecurringEventBucket Bucket(int count, int of) =>
        new() { Count = count, Share = of > 0 ? SlotSummary.Round(count / (double)of) : 0 };
}
