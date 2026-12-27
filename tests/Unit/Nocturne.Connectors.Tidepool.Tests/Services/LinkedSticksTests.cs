using FluentAssertions;
using Nocturne.Connectors.Tidepool.Mappers;
using Nocturne.Connectors.Tidepool.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Tidepool.Tests.Services;

public class LinkedSticksTests
{
    private static readonly DateTime At = new(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc);

    private static FingerStick Of(string device, double minutes, double mgdl = 120, bool linked = false) => new(
        new BGCheck
        {
            LegacyId = $"{device}{minutes}",
            Timestamp = At.AddMinutes(minutes),
            Glucose = mgdl,
            Units = GlucoseUnit.MgDl,
        }, device, linked);

    private static FingerStick Linked(string device, double minutes, double mgdl = 120) => Of(device, minutes, mgdl, linked: true);

    private static IEnumerable<string> CopiesIn(params FingerStick[] sticks) =>
        LinkedSticks.CopiesIn([.. sticks.OrderBy(stick => stick.Check.Timestamp)]).Keys.Select(stick => stick.Check.LegacyId!);

    [Theory]
    [InlineData(-10, 120, true)]
    [InlineData(0, 120, true)]
    [InlineData(10, 120, true)]
    [InlineData(10.1, 120, false)]
    [InlineData(-10.1, 120, false)]
    [InlineData(1, 120.4, true)]
    [InlineData(1, 121, false)]
    [InlineData(1, 119, false)]
    public void ALinkedStick_IsACopyOfTheSameValueCloseInTime(double minutes, double mgdl, bool isCopy) =>
        CopiesIn(Of("meter", 0), Linked("pump", minutes, mgdl)).Any().Should().Be(isCopy);

    [Theory]
    [InlineData(120, true)]
    [InlineData(121, true)]
    [InlineData(119, false)]
    [InlineData(122, false)]
    public void AValueInTenthsOfAMmol_IsTheMgdlThatRoundsToIt(double mgdl, bool isCopy)
    {
        var mmol = 6.7 * GlucoseConstants.MgdlPerMmol;
        CopiesIn(Of("meter", 0, mmol), Linked("pump", 1, mgdl)).Any().Should().Be(isCopy);
        CopiesIn(Of("meter", 0, mgdl), Linked("pump", 1, mmol)).Any().Should().Be(isCopy);
    }

    [Fact]
    public void AStickThatIsNotLinked_IsNeverACopy() =>
        CopiesIn(Of("meter", 0), Of("other", 1)).Should().BeEmpty();

    [Fact]
    public void TwoTestsInARow_StayTwo_WithAndWithoutTheMeter()
    {
        CopiesIn(Linked("pump", 0), Linked("pump", 2)).Should().BeEmpty();
        CopiesIn(Of("meter", 0), Of("meter", 2), Linked("pump", 3), Linked("pump", 5)).Should().Equal("pump3", "pump5");
        CopiesIn(Of("meter", 0), Linked("pump", 0), Linked("pump", 2)).Should().Equal("pump0");
    }

    [Fact]
    public void ATestInThreeDevices_IsShownOnce()
    {
        CopiesIn(Of("meter", 0), Linked("pump", 1), Linked("tandem", 2)).Should().Equal("pump1", "tandem2");
        CopiesIn(Linked("pump", 1), Linked("tandem", 2)).Should().Equal("tandem2");
    }

    [Fact]
    public void EachOfManyTests_FindsItsOwnOriginal() =>
        CopiesIn([.. Enumerable.Range(0, 50).SelectMany(i => new[] { Of("meter", 30 * i), Linked("pump", 30 * i + 7) })])
            .Should().HaveCount(50);
}
