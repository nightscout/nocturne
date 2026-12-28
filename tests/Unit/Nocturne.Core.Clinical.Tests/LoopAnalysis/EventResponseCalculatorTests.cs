using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis;

public class EventResponseCalculatorTests
{
    private static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");
    private const long Minute = 60_000;
    private const long Hour = 60 * Minute;
    private const long Day = 24 * Hour;

    private static long Local(int y, int mo, int d, int h, int mi = 0) =>
        new DateTimeOffset(new DateTime(y, mo, d, h, mi, 0), Sydney.GetUtcOffset(new DateTime(y, mo, d, h, mi, 0)))
            .ToUnixTimeMilliseconds();

    // A June week in Sydney, UTC+10 with no DST.
    private static readonly long From = Local(2024, 6, 10, 0);
    private static readonly long To = Local(2024, 6, 17, 0);

    private static EventCohortDefinition Cohort(
        int n, EventAnchorKind anchor = EventAnchorKind.Meal, int? from = null, int? to = null, double? minGrams = null, double? maxGrams = null) =>
        new() { Cohort = n, Anchor = anchor, FromMinute = from, ToMinute = to, MinGrams = minGrams, MaxGrams = maxGrams };

    private static DeviceEvent Event(long at, DeviceEventType type) =>
        new() { Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime, EventType = type };

    private static EventResponseRange Calculate(
        IEnumerable<EventCohortDefinition> cohorts,
        IEnumerable<GlucoseSample>? glucose = null,
        IEnumerable<CarbEvent>? carbs = null,
        IEnumerable<InsulinDose>? doses = null,
        IEnumerable<DeliveredBasalSegment>? delivered = null,
        IEnumerable<RateSegment>? scheduled = null,
        IEnumerable<IobCobTick>? iobCob = null,
        LoopAnalysisMaskSources? sources = null,
        IReadOnlyList<long>? sensorStarts = null,
        bool isolatedOnly = false,
        bool requireCorroboration = false,
        long? from = null,
        long? to = null,
        long? now = null,
        IReadOnlyDictionary<long, IReadOnlyList<MealFood>>? mealFoods = null,
        bool includeTraces = false,
        IReadOnlyList<long>? siteChanges = null,
        IReadOnlyList<MillsInterval>? sleep = null)
    {
        var definition = new EventResponseDefinition
        {
            Cohorts = [.. cohorts],
            IsolatedOnly = isolatedOnly,
            RequireCorroboration = requireCorroboration,
            IncludeTraces = includeTraces,
        };
        var inputs = new EventResponseInputs
        {
            Series = new DailyProfileInputs
            {
                Zone = Sydney,
                Insulin = new NetInsulinAboveSchedule(delivered ?? [], scheduled ?? [], doses ?? []),
                Glucose = [.. glucose ?? []],
                Carbs = [.. carbs ?? []],
                IobCob = [.. iobCob ?? []],
            },
            Sources = sources ?? new LoopAnalysisMaskSources(),
            DeviceEvents =
            [
                .. (sensorStarts ?? []).Select(at => Event(at, DeviceEventType.SensorStart)),
                .. (siteChanges ?? []).Select(at => Event(at, DeviceEventType.SiteChange)),
            ],
            SleepSessions = sleep ?? [],
            Now = now ?? long.MaxValue,
            MealFoods = mealFoods ?? new Dictionary<long, IReadOnlyList<MealFood>>(),
        };
        var start = from ?? From;
        var end = to ?? To;
        var mask = LoopAnalysisMask.Build(new LoopAnalysisMasks(), start, end, Sydney, inputs.Sources);
        return EventResponseCalculator.Calculate(inputs, mask, start, end, definition);
    }

    private static IEnumerable<GlucoseSample> Readings(long from, long to, Func<long, double> mgdl)
    {
        for (var t = from; t < to; t += 5 * Minute)
            yield return new GlucoseSample(t, mgdl(t));
    }

    private static IEnumerable<GlucoseSample> Flat(double mgdl) =>
        Readings(From - 12 * Hour, To + 12 * Hour, _ => mgdl);

    [Fact]
    public void AMealWhoseWindowHasNotEnded_IsNotCounted()
    {
        var now = Local(2024, 6, 16, 14);
        var earlier = now - 6 * Hour;
        var underWay = now - 30 * Minute;

        var range = Calculate(
            [Cohort(1)],
            glucose: Readings(From - 12 * Hour, now, _ => 120),
            carbs: [new(earlier, 40), new(underWay, 40)],
            to: now,
            now: now);

        range.Cohorts.Single().Events.Should().Be(1);
        range.Cohorts.Single().Anchors.Should().Be(1);
        range.Events.Should().ContainSingle().Which.Time.Should().Be("08:00");
    }

    [Fact]
    public void AFoodFilter_CountsMealsWithAMatchingRecord_AndCountsCarbsOnlyMealsApart()
    {
        var pasta = Guid.NewGuid();
        var rice = Guid.NewGuid();
        var withPasta = Local(2024, 6, 11, 12);
        var withRice = Local(2024, 6, 12, 12);
        var carbsOnly = Local(2024, 6, 13, 12);
        var uncategorised = Local(2024, 6, 14, 12);
        var foods = new Dictionary<long, IReadOnlyList<MealFood>>
        {
            [withPasta] = [new MealFood(pasta, "Pasta"), new MealFood(null, null)],
            [withRice] = [new MealFood(rice, "Grains")],
            [uncategorised] = [new MealFood(null, null)],
        };
        CarbEvent[] carbs = [new(withPasta, 60), new(withRice, 50), new(carbsOnly, 40), new(uncategorised, 30)];

        var byId = Calculate(
            [new EventCohortDefinition { Cohort = 1, Anchor = EventAnchorKind.Meal, FoodIds = [pasta] }],
            glucose: Flat(120), carbs: carbs, mealFoods: foods).Cohorts.Single();
        var byCategory = Calculate(
            [new EventCohortDefinition { Cohort = 1, Anchor = EventAnchorKind.Meal, FoodCategory = " grains " }],
            glucose: Flat(120), carbs: carbs, mealFoods: foods).Cohorts.Single();
        var both = Calculate(
            [new EventCohortDefinition { Cohort = 1, Anchor = EventAnchorKind.Meal, FoodIds = [pasta], FoodCategory = "Grains" }],
            glucose: Flat(120), carbs: carbs, mealFoods: foods).Cohorts.Single();
        var unfiltered = Calculate([Cohort(1)], glucose: Flat(120), carbs: carbs, mealFoods: foods).Cohorts.Single();

        // A record of unspecified carbs names no food, so that meal is counted as carbs only.
        byId.Events.Should().Be(1);
        byId.Anchors.Should().Be(1);
        byId.MealsWithFoodRecord.Should().Be(2);
        byId.MealsWithoutFoodRecord.Should().Be(2);
        byCategory.Events.Should().Be(1);
        byCategory.MealsWithFoodRecord.Should().Be(2);
        byCategory.MealsWithoutFoodRecord.Should().Be(2);
        both.Events.Should().Be(0);
        unfiltered.Events.Should().Be(4);
        unfiltered.MealsWithFoodRecord.Should().Be(0);
        unfiltered.MealsWithoutFoodRecord.Should().Be(0);
    }

