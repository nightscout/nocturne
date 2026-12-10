using Nocturne.API.Services.Wrapped;
using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Models.Wrapped;

namespace Nocturne.API.Tests.Services.Wrapped;

public class WrappedArchetypesTests
{
    private static GlucoseYearSummary Summary(
        double tir = 70, double? night = 70, double? morning = 70, double? weekend = 70, double? weekday = 70,
        double cv = 36, int nights = 200, int nightsInRange = 50, int? calmestHour = 4) =>
        new(tir, night, morning, weekend, weekday, cv, 140, 6.7, 300, nights, nightsInRange, calmestHour);

    [Fact]
    public void SteadyNightsMakeANightOwl()
    {
        var payload = WrappedArchetypes.Pick(Summary(night: 88), null, [])!;

        payload.Archetype.Should().Be(WrappedArchetype.NightOwl);
        payload.Traits.Should().Equal(
            new WrappedTrait(WrappedTraitId.NightTir, 88),
            new WrappedTrait(WrappedTraitId.QuietNights, 25),
            new WrappedTrait(WrappedTraitId.CalmestHour, 4));
    }

    [Fact]
    public void ALargeGainInRangeMakesAClimber()
    {
        GrowthFact[] growth = [new(GrowthFigure.TimeInRange, 58, 76, GrowthDirection.Up)];

        var payload = WrappedArchetypes.Pick(Summary(night: 75), null, growth)!;

        payload.Archetype.Should().Be(WrappedArchetype.Climber);
        payload.Traits.Select(t => t.Id).Should().Equal(WrappedTraitId.TirFrom, WrappedTraitId.TirTo, WrappedTraitId.Tir);
    }

    [Fact]
    public void FrequentPreBolusesMakeAPlanner()
    {
        var meals = new WrappedMealSummary(400, 60, 90, null, 15);

        WrappedArchetypes.Pick(Summary(), meals, [])!.Archetype.Should().Be(WrappedArchetype.Planner);
    }

    [Fact]
    public void WithNothingStandingOutThePersonIsASteadyHand()
    {
        var payload = WrappedArchetypes.Pick(Summary(night: null, morning: null, weekend: null, weekday: null, cv: 30), null, [])!;

        payload.Archetype.Should().Be(WrappedArchetype.SteadyHand);
        payload.Traits.Should().Equal(
            new WrappedTrait(WrappedTraitId.Cv, 30),
            new WrappedTrait(WrappedTraitId.Tir, 70),
            new WrappedTrait(WrappedTraitId.Gmi, 6.7));
    }

    [Fact]
    public void AStrengthThatIsAWeaknessIsNoArchetype()
    {
        var summary = Summary(tir: 60, night: 55, morning: 50, weekend: 58, weekday: 62, cv: 44);

        WrappedArchetypes.Pick(summary, new WrappedMealSummary(400, 20, 15, null, 15), []).Should().BeNull();
    }

    [Fact]
    public void NoReadingsHaveNoArchetype() =>
        WrappedArchetypes.Pick(null, null, []).Should().BeNull();
}
