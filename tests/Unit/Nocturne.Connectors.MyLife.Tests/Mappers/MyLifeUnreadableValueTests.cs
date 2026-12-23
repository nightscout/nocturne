using System.Globalization;
using FluentAssertions;
using Nocturne.Connectors.MyLife.Mappers;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Mappers.Helpers;
using Nocturne.Connectors.MyLife.Models;
using Xunit;

namespace Nocturne.Connectors.MyLife.Tests.Mappers;

/// <summary>A value that cannot be read leaves out its own record alone, and carbs that can be read are stored once.</summary>
[Trait("Category", "Unit")]
public class MyLifeUnreadableValueTests
{
    private static readonly DateTime Start = new(2026, 4, 1, 10, 0, 0, DateTimeKind.Utc);

    private static MyLifeEvent Event(MyLifeEventType type, double minutes, string? value = null, string? info = null) => new()
    {
        EventTypeId = type,
        EventDateTime = new DateTimeOffset(Start.AddMinutes(minutes)).ToUnixTimeMilliseconds() * 10_000,
        Value = value,
        InformationFromDevice = info,
        PatientId = "patient",
        DeviceId = "device",
    };

    private static MyLifeEvent Carbs(double minutes, string grams) => Event(MyLifeEventType.CarbCorrection, minutes, grams);

    private static MyLifeEvent Bolus(double minutes, string info) => Event(MyLifeEventType.BolusNormal, minutes, info: info);

    private static MyLifeResult Records(params MyLifeEvent[] events) => new MyLifeEventProcessor().MapRecords(events, true);

    private static IEnumerable<(double Minutes, double Grams)> Stored(MyLifeResult records) =>
        records.CarbIntakes.Select(c => ((c.Timestamp - Start).TotalMinutes, c.Carbs));

    public static TheoryData<string> NoAmount => ["""{"AmountOfBolus":"1.234,5"}""", """{"AmountOfBolus":1e400}""", """{"AmountOfBolus":-1}""", "{}", "", "[1]"];

    [Theory]
    [MemberData(nameof(NoAmount))]
    public void ACarbEntryBesideABolusWithNoReadableAmountIsStoredByItself(string info)
    {
        var records = Records(Carbs(1, "30"), Bolus(0, info));

        Stored(records).Should().Equal((1, 30));
        records.Boluses.Should().BeEmpty();
        records.BolusesWithoutAmount.Should().Be(1);
    }

    [Fact]
    public void ABolusWithNoReadableAmountLeavesTheEntryToTheNextBolus()
    {
        var records = Records(Bolus(0, "{}"), Bolus(2, """{"AmountOfBolus":3}"""), Carbs(1, "30"));

        Stored(records).Should().Equal((2, 30));
    }

    [Fact]
    public void CarbsThatABolusNamesAreStoredWhenItsAmountCannotBeRead()
    {
        var records = Records(Bolus(0, """{"AmountOfBolus":"1.234,5","CalcCarbs":30}"""), Carbs(1, "30"));

        Stored(records).Should().Equal((0, 30));
        records.Boluses.Should().BeEmpty();
        records.BolusCalculations.Should().ContainSingle().Which.CarbInput.Should().Be(30);
        records.BolusesWithoutAmount.Should().Be(1);
    }

    [Fact]
    public void ABolusOfZeroStoresTheCarbsJoinedToIt_AndIsNoUnreadableDose()
    {
        var records = Records(Bolus(0, """{"AmountOfBolus":0}"""), Carbs(1, "30"));

        Stored(records).Should().Equal((0, 30));
        records.Boluses.Should().BeEmpty();
        records.BolusesWithoutAmount.Should().Be(0);
    }

    [Fact]
    public void ADeletedBolusIsNoUnreadableDose()
    {
        var deleted = Bolus(0, "{}");
        deleted.Deleted = true;

        Records(deleted).BolusesWithoutAmount.Should().Be(0);
    }

    [Fact]
    public void OfTwoEntriesAtOneInstantTheOneThatIsNotJoinedIsStoredByItself() =>
        Stored(Records(Bolus(0, """{"AmountOfBolus":3}"""), Carbs(1, "30"), Carbs(1, "12")))
            .Should().BeEquivalentTo([(0d, 30d), (1d, 12d)]);

    [Fact]
    public void AnEntryThatRepeatsTheCarbsOfABolusIsNotJoinedToAnotherOne() =>
        Stored(Records(
                Bolus(0, """{"AmountOfBolus":1}"""), Bolus(1, """{"AmountOfBolus":3,"CalcCarbs":30}"""), Carbs(1, "30")))
            .Should().Equal((1, 30));

    [Fact]
    public void WithNoMealConsolidationAnEntryIsStoredByItself() =>
        Stored(new MyLifeEventProcessor().MapRecords([Bolus(0, """{"AmountOfBolus":3}"""), Carbs(1, "30")], false))
            .Should().Equal((1, 30));

    [Theory]
    [InlineData("""{"Rate":1e400}""", null)]
    [InlineData("""{"Rate":-1e400}""", null)]
    [InlineData("""{"Rate":"1e400"}""", null)]
    [InlineData("""{"Rate":1.5}""", 1.5)]
    [InlineData("[1.5]", null)]
    [InlineData("\"Rate\"", null)]
    public void ANumberIsReadOnlyWhenItIsFinite(string info, double? expected) =>
        (MyLifeMapperHelpers.TryGetInfoDouble(MyLifeMapperHelpers.ParseInfo(info), "Rate", out var value) ? value : (double?)null)
            .Should().Be(expected);

    [Fact]
    public void APrimingAmountIsWrittenAlikeInEveryCulture()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Records(Event(MyLifeEventType.Priming, 0, info: """{"PrimingAmount":1.5}"""))
                .DeviceEvents.Should().ContainSingle().Which.Notes.Should().EndWith("(Priming amount: 1.5U)");
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }
}
