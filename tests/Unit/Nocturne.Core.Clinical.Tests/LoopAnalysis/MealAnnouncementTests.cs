using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis;

public class MealAnnouncementTests
{
    private const long Minute = 60_000;
    private const long Day = 24 * 60 * Minute;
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
    public void CarbEntriesWithinHalfAnHourOfEachOther_AreOneMeal()
    {
        var profile = Profile(carbs: [new CarbEvent(At(600), 20), new CarbEvent(At(630), 15), new CarbEvent(At(655), 5)]);

        profile.LoggedMeals.Should().Be(1, "each entry is within 30 minutes of the one before");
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
    public void AMealStartingOutsideTheAnalysedTime_IsNotCounted()
    {
        var analysed = IntervalSet.Of(At(0), At(12 * 60));

        var profile = Profile(carbs: [new CarbEvent(At(11 * 60 + 50), 30), new CarbEvent(At(13 * 60), 30)], analysed: analysed);

        profile.LoggedMeals.Should().Be(1);
        profile.Days.Should().Be(0.5);
        profile.LoggedMealsPerDay.Should().Be(2);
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
        var carbs = Enumerable.Range(0, meals).Select(i => new CarbEvent(Start + i * 12 * 60 * Minute, 40));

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

    [Fact]
    public void NoAnalysedTime_HasNoProfile()
    {
        MealAnnouncement.Profile([new CarbEvent(At(600), 40)], [], [], IntervalSet.Empty).Should().BeNull();
    }
}
