using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Models.V4;
using static Nocturne.Core.Clinical.Tests.Wrapped.SyntheticGlucose;

namespace Nocturne.Core.Clinical.Tests.Wrapped;

public class GlucoseNumberFactsTests
{
    private static readonly DateTime Jan1 = new(2026, 1, 1);
    private static readonly WrappedWindow January = Window(Date(1, 1), Date(1, 31));

    private static List<SensorGlucose> Values(params IEnumerable<double>[] runs) => Sequence(Jan1, runs.SelectMany(run => run));

    private static IEnumerable<double> Times(double mgdl, int times) => Enumerable.Repeat(mgdl, times);

    [Fact]
    public void Favourite_IsTheMostShownValue_InMgdl()
    {
        var favourite = Compute(Values(Times(130, 20), Times(120, 30), Times(120.4, 1)), January).Favourite;

        favourite.Should().Be(new FavouriteFact(120, 31));
    }

    [Fact]
    public void Favourite_CountsDisplayedValues_InMmol()
    {
        var favourite = Compute(Values(Times(Mmol(6.1), 30), Times(Mmol(6.14), 5), Times(Mmol(6.2), 20)), January, GlucoseUnit.Mmol).Favourite;

        favourite.Should().Be(new FavouriteFact(6.1, 35));
    }

    [Fact]
    public void NeverSeen_IsTheOneInRangeValueNoReadingShowed_InMmol()
    {
        var shown = Enumerable.Range(39, 62).Where(tenths => tenths != 76).Select(tenths => Mmol(tenths / 10.0));

        var neverSeen = Compute(Values(shown), January, GlucoseUnit.Mmol).NeverSeen;

        neverSeen.Should().Be(new NeverSeenFact(7.6, 61, 62));
    }

    [Fact]
    public void NeverSeen_InMgdl_CountsWholeValues()
    {
        var shown = Enumerable.Range(70, 111).Where(mgdl => mgdl != 123).Select(mgdl => (double)mgdl);

        var neverSeen = Compute(Values(shown), January).NeverSeen;

        neverSeen.Should().Be(new NeverSeenFact(123, 110, 111));
    }

    [Fact]
    public void NeverSeen_DoesNotQualify_WithTwoValuesMissing()
    {
        var shown = Enumerable.Range(70, 111).Where(mgdl => mgdl is not (123 or 124)).Select(mgdl => (double)mgdl);

        Compute(Values(shown), January).NeverSeen.Should().BeNull();
    }

    [Fact]
    public void RepeatedDigits_InMmol_AreTheSameDigitEitherSideOfThePoint()
    {
        var digits = Compute(Values(Times(Mmol(5.5), 60), Times(Mmol(6.6), 40), Times(Mmol(6.5), 300)), January, GlucoseUnit.Mmol)
            .RepeatedDigits;

        digits.Should().NotBeNull();
        digits!.Values.Should().Equal(5.5, 6.6);
        digits.Counts.Should().Equal(60, 40);
        digits.Labels.Should().Equal(5.5, 6.6);
        digits.Times.Should().Be(100);
    }

    [Fact]
    public void RepeatedDigits_InMgdl_ArePalindromes()
    {
        var digits = Compute(Values(Times(77, 50), Times(121, 30), Times(151, 20), Times(120, 300)), January).RepeatedDigits;

        digits.Should().NotBeNull();
        digits!.Values.Should().Equal(77, 121, 151);
        digits.Counts.Should().Equal(50, 30, 20);
        digits.Times.Should().Be(100);
    }

    [Fact]
    public void RepeatedDigits_NeedsAHundredReadings()
    {
        Compute(Values(Times(77, 99), Times(120, 300)), January).RepeatedDigits.Should().BeNull();
    }

    [Fact]
    public void Milestone_IsTheLargestReachedReading_AtItsLocalTime()
    {
        var readings = Values(Times(120, 24_999), Times(150, 1));

        var milestone = Compute(readings, Window(Date(1, 1), Date(3, 31))).Milestone;

        milestone.Should().Be(new MilestoneFact(25_000, new DateTime(2026, 3, 28, 19, 15, 0), 150));
    }

    [Fact]
    public void Milestone_NeedsTwentyFiveThousandReadings()
    {
        Compute(Values(Times(120, 24_999)), Window(Date(1, 1), Date(3, 31))).Milestone.Should().BeNull();
    }

    [Fact]
    public void Readings_CountsEachInstantOnce()
    {
        var readings = Values(Times(120, 10));
        readings.Add(At(Jan1.AddSeconds(5), 121));

        Compute(readings, January).Readings.Count.Should().Be(10);
    }
}
