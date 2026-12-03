using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis;

public class MealAnnouncementTests
{
    private const long Minute = 60_000;
    private const long Hour = 60 * Minute;
    private const long Day = 24 * Hour;
    private static readonly long Start = new DateTimeOffset(2024, 6, 10, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
    private static readonly IntervalSet OneDay = IntervalSet.Of(Start, Start + Day);

    private static long At(long minutes) => Start + minutes * Minute;

    private static EventAnchor Rise(long minutes) => new(At(minutes), EventAnchorKind.UnannouncedRise);

    private static MealAnnouncementProfile Profile(
        IEnumerable<CarbEvent>? carbs = null,
        IEnumerable<InsulinDose>? doses = null,
        IEnumerable<EventAnchor>? rises = null,
        IntervalSet? analysed = null) =>
        MealAnnouncement.Profile(carbs ?? [], doses ?? [], rises ?? [], analysed ?? OneDay)!;

    [Fact]
    public void CarbEntriesWithinHalfAnHourOfTheMealsFirstEntry_AreOneMeal()
    {
        var profile = Profile(carbs: [new CarbEvent(At(600), 20), new CarbEvent(At(615), 15), new CarbEvent(At(630), 5)]);

        profile.LoggedMeals.Should().Be(1);
    }

    [Fact]
    public void EntriesEachWithinHalfAnHourOfTheOneBefore_DoNotChainPastTheFirstEntrysHalfHour()
    {
        var profile = Profile(carbs: [new CarbEvent(At(600), 20), new CarbEvent(At(625), 20), new CarbEvent(At(650), 20)]);

        profile.LoggedMeals.Should().Be(2, "the entry at 50 minutes is more than 30 minutes after the meal's first entry");
    }

    [Fact]
    public void CarbEntriesMoreThanHalfAnHourApart_AreTwoMeals()
    {
        var profile = Profile(carbs: [new CarbEvent(At(600), 20), new CarbEvent(At(631), 20)]);

        profile.LoggedMeals.Should().Be(2);
    }

    [Fact]
    public void AMealUnderTenGrams_IsNotCounted()
    {
        var profile = Profile(carbs: [new CarbEvent(At(600), 9.9), new CarbEvent(At(800), 10)]);

        profile.LoggedMeals.Should().Be(1, "only the 10 g entry reaches the floor");
    }

    [Fact]
    public void SmallEntriesMerged_CountWhenTheirTotalReachesTenGrams()
    {
        var profile = Profile(carbs: [new CarbEvent(At(600), 6), new CarbEvent(At(620), 4)]);

        profile.LoggedMeals.Should().Be(1);
    }

    [Fact]
    public void ZeroGramEntries_AreIgnored()
    {
        var profile = Profile(carbs: [new CarbEvent(At(600), 0), new CarbEvent(At(700), 0)]);

        profile.LoggedMeals.Should().Be(0);
    }

    [Fact]
    public void AMealStartingOutsideTheAnalysedTime_IsNotCounted_AndTheRateIsPerAnalysedDay()
    {
        var analysed = IntervalSet.Of(Start, Start + 2 * Day).Subtract(IntervalSet.Of(At(12 * 60), At(24 * 60)));

        var profile = Profile(carbs: [new CarbEvent(At(11 * 60 + 50), 30), new CarbEvent(At(13 * 60), 30)], analysed: analysed);

        profile.LoggedMeals.Should().Be(1, "the second meal falls in the masked half day");
        profile.Days.Should().Be(1.5);
        profile.LoggedMealsPerDay.Should().BeApproximately(1 / 1.5, 1e-9);
    }

    [Fact]
    public void LessThanADayAnalysed_HasTheCounts_ButNoRatesOrStyle()
    {
        var profile = MealAnnouncement.Profile(
            [new CarbEvent(At(600), 40)], [], [Rise(605)], IntervalSet.Of(At(590), At(610)))!;

        profile.LoggedMeals.Should().Be(1);
        profile.UnannouncedRises.Should().Be(1);
        profile.Days.Should().BeApproximately(20.0 / (24 * 60), 1e-12);
        profile.LoggedMealsPerDay.Should().BeNull("twenty minutes with one meal would read as 72 meals a day");
        profile.UnannouncedRisesPerDay.Should().BeNull();
        profile.Style.Should().BeNull();
    }

    [Fact]
    public void ADayAnalysed_HasRatesAndStyle_AndNothingAnalysed_HasNoProfile()
    {
        var almost = MealAnnouncement.Profile([], [], [], IntervalSet.Of(Start, Start + Day - 1))!;
        almost.LoggedMealsPerDay.Should().BeNull();

        var day = MealAnnouncement.Profile([], [], [], OneDay)!;
        day.LoggedMealsPerDay.Should().Be(0);
        day.UnannouncedRisesPerDay.Should().Be(0);
        day.Style.Should().Be(MealAnnouncementStyle.Unannounced);

        MealAnnouncement.Profile([], [], [], IntervalSet.Empty).Should().BeNull();
    }

    [Theory]
    [InlineData(-60, true)]
    [InlineData(-30, true)]
    [InlineData(0, true)]
    [InlineData(15, true)]
    [InlineData(-61, false)]
    [InlineData(16, false)]
    public void AManualBolus_CountsFromAnHourBeforeTheRiseToAQuarterHourAfter(long minutes, bool counts)
    {
        var profile = Profile(doses: [new InsulinDose(At(600 + minutes), 2, Automatic: false)], rises: [Rise(600)]);

        profile.UnannouncedRises.Should().Be(1);
        profile.UnannouncedRisesWithManualBolus.Should().Be(counts ? 1 : 0);
    }

    [Fact]
    public void AnAutomaticBolus_DoesNotCountAsAManualBolus()
    {
        var profile = Profile(doses: [new InsulinDose(At(600), 0.5, Automatic: true)], rises: [Rise(600)]);

        profile.UnannouncedRisesWithManualBolus.Should().Be(0);
    }

    [Fact]
    public void ARiseOutsideTheAnalysedTime_IsNotCounted()
    {
        var profile = Profile(rises: [Rise(600), Rise(Day / Minute + 60)]);

        profile.UnannouncedRises.Should().Be(1);
        profile.UnannouncedRisesPerDay.Should().Be(1);
    }

    [Theory]
    [InlineData(20, MealAnnouncementStyle.Announced)]
    [InlineData(19, MealAnnouncementStyle.Partial)]
    [InlineData(3, MealAnnouncementStyle.Partial)]
    [InlineData(2, MealAnnouncementStyle.Unannounced)]
    [InlineData(0, MealAnnouncementStyle.Unannounced)]
    public void TheStyle_FollowsLoggedMealsPerDay(int meals, MealAnnouncementStyle style)
    {
        var tenDays = IntervalSet.Of(Start, Start + 10 * Day);
        var carbs = Enumerable.Range(0, meals).Select(i => new CarbEvent(Start + i * 12 * Hour, 40));

        var profile = Profile(carbs: carbs, analysed: tenDays);

        profile.LoggedMeals.Should().Be(meals);
        profile.Style.Should().Be(style);
    }

    [Theory]
    [InlineData(2.0, MealAnnouncementStyle.Announced)]
    [InlineData(1.99, MealAnnouncementStyle.Partial)]
    [InlineData(0.3, MealAnnouncementStyle.Partial)]
    [InlineData(0.29, MealAnnouncementStyle.Unannounced)]
    public void StyleOf_HoldsAtItsBoundaries(double perDay, MealAnnouncementStyle style)
    {
        MealAnnouncement.StyleOf(perDay).Should().Be(style);
    }

    /// <summary>
    /// The overload that finds the rises itself, over a day either side of a climb at
    /// <see cref="RiseAt"/>: glucose flat at 110 for 90 minutes, then 3 mg/dL a minute to 200.
    /// </summary>
    public class FromTheSeries
    {
        private static readonly long RiseAt = Start + Day;
        private static readonly IntervalSet TwoDays = IntervalSet.Of(Start, Start + 2 * Day);

        private static List<GlucoseSample> Climb()
        {
            var readings = new List<GlucoseSample>();
            for (var m = -90L; m < 240; m += 5)
                readings.Add(new GlucoseSample(RiseAt + m * Minute, m <= 0 ? 110 : Math.Min(200, 110 + 3 * m)));
            return readings;
        }

        /// <summary>A 1 U/h schedule over both days, delivered by the algorithm as scheduled.</summary>
        private static NetInsulinAboveSchedule Insulin(IEnumerable<InsulinDose>? doses = null) =>
            new([new DeliveredBasalSegment(Start, Start + 2 * Day, 1.0, BasalDeliveryOrigin.Algorithm)],
                [new RateSegment(Start, Start + 2 * Day, 1.0)],
                doses ?? []);

        private static DailyProfileInputs Series(
            IReadOnlyList<CarbEvent>? carbs = null, long? historyVisibleFrom = null, IEnumerable<InsulinDose>? doses = null) => new()
        {
            Zone = TimeZoneInfo.Utc,
            Glucose = Climb(),
            Insulin = Insulin(doses),
            Carbs = carbs ?? [],
            HistoryVisibleFrom = historyVisibleFrom,
        };

        [Fact]
        public void FindsTheRiseNoCarbEntryAnnounced_AndTheManualBolusBeforeIt()
        {
            var profile = MealAnnouncement.Profile(
                Series(doses: [new InsulinDose(RiseAt - 20 * Minute, 3, Automatic: false)]), IntervalSet.Empty, TwoDays)!;

            profile.UnannouncedRises.Should().Be(1);
            profile.UnannouncedRisesWithManualBolus.Should().Be(1);
            profile.Days.Should().Be(2);
            profile.UnannouncedRisesPerDay.Should().Be(0.5);
        }

        [Fact]
        public void ACarbEntryBeforeTheClimb_MakesItALoggedMeal_NotARise()
        {
            var profile = MealAnnouncement.Profile(
                Series(carbs: [new CarbEvent(RiseAt - 10 * Minute, 45)]), IntervalSet.Empty, TwoDays)!;

            profile.UnannouncedRises.Should().Be(0);
            profile.LoggedMeals.Should().Be(1);
        }

        [Fact]
        public void ADataExclusionOverTheClimb_RemovesTheRise()
        {
            var exclusions = IntervalSet.Of(RiseAt - 30 * Minute, RiseAt + 60 * Minute);

            MealAnnouncement.Profile(Series(), exclusions, TwoDays)!.UnannouncedRises.Should().Be(0);
        }

        [Fact]
        public void AMaskOverTheClimb_RemovesTheRise_AndShortensTheDays()
        {
            var analysed = TwoDays.Subtract(IntervalSet.Of(RiseAt - Hour, RiseAt + 5 * Hour));

            var profile = MealAnnouncement.Profile(Series(), IntervalSet.Empty, analysed)!;

            profile.UnannouncedRises.Should().Be(0);
            profile.Days.Should().Be(1.75);
        }

        [Fact]
        public void ForAHistoryClampedCaller_TheAnalysedTimeStartsALookBackAfterTheVisibleEdge()
        {
            var edge = RiseAt - 2 * Hour;
            var analysed = IntervalSet.Of(Start, Start + 3 * Day);

            var clamped = MealAnnouncement.Profile(Series(historyVisibleFrom: edge), IntervalSet.Empty, analysed)!;
            var unclamped = MealAnnouncement.Profile(Series(), IntervalSet.Empty, analysed)!;

            unclamped.UnannouncedRises.Should().Be(1);
            clamped.UnannouncedRises.Should().Be(0, "a carb entry up to three hours before the rise could be hidden behind the edge");
            clamped.Days.Should().BeApproximately((Start + 3 * Day - (edge + MealAnnouncement.LookbackMs)) / (double)Day, 1e-9);
        }

        [Fact]
        public void ForAHistoryClampedCaller_UnderADayAnalysed_StillHasTheCounts()
        {
            var edge = RiseAt + 2 * Hour;

            var profile = MealAnnouncement.Profile(Series(historyVisibleFrom: edge), IntervalSet.Empty, TwoDays)!;

            profile.Should().NotBeNull("the clamp leaves at most a day less the look-back to analyse");
            profile.Days.Should().BeApproximately((Start + 2 * Day - (edge + MealAnnouncement.LookbackMs)) / (double)Day, 1e-9);
            profile.LoggedMealsPerDay.Should().BeNull();
        }

        [Fact]
        public void WithCorroborationAsked_ARiseTheLoopDidNotAnswer_IsNotCounted()
        {
            MealAnnouncement.Profile(Series(), IntervalSet.Empty, TwoDays, requireCorroboration: true)!
                .UnannouncedRises.Should().Be(0, "the basal was delivered as scheduled, with nothing added");
            MealAnnouncement.Profile(Series(), IntervalSet.Empty, TwoDays, requireCorroboration: false)!
                .UnannouncedRises.Should().Be(1);
        }
    }
}
