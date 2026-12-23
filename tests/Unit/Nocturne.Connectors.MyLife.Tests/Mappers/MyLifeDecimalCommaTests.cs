using FluentAssertions;
using Nocturne.Connectors.MyLife.Mappers;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Mappers.Helpers;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.MyLife.Tests.Mappers;

/// <summary>
/// A number mylife writes with a decimal comma keeps its size, and one that can be read two ways
/// is never stored: the record is left out, or for a basal rate stored with an unknown rate.
/// </summary>
[Trait("Category", "Unit")]
public class MyLifeDecimalCommaTests
{
    private const string Ambiguous = "1.234,5";

    private static readonly long Ticks =
        new DateTimeOffset(2026, 4, 1, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() * 10_000;

    private static MyLifeEvent Event(
        MyLifeEventType type, string? value = null, string? info = null, int minutes = 0) => new()
        {
            EventTypeId = type,
            EventDateTime = Ticks + minutes * 600_000_000L,
            Value = value,
            InformationFromDevice = info,
            PatientId = "patient",
            DeviceId = "device",
        };

    private static MyLifeResult Records(params MyLifeEvent[] events) =>
        new MyLifeEventProcessor().MapRecords(events, enableMealCarbConsolidation: true, false, 0);

    private static List<double> ProgramRates(params string[] rates)
    {
        var readout = new MyLifePumpSettingsReadout
        {
            Id = "readout",
            UploadDateTime = Ticks,
            BasalPrograms =
            [
                new MyLifeBasalProgram
                {
                    BasalProgramName = "Weekday",
                    BasalProgramEntries =
                    [
                        .. rates.Select((rate, hour) =>
                            new MyLifeBasalProgramEntry { Hour = hour, Minute = 0, BasalRateUnitsPerHour = rate }),
                    ],
                },
            ],
        };

        return [.. MyLifePumpSettingsMapper.MapToProfiles([readout]).Single().Store["Weekday"].Basal!.Select(b => b.Value)];
    }

    [Fact]
    public void ABasalProgramRateKeepsItsSize() => ProgramRates("0,8", "1.5").Should().Equal(0.8, 1.5);

    [Fact]
    public void AnAmbiguousBasalProgramRateIsLeftOut() => ProgramRates("0,8", Ambiguous).Should().Equal(0.8);

    [Fact]
    public void ABolusAmountKeepsItsSize() =>
        Records(Event(MyLifeEventType.BolusNormal, info: """{"AmountOfBolus":"0,8"}"""))
            .Boluses.Should().ContainSingle().Which.Insulin.Should().Be(0.8);

    [Fact]
    public void AnAmbiguousBolusAmountStoresNoBolus() =>
        Records(Event(MyLifeEventType.BolusNormal, info: $$"""{"AmountOfBolus":"{{Ambiguous}}"}"""))
            .Boluses.Should().BeEmpty();

    [Fact]
    public void ABasalAmountKeepsItsSize() =>
        MyLifeStateSpanMapper.MapTempBasals([Event(MyLifeEventType.Basal, "0,8")], false, 0)
            .Should().ContainSingle().Which.Rate.Should().Be(0.8);

    [Fact]
    public void AnAmbiguousBasalAmountIsUnknownAndEndsTheOneBeforeIt() =>
        ShouldEndTheFirstWithAnUnknownRate(
            Event(MyLifeEventType.Basal, "0,8"),
            Event(MyLifeEventType.Basal, Ambiguous, minutes: 60),
            Event(MyLifeEventType.Basal, "0", minutes: 120));

    private static void ShouldEndTheFirstWithAnUnknownRate(params MyLifeEvent[] events)
    {
        var basals = MyLifeStateSpanMapper.MapTempBasals(events, false, 0).ToList();

        basals.Select(b => b.Rate).Should().Equal(0.8, null, 0.0);
        basals[0].EndTimestamp.Should().Be(basals[0].StartTimestamp.AddHours(1));
        basals[1].EndTimestamp.Should().Be(basals[0].StartTimestamp.AddHours(2));
        basals[1].Origin.Should().Be(TempBasalOrigin.Scheduled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AKnownBasalRateWinsOverAnUnknownOneThatStartsWithIt(bool knownFirst)
    {
        var known = Event(MyLifeEventType.BasalRate, info: """{"BasalRate":"0,8"}""");
        var unknown = Event(MyLifeEventType.BasalRate, info: "{}");
        var next = Event(MyLifeEventType.BasalRate, info: """{"BasalRate":0}""", minutes: 60);

        var basals = MyLifeStateSpanMapper.MapTempBasals(
            knownFirst ? [known, unknown, next] : [unknown, known, next], false, 0).ToList();

        basals.Select(b => b.Rate).Should().Equal(0.8, 0.0);
        basals[0].EndTimestamp.Should().Be(basals[0].StartTimestamp.AddHours(1));
    }

    [Fact]
    public void AKnownTempBasalWinsOverAnUnknownRateThatStartsWithIt() =>
        MyLifeStateSpanMapper.MapTempBasals(
            [
                Event(MyLifeEventType.TempBasal, info: """{"ValueInUperH":"0,8","Minutes":30}"""),
                Event(MyLifeEventType.BasalRate, info: "{}"),
            ], false, 0)
            .Should().ContainSingle().Which.Rate.Should().Be(0.8);

    [Fact]
    public void AnUnknownRateIsKeptBesideATempBasalThatRanForNoTime() =>
        MyLifeStateSpanMapper.MapTempBasals(
            [
                Event(MyLifeEventType.TempBasal, info: """{"ValueInUperH":"0,8","Minutes":0}"""),
                Event(MyLifeEventType.BasalRate, info: "{}"),
            ], false, 0)
            .Select(b => b.Rate).Should().BeEquivalentTo(new double?[] { 0.8, null });

    [Fact]
    public void AFingerstickKeepsItsSizeAndAnAmbiguousOneIsNotStored() =>
        Records(Event(MyLifeEventType.ManualGlucose, "112,5"), Event(MyLifeEventType.ManualGlucose, Ambiguous, minutes: 60))
            .BGChecks.Should().ContainSingle().Which.Mgdl.Should().Be(112.5);

    [Fact]
    public void ASensorReadingKeepsItsSizeAndAnAmbiguousOneIsNotStored() =>
        new MyLifeEventProcessor()
            .MapSensorGlucose([Event(MyLifeEventType.Glucose, "112,5"), Event(MyLifeEventType.Glucose, Ambiguous, minutes: 5)])
            .Should().ContainSingle().Which.Mgdl.Should().Be(112.5);

    [Fact]
    public void ACarbEntryKeepsItsSizeAndAnAmbiguousOneIsNotStored() =>
        Records(Event(MyLifeEventType.CarbCorrection, "12,5"), Event(MyLifeEventType.CarbCorrection, Ambiguous, minutes: 60))
            .CarbIntakes.Should().ContainSingle().Which.Carbs.Should().Be(12.5);

    [Fact]
    public void ACarbEntryBesideABolusIsJoinedToItAtItsOwnSize()
    {
        var records = Records(
            Event(MyLifeEventType.CarbCorrection, "12,5", minutes: 2),
            Event(MyLifeEventType.BolusNormal, info: """{"AmountOfBolus":"0,8"}"""));

        var carbs = records.CarbIntakes.Should().ContainSingle().Which;
        carbs.Carbs.Should().Be(12.5);
        carbs.Timestamp.Should().Be(records.Boluses.Should().ContainSingle().Which.Timestamp);
    }

    [Fact]
    public void AnAmbiguousCarbEntryBesideABolusIsNotJoinedToIt()
    {
        var records = Records(
            Event(MyLifeEventType.CarbCorrection, Ambiguous, minutes: 2),
            Event(MyLifeEventType.BolusNormal, info: """{"AmountOfBolus":"0,8"}"""));

        records.Boluses.Should().ContainSingle();
        records.CarbIntakes.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"CalcCarbs":"12,5","Carbs":"40"}""", 12.5)]
    [InlineData("""{"Carbs":"12,5","CalcCarb":"40"}""", 12.5)]
    [InlineData("""{"CalcCarb":"12,5"}""", 12.5)]
    [InlineData("""{"CalcCarbs":"","Carbs":"40"}""", 40.0)]
    [InlineData("""{"CalcCarbs":null,"Carbs":40}""", 40.0)]
    [InlineData("""{"CalcCarbs":false,"Carbs":"40"}""", 40.0)]
    [InlineData("""{"CalcCarbs":"1.234,5","Carbs":"40"}""", null)]
    [InlineData("""{"Carbs":"1,2,3","CalcCarb":"40"}""", null)]
    [InlineData("{}", null)]
    [InlineData(null, null)]
    public void BolusCarbsThatCannotBeReadAreNotTakenFromAnotherField(string? info, double? expected) =>
        MyLifeMapperHelpers.ResolveBolusCarbs(MyLifeMapperHelpers.ParseInfo(info)).Should().Be(expected);

    [Theory]
    [InlineData("""{"ValueInUperH":"0,8","Percentage":0,"Minutes":"22,5"}""", 0.8)]
    [InlineData("""{"ValueInUperH":"1,234.5","Percentage":0,"Minutes":"22,5"}""", null)]
    [InlineData("""{"ValueInUperH":"1.234,5","Percentage":0,"Minutes":"22,5"}""", null)]
    [InlineData("""{"ValueInUperH":"","Percentage":0,"Minutes":"22,5"}""", 0.0)]
    public void ATempBasalRateThatCannotBeReadIsNotTakenFromThePercentage(string info, double? expected)
    {
        var basal = MyLifeStateSpanMapper.MapTempBasals([Event(MyLifeEventType.TempBasal, info: info)], false, 0)
            .Should().ContainSingle().Which;

        basal.Rate.Should().Be(expected);
        basal.EndTimestamp.Should().Be(basal.StartTimestamp.AddMinutes(22.5));
    }

    [Fact]
    public void AnAmbiguousTempBasalLengthGivesNoEnd() =>
        MyLifeStateSpanMapper.MapTempBasals(
                [Event(MyLifeEventType.TempBasal, info: $$"""{"ValueInUperH":"0,8","Minutes":"{{Ambiguous}}"}""")], false, 0)
            .Should().ContainSingle().Which.EndTimestamp.Should().BeNull();

    [Theory]
    [InlineData("""{"BasalRate":"1.234,5"}""")]
    [InlineData("""{"BasalRate":-1}""")]
    [InlineData("{}")]
    [InlineData(null)]
    public void ABasalRateThatCannotBeReadIsUnknownAndEndsTheOneBeforeIt(string? info) =>
        ShouldEndTheFirstWithAnUnknownRate(
            Event(MyLifeEventType.BasalRate, info: """{"BasalRate":"0,8"}"""),
            Event(MyLifeEventType.BasalRate, info: info, minutes: 60),
            Event(MyLifeEventType.BasalRate, info: """{"BasalRate":0}""", minutes: 120));
}
