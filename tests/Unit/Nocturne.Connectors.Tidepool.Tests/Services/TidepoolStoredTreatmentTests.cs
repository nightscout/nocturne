using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Tidepool.Configurations;
using Nocturne.Connectors.Tidepool.Services;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Tidepool.Tests.Services;

/// <summary>
/// What is stored after several reads, each of which can answer otherwise. The records are at 12:00 unless a test
/// says when.
/// </summary>
public class TidepoolStoredTreatmentTests
{
    private const string Noon = "2026-03-01T12:00:00Z";

    private readonly StoringConnectorPublisher _store = new();
    private readonly List<string> _queries = [];
    private string? _refused;
    private SyncResult _last = null!;
    private DateTime _from = new(2026, 2, 28, 0, 0, 0, DateTimeKind.Utc);
    private DateTime _to = new(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc);

    private static string Bolus(string amounts) => $$"""{ "id": "b1", "type": "bolus", "time": "{{Noon}}", {{amounts}} }""";

    private static string Food(double grams, string time = Noon, string id = "f1") =>
        $$"""{ "id": "{{id}}", "type": "food", "time": "{{time}}", "nutrition": { "carbohydrate": { "net": {{grams}}, "units": "grams" } } }""";

    private static string Wizard(string members, string time = Noon, string id = "w1") =>
        $$"""{ "id": "{{id}}", "type": "wizard", "time": "{{time}}", {{members}} }""";

    private async Task SyncAsync(string[] boluses, string[] carbs, params SyncDataType[] types)
    {
        var handler = new Handler(_queries, $"[{string.Join(',', boluses)}]", $"[{string.Join(',', carbs)}]", _refused, _unfiltered, _user);
        var resolver = new ConnectorServerResolver<TidepoolConnectorConfiguration>(null, null, "api.tidepool.example");
        var service = new TidepoolConnectorService(
            new HttpClient(handler), resolver, NullLogger<TidepoolConnectorService>.Instance, Mock.Of<IRetryDelayStrategy>(),
            new TidepoolAuthTokenProvider(
                new HttpClient(handler), new ConnectorTokenCache(TimeProvider.System), resolver, ResolvedTenant.Accessor(),
                NullLogger<TidepoolAuthTokenProvider>.Instance, Mock.Of<IRetryDelayStrategy>(), TimeProvider.System),
            TimeProvider.System, _store);

        var result = _last = await service.SyncDataAsync(
            new SyncRequest { From = _from, To = _to, DataTypes = types.Length > 0 ? [.. types] : [SyncDataType.Boluses, SyncDataType.CarbIntake] },
            new TidepoolConnectorConfiguration { Username = "user@example.com", Password = "secret" }, CancellationToken.None);
        result.Success.Should().Be(_refused is null && !_store.FailDoses, string.Join("; ", result.Errors));
    }

    private IEnumerable<Bolus> Boluses => _store.Stored.Values.OfType<Bolus>();

    private IEnumerable<(string Id, double Carbs)> Carbs =>
        _store.Stored.Values.OfType<CarbIntake>().Select(c => (c.LegacyId!, c.Carbs)).OrderBy(c => c.Item1, StringComparer.Ordinal);

    [Theory]
    [InlineData("\"normal\": 2, \"expectedNormal\": 5", 2)]
    [InlineData("\"expectedNormal\": 5", 5)]
    public async Task ABolusStoppedAfterItWasRead_HasTheAmountThatWasGiven(string later, double insulin)
    {
        await SyncAsync([Bolus("\"normal\": 5")], []);
        await SyncAsync([Bolus(later)], []);

        Boluses.Should().ContainSingle().Which.Insulin.Should().Be(insulin);
    }

    [Theory]
    [InlineData("\"expectedNormal\": 5")]
    [InlineData("\"normal\": -1")]
    public async Task ABolusWithNoAmountStandsUntilASyncReadsOne(string amounts)
    {
        await SyncAsync([Bolus(amounts)], []);

        _last.DosesUnreadable.Should().Be(1);
        Boluses.Should().BeEmpty();
        var standing = _store.Unread.Standing.Values.Should().ContainSingle().Subject;
        (standing.Kind, standing.Key, standing.At).Should().Be(
            (UnreadRecordKind.Insulin, "bolus:b1", new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc)));

        await SyncAsync([Bolus("\"normal\": 0")], [], SyncDataType.CarbIntake);
        _store.Unread.Standing.Should().ContainSingle("a sync without boluses reads none");