    [Fact]
    public void AWithheldFoodFilter_CountsNoEvents_NeverEveryMeal()
    {
        var lunch = Local(2024, 6, 11, 12);

        var cohort = Calculate(
            [new EventCohortDefinition { Cohort = 1, Anchor = EventAnchorKind.Meal, FoodFilterWithheld = true }],
            glucose: Flat(120), carbs: [new(lunch, 60)]).Cohorts.Single();

        cohort.Events.Should().Be(0);
        cohort.Anchors.Should().Be(0);
        cohort.MealsWithFoodRecord.Should().Be(0);
        cohort.MealsWithoutFoodRecord.Should().Be(0);
    }

    [Fact]
    public void AFoodFilter_CountsOnlyMealsThatPassTheOtherFilters()
    {
        var pasta = Guid.NewGuid();
        var lunch = Local(2024, 6, 11, 12);
        var dinner = Local(2024, 6, 11, 19);
        var foods = new Dictionary<long, IReadOnlyList<MealFood>> { [lunch] = [new MealFood(pasta, "Pasta")] };

        var cohort = Calculate(
            [new EventCohortDefinition { Cohort = 1, Anchor = EventAnchorKind.Meal, FromMinute = 11 * 60, ToMinute = 14 * 60, FoodIds = [pasta] }],
            glucose: Flat(120), carbs: [new(lunch, 60), new(dinner, 40)], mealFoods: foods).Cohorts.Single();

        cohort.Events.Should().Be(1);
        cohort.MealsWithFoodRecord.Should().Be(1);
        cohort.MealsWithoutFoodRecord.Should().Be(0);
    }

    [Fact]
    public void ADayOfWeekFilter_KeepsAnchorsOnThoseLocalDays()
    {
        // 2024-06-10 is a Monday in Sydney; 23:30 Monday local is still Monday 13:30 UTC.
        var monday = Local(2024, 6, 10, 23, 30);
        var tuesday = Local(2024, 6, 11, 8);
        var saturday = Local(2024, 6, 15, 8);

        var range = Calculate(
            [new EventCohortDefinition { Cohort = 1, Anchor = EventAnchorKind.Meal, DaysOfWeek = [DayOfWeek.Monday, DayOfWeek.Saturday] }],
            glucose: Flat(120), carbs: [new(monday, 30), new(tuesday, 30), new(saturday, 30)]);

        range.Cohorts.Single().Events.Should().Be(2);
        range.Events.Select(e => e.Date).Should().Equal("2024-06-10", "2024-06-15");
    }

    [Fact]
    public void EachEventsGlucoseTrace_IsKeptOnlyWhenAsked()
    {
        var meal = Local(2024, 6, 12, 8);

        var plain = Calculate([Cohort(1, from: 0, to: 1439)], glucose: Flat(120), carbs: [new(meal, 30)]);
        var traced = Calculate([Cohort(1, from: 0, to: 1439)], glucose: Flat(120), carbs: [new(meal, 30)], includeTraces: true);

        plain.Events.Single().GlucoseTrace.Should().BeEmpty();
        traced.Events.Single().GlucoseTrace.Should().HaveCount(72).And.Contain(120);
    }

    [Fact]
    public void AMealAtMidnight_IsAnchoredOnTheDayItStarts()
    {
        var midnight = Local(2024, 6, 12, 0);

        var range = Calculate([Cohort(1, from: 0, to: 60)], glucose: Flat(120), carbs: [new(midnight, 30)]);

        var cohort = range.Cohorts.Single();
        cohort.Events.Should().Be(1);
        cohort.Slots.Should().HaveCount(72);
        var minutes = EventResponseCalculator.SlotMinutes(new EventResponseDefinition());
        minutes[12].Should().Be(0);
        minutes[0].Should().Be(-60);
        cohort.Slots[12].GlucoseChange!.P50.Should().Be(0);
        var e = range.Events.Single();
        e.Date.Should().Be("2024-06-12");
        e.Time.Should().Be("00:00");
        e.Grams.Should().Be(30);
        e.Cohorts.Should().Equal(1);
    }

    [Fact]
    public void AnchorsNearMidnight_ReadTheirWindowPastTheRangeAndWrapTheTimeOfDayWindow()
    {
        var lastEvening = Local(2024, 6, 16, 23, 55);
        var justAfter = Local(2024, 6, 13, 0, 30);
        var breakfast = Local(2024, 6, 13, 7, 0);
        // Glucose rises an hour after the last anchor, which is past the range's end.
        var glucose = Flat(120).Select(g => g.Mills >= lastEvening + Hour ? g with { Mgdl = 180 } : g);

        var range = Calculate(
            [Cohort(1, from: 22 * 60, to: 2 * 60)],
            glucose: glucose,
            carbs: [new(lastEvening, 20), new(justAfter, 20), new(breakfast, 20)]);

        range.Cohorts.Single().Events.Should().Be(2, "22:00-02:00 wraps midnight and leaves 07:00 out");
        var last = range.Events.Single(e => e.At == DateTimeOffset.FromUnixTimeMilliseconds(lastEvening).UtcDateTime);
        last.Date.Should().Be("2024-06-16");
        last.Time.Should().Be("23:55");
        last.Metrics.PeakRise.Should().Be(60);
        last.Metrics.GlucoseAt2Hours.Should().Be(180);
    }

