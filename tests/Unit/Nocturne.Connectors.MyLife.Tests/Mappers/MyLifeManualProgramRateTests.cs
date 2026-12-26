using FluentAssertions;
using Nocturne.Connectors.MyLife.Mappers;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.MyLife.Tests.Mappers;

/// <summary>
/// The origin of a rate that the pump reports without the temporary mark, inside and outside a temp basal program.
/// </summary>
[Trait("Category", "Unit")]
public class MyLifeManualProgramRateTests
{
    private static readonly DateTime Start = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    private static MyLifeEvent Event(MyLifeEventType type, string info, double minutes) => new()
    {
        EventTypeId = type,
        EventDateTime = new DateTimeOffset(Start.AddMinutes(minutes)).ToUnixTimeMilliseconds() * 10_000,
        InformationFromDevice = info,
        PatientId = "test-patient",
        DeviceId = "test-device",
    };

    private static MyLifeEvent Percentage(int percentage, double at, double minutes) =>
        Event(MyLifeEventType.TempBasal, $$"""{"Percentage": {{percentage}}, "Minutes": {{minutes}}}""", at);

    private static MyLifeEvent Absolute(string rate, double at, double minutes) =>
        Event(MyLifeEventType.TempBasal, $$"""{"ValueInUperH": {{rate}}, "Minutes": {{minutes}}}""", at);

    private static MyLifeEvent Rate(string rate, double at, bool temporary = false) =>
        Event(MyLifeEventType.BasalRate, $$"""{"BasalRate": {{rate}}, "IsTempBasalRate": {{(temporary ? "true" : "false")}}}""", at);

    private static TempBasalOrigin OriginAt(double minutes, params MyLifeEvent[] events) =>
        MyLifeStateSpanMapper.MapTempBasals(events)
            .Should().ContainSingle(t => t.StartTimestamp == Start.AddMinutes(minutes)).Which.Origin;

    [Theory]
    [InlineData(20, TempBasalOrigin.Manual)]
    [InlineData(59, TempBasalOrigin.Manual)]
    [InlineData(60, TempBasalOrigin.Scheduled)]
    [InlineData(80, TempBasalOrigin.Scheduled)]
    public void ARateIsOfTheProgramUntilTheProgramEnds(double at, TempBasalOrigin expected) =>
        OriginAt(at, Rate("0.8", -60), Percentage(50, 0, 60), Rate("0.4", 0), Rate("0.6", at)).Should().Be(expected);

    /// <summary>Two rates of a pump can lie 0.01 U/h apart, so a near one is another rate.</summary>
    [Fact]
    public void ARateNearTheScheduleDoesNotShowThatThePersonStoppedAPercentage() =>
        OriginAt(20, Rate("0.80", -60), Percentage(50, 0, 60), Rate("0.40", 0), Rate("0.81", 20))
            .Should().Be(TempBasalOrigin.Manual);

    [Fact]
    public void ARateNearTheRateOfAProgramShowsThatThePersonStoppedIt() =>
        OriginAt(20, Rate("0.31", -60), Absolute("0.30", 0, 60), Rate("0.31", 20)).Should().Be(TempBasalOrigin.Scheduled);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheRateAtTheStartOfAProgramIsManualInEitherOrder(bool programFirst)
    {
        MyLifeEvent[] events = [Absolute("1.2", 0, 60), Rate("1.2", 0)];
        if (!programFirst)
            Array.Reverse(events);

        MyLifeStateSpanMapper.MapTempBasals(events).Should().OnlyContain(t => t.Origin == TempBasalOrigin.Manual);
    }

    [Fact]
    public void ARateOfAProgramWithNoEarlierRateIsManual() =>
        OriginAt(20, Percentage(50, 0, 60), Rate("0.6", 20)).Should().Be(TempBasalOrigin.Manual);

