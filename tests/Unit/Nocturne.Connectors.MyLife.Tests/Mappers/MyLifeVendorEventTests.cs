using System.Text.Json;
using FluentAssertions;
using Nocturne.Connectors.MyLife.Mappers;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.Connectors.MyLife.Tests.Mappers;

/// <summary>What each event number and field name of the mylife JSON is stored as.</summary>
[Trait("Category", "Unit")]
public class MyLifeVendorEventTests
{
    private static readonly DateTime At = new(2026, 4, 1, 10, 0, 0, DateTimeKind.Utc);

    private static string Json(int number, string? info = null, string? value = null, double seconds = 0, bool deleted = false) =>
        $$"""{"EventTypeId":{{number}},"EventDateTime":{{MyLifeArchives.Ticks(At.AddSeconds(seconds))}},"InformationFromDevice":{{JsonSerializer.Serialize(info)}},"Value":{{JsonSerializer.Serialize(value)}},"Deleted":{{(deleted ? "true" : "false")}},"PatientId":"patient-1","DeviceId":"device-1"}""";

    private static MyLifeResult Map(params string[] events) =>
        new MyLifeEventProcessor().MapRecords(MyLifeArchives.Events($"[{string.Join(',', events)}]"), true);

    private static MyLifeResult MapOne(int number, string? info = null, string? value = null) => Map(Json(number, info, value));

    [Theory]
    [InlineData(10, DeviceEventType.PodActivated)]
    [InlineData(11, DeviceEventType.PodDeactivated)]
    [InlineData(12, DeviceEventType.PumpSuspend)]
    [InlineData(13, DeviceEventType.PumpResume)]
    [InlineData(15, DeviceEventType.DateChanged)]
    [InlineData(16, DeviceEventType.TimeChanged)]
    [InlineData(19, DeviceEventType.SiteChange)]
    [InlineData(20, DeviceEventType.Priming)]
    [InlineData(21, DeviceEventType.Rewind)]
    [InlineData(23, DeviceEventType.TubePriming)]
    [InlineData(24, DeviceEventType.NeedlePriming, DeviceEventType.SiteChange)]
    [InlineData(25, DeviceEventType.BolusMaxChanged)]
    [InlineData(26, DeviceEventType.BasalMaxChanged)]
    public void AnEventNumberIsStoredAsItsDeviceEvent(int number, params DeviceEventType[] expected)
    {
        var records = MapOne(number);

        records.DeviceEvents.Select(e => e.EventType).Should().Equal(expected);
        records.AllRecords.Should().HaveCount(expected.Length);
        records.DeviceEvents.Should().OnlyContain(e => e.Timestamp == At);
    }

    [Theory]
    [InlineData("""{"KEY":"IndicationBasalProfileXChanged","P0":"B","P1":"other"}""", DeviceEventType.ProfileSwitch, "Profile: B")]
    [InlineData("""{"KEY":"IndicationBasalProfileChanged","P0":"other","P1":"B"}""", DeviceEventType.ProfileSwitch, "Profile: B")]
    [InlineData("""{"KEY":"IndicationBasalProfileChanged"}""", DeviceEventType.ProfileSwitch, """{"KEY":"IndicationBasalProfileChanged"}""")]
    [InlineData("""{"KEY":"IndicationBasalProfileChanged","P1":2}""", DeviceEventType.ProfileSwitch, """{"KEY":"IndicationBasalProfileChanged","P1":2}""")]
    [InlineData("""{"KEY":"IndicationBatteryRemoved"}""", DeviceEventType.PumpBatteryChange, """{"KEY":"IndicationBatteryRemoved"}""")]
    public void AnIndicationOfAProfileOrBatteryChangeIsADeviceEvent(string info, DeviceEventType expected, string notes)
    {
        var records = MapOne(18, info);

        var stored = records.DeviceEvents.Should().ContainSingle().Subject;
        (stored.EventType, stored.Notes).Should().Be((expected, notes));
        records.Notes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(14, "Low reservoir")]
    [InlineData(14, null)]
    [InlineData(18, """{"KEY":"IndicationReservoirLow"}""")]
    [InlineData(18, """{"P0":"x"}""")]
    [InlineData(18, """{"KEY":null}""")]
    [InlineData(18, """{"KEY":""}""")]
    [InlineData(18, null)]
    public void AnAlertOrAnyOtherIndicationIsANoteWithItsTextAndNoAnnouncement(int number, string? info)
    {
        var records = MapOne(number, info);

        var note = records.Notes.Should().ContainSingle().Subject;
        note.Text.Should().Be(info ?? "");
        note.IsAnnouncement.Should().BeFalse();
        records.DeviceEvents.Should().BeEmpty();
    }

    [Theory]
    [InlineData(17, """{"BasalRate":0.8}""", null, false)]
    [InlineData(1, null, "150", true)]
    [InlineData(1, null, "", false)]
    public void AnEventThatGivesNoReadingLeavesTheReadingsAfterIt(int number, string? info, string? value, bool deleted)
    {
        var events = MyLifeArchives.Events($"[{Json(number, info, value, deleted: deleted)},{Json(1, value: "120", seconds: 300)}]");

        new MyLifeEventProcessor().MapSensorGlucose(events).Select(r => r.Mgdl).Should().Equal(120);
    }