    [Fact]
    public void OverlappingCohorts_CountAnEventInEach_AndListItOnce()
    {
        var breakfast = Local(2024, 6, 11, 7, 0);
        var smallBreakfast = Local(2024, 6, 12, 7, 0);
        var dinner = Local(2024, 6, 11, 19, 0);

        var range = Calculate(
            [Cohort(1, minGrams: 40), Cohort(2, from: 5 * 60, to: 10 * 60)],
            glucose: Flat(120),
            carbs: [new(breakfast, 50), new(smallBreakfast, 20), new(dinner, 60)]);

        range.Cohorts.Select(c => c.Events).Should().Equal(2, 2);
        range.Events.Should().HaveCount(3);
        range.Events.Single(e => e.Grams == 50).Cohorts.Should().Equal(1, 2);
        range.Events.Single(e => e.Grams == 20).Cohorts.Should().Equal(2);
        range.Events.Single(e => e.Grams == 60).Cohorts.Should().Equal(1);
    }

    [Fact]
    public void AWindowAcrossAFallBack_StepsInAbsoluteTime()
    {
        // 2024-04-07 in Sydney: 03:00 AEDT falls back to 02:00 AEST, so local 01:30 plus 300
        // minutes is local 05:30, not 06:30.
        var from = new DateTimeOffset(2024, 4, 6, 13, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var to = from + 25 * Hour;
        var anchor = from + 90 * Minute;
        var glucose = Readings(from - 2 * Hour, to + 6 * Hour, t => 100 + (t - anchor) / (double)Minute);

        var range = Calculate([Cohort(1, from: 60, to: 120)], glucose: glucose, carbs: [new(anchor, 40)], from: from, to: to);

        var cohort = range.Cohorts.Single();
        cohort.Events.Should().Be(1);
        range.Events.Single().Time.Should().Be("01:30");
        cohort.Slots.Should().HaveCount(72);
        cohort.Slots.Select(s => s.GlucoseChange!.P50).Should().Equal(
            Enumerable.Range(0, 72).Select(k => (double)(k * 5 - 60)),
            "each slot is five minutes of absolute time from the anchor, across the transition");
        range.Events.Single().Metrics.GlucoseAt4Hours.Should().Be(340);
    }

    [Fact]
    public void IsolatedOnly_DropsAnEventWithAnotherMealOrCorrectionInItsWindow()
    {
        var first = Local(2024, 6, 11, 12, 0);
        var second = first + 2 * Hour;
        var correction = Local(2024, 6, 13, 12, 0);
        var alone = Local(2024, 6, 15, 12, 0);
        var mealBolus = new InsulinDose(alone - 10 * Minute, 4, false);

        var range = Calculate(
            [Cohort(1)],
            glucose: Flat(120),
            carbs: [new(first, 40), new(second, 40), new(correction - 30 * Minute, 40), new(alone, 40)],
            doses: [mealBolus, new(correction + 2 * Hour, 1, false)],
            isolatedOnly: true);

        var cohort = range.Cohorts.Single();
        cohort.Anchors.Should().Be(4);
        cohort.NotIsolated.Should().Be(2, "the first meal has the second in its window, the third a correction bolus");
        cohort.Events.Should().Be(2, "a meal's own bolus is not another event, and a meal 2 h before is outside the 60-minute lead");
        range.Events.Select(e => e.At).Should().Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(second).UtcDateTime,
            DateTimeOffset.FromUnixTimeMilliseconds(alone).UtcDateTime);
    }

    [Fact]
    public void AnEventWithoutAnAnchorGlucose_IsDroppedAndCounted()
    {
        var meal = Local(2024, 6, 11, 12, 0);
        var glucose = Flat(120).Where(g => Math.Abs(g.Mills - meal) > 5 * Minute);

        var cohort = Calculate([Cohort(1)], glucose: glucose, carbs: [new(meal, 40)]).Cohorts.Single();

        cohort.Anchors.Should().Be(1);
        cohort.MissingAnchorGlucose.Should().Be(1);
        cohort.Events.Should().Be(0);
        cohort.Slots.Should().OnlyContain(s => s.Glucose == null);
    }

    [Fact]
    public void AMealsFiguresAreReadOffItsWindow()
    {
        var meal = Local(2024, 6, 11, 12, 0);
        // 100 at the meal, up 80 by +60, back down to 110 by +180 and staying there.
        double Shape(long t) => ((t - meal) / (double)Minute) switch
        {
            var m and < 0 => 100,
            var m and <= 60 => 100 + m * 80 / 60,
            var m and <= 180 => 180 - (m - 60) * 70 / 120,
            _ => 110,
        };

        var range = Calculate(
            [Cohort(1)],
            glucose: Readings(From, To, Shape),
            carbs: [new(meal, 60)],
            doses: [new(meal, 4, false), new(meal + 30 * Minute, 1, true)],
            delivered: [new(From, To, 1.5, BasalDeliveryOrigin.Algorithm)],
            scheduled: [new(From, To, 1.0)],
            iobCob: [new(meal - 5 * Minute, 0.5, IobCobSource.Device, 0, IobCobSource.Device), new(meal, 4.5, IobCobSource.Device, 60, IobCobSource.Device)]);

        var m = range.Events.Single().Metrics;
        m.StartGlucose.Should().Be(100);
        m.PeakRise.Should().Be(80);
        m.MinutesToPeak.Should().Be(60);
        m.GlucoseAt2Hours.Should().Be(145);
        m.MinutesBackToStart.Should().Be(165, "the first reading within 20 of the start after the peak is 120 at +165");
        m.TotalInsulin.Should().Be(14, "1.5 U/h for six hours and 5 U of boluses");
        m.NetInsulin.Should().Be(8, "0.5 U/h above schedule for six hours and 5 U of boluses");
        m.GramsPerUnit.Should().Be(7.5);
        m.NetInsulinFirst30.Should().Be(4.25, "the meal bolus at the anchor and 0.5 U/h above schedule");
        m.NetInsulinFirst60.Should().Be(5.5);
        m.IobAtAnchor.Should().Be(0.5, "the 4 U of the meal are not in the insulin on board it started from");
        m.IobAtEnd.Should().BeNull("no IOB reached the window's end");
        range.Events.Single().Response.Should().Be(EventResponseKind.Rise);
        m.Drop.Should().BeNull("a meal is a rise, so it carries no fall figures");
        m.Nadir.Should().BeNull();
        m.MinutesToNadir.Should().BeNull();
        m.WentBelowRange.Should().BeNull();
        m.DropPerUnit.Should().BeNull();

        var slot = range.Cohorts.Single().Slots;
        slot[12].NetLoopCorrection!.P50.Should().Be(0.5);
        slot[18].NetLoopCorrection!.P50.Should().Be(12.5, "a 1 U automatic bolus in five minutes is 12 U/h on top");
        slot[11].NetInsulinSinceAnchor.Should().BeNull("before the anchor nothing has accrued since it");
        slot[12].NetInsulinSinceAnchor!.P50.Should().BeApproximately(4.042, 0.001);
        slot[12].NetLoopCorrectionSinceAnchor!.P50.Should().BeApproximately(0.042, 0.001);
        slot[12].Iob!.P50.Should().Be(4.5);
        slot[12].Cob!.P50.Should().Be(60);
    }

