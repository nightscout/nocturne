using System.Globalization;
using FluentAssertions;
using Nocturne.Connectors.MyLife.Mappers;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.MyLife.Tests.Mappers;

/// <summary>
/// A basal amount (event 22) is left out only for time that a rate event (17) covers, and one inside a temp basal
/// program that a person set is theirs.
/// </summary>
[Trait("Category", "Unit")]
public class MyLifeBasalAmountTests
{
    private static readonly DateTime Start = new(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);

    private static MyLifeEvent Event(MyLifeEventType type, double hour, string? value = null, string? info = null) => new()
    {
        EventTypeId = type,
        EventDateTime = new DateTimeOffset(Start.AddHours(hour)).ToUnixTimeMilliseconds() * 10_000,
        Value = value,
        InformationFromDevice = info,
        PatientId = "test-patient",
        DeviceId = "test-device",
    };

    private static MyLifeEvent Amount(double hour, double units) =>
        Event(MyLifeEventType.Basal, hour, units.ToString(CultureInfo.InvariantCulture));

    private static MyLifeEvent Rate(double hour, string rate, bool temporary = false) =>
        Event(MyLifeEventType.BasalRate, hour, info: $$"""{"BasalRate": {{rate}}, "IsTempBasalRate": {{(temporary ? "true" : "false")}}}""");

    private static MyLifeEvent Program(double hour, string fields, double hours) =>
        Event(MyLifeEventType.TempBasal, hour, info: $$"""{{{fields}}, "Minutes": {{(hours * 60).ToString(CultureInfo.InvariantCulture)}}}""");

    private static List<(double Hour, double? Rate, double? EndHour)> Spans(params MyLifeEvent[] events) =>
        [.. MyLifeStateSpanMapper.MapTempBasals(events)
            .Select(t => ((t.StartTimestamp - Start).TotalHours, t.Rate, (t.EndTimestamp - Start)?.TotalHours))];

    private static TempBasalOrigin OriginAt(double hour, params MyLifeEvent[] events) =>
        MyLifeStateSpanMapper.MapTempBasals(events)
            .Should().ContainSingle(t => t.StartTimestamp == Start.AddHours(hour)).Which.Origin;

    [Fact]
    public void RatesThatStartInTheMonthKeepTheAmountsBeforeThem()
    {
        MyLifeEvent[] days = [.. Enumerable.Range(-19, 19).Select(day => Amount(day * 24, 0.5))];

        var spans = Spans([.. days, Rate(0, "0.8"), Amount(0, 0.6), Amount(1, 0.7), Rate(2, "0.9")]);

        spans.Take(19).Should().OnlyContain(s => s.Rate == 0.5);
        spans.Skip(19).Should().Equal((0, 0.8, 2), (2, 0.9, null));
        spans.Zip(spans.Skip(1)).Should().OnlyContain(pair => pair.First.EndHour == pair.Second.Hour, "no time counts twice");
    }

    [Fact]
    public void ARateCoversTheAmountsForADayAtMost() =>
        Spans(Rate(0, "0.8"), Amount(23.9, 0.6), Amount(24, 0.7), Amount(25, 0.5))
            .Should().Equal((0, 0.8, 24), (24, 0.7, 25), (25, 0.5, null));

    [Fact]
    public void ANegativeAmountIsAnUnknownRate() =>
        Spans(Amount(1, -0.5)).Should().Equal((1, null, null));

    [Fact]
    public void ARateThatCannotBeReadCoversNothing() =>
        Spans(Amount(0, 0.5), Rate(1.5, "\"1.234,5\""), Amount(2, 0.6), Amount(3, 0.7))
            .Should().Equal((0, 0.5, 1.5), (1.5, null, 2), (2, 0.6, 3), (3, 0.7, null));

