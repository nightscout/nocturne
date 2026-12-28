using Nocturne.Core.Clinical.Treatments;

namespace Nocturne.Core.Clinical.Tests.Treatments;

public class UnknownTempBasalsTests
{
    private const long Start = 1_750_000_200_000;

    [Theory]
    [InlineData("loop", 10)]
    [InlineData("mirror", 50)]
    public void ATempOfUnknownRate_EndsOnlyTheTempOfItsOwnDevice_WhenNeitherNamesWhoEnteredIt(string unknownDevice, double minutes)
    {
        var unknown = new UnknownTempBasals([Temp(unknownDevice, minutesIn: 10, duration: 30)]);

        Assert.Equal(minutes, unknown.MinutesOf(Temp("loop", minutesIn: 0, duration: 50)), 9);
    }

    [Fact]
    public void ATempOfUnknownRateThatRanBefore_DoesNotShortenTheNext()
    {
        var unknown = new UnknownTempBasals([Temp("loop", minutesIn: 0, duration: 30)]);

        Assert.Equal(30, unknown.MinutesOf(Temp("loop", minutesIn: 60, duration: 30)), 9);
    }

    /// <summary>AAPS cuts <c>duration</c> to whole minutes beside the exact length.</summary>
    [Fact]
    public void ATempRunsForItsExactLength()
    {
        var temp = Temp("loop", minutesIn: 0, duration: 0);
        temp.DurationInMilliseconds = 45_000;

        Assert.Equal(0.75, new UnknownTempBasals([]).MinutesOf(temp), 9);
        Assert.Equal(0.5, new UnknownTempBasals([]).MinutesOf(Temp("loop", minutesIn: 0, duration: 0.5)), 9);
    }

    private static Treatment Temp(string device, int minutesIn, double duration) => new()
    {
        Mills = Start + minutesIn * 60_000L,
        Duration = duration,
        AdditionalProperties = new Dictionary<string, object> { ["device"] = device },
    };
}