    [Fact]
    public void ACorrectionBolus_IsAManualBolusPairedWithNoMeal()
    {
        var correction = Local(2024, 6, 11, 15, 0);
        var mealBolus = Local(2024, 6, 12, 12, 0);

        var range = Calculate(
            [Cohort(1, EventAnchorKind.CorrectionBolus)],
            glucose: Flat(180),
            carbs: [new(mealBolus + 45 * Minute, 40)],
            doses: [new(correction, 2, false), new(mealBolus, 4, false), new(correction + Hour, 0.5, true)]);

        range.Events.Should().ContainSingle().Which.At.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(correction).UtcDateTime);
    }

    [Fact]
    public void SpanStarts_AnchorOnlyInsideTheRange()
    {
        var exercise = Local(2024, 6, 11, 17, 0);

        var range = Calculate(
            [Cohort(1, EventAnchorKind.ExerciseStart), Cohort(2, EventAnchorKind.SensorStart)],
            glucose: Flat(120),
            sources: new LoopAnalysisMaskSources
            {
                Exercise = [new(exercise, exercise + Hour), new(From - Hour, From + Hour)],
            });

        range.Cohorts[0].Events.Should().Be(1, "an exercise span that began before the range is not an anchor in it");
        range.Cohorts[1].Events.Should().Be(0);
    }

    [Fact]
    public void ASensorStart_TakesItsStartGlucoseFromTheFirstReadingAfterWarmUp()
    {
        var start = Local(2024, 6, 11, 9, 0);
        var firstReading = start + 2 * Hour;
        var glucose = Flat(140).Where(g => g.Mills < start - 10 * Minute || g.Mills >= firstReading);

        var range = Calculate([Cohort(1, EventAnchorKind.SensorStart)], glucose: glucose, sensorStarts: [start]);

        var cohort = range.Cohorts.Single();
        cohort.MissingAnchorGlucose.Should().Be(0);
        cohort.Events.Should().Be(1);
        range.Events.Single().Metrics.StartGlucose.Should().Be(140);

        var lateSensor = Calculate(
            [Cohort(1, EventAnchorKind.SensorStart)],
            glucose: Flat(140).Where(g => g.Mills < start || g.Mills >= start + 4 * Hour),
            sensorStarts: [start]);
        lateSensor.Cohorts.Single().MissingAnchorGlucose.Should().Be(1, "no reading came within three hours");
    }

    [Fact]
    public void GramsPerUnit_IsReadOnlyOffIsolatedMeals_AndTheRestAreCounted()
    {
        var lunch = Local(2024, 6, 11, 12, 0);
        var snack = lunch + 2 * Hour;
        var dinner = Local(2024, 6, 12, 18, 0);

        var range = Calculate(
            [Cohort(1)],
            glucose: Flat(120),
            carbs: [new(lunch, 60), new(snack, 20), new(dinner, 40)],
            doses: [new(lunch, 4, false), new(snack, 1, false), new(dinner, 3, false)],
            delivered: [new(From - Day, To + Day, 1.0, BasalDeliveryOrigin.Algorithm)],
            scheduled: [new(From - Day, To + Day, 1.0)]);

        var cohort = range.Cohorts.Single();
        cohort.Events.Should().Be(3, "isolation decides grams per unit, not whether a meal is counted");
        cohort.GramsPerUnitNotIsolated.Should().Be(1, "the snack falls in lunch's window");
        cohort.Metrics.GramsPerUnit!.N.Should().Be(2);
        range.Events.Single(e => e.Grams == 60).Metrics.GramsPerUnit.Should().BeNull();
        range.Events.Single(e => e.Grams == 40).Metrics.GramsPerUnit.Should().BeApproximately(13.333, 0.001);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnansweredRiseInAMealsWindow_TakesItsGramsPerUnitWhateverCorroborationIsAskedFor(bool requireCorroboration)
    {
        // Lunch at 12:00 with its own climb, then a climb at 07:00 nobody logged and the loop did
        // not answer: a second intake inside lunch's window.
        var lunch = Local(2024, 6, 11, 12, 0);
        double Shape(long t) => ((t - lunch) / (double)Minute) switch
        {
            < 0 => 110,
            <= 30 => 110 + 2 * (t - lunch) / (double)Minute,
            <= 120 => 170 - (((t - lunch) / (double)Minute) - 30) * 60 / 90,
            < 180 => 110,
            var m => Math.Min(180, 110 + 2 * (m - 180)),
        };

        var range = Calculate(
            [Cohort(1)],
            glucose: Readings(From, To, Shape),
            carbs: [new(lunch, 60)],
            doses: [new(lunch, 4, false)],
            delivered: [new(From - Day, To + Day, 1.0, BasalDeliveryOrigin.Algorithm)],
            scheduled: [new(From - Day, To + Day, 1.0)],
            requireCorroboration: requireCorroboration);

        var cohort = range.Cohorts.Single();
        cohort.GramsPerUnitNotIsolated.Should().Be(1, "the climb at 15:00 is a second intake");
        range.Events.Single().Metrics.GramsPerUnit.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(EveryAnchor))]
    public void CorroborationChangesOnlyTheAnchorsThatReadIt(EventAnchorKind anchor)
    {
        // Each day: a low at 03:00 treated with carbs, a climb at 07:00 nobody logged and the loop did not answer,
        // lunch with its climb, and a correction at 19:00; with a sensor start, a site change and nights of sleep, so
        // every anchor with a source has events.
        double Shape(long t)
        {
            var minute = (t - From) % Day / (double)Minute;
            return minute switch
            {
                >= 180 and < 240 => 60,
                >= 720 and <= 750 => 110 + 2 * (minute - 720),
                > 750 and <= 840 => 170 - (minute - 750) * 60 / 90,
                >= 420 and < 450 => 110 + 3 * (minute - 420),
                >= 450 and < 540 => 200 - (minute - 450),
                _ => 110,
            };
        }
        var days = Enumerable.Range(0, 7).Select(d => From + d * Day).ToList();
        EventResponseRange Run(bool corroborate) => Calculate(
            [Cohort(1, anchor)],
            glucose: Readings(From - 12 * Hour, To + 12 * Hour, Shape),
            carbs: [.. days.SelectMany(d => new CarbEvent[] { new(d + 12 * Hour, 60), new(d + 3 * Hour + 20 * Minute, 15) })],
            doses: [.. days.SelectMany(d => new InsulinDose[] { new(d + 12 * Hour, 4, false), new(d + 19 * Hour, 1, false) })],
            delivered: [new(From - Day, To + Day, 1.0, BasalDeliveryOrigin.Algorithm)],
            scheduled: [new(From - Day, To + Day, 1.0)],
            sensorStarts: [From + Day + 9 * Hour],
            siteChanges: [From + 2 * Day + 9 * Hour],
            sleep: [.. days.Select(d => new MillsInterval(d + 22 * Hour, d + 30 * Hour))],
            requireCorroboration: corroborate);

        var plain = Run(false);
        var corroborated = Run(true);

        if (EventAnchors.ReadsCorroboration(anchor))
            corroborated.Cohorts.Single().Events.Should().BeLessThan(plain.Cohorts.Single().Events);
        else
        {
            if (anchor is not (EventAnchorKind.ExerciseStart or EventAnchorKind.OverrideStart or EventAnchorKind.TemporaryTargetStart))
                plain.Events.Should().NotBeEmpty("the fixture has events of every anchor it has a source for");
            corroborated.Events.Select(e => e.Time).Should().Equal(plain.Events.Select(e => e.Time));
        }
    }

    public static TheoryData<EventAnchorKind> EveryAnchor() => [.. Enum.GetValues<EventAnchorKind>()];

    [Fact]
    public void AFastUnloggedSnackBesideALoggedMeal_TakesTheMealsGramsPerUnit()
    {
        // Lunch is bolused well and does not climb; an unlogged snack 90 minutes later climbs at
        // 4.5 mg/dL a minute, inside lunch's window.
        var lunch = Local(2024, 6, 11, 12, 0);
        var snack = lunch + 90 * Minute;
        double Shape(long t) => t <= snack ? 110 : Math.Min(240, 110 + 4.5 * (t - snack) / Minute);

        var range = Calculate(
            [Cohort(1)],
            glucose: Readings(From, To, Shape),
            carbs: [new(lunch, 60)],
            doses: [new(lunch, 4, false)],
            delivered: [new(From - Day, To + Day, 1.0, BasalDeliveryOrigin.Algorithm)],
            scheduled: [new(From - Day, To + Day, 1.0)]);

        range.Cohorts.Single().GramsPerUnitNotIsolated.Should().Be(1);
        range.Events.Single().Metrics.GramsPerUnit.Should().BeNull();
    }

    [Fact]
    public void ATwoStepMeal_KeepsItsGramsPerUnit()
    {
        // Lunch climbs, plateaus for an hour, then climbs again as its fat and protein absorb.
        var lunch = Local(2024, 6, 11, 12, 0);
        double Shape(long t) => ((t - lunch) / (double)Minute) switch
        {
            <= 0 => 110,
            <= 25 => 110 + 2 * (t - lunch) / (double)Minute,
            <= 90 => 160,
            var m => Math.Min(220, 160 + 1.5 * (m - 90)),
        };

        var range = Calculate(
            [Cohort(1)],
            glucose: Readings(From, To, Shape),
            carbs: [new(lunch, 60)],
            doses: [new(lunch, 4, false)],
            delivered: [new(From - Day, To + Day, 1.0, BasalDeliveryOrigin.Algorithm)],
            scheduled: [new(From - Day, To + Day, 1.0)]);

        range.Cohorts.Single().GramsPerUnitNotIsolated.Should().Be(0);
        range.Events.Single().Metrics.GramsPerUnit.Should().Be(15, "60 g over its 4 U bolus");
    }

    [Fact]
    public void AMealWhoseWindowThePumpDidNotRecord_IsCountedAsUncovered()
    {
        var dinner = Local(2024, 6, 12, 18, 0);

        var cohort = Calculate(
            [Cohort(1)],
            glucose: Flat(120),
            carbs: [new(dinner, 40)],
            doses: [new(dinner, 3, false)]).Cohorts.Single();

        cohort.GramsPerUnitUncovered.Should().Be(1);
        cohort.GramsPerUnitNoNetInsulin.Should().Be(0);
        cohort.GramsPerUnitNotIsolated.Should().Be(0);
    }

    [Fact]
    public void SensorStarts_LoggedTogether_AreOneSensor()
    {
        var change = Local(2024, 6, 11, 9, 0);

        EventAnchors.SensorStarts([change, change + 30 * Minute, change + 3 * Day])
            .Select(a => a.Mills).Should().Equal(change, change + 3 * Day);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    public void TwoSensorRecords_AreTwoSensorsOnceMoreThanTheMergeTimeApart(long pastTheLimitMs, int sensors)
    {
        var first = Local(2024, 6, 11, 9, 0);

        EventAnchors.SensorStarts([first, first + EventAnchors.SensorSessionMergeMs + pastTheLimitMs])
            .Should().HaveCount(sensors);
    }

    [Fact]
    public void ARunOfSensorRecordsLongerThanTwoHours_IsOneEventAtItsFirstRecord()
    {
        var first = Local(2024, 6, 11, 9, 0);

        var range = Calculate(
            [Cohort(1, EventAnchorKind.SensorStart)],
            glucose: Flat(120),
            sensorStarts: [.. Enumerable.Range(0, 16).Select(i => first + i * 10 * Minute)]);

        range.Events.Should().ContainSingle().Which.At.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(first).UtcDateTime);
    }

    [Fact]
    public void AnUnannouncedRise_IsAnchoredAndMeasuredLikeAMeal()
    {
        var start = Local(2024, 6, 11, 13, 0);
        var glucose = Readings(From, To, t => t <= start ? 110 : Math.Min(200, 110 + 3 * (t - start) / (double)Minute));
        var smbs = Enumerable.Range(1, 6).Select(i => new InsulinDose(start + i * 5 * Minute, 0.3, true));

        var range = Calculate(
            [Cohort(1, EventAnchorKind.UnannouncedRise), Cohort(2)],
            glucose: glucose,
            doses: smbs,
            delivered: [new(From, To, 1.0, BasalDeliveryOrigin.Algorithm)],
            scheduled: [new(From, To, 1.0)]);

        var e = range.Events.Should().ContainSingle().Subject;
        e.Anchor.Should().Be(EventAnchorKind.UnannouncedRise);
        e.Metrics.PeakRise.Should().Be(90);
        e.Metrics.NetInsulinFirst30.Should().BeApproximately(1.5, 0.001, "five of the 0.3 U boluses land in the first half hour");
        e.Metrics.NetInsulinFirst60.Should().BeApproximately(1.8, 0.001);
        range.Cohorts[1].Anchors.Should().Be(0);
    }

    public static TheoryData<EventAnchorKind, EventResponseKind> ResponseKinds => new()
    {
        { EventAnchorKind.Meal, EventResponseKind.Rise },
        { EventAnchorKind.UnannouncedRise, EventResponseKind.Rise },
        { EventAnchorKind.SensorStart, EventResponseKind.Rise },
        { EventAnchorKind.CorrectionBolus, EventResponseKind.Fall },
        { EventAnchorKind.ExerciseStart, EventResponseKind.Fall },
        { EventAnchorKind.OverrideStart, EventResponseKind.Fall },
        { EventAnchorKind.TemporaryTargetStart, EventResponseKind.Fall },
        { EventAnchorKind.LowStart, EventResponseKind.Fall },
        { EventAnchorKind.HighStart, EventResponseKind.Rise },
        { EventAnchorKind.SiteChange, EventResponseKind.Rise },
        { EventAnchorKind.SleepStart, EventResponseKind.Rise },
        { EventAnchorKind.Wake, EventResponseKind.Rise },
        { EventAnchorKind.LowTreatment, EventResponseKind.Rise },
        { EventAnchorKind.AnyBolus, EventResponseKind.Fall },
    };

    [Fact]
    public void EveryAnchorKind_IsGivenAResponseKindBelow()
    {
        ResponseKinds.Select(row => (EventAnchorKind)row[0]).Should().BeEquivalentTo(Enum.GetValues<EventAnchorKind>());
    }

    [Theory]
    [MemberData(nameof(ResponseKinds))]
    public void EachAnchorKind_HasTheResponseItsCohortAndEventsCarry(EventAnchorKind anchor, EventResponseKind expected)
    {
        var at = Local(2024, 6, 11, 15, 0);

        var range = Calculate(
            [Cohort(1, anchor)],
            glucose: Readings(From, To, anchor switch
            {
                EventAnchorKind.LowStart => t => t >= at && t < at + 30 * Minute ? 60 : 120,
                EventAnchorKind.LowTreatment => t => t >= at - 20 * Minute && t < at + 20 * Minute ? 60 : 120,
                EventAnchorKind.HighStart => t => t >= at && t < at + 2 * Hour ? 200 : 120,
                _ => t => t <= at + 25 * Minute ? 120 : Math.Min(200, 120 + 3 * (t - at - 25 * Minute) / (double)Minute),
            }),
            carbs: anchor is EventAnchorKind.Meal or EventAnchorKind.LowTreatment ? [new(at, 15)] : [],
            doses: anchor is EventAnchorKind.CorrectionBolus or EventAnchorKind.AnyBolus ? [new(at, 2, false)] : [],
            sources: new LoopAnalysisMaskSources
            {
                Exercise = anchor == EventAnchorKind.ExerciseStart ? [new(at, at + Hour)] : [],
                Overrides = anchor == EventAnchorKind.OverrideStart ? [new(at, at + Hour)] : [],
                TemporaryTargets = anchor == EventAnchorKind.TemporaryTargetStart ? [new(at, at + Hour)] : [],
            },
            sensorStarts: anchor == EventAnchorKind.SensorStart ? [at] : [],
            siteChanges: anchor == EventAnchorKind.SiteChange ? [at] : [],
            sleep: anchor == EventAnchorKind.SleepStart ? [new(at, at + 7 * Hour)] : anchor == EventAnchorKind.Wake ? [new(at - 7 * Hour, at)] : []);

        EventAnchors.ResponseOf(anchor).Should().Be(expected);
        var cohort = range.Cohorts.Single();
        cohort.Response.Should().Be(expected);
        cohort.Events.Should().Be(1);
        range.Events.Single().Response.Should().Be(expected);
        (range.Events.Single().Metrics.PeakRise is null).Should().Be(expected == EventResponseKind.Fall);
        (range.Events.Single().Metrics.Drop is null).Should().Be(expected == EventResponseKind.Rise);
    }

    [Fact]
    public void ACorrectionsFallFigures_AreReadOffItsWindow()
    {
        var correction = Local(2024, 6, 11, 15, 0);
        // 200 at the bolus, down to 60 by +120, back up to 90 by +240 and staying there.
        double Shape(long t) => ((t - correction) / (double)Minute) switch
        {
            < 0 => 200,
            var m and <= 120 => 200 - m * 140 / 120,
            var m and <= 240 => 60 + (m - 120) * 30 / 120,
            _ => 90,
        };

        var range = Calculate(
            [Cohort(1, EventAnchorKind.CorrectionBolus)],
            glucose: Readings(From, To, Shape),
            doses: [new(correction, 2, false)],
            delivered: [new(From - Day, To + Day, 1.0, BasalDeliveryOrigin.Algorithm)],
            scheduled: [new(From - Day, To + Day, 1.0)]);

        var e = range.Events.Single();
        e.Response.Should().Be(EventResponseKind.Fall);
        var m = e.Metrics;
        m.StartGlucose.Should().Be(200);
        m.Drop.Should().Be(110, "the start minus 90 at the window's end, not minus the nadir");
        m.Nadir.Should().Be(60);
        m.MinutesToNadir.Should().Be(120);
        m.WentBelowRange.Should().BeTrue("60 is below 70");
        m.NetInsulin.Should().Be(2, "the bolus, with the loop on schedule");
        m.DropPerUnit.Should().BeNull("a window that went below 70 is cut short by treatment, as observed ISF rejects it");
        m.GlucoseAt2Hours.Should().Be(60);
        m.GlucoseAt4Hours.Should().Be(90);
        m.PeakRise.Should().BeNull("a correction is a fall, so it carries no rise figures");
        m.MinutesToPeak.Should().BeNull();
        m.MinutesBackToStart.Should().BeNull();

        var cohort = range.Cohorts.Single();
        cohort.Response.Should().Be(EventResponseKind.Fall);
        cohort.WentBelowRange.Should().Be(1);
        cohort.WentBelowRangeObserved.Should().Be(1);
        cohort.Metrics.Drop!.P50.Should().Be(110);
        cohort.Metrics.Nadir!.P50.Should().Be(60);
        cohort.Metrics.MinutesToNadir!.P50.Should().Be(120);
        cohort.Metrics.DropPerUnit.Should().BeNull();
        cohort.Metrics.PeakRise.Should().BeNull();
    }

    [Theory]
    [InlineData(75.0, 55.0)]
    [InlineData(70.0, 55.0)]
    [InlineData(69.0, null)]
    public void DropPerUnit_IsNull_WhereAnIsolatedCorrectionWentBelow70(double nadir, double? expected)
    {
        var correction = Local(2024, 6, 11, 15, 0);
        double Shape(long t) => ((t - correction) / (double)Minute) switch
        {
            < 0 => 200,
            var m and <= 120 => 200 - m * (200 - nadir) / 120,
            var m and <= 240 => nadir + (m - 120) * (90 - nadir) / 120,
            _ => 90,
        };

        var range = Calculate(
            [Cohort(1, EventAnchorKind.CorrectionBolus)],
            glucose: Readings(From, To, Shape),
            doses: [new(correction, 2, false)],
            delivered: [new(From - Day, To + Day, 1.0, BasalDeliveryOrigin.Algorithm)],
            scheduled: [new(From - Day, To + Day, 1.0)]);

        var m = range.Events.Single().Metrics;
        m.Drop.Should().Be(110);
        m.NetInsulin.Should().Be(2);
        m.Nadir.Should().Be(nadir);
        m.DropPerUnit.Should().Be(expected);
        (range.Cohorts.Single().Metrics.DropPerUnit?.P50).Should().Be(expected);
    }

    [Theory]
    [InlineData(0, 125.0, 300.0)]
    [InlineData(3, 124.5, 302.0)]
    public void AFallsLowestGlucose_TakesInTheReadingTheDropEndsAt(int offGridMinutes, double nadir, double minutesToNadir)
    {
        var correction = Local(2024, 6, 11, 15, 0) + offGridMinutes * Minute;

        var range = Calculate(
            [Cohort(1, EventAnchorKind.CorrectionBolus)],
            glucose: Readings(From, To, t => t < correction ? 200 : 200 - (t - correction) / (double)Minute / 4),
            doses: [new(correction, 2, false)]);

        var m = range.Events.Single().Metrics;
        m.Drop.Should().Be(75);
        m.Nadir.Should().BeLessThanOrEqualTo(m.StartGlucose!.Value - m.Drop!.Value);
        m.Nadir.Should().Be(nadir, "the reading nearest the window's end is the drop's end and the lowest");
        m.MinutesToNadir.Should().Be(minutesToNadir);
    }

    [Fact]
    public void DropPerUnit_IsReadOnlyOffAnIsolatedFallWithHalfAUnitAboveSchedule()
    {
        var small = Local(2024, 6, 11, 15, 0);
        var first = Local(2024, 6, 13, 15, 0);
        var second = first + 30 * Minute;

        var range = Calculate(
            [Cohort(1, EventAnchorKind.CorrectionBolus)],
            glucose: Flat(180),
            doses: [new(small, 0.4, false), new(first, 2, false), new(second, 1, false)],
            delivered: [new(From - Day, To + Day, 1.0, BasalDeliveryOrigin.Algorithm)],
            scheduled: [new(From - Day, To + Day, 1.0)]);

        range.Events.Should().HaveCount(3);
        range.Events.Should().OnlyContain(e => e.Metrics.Drop == 0 && e.Metrics.WentBelowRange == false);
        range.Events.Single(e => e.At == DateTimeOffset.FromUnixTimeMilliseconds(small).UtcDateTime)
            .Metrics.Should().Match<EventMetrics>(m => m.NetInsulin == 0.4 && m.DropPerUnit == null, "0.4 U is too little to divide by");
        range.Events.Where(e => e.At != DateTimeOffset.FromUnixTimeMilliseconds(small).UtcDateTime)
            .Should().OnlyContain(e => e.Metrics.NetInsulin >= 0.5 && e.Metrics.DropPerUnit == null, "each has the other in its window");
        range.Cohorts.Single().WentBelowRange.Should().Be(0);
    }

    /// <summary>A meal at 100 whose glucose reads <paramref name="at30"/>, <paramref name="at60"/> and <paramref name="at120"/> then, and 150 between.</summary>
    private static EventResponseRange MealReading(GlucoseSample start, GlucoseSample at30, GlucoseSample at60, GlucoseSample at120)
    {
        var meal = Local(2024, 6, 11, 12, 0);
        var special = new Dictionary<long, GlucoseSample> { [0] = start, [30] = at30, [60] = at60, [120] = at120 };
        return Calculate(
            [Cohort(1)],
            glucose: Readings(From, To, t => t < meal ? 100 : 150).Select(r =>
                special.TryGetValue((r.Mills - meal) / Minute, out var s) ? s with { Mills = r.Mills } : r),
            carbs: [new(meal, 60)]);
    }

    private static GlucoseSample Shown(double mgdl, SensorRangeSide? side = null) => new(0, mgdl, side);

    [Fact]
    public void APeakPastTheSensorsRange_GoesBeforeAMeasuredReadingOfItsValue_AndMakesTheRiseAnEstimate()
    {
        var range = MealReading(Shown(100), at30: Shown(401), at60: Shown(401, SensorRangeSide.Above), at120: Shown(401, SensorRangeSide.Above));

        var m = range.Events.Single().Metrics;
        m.PeakRise.Should().Be(301);
        m.PeakRiseIsEstimate.Should().BeTrue();
        m.MinutesToPeak.Should().Be(60, "the first of the stand-ins, not the measured 401 before it");
        m.StartOutsideSensorRange.Should().BeNull();
        m.At2HoursOutsideSensorRange.Should().Be(SensorRangeSide.Above);
        m.At4HoursOutsideSensorRange.Should().BeNull();
        var spread = range.Cohorts.Single().Metrics;
        spread.PeakRise!.PercentilesAreEstimates.Should().BeTrue();
        spread.PeakRise.MeanIsEstimate.Should().BeTrue();
        spread.GlucoseAt2Hours!.OutsideSensorRange!.P50.Should().Be(SensorRangeSide.Above);
        spread.GlucoseAt2Hours.PercentilesAreEstimates.Should().BeFalse();
        spread.StartGlucose!.OutsideSensorRange.Should().BeNull();
        spread.StartGlucose.MeanIsEstimate.Should().BeFalse();
    }

    [Fact]
    public void AStartPastTheSensorsRange_MakesTheRiseAndEveryChangeAnEstimate()
    {
        var range = MealReading(Shown(39, SensorRangeSide.Below), Shown(150), Shown(200), Shown(150));

        var m = range.Events.Single().Metrics;
        m.StartOutsideSensorRange.Should().Be(SensorRangeSide.Below);
        m.PeakRiseIsEstimate.Should().BeTrue();
        var slot = range.Cohorts.Single().Slots[^1];
        slot.Glucose!.OutsideSensorRange.Should().BeNull();
        slot.Glucose.MeanIsEstimate.Should().BeFalse();
        slot.GlucoseChange!.PercentilesAreEstimates.Should().BeTrue();
    }

    [Fact]
    public void MeasuredReadings_AreNeitherStandInsNorEstimates()
    {
        var range = MealReading(Shown(100), Shown(401), Shown(200), Shown(150));

        var m = range.Events.Single().Metrics;
        m.PeakRise.Should().Be(301);
        m.PeakRiseIsEstimate.Should().BeFalse();
        range.Cohorts.Single().Slots.Should().OnlyContain(s =>
            !s.GlucoseChange!.PercentilesAreEstimates && !s.GlucoseChange.MeanIsEstimate
            && !s.Glucose!.MeanIsEstimate && s.Glucose.OutsideSensorRange == null);
    }

    [Fact]
    public void ASlotOfOneStandInAndOneMeasuredReading_IsAnEstimateAndNoStandIn()
    {
        var meal = Local(2024, 6, 11, 12, 0);
        GlucoseSample[] extra =
        [
            new(meal + 61 * Minute, 401, SensorRangeSide.Above),
            new(meal + 70 * Minute, 401, SensorRangeSide.Above), new(meal + 71 * Minute, 401, SensorRangeSide.Above),
        ];
        var slots = Calculate(
            [Cohort(1)],
            glucose: Readings(From, To, _ => 150).Where(r => r.Mills != meal + 70 * Minute).Concat(extra),
            carbs: [new(meal, 60)]).Cohorts.Single().Slots;
        var minutes = EventResponseCalculator.SlotMinutes(new EventResponseDefinition());

        var mixed = slots[minutes.IndexOf(60)];
        mixed.Glucose!.OutsideSensorRange.Should().BeNull();
        mixed.Glucose.MeanIsEstimate.Should().BeTrue();
        mixed.Glucose.PercentilesAreEstimates.Should().BeTrue();
        mixed.GlucoseChange!.PercentilesAreEstimates.Should().BeTrue();
        var past = slots[minutes.IndexOf(70)].Glucose!;
        past.OutsideSensorRange!.P50.Should().Be(SensorRangeSide.Above);
        past.PercentilesAreEstimates.Should().BeFalse();
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void AFallsStandIns_AreTheReadingsItStartsEndsAndIsLowestAt(bool atStart, bool atNadir, bool atEnd)
    {
        var correction = Local(2024, 6, 11, 15, 0);
        SensorRangeSide? Side(bool past) => past ? SensorRangeSide.Below : null;
        var range = Calculate(
            [Cohort(1, EventAnchorKind.CorrectionBolus)],
            glucose: Readings(From, To, t => ((t - correction) / Minute) switch { <= 0 => 200, 60 or 90 => 80, _ => 100 })
                .Select(r => r with
                {
                    OutsideSensorRange = ((r.Mills - correction) / Minute) switch
                    {
                        0 => Side(atStart),
                        90 => Side(atNadir),
                        240 => Side(atStart),
                        300 => Side(atEnd),
                        _ => null,
                    },
                }),
            doses: [new(correction, 2, false)],
            delivered: [new(From - Day, To + Day, 1.0, BasalDeliveryOrigin.Algorithm)],
            scheduled: [new(From - Day, To + Day, 1.0)]);

        var m = range.Events.Single().Metrics;
        m.DropIsEstimate.Should().Be(atStart || atEnd);
        m.NadirOutsideSensorRange.Should().Be(Side(atNadir));
        m.At4HoursOutsideSensorRange.Should().Be(Side(atStart));
        m.MinutesToNadir.Should().Be(atNadir ? 90 : 60);
        var spread = range.Cohorts.Single().Metrics;
        spread.Drop!.PercentilesAreEstimates.Should().Be(atStart || atEnd);
        spread.DropPerUnit!.PercentilesAreEstimates.Should().Be(atStart || atEnd);
        (spread.Nadir!.OutsideSensorRange?.P50).Should().Be(Side(atNadir));
    }
}