        await SyncAsync([Bolus("\"normal\": 0")], []);
        _last.DosesUnreadable.Should().Be(0);
        _store.Unread.Standing.Should().BeEmpty();
    }

    [Theory]
    [InlineData("\"normal\": 2", 1)]
    [InlineData("\"extended\": 2", 1)]
    [InlineData("\"normal\": 0", 0)]
    public async Task ABolusWithNoTimeIsReportedWhenItGaveInsulin(string amounts, int reported)
    {
        await SyncAsync([$$"""{ "id": "b1", "type": "bolus", {{amounts}} }"""], []);

        _last.DosesUnreadable.Should().Be(reported);
        Boluses.Should().BeEmpty();
    }

    [Fact]
    public async Task ABolusWithoutAnIdOfWhichNothingWasGiven_RemovesNoOther()
    {
        await SyncAsync(["""{ "time": "2026-03-01T12:00:00Z", "normal": 5 }"""], []);
        await SyncAsync(["""{ "time": "2026-03-01T13:00:00Z", "normal": 0, "expectedNormal": 2 }"""], []);

        Boluses.Should().ContainSingle().Which.Insulin.Should().Be(5);
    }

    [Theory]
    [InlineData(nameof(CarbIntake.Carbs), 10)]
    [InlineData(nameof(CarbIntake.AbsorptionTime), 55)]
    public async Task AFoodRemovedFromTidepool_CoversAnotherAmountOnlyWhenAPersonChangedItsCarbs(string edited, double total)
    {
        await SyncAsync([], [Food(10)]);
        _store.Stored.Values.OfType<CarbIntake>().Single().EditedFields = [edited];
        await SyncAsync([], [Wizard("\"carbInput\": 45")]);

        Carbs.Sum(row => row.Carbs).Should().Be(total);
    }

    [Theory]
    [InlineData(55)]
    [InlineData(0)]
    public async Task AFoodEditedAfterItWasRead_HasItsNewCarbs(double grams)
    {
        await SyncAsync([], [Food(40)]);
        await SyncAsync([], [Food(grams)]);

        Carbs.Should().Equal(("tidepool_f1", grams));
    }

    [Fact]
    public async Task ARecordOfNothing_IsNotStored()
    {
        await SyncAsync([Bolus("\"normal\": 0, \"expectedNormal\": 5")], [Food(0), Wizard("\"bolus\": \"b1\", \"carbInput\": 0")]);

        _store.StoredCount.Should().Be(0);
    }

    [Theory]
    [InlineData("\"bolus\": \"b1\"", "2026-03-01T12:00:01Z")]
    [InlineData("\"bolus\": \"b1\", \"carbUnits\": \"grams\"", Noon)]
    [InlineData("\"bolus\": { \"id\": \"b1\", \"normal\": 5 }", Noon)]
    public async Task TheCarbsOfTheBolusCalculator_AreStoredInTheGroupOfItsBolus(string members, string time)
    {
        await SyncAsync([Bolus("\"normal\": 5")], [Wizard($"{members}, \"carbInput\": 45", time)]);

        var bolus = Boluses.Should().ContainSingle().Subject;
        bolus.Insulin.Should().Be(5);
        var carbs = _store.Stored.Values.OfType<CarbIntake>().Should().ContainSingle().Subject;
        (carbs.LegacyId, carbs.Carbs).Should().Be(("tidepool_w1", 45));
        carbs.CorrelationId.Should().NotBeNull().And.Be(bolus.CorrelationId);
        _queries.Should().Contain(query => query.Contains("type=food,wizard"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheCopiesOfADoseAndOfItsFood_AreInOneGroup(bool wizard)
    {
        string Copy(string id) => $$"""{ "id": "{{id}}", "time": "{{Noon}}", "normal": 5 }""";
        await SyncAsync(
            [Copy("b3"), Copy("b1"), Copy("b2"), """{ "id": "b4", "time": "2026-03-01T12:00:00Z", "normal": 1 }"""],
            [
                Food(45, id: "f3"), Food(45, id: "f1"), Food(45.5, "2026-03-01T11:59:55Z", "f2"),
                .. wizard ? [Wizard("\"bolus\": \"b2\", \"carbInput\": 30")] : (string[])[],
            ]);

        var group = Boluses.Single(b => b.LegacyId == "tidepool_b1").CorrelationId;
        group.Should().NotBeNull();
        _store.Stored.Values.OfType<Bolus>().Where(b => b.CorrelationId == group).Select(b => b.LegacyId)
            .Should().BeEquivalentTo("tidepool_b1", "tidepool_b2", "tidepool_b3");
        _store.Stored.Values.OfType<CarbIntake>().Should().HaveCount(wizard ? 4 : 3).And.OnlyContain(c => c.CorrelationId == group);
    }

    /// <summary>The wizard is beside one copy only when the food was entered nearly five minutes before.</summary>
    [Theory]
    [InlineData("2026-03-01T12:01:00Z", "2026-03-01T12:01:00Z", Noon)]
    [InlineData("2026-03-01T11:55:05Z", "2026-03-01T11:55:15Z", "2026-03-01T12:00:10Z")]
    public async Task ACopyOfTheFoodAWizardRepeats_IsInItsGroupToo(string first, string second, string wizardTime)
    {
        string[] boluses = [Bolus("\"normal\": 5")];
        string[] foods = [Food(45, first, "f1"), Food(45, second, "f2"), Food(20, first, "f3"), Food(45, "2026-03-01T12:01:31Z", "f4")];
        await SyncAsync(boluses, foods);
        await SyncAsync(boluses, [.. foods, Wizard("\"bolus\": \"b1\", \"carbInput\": 45", wizardTime)]);

        var group = Boluses.Single().CorrelationId;
        var inGroup = _store.Stored.Values.OfType<CarbIntake>().ToDictionary(c => c.LegacyId!, c => c.CorrelationId == group);
        inGroup.Should().NotContainKey("tidepool_w1");
        (inGroup["tidepool_f1"], inGroup["tidepool_f2"], inGroup["tidepool_f3"], inGroup["tidepool_f4"])
            .Should().Be((true, true, false, false));
    }

    [Fact]
    public async Task TheBolusAWizardNames_IsItsOwn_AlsoWhenAnotherIsAtItsTime()
    {
        const string other = """{ "id": "b2", "time": "2026-03-01T12:00:01Z", "normal": 9 }""";
        await SyncAsync([Bolus("\"normal\": 5"), other], [Wizard("\"bolus\": \"b1\", \"carbInput\": 45", "2026-03-01T12:00:01Z")]);

        Boluses.Single(b => b.LegacyId == "tidepool_b1").CorrelationId.Should().NotBeNull();
        Boluses.Single(b => b.LegacyId == "tidepool_b2").CorrelationId.Should().BeNull();
    }

    [Fact]
    public async Task CarbsInExchanges_AreNotTakenForGrams()
    {
        await SyncAsync([Bolus("\"normal\": 5")], [Wizard("\"bolus\": \"b1\", \"carbInput\": 3, \"carbUnits\": \"exchanges\"")]);

        Carbs.Should().BeEmpty();
        Boluses.Should().ContainSingle();
        _last.CarbsInExchanges.Should().Be(1);
    }

    [Fact]
    public async Task WithCarbsOff_ThoseOfTheCalculatorAreNotStored()
    {
        await SyncAsync([Bolus("\"normal\": 5")], [Wizard("\"bolus\": \"b1\", \"carbInput\": 45")], SyncDataType.Boluses);

        Carbs.Should().BeEmpty();
    }

    /// <summary>The food is stored first, the wizard is, or both are read at once.</summary>
    [Theory]
    [InlineData("food", Noon, "tidepool_f1")]
    [InlineData("food", "2026-03-01T12:04:50Z", "tidepool_f1")]
    [InlineData("wizard", Noon, "tidepool_w1")]
    [InlineData("wizard", "2026-03-01T11:55:10Z", "tidepool_w1")]
    [InlineData(null, Noon, "tidepool_w1")]
    public async Task AMealGivenAsAFoodAndByTheCalculator_CountsOnce(string? first, string foodTime, string stored)
    {
        var food = Food(45, foodTime);
        var wizard = Wizard("\"bolus\": \"b1\", \"carbInput\": 45");
        string[] boluses = [Bolus("\"normal\": 5")];
        if (first is not null)
            await SyncAsync(boluses, [first == "food" ? food : wizard]);
        await SyncAsync(boluses, [food, wizard]);
        await SyncAsync(boluses, [wizard, food]);

        Carbs.Should().Equal((stored, 45));
        _store.Stored.Values.OfType<CarbIntake>().Single().CorrelationId.Should().Be(Boluses.Single().CorrelationId).And.NotBeNull();
    }

    [Theory]
    [InlineData(45, "2026-03-01T12:05:01Z")]
    [InlineData(50, "2026-03-01T12:03:00Z")]
    [InlineData(50, Noon)]
    public async Task AFoodLaterOrOfAnotherAmount_IsAnotherOne(double grams, string time)
    {
        await SyncAsync([Bolus("\"normal\": 5")], [Food(grams, time), Wizard("\"bolus\": \"b1\", \"carbInput\": 45")]);

        Carbs.Should().Equal(("tidepool_f1", grams), ("tidepool_w1", 45));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task ABolusStoppedBeforeAnyWasGiven_IsRemoved_UnlessAPersonEditedIt(bool edited, int left)
    {
        await SyncAsync([Bolus("\"normal\": 5")], []);
        if (edited)
            Boluses.Single().EditedFields = [nameof(Nocturne.Core.Models.V4.Bolus.Insulin)];
        await SyncAsync([Bolus("\"normal\": 0, \"expectedNormal\": 5")], []);

        Boluses.Should().HaveCount(left);
    }

    /// <summary>The bolus is stored under the time of the wizard too, and is no food.</summary>
    [Theory]
    [InlineData("2026-03-01T12:01:00Z", 45)]
    [InlineData("2026-03-01T12:05:01Z", 45)]
    public async Task AFoodRemovedFromTidepoolAfterItWasMatched_LeavesTheCarbsOfItsWizard(string foodTime, double total)
    {
        string[] boluses = [Bolus("\"normal\": 5")];
        var wizard = Wizard("\"bolus\": \"b1\", \"carbInput\": 45");
        await SyncAsync(boluses, [Food(45, foodTime)]);
        await SyncAsync(boluses, [Food(45, foodTime), wizard]);
        await SyncAsync(boluses, [wizard]);

        Carbs.Should().Equal(("tidepool_w1", total));
    }

    /// <summary>Carbs of a stored record, minutes after noon. A wizard gave its id to the group of its bolus.</summary>
    private static CarbIntake Row(string id, double minutesLater = 0, double grams = 45, bool namesGroup = false) => new()
    {
        LegacyId = $"tidepool_{id}",
        Timestamp = DateTime.Parse(Noon, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal).AddMinutes(minutesLater),
        Carbs = grams,
        CorrelationId = namesGroup ? new ConnectorLegacyIds("tidepool").GroupOf(id) : null,
    };

    private void Deleted(string id, double minutesLater = 0, double grams = 45, bool namesGroup = false, params CarbIntake[] stayed) =>
        _store.DeletedCarbs.Add(new(Row(id, minutesLater, grams, namesGroup), stayed));

    private static string At(double minutesLater) =>
        DateTime.Parse(Noon, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal).AddMinutes(minutesLater).ToString("O", CultureInfo.InvariantCulture);

    /// <summary>The copies of one food are one deleted meal, so another wizard of the same carbs is another meal.</summary>
    [Fact]
    public async Task DeletedCopiesOfOneFood_HoldBackOneWizard()
    {
        Deleted("f1", 1);
        Deleted("f2", 1.2);

        await SyncAsync([], [Wizard("\"carbInput\": 45", id: "w1"), Wizard("\"carbInput\": 45", At(4), "w2")]);

        Carbs.Should().Equal(("tidepool_w2", 45));
    }

    /// <summary>Two wizards minutes apart are two meals, so the second one counts, and once when its food comes.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task AWizardMinutesAfterADeletedOne_CountsOnce(int foods)
    {
        Deleted("w1", namesGroup: true);

        await SyncAsync([], [Wizard("\"carbInput\": 45", At(2.4), "w2"), .. Enumerable.Repeat(Food(45, At(5.2)), foods)]);
        await SyncAsync([], [Wizard("\"carbInput\": 45", At(2.4), "w2"), Food(45, At(5.2))]);

        Carbs.Sum(row => row.Carbs).Should().Be(45);
    }

    /// <summary>Only a wizard repeats a food minutes away. Two foods of the same carbs are two.</summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 45)]
    public async Task ADeletedRecord_HoldsBackAFoodMinutesAwayOnlyWhenItWasAWizard(bool wizard, double total)
    {
        Deleted("x1", 2, namesGroup: wizard);

        await SyncAsync([], [Food(45)]);

        Carbs.Sum(row => row.Carbs).Should().Be(total);
    }

    /// <summary>Two copies of a deleted wizard, of which the first named the group, hold back one food.</summary>
    [Fact]
    public async Task DeletedCopiesOfOneWizard_HoldBackOneFood()
    {
        Deleted("w0", 0.3);
        Deleted("w1", 0.4, namesGroup: true);

        await SyncAsync([], [Food(45, At(1)), Food(45, At(4), "f2")]);

        Carbs.Should().Equal(("tidepool_f2", 45));
    }

    /// <summary>A deleted wizard and the food that is left of its meal, both of which Tidepool gives under another id.</summary>
    [Fact]
    public async Task WhatAPersonLeftOfAMeal_StaysWhenBothHalvesGetAnotherId()
    {
        await SyncAsync([], [Food(45, At(1))]);
        Deleted("w1", namesGroup: true);

        await SyncAsync([], [Food(45, At(1), "f2"), Wizard("\"carbInput\": 45", At(0.1), "w2")]);

        Carbs.Should().Equal(("tidepool_f2", 45));
    }

    [Theory]
    [InlineData(5, 45, 0)]
    [InlineData(5.1, 45, 45)]
    [InlineData(-5, 45, 0)]
    [InlineData(2, 44, 45)]
    public async Task ADeletedFood_HoldsBackAWizardOfItsCarbsWithinFiveMinutes(double minutesLater, double grams, double total)
    {
        Deleted("f1", minutesLater, grams);

        await SyncAsync([], [Wizard("\"carbInput\": 45")]);

        Carbs.Sum(row => row.Carbs).Should().Be(total);
    }

    /// <summary>The deleted food is only near the first wizard, and the other food is near both.</summary>
    [Fact]
    public async Task ADeletedFood_TakesItsOwnWizard_AndLeavesTheNextOneItsFood()
    {
        Deleted("f1", 1);

        await SyncAsync([], [Wizard("\"carbInput\": 45"), Wizard("\"carbInput\": 45", At(8), "w2"), Food(45, At(5), "f2")]);

        Carbs.Sum(row => row.Carbs).Should().Be(45);
    }

    [Fact]
    public async Task ADeletedWizard_TakesItsOwnFood_AndLeavesTheNextOneItsWizard()
    {
        Deleted("x1", namesGroup: true);

        await SyncAsync([], [Food(45, At(1)), Food(45, At(5.4), "f2"), Wizard("\"carbInput\": 45", At(5.5), "w2")]);

        Carbs.Sum(row => row.Carbs).Should().Be(45);
    }

    [Fact]
    public async Task ADeletedFoodThatTidepoolCorrectedToNothing_HoldsBackNoWizard()
    {
        Deleted("f1", 1);

        await SyncAsync([], [Wizard("\"carbInput\": 45"), Food(0, At(1))]);

        Carbs.Should().Equal(("tidepool_w1", 45));
    }

    /// <summary>The person kept the other half of the meal, which Tidepool gives under another id now.</summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task ADeletedWizard_LeavesTheFoodThatThePersonKept(bool stillGiven, double foodAt)
    {
        Deleted("w1", namesGroup: true, stayed: Row("f1", 1));

        await SyncAsync([], [Food(45, At(foodAt), "f2"), Wizard("\"carbInput\": 45", id: stillGiven ? "w1" : "w2")]);

        Carbs.Should().Equal(("tidepool_f2", 45));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADeletedFood_LeavesTheWizardThatThePersonKept(bool stillGiven)
    {
        Deleted("f1", 1, stayed: Row("w1", namesGroup: true));

        await SyncAsync([], [Food(45, At(1), stillGiven ? "f1" : "f2"), Wizard("\"carbInput\": 45", id: "w2"), Food(20, At(3), "f3")]);

        Carbs.Should().Equal(("tidepool_f3", 20), ("tidepool_w2", 45));
    }

    /// <summary>Tidepool did not give the half that the person kept for a sync, and gives it again under its own id.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatAPersonKept_CountsWhenItComesBackUnderItsOwnId(bool wizard)
    {
        if (wizard)
            Deleted("f1", 1, stayed: Row("w1", namesGroup: true));
        else
            Deleted("w1", namesGroup: true, stayed: Row("f1", 1));

        await SyncAsync([], [Food(45, At(1)), Wizard("\"carbInput\": 45")]);

        Carbs.Should().Equal((wizard ? "tidepool_w1" : "tidepool_f1", 45));
    }

    /// <summary>What stayed is a food of other carbs, one whose carbs the person changed, or a wizard of its own.</summary>
    [Theory]
    [InlineData(20, false, false, 0)]
    [InlineData(20, true, false, 45)]
    [InlineData(45, false, true, 0)]
    public async Task ADeletedWizard_LeavesItsFoodOnlyWhenThatIsWhatStayed(double grams, bool edited, bool wizard, double total)
    {
        var other = Row("x9", 3, grams, wizard);
        other.EditedFields = edited ? [nameof(CarbIntake.Carbs)] : null;
        Deleted("w1", namesGroup: true, stayed: other);

        await SyncAsync([], [Food(45, At(1), "f2")]);

        Carbs.Sum(row => row.Carbs).Should().Be(total);
    }

    /// <summary>What Tidepool still gives says itself what it is, whatever group it is in.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task WhatStayedAndIsStillGiven_IsWhatTidepoolSays(bool wizard, bool namesGroup)
    {
        if (wizard)
        {
            Deleted("w1", namesGroup: true, stayed: Row("w2", 3, namesGroup: namesGroup));
            await SyncAsync([], [Food(45, At(-3), "f1"), Wizard("\"carbInput\": 45", At(3), "w2")]);
            Carbs.Should().Equal(("tidepool_w2", 45));
        }
        else
        {
            Deleted("f1", 1, stayed: Row("f2", 5, namesGroup: namesGroup));
            await SyncAsync([], [Wizard("\"carbInput\": 45", At(-3)), Food(45, At(5), "f2")]);
            Carbs.Should().Equal(("tidepool_f2", 45));
        }
    }

    /// <summary>The person deleted the wizard, kept the food, and deleted that later too.</summary>
    [Fact]
    public async Task AFoodThatThePersonKeptAndThenDeleted_StaysDeleted()
    {
        Deleted("w1", namesGroup: true, stayed: Row("f1", 1));
        Deleted("f2", 1);

        await SyncAsync([], [Food(45, At(1.1), "f3")]);

        Carbs.Should().BeEmpty();
    }

    [Fact]
    public async Task ADeletedFoodThatTidepoolStillGives_HoldsBackItsWizard()
    {
        Deleted("f1", 1);

        await SyncAsync([], [Wizard("\"carbInput\": 45"), Food(45, At(1))]);

        Carbs.Should().BeEmpty();
    }

    /// <summary>One entry of the calculator beside the deleted meal has another amount, and is another meal.</summary>
    [Fact]
    public async Task AnotherMealBesideADeletedOne_Counts()
    {
        Deleted("f1", 1);

        await SyncAsync([], [Wizard("\"carbInput\": 45"), Wizard("\"carbInput\": 20", At(1), "w2"), Food(20, At(2), "f2")]);

        Carbs.Should().Equal(("tidepool_w2", 20));
    }

    [Fact]
    public async Task AFoodRemovedFromTidepoolAndEnteredAgain_CountsOnce()
    {
        var wizard = Wizard("\"carbInput\": 45");
        await SyncAsync([], [Food(45)]);
        await SyncAsync([], [Food(45), wizard]);
        await SyncAsync([], [Food(45, id: "f2"), wizard]);

        Carbs.Should().Equal(("tidepool_w1", 45));
    }

    /// <summary>
    /// The copies are too far from the wizard for the store to join them with it. <paramref name="reads"/> names what
    /// Tidepool holds at each sync.
    /// </summary>
    [Theory]
    [InlineData("f1 f2 w1", "tidepool_w1")]
    [InlineData("f1 f2 f3 w1", "tidepool_w1")]
    [InlineData("w1, f1 w1, f1 f2 w1, f1 f2 f3 w1", "tidepool_w1")]
    [InlineData("w1, f3 f2 w1", "tidepool_w1")]
    [InlineData("f1, f1 w1, f1 f2 w1, f1 f2 f3 w1", "tidepool_f1")]
    [InlineData("f2, f1 f2 f3 w1", "tidepool_f2")]
    [InlineData("f2, f2 w1 w2, f1 f2 w1 w2", "tidepool_f2")]
    [InlineData("f1, f1 f2 w1, f2 w1, f2 w1", "tidepool_w1")]
    public async Task TheCopiesOfAFoodThatRepeatsAWizard_CountOnce(string reads, string stored)
    {
        var records = CopiedMeal();
        foreach (var read in reads.Split(", "))
            await SyncAsync([Bolus("\"normal\": 5")], [.. read.Split(' ').Select(id => records[id])]);

        Carbs.Should().Equal((stored, 45));
    }

    /// <summary>A food of 45 g in three copies, one beside the wizard of its amount only as a copy, and a wizard in two.</summary>
    private static Dictionary<string, string> CopiedMeal() => new()
    {
        ["f1"] = Food(45, "2026-03-01T12:04:50Z"),
        ["f2"] = Food(45, "2026-03-01T12:04:50Z", "f2"),
        ["f3"] = Food(45.4, "2026-03-01T12:05:10Z", "f3"),
        ["w1"] = Wizard("\"bolus\": \"b1\", \"carbInput\": 45"),
        ["w2"] = Wizard("\"carbInput\": 45", id: "w2"),
    };

    /// <summary>Stores 45 g under each id, as an earlier release did beside a wizard.</summary>
    private Task StoreAsync(params (string Id, string Time)[] carbs) => _store.PublishCarbIntakesAsync(
        carbs.Select(row => new CarbIntake
        {
            LegacyId = $"tidepool_{row.Id}",
            SyncIdentifier = $"tidepool_{row.Id}",
            Carbs = 45,
            Timestamp = DateTimeOffset.Parse(row.Time, CultureInfo.InvariantCulture).UtcDateTime,
        }), "tidepool-connector", WriteOrigin.Live);

    [Fact]
    public async Task CopiesOfAFoodStoredBesideItsWizard_AreRemovedForIt()
    {
        var records = CopiedMeal();
        const string later = "2026-03-01T12:04:50Z";
        await StoreAsync(("f1", later), ("f2", later), ("f3", later), ("w1", Noon));
        Carbs.Should().HaveCount(4);

        await SyncAsync([], [records["f1"], records["f2"], records["f3"], records["w1"]]);

        Carbs.Should().Equal(("tidepool_w1", 45));
    }

    [Theory]
    [InlineData("f1", "f1 f2 f3 w1 w2")]
    [InlineData("f2", "f1 f2 w1")]
    [InlineData("w1", "f1 f2 f3 w1")]
    public async Task WhatAPersonEditedInACopiedMeal_StandsForAllCopies(string edited, string later)
    {
        var records = CopiedMeal();
        await SyncAsync([], [records[edited]]);
        var held = _store.Stored.Values.OfType<CarbIntake>().Single();
        held.Carbs = 30;
        held.EditedFields = [nameof(CarbIntake.Carbs)];

        await SyncAsync([], [.. later.Split(' ').Select(id => records[id])]);

        Carbs.Select(row => row.Id).Should().Equal($"tidepool_{edited}");
    }

    /// <summary>A food that was removed from Tidepool stays when a person changed it, and holds back every copy of the wizard.</summary>
    [Fact]
    public async Task AnEditedFoodThatTidepoolNoLongerHas_HoldsBackEachCopyOfItsWizard()
    {
        var records = CopiedMeal();
        await SyncAsync([], [records["f1"]]);
        _store.Stored.Values.OfType<CarbIntake>().Single().EditedFields = [nameof(CarbIntake.Carbs)];

        await SyncAsync([], [records["w1"], records["w2"]]);

        Carbs.Select(row => row.Id).Should().Equal("tidepool_f1");
    }

    /// <summary>
    /// Two foods too far apart to be copies are two foods, of which two copies of one wizard hold back one. This is what one
    /// copy of the wizard does too.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnotherFoodOfTheSameCarbs_CountsBesideACopiedWizard(bool copied)
    {
        var records = CopiedMeal();
        string[] wizards = copied ? [records["w1"], records["w2"]] : [records["w1"]];
        await SyncAsync([], [Food(45, "2026-03-01T12:01:00Z"), Food(45, "2026-03-01T12:01:40Z", "f2"), .. wizards]);

        Carbs.Select(row => row.Id).Where(id => id.StartsWith("tidepool_f", StringComparison.Ordinal)).Should().Equal("tidepool_f2");
    }

    /// <summary>Only the copy that repeats the wizard says what the food is.</summary>
    [Fact]
    public async Task AStoredCopyOfNearlyTheSameCarbs_StandsForTheMeal()
    {
        var copy = Food(45.4, "2026-03-01T12:01:00Z", "f1");
        await SyncAsync([], [copy]);
        await SyncAsync([], [copy, Food(45, "2026-03-01T12:01:10Z", "f2"), Wizard("\"carbInput\": 45")]);

        Carbs.Should().Equal(("tidepool_f1", 45.4));
    }

    /// <summary>The range starts between two copies of the wizard. Its food is before both.</summary>
    [Fact]
    public async Task AWizardWithACopyBeforeTheRange_StillHasItsFood()
    {
        string[] carbs =
        [
            Food(45, "2026-03-01T11:58:00Z"), Wizard("\"carbInput\": 45", "2026-03-01T11:59:40Z"),
            Wizard("\"carbInput\": 45", "2026-03-01T11:59:50Z", "w2"),
        ];
        await SyncAsync([], carbs[..1]);

        _from = new DateTime(2026, 3, 1, 11, 59, 45, DateTimeKind.Utc);
        await SyncAsync([], carbs);

        Carbs.Should().Equal(("tidepool_f1", 45));
    }

    [Fact]
    public async Task AnEditedFoodThatTidepoolNoLongerHas_HoldsBackAWizardAtTheStartOfTheRange()
    {
        await SyncAsync([], [Food(45, "2026-03-01T12:04:00Z")]);
        _store.Stored.Values.OfType<CarbIntake>().Single().EditedFields = [nameof(CarbIntake.Carbs)];

        _from = new DateTime(2026, 3, 1, 11, 59, 45, DateTimeKind.Utc);
        await SyncAsync([], [Wizard("\"carbInput\": 45", "2026-03-01T11:59:40Z"), Wizard("\"carbInput\": 45", Noon, "w2")]);

        Carbs.Select(row => row.Id).Should().Equal("tidepool_f1");
    }

    [Fact]
    public async Task AMealBeforeTheRange_IsLeftAsItIsStored()
    {
        await StoreAsync(("f1", "2026-03-01T11:57:00Z"), ("w1", "2026-03-01T11:56:00Z"));

        _from = new DateTime(2026, 3, 1, 11, 59, 45, DateTimeKind.Utc);
        await SyncAsync([], [Wizard("\"carbInput\": 45", "2026-03-01T11:56:00Z"), Wizard("\"carbInput\": 7", Noon, "w2")]);

        Carbs.Should().Equal(("tidepool_f1", 45), ("tidepool_w1", 45), ("tidepool_w2", 7));
    }

    /// <summary>The copy that was dropped is more than five minutes after the wizard, and the other is less.</summary>
    [Fact]
    public async Task AnEditedCopyJustPastTheWindow_StandsForTheMeal()
    {
        await SyncAsync([], [Food(45, "2026-03-01T12:05:15Z")]);
        _store.Stored.Values.OfType<CarbIntake>().Single().EditedFields = [nameof(CarbIntake.Carbs)];

        await SyncAsync([], [Food(45, "2026-03-01T12:04:50Z", "f2"), Wizard("\"carbInput\": 45")]);

        Carbs.Select(row => row.Id).Should().Equal("tidepool_f1");
    }

    /// <summary>The food that was dropped is as near to the wizard as to its copy, which a person changed.</summary>
    [Fact]
    public async Task AStoredFoodAtTheTimeOfAWizard_IsStillACopyOfItsFood()
    {
        string[] foods = [Food(45, "2026-03-01T12:00:20Z", "f2"), Food(45, "2026-03-01T12:00:40Z")];
        await SyncAsync([], foods);
        _store.Stored.Values.OfType<CarbIntake>().Single(c => c.LegacyId == "tidepool_f1").EditedFields = [nameof(CarbIntake.Carbs)];

        await SyncAsync([], [foods[1], Wizard("\"carbInput\": 45")]);

        Carbs.Select(row => row.Id).Should().Equal("tidepool_f1");
    }

    /// <summary>One copy of the wizard names the bolus. Any of the copies can be the one that lists show.</summary>
    [Fact]
    public async Task TheCopiesOfAWizard_AreInTheGroupOfItsBolus()
    {
        var records = CopiedMeal();
        var late = Wizard("\"carbInput\": 45", "2026-03-01T12:00:10Z", "w3");
        await SyncAsync([Bolus("\"normal\": 5")], [late, records["w1"], records["f1"]]);

        _store.Stored.Values.OfType<CarbIntake>().Select(c => c.LegacyId).Should().BeEquivalentTo("tidepool_w1", "tidepool_w3");
        _store.Stored.Values.OfType<CarbIntake>().Select(c => c.CorrelationId)
            .Should().AllBeEquivalentTo(Boluses.Single().CorrelationId!.Value);
    }

    /// <summary>The first wizard takes the earlier food, so that the other is left for the second.</summary>
    [Fact]
    public async Task EachWizardIsRepeatedByAFoodOfItsOwn()
    {
        await SyncAsync(
            [],
            [
                Food(20, "2026-03-01T12:04:00Z", "f2"),
                Food(20, "2026-03-01T11:56:00Z"),
                Wizard("\"carbInput\": 20", "2026-03-01T12:08:00Z", "w2"),
                Wizard("\"carbInput\": 20"),
            ]);

        Carbs.Sum(row => row.Carbs).Should().Be(40);
    }

    [Fact]
    public async Task RecordsWithoutAnId_AreNotTakenForOneMeal()
    {
        await SyncAsync([], [Food(45, id: ""), Wizard("\"carbInput\": 45", id: "")]);

        Carbs.Should().ContainSingle().Which.Carbs.Should().Be(45);
    }

    /// <summary>One read holds the food alone and the other the wizard, on either side of an end of the range.</summary>
    [Theory]
    [InlineData("2026-03-01T11:59:30Z", Noon, true)]
    [InlineData("2026-03-01T11:59:30Z", Noon, false)]
    [InlineData(Noon, "2026-03-01T11:59:30Z", true)]
    [InlineData(Noon, "2026-03-01T11:59:30Z", false)]
    public async Task AMealOnBothSidesOfAnEndOfTheRange_CountsOnce(string foodTime, string wizardTime, bool start)
    {
        var edge = new DateTime(2026, 3, 1, 11, 59, 45, DateTimeKind.Utc);
        string[] carbs = [Food(45, foodTime), Wizard("\"carbInput\": 45", wizardTime), Food(7, "2026-03-01T11:50:30Z", "f0")];
        await SyncAsync([], [Food(45, foodTime)]);

        _from = start ? edge : edge.AddHours(-1);
        _to = start ? edge.AddHours(1) : edge;
        await SyncAsync([], carbs);

        Carbs.Should().Equal(start ? [("tidepool_f1", 45)] : [("tidepool_f0", 7), ("tidepool_f1", 45)]);
    }

    [Fact]
    public async Task EveryCarbOfABolus_IsInItsGroup()
    {
        await SyncAsync(
            [Bolus("\"normal\": 5")],
            [Food(10), Wizard("\"bolus\": \"b1\", \"carbInput\": 45", "2026-03-01T12:02:01Z")]);

        _store.Stored.Values.OfType<CarbIntake>().Select(c => c.CorrelationId)
            .Should().HaveCount(2).And.AllBeEquivalentTo(Boluses.Single().CorrelationId!.Value);
    }

    [Fact]
    public async Task ABolusOfWhichNothingWasGiven_GroupsNoCarbs()
    {
        await SyncAsync([Bolus("\"normal\": 0, \"expectedNormal\": 5")], [Food(40)]);

        _store.Stored.Values.OfType<CarbIntake>().Should().ContainSingle().Which.CorrelationId.Should().BeNull();
    }

    [Fact]
    public async Task WhenTheReadPastAnEndFails_NoCarbsAreStored_AndTheRunFails()
    {
        _from = new DateTime(2026, 3, 1, 11, 59, 0, DateTimeKind.Utc);
        _refused = "startDate=2026-03-01T11:44";
        await SyncAsync([Bolus("\"normal\": 5")], [Wizard("\"carbInput\": 45")]);

        Carbs.Should().BeEmpty();
        Boluses.Should().ContainSingle();
    }

    private const string Kept = """{ "id": "b0", "type": "bolus", "time": "2026-03-01T08:00:00Z", "normal": 1 }""";

    private static string BolusAt(string time, string id = "b1") => $$"""{ "id": "{{id}}", "type": "bolus", "time": "{{time}}", "normal": 5 }""";

    private string[] BolusIds => [.. Boluses.Select(bolus => bolus.LegacyId!).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task ABolusAndAFoodRemovedFromTidepool_AreDeleted()
    {
        await SyncAsync([Kept, Bolus("\"normal\": 5")], [Food(40)]);
        await SyncAsync([Kept], []);

        BolusIds.Should().Equal("tidepool_b0");
        Carbs.Should().BeEmpty();
    }

    [Fact]
    public async Task ABolusUploadedAgainUnderAnotherId_CountsOnce()
    {
        await SyncAsync([Kept, BolusAt(Noon)], []);
        await SyncAsync([Kept, BolusAt(Noon, "b2")], []);

        BolusIds.Should().Equal("tidepool_b0", "tidepool_b2");
    }

    [Fact]
    public async Task ADoseWhoseReplacementIsNotStored_Stays()
    {
        await SyncAsync([Kept, BolusAt(Noon)], [Food(40)]);
        _store.FailDoses = true;
        await SyncAsync([Kept, BolusAt(Noon, "b2")], [Food(40, id: "f2")]);

        BolusIds.Should().Equal("tidepool_b0", "tidepool_b1");
        Carbs.Should().Equal(("tidepool_f1", 40));
    }

    /// <summary>Each account is read more than once, and the second read knows the records that the first one stored.</summary>
    [Fact]
    public async Task TheRecordsOfAnotherAccount_AreNeverTakenForRemoved()
    {
        string[] boluses = [Kept, Bolus("\"normal\": 5")];
        string[] others = [BolusAt("2026-03-01T13:00:00Z", "other")];
        await SyncAsync(boluses, [Food(40)]);
        _user = "user-2";
        await SyncAsync(others, [Food(9, "2026-03-01T13:00:00Z", "other-food")]);
        await SyncAsync(others, [Food(9, "2026-03-01T13:00:00Z", "other-food")]);
        _user = "user-1";
        await SyncAsync(boluses, [Food(40)]);
        await SyncAsync(boluses, [Food(40)]);

        BolusIds.Should().Equal("tidepool_b0", "tidepool_b1", "tidepool_other");
        Carbs.Should().Equal(("tidepool_f1", 40), ("tidepool_other-food", 9));
    }

    [Fact]
    public async Task TheOnlyRecordRemovedFromTidepool_IsDeleted()
    {
        await SyncAsync([Bolus("\"normal\": 5")], []);
        await SyncAsync([], []);

        Boluses.Should().BeEmpty();
    }

    [Fact]
    public async Task ARecordThatAPersonEdited_Stays()
    {
        await SyncAsync([Kept, Bolus("\"normal\": 5")], [Food(40)]);
        Boluses.Single(bolus => bolus.LegacyId == "tidepool_b1").EditedFields = [nameof(IV4Record.Timestamp)];
        _store.Stored.Values.OfType<CarbIntake>().Single().EditedFields = [nameof(CarbIntake.AbsorptionTime)];
        await SyncAsync([Kept], []);

        BolusIds.Should().Equal("tidepool_b0", "tidepool_b1");
        Carbs.Should().Equal(("tidepool_f1", 40));
    }

    /// <summary>An end of the range can be left out of the answer.</summary>
    [Theory]
    [InlineData("2026-03-01T06:00:00Z", "2026-03-01T11:59:59Z", false)]
    [InlineData("2026-03-01T06:00:00Z", Noon, false)]
    [InlineData("2026-03-01T06:00:00Z", "2026-03-01T12:00:01Z", true)]
    [InlineData(Noon, "2026-03-01T18:00:00Z", false)]
    [InlineData("2026-03-01T11:59:59Z", "2026-03-01T18:00:00Z", true)]
    public async Task ARecordIsDeletedOnlyInsideTheRangeThatWasRead(string from, string to, bool deleted)
    {
        const string late = """{ "id": "b9", "type": "bolus", "time": "2026-03-01T15:00:00Z", "normal": 1 }""";
        await SyncAsync([Kept, late, BolusAt(Noon)], [Food(40)]);
        _from = DateTime.Parse(from, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
        _to = DateTime.Parse(to, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
        await SyncAsync([Kept, late], []);

        BolusIds.Contains("tidepool_b1").Should().Be(!deleted);
        Carbs.Any().Should().Be(!deleted);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{ "time": "2026-03-01T09:00:00Z", "normal": 1 }""")]
    public async Task AnAnswerWithARecordThatHasNoId_DeletesNothing(string unnamed)
    {
        await SyncAsync([Kept, Bolus("\"normal\": 5")], []);
        _unfiltered = true;
        await SyncAsync([Kept, unnamed], []);

        BolusIds.Should().Contain("tidepool_b1");
    }

    [Fact]
    public async Task ARecordThatCannotBeRead_IsNotTakenForRemoved()
    {
        await SyncAsync([Kept, Bolus("\"normal\": 5")], [Food(40)]);
        await SyncAsync(
            [Kept, Bolus("\"expectedNormal\": null")],
            [$$"""{ "id": "f1", "type": "food", "time": "{{Noon}}" }"""]);

        BolusIds.Should().Contain("tidepool_b1");
        Carbs.Should().Equal(("tidepool_f1", 40));
    }

    [Theory]
    [InlineData(SyncDataType.Boluses)]
    [InlineData(SyncDataType.CarbIntake)]
    public async Task ATypeThatIsOff_KeepsItsRecords(SyncDataType on)
    {
        await SyncAsync([Kept, Bolus("\"normal\": 5")], [Food(40)]);
        await SyncAsync([], [], on);

        BolusIds.Contains("tidepool_b1").Should().Be(on != SyncDataType.Boluses);
        Carbs.Any().Should().Be(on != SyncDataType.CarbIntake);
    }

    [Fact]
    public async Task ATypeWhoseReadFails_KeepsItsRecords()
    {
        await SyncAsync([Kept, Bolus("\"normal\": 5")], [Food(40)]);
        _refused = "type=food";
        await SyncAsync([Kept], []);

        BolusIds.Should().Equal("tidepool_b0");
        Carbs.Should().Equal(("tidepool_f1", 40));
    }

    private bool _unfiltered;
    private string _user = "user-1";

    private sealed class Handler(List<string> queries, string boluses, string carbs, string? refused, bool unfiltered, string user) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/auth/login")
            {
                var login = Json($$"""{"userid":"{{user}}"}""");
                login.Headers.Add(TidepoolConstants.Headers.SessionToken, "session-token");
                return Task.FromResult(login);
            }

            var query = Uri.UnescapeDataString(request.RequestUri.Query);
            lock (queries)
                queries.Add(query);
            if (refused is not null && query.Contains(refused, StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var records = query.Contains("type=bolus", StringComparison.Ordinal) ? boluses : carbs;
            return Task.FromResult(Json(unfiltered ? records : Within(query, records)));
        }

        private static string Within(string query, string records)
        {
            var bounds = query.TrimStart('?').Split('&').Select(part => part.Split('=', 2)).ToDictionary(part => part[0], part => part[1]);
            DateTimeOffset? Bound(string name) => bounds.TryGetValue(name, out var at) ? DateTimeOffset.Parse(at, CultureInfo.InvariantCulture) : null;
            return new JsonArray([.. JsonNode.Parse(records)!.AsArray()
                .Where(record => (DateTimeOffset?)record!["time"] is var at && !(at < Bound("startDate")) && !(at > Bound("endDate")))
                .Select(record => record!.DeepClone())]).ToJsonString();
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
