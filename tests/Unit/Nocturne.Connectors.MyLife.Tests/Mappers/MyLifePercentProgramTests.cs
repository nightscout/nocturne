using FluentAssertions;
using Nocturne.Connectors.MyLife.Mappers;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Mappers.Helpers;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.MyLife.Tests.Mappers;

/// <summary>
/// A temp basal program set as a percentage, and the basal rate the pump reports at the same instant, are one record.
/// </summary>
[Trait("Category", "Unit")]
public class MyLifePercentProgramTests
{
    private const string Half = """{"Percentage": 50, "Minutes": 30}""";

    private static readonly DateTime Start = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    private static MyLifeEvent Event(MyLifeEventType type, string info, double minutes) => new()
    {
        EventTypeId = type,
        EventDateTime = new DateTimeOffset(Start.AddMinutes(minutes)).ToUnixTimeMilliseconds() * 10_000,
        InformationFromDevice = info,
        PatientId = "test-patient",
        DeviceId = "test-device",
    };

    private static MyLifeEvent Program(string info = Half, double minutes = 0) => Event(MyLifeEventType.TempBasal, info, minutes);

    private static MyLifeEvent Rate(string rate, double minutes = 0, bool temporary = false) =>
        Event(MyLifeEventType.BasalRate, $$"""{"BasalRate": {{rate}}, "IsTempBasalRate": {{(temporary ? "true" : "false")}} }""", minutes);

    private static List<TempBasal> Map(params MyLifeEvent[] events) =>
        [.. MyLifeStateSpanMapper.MapTempBasals(events)];

    /// <summary>Each record as its rate, and its start and end in minutes from <see cref="Start"/>.</summary>
    private static IEnumerable<(double? Rate, double From, double? To)> Shapes(IEnumerable<TempBasal> records) =>
        records.Select(t => (
            t.Rate, (t.StartTimestamp - Start).TotalMinutes, (t.EndTimestamp - Start)?.TotalMinutes));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheReportedRateAndTheProgramAreOneRecordInBothOrders(bool programFirst)
    {
        var program = Program();
        var rate = Rate("0.4", temporary: true);

        var records = Map(programFirst ? [program, rate] : [rate, program]);

        Shapes(records).Should().Equal((0.4, 0.0, 30.0));
        records[0].Origin.Should().Be(TempBasalOrigin.Manual);
        records[0].Percent.Should().BeNull();
        records[0].ReportedPercent.Should().Be(-50);
        records[0].LegacyId.Should().Be(MyLifeMapperHelpers.BuildEventKey(rate));
        records[0].SyncIdentifier.Should().BeNull();
    }

    [Theory]
    [InlineData("""{"Percentage": 50, "Minutes": 30}""", -50.0, null)]
    [InlineData("""{"Percentage": "150", "Minutes": 30}""", 50.0, null)]
    [InlineData("""{"Percentage": 100, "Minutes": 30}""", 0.0, null)]
    [InlineData("""{"Percentage": 0, "Minutes": 30}""", -100.0, 0.0)]
    [InlineData("""{"Percentage": 50, "ValueInUperH": 0.4, "Minutes": 30}""", -50.0, 0.4)]
    [InlineData("""{"Percentage": -20, "Minutes": 30}""", null, null)]
    [InlineData("""{"Percentage": "1.234,5", "Minutes": 30}""", null, null)]
    [InlineData("""{"ValueInUperH": 0.4, "Minutes": 30}""", null, 0.4)]
    public void AProgramKeepsThePercentageItWasSetTo(string info, double? percent, double? rate)
    {
        var record = Map(Program(info)).Should().ContainSingle().Subject;

        record.ReportedPercent.Should().Be(percent);
        record.Percent.Should().BeNull();
        record.Rate.Should().Be(rate);
    }

    [Fact]
    public void AProgramWithNoReportedRateKeepsTheKeyOfItsEvent()
    {
        var program = Program();

        Map(program).Should().ContainSingle().Which.LegacyId.Should().Be(MyLifeMapperHelpers.BuildEventKey(program));
    }

    [Fact]
    public void AProgramWithNoRateEventBesideItKeepsItsUnknownRateAndItsEnd() =>
        Shapes(Map(Rate("0.8", -60), Program(), Rate("0.8", 30)))
            .Should().Equal((0.8, -60.0, 30.0), (null, 0.0, 30.0), (0.8, 30.0, null));

    [Fact]
    public void ARateChangeInsideTheProgramEndsTheRecordOfTheFirstRate() =>
        Shapes(Map(Rate("0.8", -60), Program(), Rate("0.4"), Rate("0.6", 10), Rate("1.2", 30)))
            .Should().Equal(
                (0.8, -60.0, 0.0),
                (0.4, 0.0, 10.0),
                (0.6, 10.0, 30.0),
                (1.2, 30.0, null));

    [Fact]
    public void ARateThatCannotBeReadInsideTheProgramEndsTheRecordToo() =>
        Shapes(Map(Program(), Rate("0.4"), Rate("\"none\"", 10)))
            .Should().Equal((0.4, 0.0, 10.0), (null, 10.0, null));

    [Fact]
    public void TheRateDoesNotRunPastTheEndOfTheProgram() =>
        Shapes(Map(Program(), Rate("0.4"), Rate("0.8", 45)))
            .Should().Equal((0.4, 0.0, 30.0), (0.8, 45.0, null));

    [Fact]
    public void ASecondProgramEndsTheFirst() =>
        Shapes(Map(
                Program(), Rate("0.4"),
                Program("""{"Percentage": 150, "Minutes": 60}""", 10), Rate("1.2", 10)))
            .Should().Equal((0.4, 0.0, 10.0), (1.2, 10.0, 70.0));