    [Fact]
    public void TheRateFromBeforeAPercentageShowsThatThePersonStoppedTheProgram()
    {
        MyLifeEvent[] events =
            [Rate("0.8", -60), Percentage(50, 0, 60), Rate("0.4", 0), Rate("0.8", 20), Rate("1.1", 40)];

        OriginAt(20, events).Should().Be(TempBasalOrigin.Scheduled);
        OriginAt(40, events).Should().Be(TempBasalOrigin.Scheduled, "the program does not start again");
    }

    [Theory]
    [InlineData("0.5", TempBasalOrigin.Manual)]
    [InlineData("0.8", TempBasalOrigin.Scheduled)]
    [InlineData("0.6", TempBasalOrigin.Scheduled)]
    public void AProgramThatNamesItsRateDeliversNoOther(string rate, TempBasalOrigin expected) =>
        OriginAt(20, Rate("0.8", -60), Absolute("0.5", 0, 60), Rate(rate, 20)).Should().Be(expected);

    [Theory]
    [InlineData("0", TempBasalOrigin.Manual)]
    [InlineData("0.8", TempBasalOrigin.Scheduled)]
    public void AZeroPercentProgramDeliversOnlyZero(string rate, TempBasalOrigin expected) =>
        OriginAt(20, Percentage(0, 0, 60), Rate(rate, 20)).Should().Be(expected);

    [Fact]
    public void AnotherRateAtTheStartOfAProgramDoesNotStopIt() =>
        OriginAt(20, Absolute("0.5", 0, 60), Rate("0.8", 0), Rate("0.5", 20)).Should().Be(TempBasalOrigin.Manual);

    [Fact]
    public void AMarkedRateInsideAProgramStaysOfTheAlgorithm()
    {
        MyLifeEvent[] events =
            [Rate("0.8", -60), Percentage(50, 0, 60), Rate("0.7", 20, temporary: true), Rate("0.6", 40)];

        OriginAt(20, events).Should().Be(TempBasalOrigin.Algorithm);
        OriginAt(40, events).Should().Be(TempBasalOrigin.Scheduled, "the pump runs no temporary rate any more");
    }

    [Fact]
    public void TheScheduleAfterTheAlgorithmStopsIsNotOfTheProgramItTookOver()
    {
        MyLifeEvent[] events =
        [
            Rate("0.8", -60), Percentage(50, 0, 1440), Rate("0.4", 0),
            Rate("0.7", 60, temporary: true), Rate("0.2", 70, temporary: true),
            Rate("1.0", 300), Rate("1.2", 480),
        ];

        OriginAt(0, events).Should().Be(TempBasalOrigin.Manual);
        OriginAt(60, events).Should().Be(TempBasalOrigin.Algorithm);
        OriginAt(300, events).Should().Be(TempBasalOrigin.Scheduled);
        OriginAt(480, events).Should().Be(TempBasalOrigin.Scheduled);
    }

    [Fact]
    public void AnUnmarkedRateAfterAMarkedOneStopsAProgramThatNamesTheSameRate() =>
        OriginAt(40, Absolute("0.5", 0, 60), Rate("0.7", 20, temporary: true), Rate("0.5", 40))
            .Should().Be(TempBasalOrigin.Scheduled);

    [Fact]
    public void AMarkedRateAtTheStartOfAProgramCountsToo() =>
        OriginAt(20, Rate("0.8", -60), Percentage(50, 0, 60), Rate("0.4", 0, temporary: true), Rate("0.6", 20))
            .Should().Be(TempBasalOrigin.Scheduled);

    [Fact]
    public void AnUnmarkedRateBesideAMarkedOneAtTheStartDoesNotStopTheProgram()
    {
        // The program names its rate, so the two rates of its start are not joined to it.
        var records = MyLifeStateSpanMapper.MapTempBasals(
            [Absolute("0.5", 0, 60), Rate("0.7", 0, temporary: true), Rate("0.5", 0)]);

        records.Select(t => (t.Rate, t.Origin)).Should().BeEquivalentTo(new (double?, TempBasalOrigin)[]
        {
            (0.5, TempBasalOrigin.Manual), (0.7, TempBasalOrigin.Algorithm), (0.5, TempBasalOrigin.Manual),
        });
    }