    [Theory]
    [InlineData(5, """{"AmountOfBolus":2.5}""", BolusType.Normal, null)]
    [InlineData(6, """{"AmountOfBolus":2.5,"DurationInMinutes":120}""", BolusType.Square, 120d)]
    [InlineData(7, """{"AmountOfBolus":2.5,"DurationInMinutes":120}""", BolusType.Dual, 120d)]
    public void ABolusNumberGivesItsTypeAndItsLengthInMinutes(int number, string info, BolusType expected, double? minutes)
    {
        var bolus = MapOne(number, info).Boluses.Should().ContainSingle().Subject;

        bolus.BolusType.Should().Be(expected);
        bolus.Insulin.Should().Be(2.5);
        bolus.Duration.Should().Be(minutes);
    }

    [Fact]
    public void TheInputsOfTheCalculatorAreStoredEachInItsOwnPlace()
    {
        var calculation = MapOne(
                5, """{"AmountOfBolus":3,"BolusIsCalculated":true,"CalcBG":180,"CalcCarbs":40,"CalcIOB":1.5,"SuggestedMealBolus":4}""")
            .BolusCalculations.Should().ContainSingle().Subject;

        calculation.BloodGlucoseInput.Should().Be(180);
        calculation.CarbInput.Should().Be(40);
        calculation.InsulinOnBoard.Should().Be(1.5);
        calculation.InsulinRecommendationForCarbs.Should().Be(4);
        calculation.InsulinRecommendationForCorrection.Should().BeNull();
        calculation.InsulinRecommendation.Should().BeNull("mylife names the meal part alone, which is not the whole");
    }

    /// <summary>The same names, in the same order, as the carbs that are stored.</summary>
    [Theory]
    [InlineData("""{"AmountOfBolus":3,"BolusIsCalculated":true,"CalcCarbs":40}""", 40d)]
    [InlineData("""{"AmountOfBolus":3,"BolusIsCalculated":true,"Carbs":40}""", 40d)]
    [InlineData("""{"AmountOfBolus":3,"BolusIsCalculated":true,"CalcCarb":40}""", 40d)]
    [InlineData("""{"AmountOfBolus":3,"BolusIsCalculated":true,"CalcCarbs":40,"Carbs":30}""", 40d)]
    [InlineData("""{"AmountOfBolus":3,"BolusIsCalculated":true,"CalcBG":180,"CalcCarbs":"1.234,5","Carbs":30}""", null)]
    public void ACalculationHasTheCarbsOfItsBolusUnderEachName(string info, double? grams)
    {
        var records = MapOne(5, info);

        records.BolusCalculations.Should().ContainSingle().Which.CarbInput.Should().Be(grams);
        records.CarbIntakes.Select(c => (double?)c.Carbs).Should().Equal(grams is null ? [] : [grams]);
    }

    [Theory]
    [InlineData("""{"AmountOfBolus":0.8,"SuggestedMealBolus":0.8}""", 1)]
    [InlineData("""{"AmountOfBolus":0.1,"CalcCarbs":1}""", 1)]
    [InlineData("""{"AmountOfBolus":1,"BolusIsCalculated":true}""", 0)]
    public void ACalculationIsStoredWhenTheEventGivesAnyOfItsNumbers(string info, int calculations)
    {
        var records = MapOne(5, info);

        records.BolusCalculations.Should().HaveCount(calculations);
        records.Boluses.Should().ContainSingle();
    }

    [Fact]
    public void ACorrectionWithNoCarbsIsLinkedToItsCalculation()
    {
        var records = MapOne(5, """{"AmountOfBolus":1,"BolusIsCalculated":true,"CalcBG":240}""");

        var link = records.Boluses.Should().ContainSingle().Which.CorrelationId;
        link.Should().NotBeNull();
        records.BolusCalculations.Should().ContainSingle().Which.CorrelationId.Should().Be(link);
    }

    [Theory]
    [InlineData("""{"AmountOfBolus":1,"CalcCarbs":0}""")]
    [InlineData("""{"AmountOfBolus":1,"SuggestedMealBolus":0}""")]
    public void AZeroInTheCalculatorFieldsOfAManualBolusIsNoCalculationAndNoCarbs(string info) =>
        MapOne(5, info).AllRecords.Should().ContainSingle().Which.Should().BeOfType<Bolus>();

    [Fact]
    public void EventTwoIsAFingerstick()
    {
        var check = MapOne(2, value: "95").BGChecks.Should().ContainSingle().Subject;

        check.Glucose.Should().Be(95);
        check.GlucoseType.Should().Be(GlucoseType.Finger);
    }