    [Fact]
    public void ARateThatCannotBeReadEndsTheCoverOfTheOneBeforeIt() =>
        Spans(Rate(0, "0.8"), Amount(1, 0.6), Rate(2, "-1"), Amount(3, 0.7))
            .Should().Equal((0, 0.8, 2), (2, null, 3), (3, 0.7, null));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OfTwoRatesAtOneInstantTheReadableOneCovers(bool readableFirst)
    {
        var (readable, unreadable) = (Rate(0, "0.8"), Rate(0, "-1"));

        Spans([.. readableFirst ? [readable, unreadable] : new[] { unreadable, readable }, Amount(1, 0.6)])
            .Should().Equal((0, 0.8, null));
    }

    [Fact]
    public void ADeletedRateCoversNothing()
    {
        var deleted = Rate(0, "0.8");
        deleted.Deleted = true;

        Spans(deleted, Amount(1, 0.6)).Should().Equal((1, 0.6, null));
    }

    [Theory]
    [InlineData("\"Percentage\": 50")]
    [InlineData("\"ValueInUperH\": 0.4")]
    public void AnAmountInsideAProgramIsManualUntilTheScheduleShowsOrTheProgramEnds(string fields)
    {
        MyLifeEvent[] events =
        [
            Amount(0, 0.8), Program(1.5, fields, 4), Amount(2, 0.6), Amount(3, 0.4), Amount(4, 0.8), Amount(5, 0.4),
        ];

        OriginAt(0, events).Should().Be(TempBasalOrigin.Scheduled);
        OriginAt(2, events).Should().Be(TempBasalOrigin.Manual, "the hour holds time from before the program");
        OriginAt(3, events).Should().Be(TempBasalOrigin.Manual);
        OriginAt(4, events).Should().Be(TempBasalOrigin.Scheduled, "the schedule's amount shows that the person stopped the program");
        OriginAt(5, events).Should().Be(TempBasalOrigin.Scheduled, "the program does not start again");
    }

    [Fact]
    public void AnAmountAfterTheProgramIsScheduled() =>
        OriginAt(3, Amount(0, 0.8), Program(1, "\"Percentage\": 50", 1), Amount(1, 0.4), Amount(3, 0.4))
            .Should().Be(TempBasalOrigin.Scheduled);

    [Fact]
    public void AProgramAtTheScheduledRateKeepsItsAmounts() =>
        OriginAt(2, Amount(0, 0.8), Program(1, "\"ValueInUperH\": 0.8", 3), Amount(2, 0.8))
            .Should().Be(TempBasalOrigin.Manual);

    [Fact]
    public void TheScheduledAmountAtTheStartOfAProgramDoesNotShowAStop() =>
        MyLifeStateSpanMapper.MapTempBasals([Amount(0, 0.8), Program(1, "\"Percentage\": 50", 3), Amount(1, 0.8)])
            .Should().ContainSingle(t => t.Rate == 0.8 && t.StartTimestamp == Start.AddHours(1))
            .Which.Origin.Should().Be(TempBasalOrigin.Manual);

    [Fact]
    public void AMarkedRateThatCannotBeReadDoesNotMakeAnAmountShowAStop() =>
        OriginAt(2, Amount(0, 0.8), Program(1, "\"Percentage\": 50", 3), Rate(1, "-1", temporary: true), Amount(2, 0.4))
            .Should().Be(TempBasalOrigin.Manual);

    [Fact]
    public void EachRecordOfAProgramKeepsItsPercentage() =>
        MyLifeStateSpanMapper.MapTempBasals(
            [
                Amount(0, 0.8), Program(1, "\"Percentage\": 50", 4), Amount(2, 0.4), Rate(3, "0.5"), Rate(6, "0.8"),
            ])
            .Select(t => t.ReportedPercent).Should().Equal(null, -50, -50, -50, null);

    [Fact]
    public void AnAmountUnderARateSaysNothingAboutTheProgram() =>
        OriginAt(3, Rate(0, "0.8"), Program(1, "\"Percentage\": 50", 4), Rate(1, "0.4"), Amount(2, 0.8), Rate(3, "0.5"))
            .Should().Be(TempBasalOrigin.Manual);
}