    [Fact]
    public void AMarkedRateFromBeforeAProgramSaysNothingAboutIt() =>
        OriginAt(
                50, Rate("0.8", -60), Percentage(50, 0, 60), Rate("0.7", 20, temporary: true),
                Percentage(150, 30, 60), Rate("1.5", 50))
            .Should().Be(TempBasalOrigin.Manual);

    [Fact]
    public void AMarkedRateFromBeforeAProgramIsNotTheRateOfTheSchedule() =>
        OriginAt(20, Rate("0.8", -60), Rate("0.4", -30, temporary: true), Percentage(50, 0, 60), Rate("0.4", 20))
            .Should().Be(TempBasalOrigin.Manual);

    [Fact]
    public void AnUnreadableRateFromBeforeAProgramLeavesTheProgramItsRates() =>
        OriginAt(20, Rate("\"none\"", -60), Percentage(50, 0, 60), Rate("0.6", 20)).Should().Be(TempBasalOrigin.Manual);

    [Fact]
    public void TheRateThatShowedTheStopOfAProgramAlsoShowsTheStopOfTheNext() =>
        OriginAt(50, Rate("0.8", -60), Absolute("0.5", 0, 60), Rate("1.0", 20), Percentage(50, 30, 60), Rate("1.0", 50))
            .Should().Be(TempBasalOrigin.Scheduled);

    [Fact]
    public void AnUnreadableRateAfterAMarkedOneLeavesTheNextToStopTheProgram()
    {
        MyLifeEvent[] events =
            [Percentage(50, 0, 60), Rate("0.7", 10, temporary: true), Rate("\"none\"", 20), Rate("0.6", 40)];

        OriginAt(20, events).Should().Be(TempBasalOrigin.Scheduled);
        OriginAt(40, events).Should().Be(TempBasalOrigin.Scheduled);
    }

    [Fact]
    public void ADeletedProgramHasNoRates()
    {
        var program = Percentage(50, 0, 60);
        program.Deleted = true;

        OriginAt(20, program, Rate("0.6", 20)).Should().Be(TempBasalOrigin.Scheduled);
    }

    [Fact]
    public void ADeletedRateDoesNotStopTheProgram()
    {
        var deleted = Rate("0.8", 10);
        deleted.Deleted = true;

        OriginAt(20, Rate("0.8", -60), Percentage(50, 0, 60), deleted, Rate("0.6", 20))
            .Should().Be(TempBasalOrigin.Manual);
    }

    [Theory]
    [InlineData(25, TempBasalOrigin.Manual)]
    [InlineData(45, TempBasalOrigin.Scheduled)]
    public void ASecondProgramEndsTheFirst(double at, TempBasalOrigin expected) =>
        OriginAt(at, Rate("0.8", -60), Percentage(50, 0, 120), Percentage(150, 10, 30), Rate("0.6", at))
            .Should().Be(expected);

    [Fact]
    public void ASecondProgramRunsAfterTheFirstWasStopped() =>
        OriginAt(40, Rate("0.8", -60), Percentage(50, 0, 60), Rate("0.8", 10), Percentage(150, 30, 60), Rate("1.5", 40))
            .Should().Be(TempBasalOrigin.Manual);

    [Fact]
    public void TheOrderOfTheEventsDoesNotMatter() =>
        OriginAt(20, Rate("0.6", 20), Percentage(50, 0, 60), Rate("0.8", -60)).Should().Be(TempBasalOrigin.Manual);

    [Fact]
    public void ARateThatCannotBeReadIsNotCountedAsSetByAPerson() =>
        OriginAt(20, Percentage(50, 0, 60), Rate("\"none\"", 20)).Should().Be(TempBasalOrigin.Scheduled);
}
