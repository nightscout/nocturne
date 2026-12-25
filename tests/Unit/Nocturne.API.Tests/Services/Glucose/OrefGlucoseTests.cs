using Nocturne.API.Services.Glucose;
using Nocturne.Core.Oref.Models;

namespace Nocturne.API.Tests.Services.Glucose;

public class OrefGlucoseTests
{
    private const long Now = 1_774_180_800_000;

    private static GlucoseReading At(double minutesAgo, double sgv) =>
        new() { Sgv = sgv, Date = Now - (long)(minutesAgo * 60_000) };

    private static List<GlucoseReading> Sampled(int everyMinutes, Func<int, double> glucose, int minutes = 45) =>
        Enumerable.Range(0, minutes / everyMinutes + 1)
            .Select(i => At(i * everyMinutes, glucose(i * everyMinutes)))
            .ToList();

    private static GlucoseStatus? Status(IEnumerable<GlucoseReading> readings) =>
        OrefGlucose.StatusOf(OrefGlucose.EveryFiveMinutes(readings));

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public void AFallOfTwoEachMinute_IsTenInFive(int everyMinutes)
    {
        var status = Status(Sampled(everyMinutes, ago => 100 + 2 * ago))!;

        status.Glucose.Should().Be(100);
        (status.Delta, status.ShortAvgDelta, status.LongAvgDelta).Should().Be((-10, -10, -10));
    }

    [Fact]
    public void ACurve_GivesTheSameAnswerSampledEachMinuteAndEachFive()
    {
        static double Curve(int ago) => 180 - 0.08 * ago * ago + ago;

        var five = Status(Sampled(5, Curve))!;

        Status(Sampled(1, Curve)).Should().BeEquivalentTo(five);
        // The rates 5, 10 and 15 minutes back are -3, -1 and 1, and those 20 to 40 back 3, 5, 7, 9 and 11.
        (five.Delta, five.ShortAvgDelta, five.LongAvgDelta).Should().Be((-3, -1, 7));
    }

    [Fact]
    public void AStreamThatChangesFromEachFiveMinutesToEachMinute_KeepsItsRate()
    {
        var readings = Sampled(1, ago => 100 + 2 * ago, 12)
            .Concat(new[] { 17, 22, 27, 32, 37, 42 }.Select(ago => At(ago, 100 + 2 * ago)));

        var status = Status(readings)!;

        (status.Delta, status.ShortAvgDelta, status.LongAvgDelta).Should().Be((-10, -10, -10));
    }

    [Fact]
    public void OneMissedReading_DoesNotChangeTheRate()
    {
        var status = Status(Sampled(5, ago => 180 - 3 * ago).Where(r => r.Date != Now - 5 * 60_000))!;

        (status.Delta, status.ShortAvgDelta, status.LongAvgDelta).Should().Be((15, 15, 15));
    }

    [Theory]
    [InlineData(17, true)]
    [InlineData(18, false)]
    [InlineData(60, false)]
    public void AReadingFromBeforeALongGap_IsNotComparedWith(double minutesAgo, bool compared) =>
        (Status([At(0, 150), At(minutesAgo, 120), At(minutesAgo + 5, 120)]) is not null).Should().Be(compared);

    [Fact]
    public void ALoneReading_OrNone_HasNoStatus()
    {
        Status([At(0, 150)]).Should().BeNull();
        Status([]).Should().BeNull();
    }

    [Fact]
    public void AnErrorCode_IsNeitherKeptNorComparedWith_AndDoesNotHideTheReadingBesideIt()
    {
        var kept = OrefGlucose.EveryFiveMinutes([At(0, 100), At(5, 10), At(6, 112), At(10, 120)]);

        kept.Select(r => r.Sgv).Should().Equal(100, 112, 120);
        Status([At(0, 100), At(5, 38)]).Should().BeNull();
    }

    [Fact]
    public void TheReadingsNearestToFiveMinutesApart_AreKept()
    {
        double[] minutesAgo = [0, 1, 2.4, 4, 5.5, 7, 9, 10.6, 30, 33, 35.2];

        OrefGlucose.EveryFiveMinutes(minutesAgo.Select(m => At(m, 100)).Reverse())
            .Select(r => (Now - r.Date) / 60_000.0)
            .Should().Equal(0, 5.5, 10.6, 30, 35.2);
    }

    [Fact]
    public void OfTwoReadingsAsNearToFiveMinutes_TheNewerIsKept() =>
        OrefGlucose.EveryFiveMinutes(Sampled(2, _ => 100, 12))
            .Select(r => (Now - r.Date) / 60_000)
            .Should().Equal(0, 4, 8, 12);

    private static double Eventual(
        double glucose, double iob, double activity = 0, double delta = 0, double? shortAverage = null, double? longAverage = null) =>
        OrefGlucose.Eventual(
            new GlucoseStatus
            {
                Glucose = glucose,
                Delta = delta,
                ShortAvgDelta = shortAverage ?? delta,
                LongAvgDelta = longAverage ?? delta,
            },
            new IobData { Iob = iob, Activity = activity },
            sensitivity: 50);

    [Fact]
    public void TheEventualGlucose_TakesOffWhatTheInsulinWillDo()
    {
        Eventual(150, 1).Should().Be(100);
        // Falling as the insulin explains: 0.02 U/min of 50 mg/dL per unit is 5 in five minutes.
        Eventual(150, 1, activity: 0.02, delta: -5).Should().Be(100);
        // Below 80 as above it.
        Eventual(79, 0.5).Should().Be(54);
        Eventual(80, 0.5).Should().Be(55);
        Eventual(79, -1).Should().Be(129);
    }

    [Theory]
    [InlineData(79, 3)]
    [InlineData(100, 4)]
    public void TheEventualGlucose_IsNeverBelowTheFloorOfTheCurves(double glucose, double iob) =>
        Eventual(glucose, iob).Should().Be(39);

    [Theory]
    [InlineData(4, 6, 2, 24)]
    [InlineData(6, 4, 2, 24)]
    [InlineData(-9, 3, 2, 12)]
    [InlineData(-9, -3, 2, 12)]
    [InlineData(-9, -3, -5, -30)]
    [InlineData(0, 5, 4, 0)]
    [InlineData(-9, 0, 2, 0)]
    public void TheEventualGlucose_FollowsAChangeTheInsulinDoesNotExplain_AndTheCalmerAverageOfAFall(
        double delta, double shortAverage, double longAverage, double change) =>
        Eventual(150, 0, delta: delta, shortAverage: shortAverage, longAverage: longAverage).Should().Be(150 + change);

    [Fact]
    public void AReadingOf39_TheLowestASensorGives_IsAMeasurement()
    {
        var status = Status([At(0, 55), At(5, 39), At(10, 39), At(15, 39)])!;

        status.Delta.Should().Be(16);
    }
}