    [Theory]
    [InlineData(-120, true)]
    [InlineData(120, true)]
    [InlineData(-121, false)]
    [InlineData(121, false)]
    public void ACarbEntryJoinsABolusUpToTwoMinutesAway(double seconds, bool joins) =>
        Map(Bolus(), Carbs(seconds, "30")).CarbIntakes.Should().ContainSingle()
            .Which.Timestamp.Should().Be(joins ? At : At.AddSeconds(seconds));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ABolusTakesTheNearestCarbEntry(bool nearestFirst)
    {
        string[] entries = [Carbs(5, "40"), Carbs(-90, "5")];
        if (!nearestFirst)
            Array.Reverse(entries);

        Map([Bolus(), .. entries]).CarbIntakes.Select(c => (c.Timestamp, c.Carbs))
            .Should().BeEquivalentTo([(At, 40d), (At.AddSeconds(-90), 5d)]);
    }

    [Fact]
    public void ABolusThatNamesZeroCarbsLeavesTheEntryBesideItStored() =>
        Map(Json(5, """{"AmountOfBolus":2,"CalcCarbs":0}"""), Carbs(30, "40"))
            .CarbIntakes.Should().ContainSingle().Which.Carbs.Should().Be(40);

    [Fact]
    public void ADeletedCarbEntryGivesItsCarbsToNoBolus() =>
        Map(Bolus(), Json(8, value: "30", seconds: 30, deleted: true)).CarbIntakes.Should().BeEmpty();

    [Fact]
    public void ADeletedBolusTakesNoCarbEntry() =>
        Map(Json(5, """{"AmountOfBolus":2}""", deleted: true), Carbs(30, "30"))
            .CarbIntakes.Should().ContainSingle().Which.Carbs.Should().Be(30);

    [Fact]
    public void AMealOfOneGramIsStoredOnce() =>
        Map(Json(5, """{"AmountOfBolus":0.1,"CalcCarbs":1}"""), Carbs(30, "1"))
            .CarbIntakes.Should().ContainSingle().Which.Carbs.Should().Be(1);

    [Fact]
    public void ABolusAndTheCarbsItNamesAreOneGroup()
    {
        var records = Map(Json(5, """{"AmountOfBolus":2,"Carbs":40}"""));

        records.CarbIntakes.Should().ContainSingle().Which.CorrelationId.Should().NotBeNull()
            .And.Be(records.Boluses.Should().ContainSingle().Subject.CorrelationId);
    }

    [Fact]
    public void AReadingNearerToTheBolusDoesNotKeepTheCarbEntryFromIt() =>
        Map(Bolus(), Json(1, value: "120", seconds: 5), Carbs(60, "30"))
            .CarbIntakes.Should().ContainSingle().Which.Timestamp.Should().Be(At);

    [Fact]
    public void TheCorrectionOfADeletedEntryJoinsTheBolus()
    {
        var carbs = Map(Bolus(), Json(8, value: "30", seconds: 10, deleted: true), Carbs(60, "40"))
            .CarbIntakes.Should().ContainSingle().Subject;

        (carbs.Timestamp, carbs.Carbs).Should().Be((At, 40d));
    }

    [Fact]
    public void AnEntryJoinsTheLiveBolusAndNotADeletedOneNearerToIt()
    {
        var records = Map(
            Json(5, """{"AmountOfBolus":2}""", deleted: true), Json(5, """{"AmountOfBolus":2}""", seconds: 90), Carbs(10, "30"));

        var carbs = records.CarbIntakes.Should().ContainSingle().Subject;
        carbs.Timestamp.Should().Be(At.AddSeconds(90));
        carbs.CorrelationId.Should().Be(records.Boluses.Should().ContainSingle().Subject.CorrelationId);
    }

    /// <summary>The keys of the events are hashes, so several amounts are tried: one can sort by its key as by its time.</summary>
    [Fact]
    public void OfTwoBolusesTheEarlierTakesTheEntryBetweenThem()
    {
        foreach (var units in Enumerable.Range(1, 8))
        {
            var info = $$"""{"AmountOfBolus":{{units}}}""";

            Map(Json(5, info, seconds: 60), Json(5, info), Carbs(30, "30"))
                .CarbIntakes.Should().ContainSingle().Which.Timestamp.Should().Be(At);
        }
    }

    [Fact]
    public void EventsOfOneInstantAreJoinedTheSameWayInWhateverOrderTheyAreSent()
    {
        string[] twoBoluses = [Bolus(), Json(5, """{"AmountOfBolus":3}"""), Carbs(30, "30")];
        string[] twoEntries = [Bolus(), Carbs(30, "30"), Carbs(30, "20")];

        foreach (var events in new[] { twoBoluses, twoEntries })
        {
            var joined = Joined(events).ToList();
            joined.Should().ContainSingle(c => c.Group != null);
            joined.Should().BeEquivalentTo(Joined([.. events.Reverse()]));
        }

        static IEnumerable<(string? Id, DateTime At, Guid? Group)> Joined(string[] events) =>
            Map(events).CarbIntakes.Select(c => (c.LegacyId, c.Timestamp, c.CorrelationId));
    }

    private static string Bolus() => Json(5, """{"AmountOfBolus":2}""");

    private static string Carbs(double seconds, string grams) => Json(8, value: grams, seconds: seconds);
}