    [Fact]
    public void ASecondProgramWithNoReportedRateEndsTheFirstAndStaysUnknown() =>
        Shapes(Map(Program(), Rate("0.4"), Program(minutes: 10)))
            .Should().Equal((0.4, 0.0, 10.0), (null, 10.0, 40.0));

    [Theory]
    [InlineData("0", "0", false, 0.0)]
    [InlineData("0", "0.1", true, 0.1)]
    [InlineData("100", "0.8", false, 0.8)]
    [InlineData("\"none\"", "0.8", false, 0.8)]
    public void TheReportedRateStandsWhateverThePercentage(string percentage, string rate, bool temporary, double expected) =>
        Shapes(Map(Program($$"""{"Percentage": {{percentage}}, "Minutes": 30}"""), Rate(rate, temporary: temporary)))
            .Should().Equal((expected, 0.0, 30.0));

    [Fact]
    public void AZeroProgramKeepsItsZeroBesideARateThatIsNotMarkedTemporary() =>
        Shapes(Map(Program("""{"Percentage": 0, "Minutes": 30}"""), Rate("0.8")))
            .Should().BeEquivalentTo(new (double?, double, double?)[] { (0, 0, 30), (0.8, 0, null) });

    [Fact]
    public void OfTwoProgramsAtOneStartTheLastTakesTheRateAndTheOtherIsDropped() =>
        Shapes(Map(Program("""{"Percentage": 50, "Minutes": 120}"""), Rate("0.4"), Program()))
            .Should().Equal((0.4, 0.0, 30.0));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AProgramThatGivesNoRateAndNoPercentageIsCountedUnlessThePumpReportsItsRate(bool reported)
    {
        var program = Program("""{"Minutes": 30}""");
        MyLifeEvent[] events = reported ? [program, Rate("0.4")] : [program];
        var withoutRate = new List<MyLifeEvent>();

        MyLifeStateSpanMapper.MapTempBasals(events, MyLifeContext.Create(events, false), withoutRate).Should().NotBeEmpty();

        withoutRate.Should().Equal(reported ? [] : [program]);
    }

    [Theory]
    [InlineData("0.4", false)]
    [InlineData("\"nothing\"", true)]
    public void AnUnreadableRateEventIsCountedOnlyWhenNoOtherGivesTheRateOfItsTime(string other, bool counted)
    {
        var unreadable = Rate("\"none\"");
        MyLifeEvent[] events = [Program(), unreadable, Rate(other)];
        var withoutRate = new List<MyLifeEvent>();

        var records = MyLifeStateSpanMapper
            .MapTempBasals(events, MyLifeContext.Create(events, false), withoutRate).ToList();

        if (counted)
            withoutRate.Should().ContainSingle();
        else
            withoutRate.Should().BeEmpty();
        records.Any(r => r.Rate == 0.4).Should().Be(!counted);
    }

    [Theory]
    [InlineData("0.4", "0.8", 0.8)]
    [InlineData("0.8", "0.4", 0.4)]
    public void OfTwoUnmarkedRatesAtTheStartTheLastStands(string first, string last, double expected) =>
        Shapes(Map(Program(), Rate(first), Rate(last)))
            .Should().Equal((expected, 0.0, 30.0));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AProgramWithNoLengthRunsToTheNextRate(bool programFirst)
    {
        var program = Program("""{"Percentage": 50}""");
        var rate = Rate("0.4");

        Shapes(Map([.. programFirst ? new[] { program, rate } : [rate, program], Rate("0.8", 20)]))
            .Should().Equal((0.4, 0.0, 20.0), (0.8, 20.0, null));
    }

    [Fact]
    public void AProgramThatRanForNoTimeTakesNoRate() =>
        Shapes(Map(Program("""{"Percentage": 50, "Minutes": 0}"""), Rate("0.8")))
            .Should().BeEquivalentTo(new (double?, double, double?)[] { (null, 0, 0), (0.8, 0, null) });

    [Fact]
    public void AProgramThatNamesItsRateIsNotJoined() =>
        Shapes(Map(Program("""{"ValueInUperH": 0.5, "Percentage": 50, "Minutes": 30}"""), Rate("0.4")))
            .Should().BeEquivalentTo(new (double?, double, double?)[] { (0.5, 0, 30), (0.4, 0, null) });

    [Fact]
    public void AProgramWhoseOwnRateIsNoRateTakesTheReportedOne() =>
        Shapes(Map(Program("""{"ValueInUperH": -1, "Percentage": 50, "Minutes": 30}"""), Rate("0.4")))
            .Should().Equal((0.4, 0.0, 30.0));

    [Fact]
    public void AProgramWithNoReportedRateLeavesTheNextProgramItsRate() =>
        Shapes(Map(Program(), Program(minutes: 60), Rate("0.4", 60)))
            .Should().Equal((null, 0.0, 30.0), (0.4, 60.0, 90.0));

    [Fact]
    public void AnUnreadableRateAtTheSameStartIsNotJoined() =>
        Map(Program(), Rate("\"none\"")).Should().HaveCount(2)
            .And.OnlyContain(t => t.Rate == null);

    [Fact]
    public void ARateAtAnotherInstantIsNotJoined() =>
        Shapes(Map(Program(), Rate("0.4", 1)))
            .Should().Equal((null, 0.0, 30.0), (0.4, 1.0, null));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OfTwoRatesAtTheStartTheOneMarkedTemporaryIsTheProgramRate(bool temporaryFirst)
    {
        var temporary = Rate("0.4", temporary: true);
        var scheduled = Rate("0.8");

        Shapes(Map([Program(), .. temporaryFirst ? new[] { temporary, scheduled } : [scheduled, temporary]]))
            .Should().Equal((0.4, 0.0, 30.0));
    }
}
