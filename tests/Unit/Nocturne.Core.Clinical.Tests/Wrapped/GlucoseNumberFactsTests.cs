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

        readings.ForEach(r => r.OutsideSensorRange = SensorRangeSide.Above);
        Compute(readings, Window(Date(1, 1), Date(3, 31))).Milestone!.OutsideSensorRange.Should().Be(SensorRangeSide.Above);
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

    [Fact]
    public void Histograms_CountEveryReadingByDisplayedValue_InMgdl()
    {
        var facts = Compute(Values(Times(70, 3), Times(120, 5), Times(250, 2), Times(54, 1), Times(200, 1)), January);

        facts.RepeatedDigitsHistogram.From.Should().Be(54);
        facts.RepeatedDigitsHistogram.Step.Should().Be(1);
        facts.RepeatedDigitsHistogram.Counts.Should().HaveCount(147);
        facts.RepeatedDigitsHistogram.Counts[0].Should().Be(1);
        facts.RepeatedDigitsHistogram.Counts[70 - 54].Should().Be(3);
        facts.RepeatedDigitsHistogram.Counts[120 - 54].Should().Be(5);
        facts.RepeatedDigitsHistogram.Counts[^1].Should().Be(1);
        facts.RepeatedDigitsHistogram.Counts.Sum().Should().Be(10, "the readings at 250 fall past the last bin");
        facts.InRangeHistogram.From.Should().Be(70);
        facts.InRangeHistogram.Counts.Should().HaveCount(111);
        facts.InRangeHistogram.Counts[0].Should().Be(3);
        facts.FavouriteHistogram.From.Should().Be(40);
        facts.FavouriteHistogram.Counts.Should().HaveCount(261);
        facts.FavouriteHistogram.Counts[250 - 40].Should().Be(2);
        facts.FavouriteHistogram.Counts.Sum().Should().Be(12, "40 to 300 mg/dL holds every reading here");
    }

    [Theory]
    [InlineData(2.2, 2.2, 89)]
    [InlineData(2.9, 3.0, 81)]
    public void RepeatedDigitsHistogram_InMmol_StartsAtTheLowestRepeatedValueShown(double lowest, double from, int columns)
    {
        var histogram = Compute(Values(Times(Mmol(lowest), 2), Times(Mmol(5.5), 4)), January, GlucoseUnit.Mmol)
            .RepeatedDigitsHistogram;

        histogram.From.Should().Be(from);
        histogram.Counts.Should().HaveCount(columns);
        histogram.Counts[0].Should().Be(from == lowest ? 2 : 0);
    }

    [Fact]
    public void Histograms_StepByATenth_InMmol()
    {
        var facts = Compute(Values(Times(Mmol(3.0), 2), Times(Mmol(6.1), 4), Times(Mmol(11.0), 1)), January, GlucoseUnit.Mmol);

        facts.RepeatedDigitsHistogram.From.Should().Be(3.0);
        facts.RepeatedDigitsHistogram.Step.Should().Be(0.1);
        facts.RepeatedDigitsHistogram.Counts.Should().HaveCount(81);
        facts.RepeatedDigitsHistogram.Counts[0].Should().Be(2);
        facts.RepeatedDigitsHistogram.Counts[31].Should().Be(4);
        facts.RepeatedDigitsHistogram.Counts[^1].Should().Be(1);
        facts.InRangeHistogram.From.Should().Be(3.9);
        facts.InRangeHistogram.Counts.Should().HaveCount(62);
        facts.InRangeHistogram.Counts[61 - 39].Should().Be(4);
    }

    [Fact]
    public void FavouriteHistogram_WidensToAFavouriteAboveTheSlidesRange_InMgdl()
    {
        var facts = Compute(Values(Times(320, 6), Times(100, 2)), January);

        facts.Favourite!.Value.Should().Be(320);
        facts.FavouriteHistogram.From.Should().Be(40);
        facts.FavouriteHistogram.Counts.Should().HaveCount(281);
        facts.FavouriteHistogram.Counts[^1].Should().Be(6, "the favourite's column is the last one");
    }

    [Fact]
    public void FavouriteHistogram_WidensToAFavouriteBelowTheSlidesRange_InMmol()
    {
        var facts = Compute(Values(Times(Mmol(1.8), 6), Times(Mmol(6.0), 2)), January, GlucoseUnit.Mmol);

        facts.Favourite!.Value.Should().Be(1.8);
        facts.FavouriteHistogram.From.Should().Be(1.8);
        facts.FavouriteHistogram.Step.Should().Be(0.1);
        facts.FavouriteHistogram.Counts.Should().HaveCount(166 - 18 + 1);
        facts.FavouriteHistogram.Counts[0].Should().Be(6, "the favourite's column is the first one");
    }

    [Fact]
    public void FavouriteHistogram_SpansTheSlidesRange_InMmol()
    {
        var facts = Compute(Values(Times(Mmol(6.0), 4), Times(Mmol(14.0), 3)), January, GlucoseUnit.Mmol);

        facts.FavouriteHistogram.From.Should().Be(2.2);
        facts.FavouriteHistogram.Counts.Should().HaveCount(166 - 22 + 1);
        facts.FavouriteHistogram.Counts[140 - 22].Should().Be(3, "readings above 11.0 mmol/L reach the favourite's chart");
        facts.RepeatedDigitsHistogram.Counts.Sum().Should().Be(4, "repeated digits keeps 3.0 to 11.0 mmol/L");
    }
}
