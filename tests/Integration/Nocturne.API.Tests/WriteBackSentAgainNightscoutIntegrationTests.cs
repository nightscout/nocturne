using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// An app took back a dose that a pump still reports, so its document stayed for the pump's dose, and the app writes there
/// again.
/// </summary>
public abstract partial class WriteBackUploadedTreatmentsNightscoutIntegrationTests<TNightscout>(
    ApiIntegrationTestFixture fixture, TNightscout nightscout, ITestOutputHelper output)
    : WriteBackTreatmentsTestBase<TNightscout>(fixture, nightscout, output)
    where TNightscout : WriteBackFingerprintNightscout
{
    private async Task LeaveADocumentForThePumpAsync()
    {
        await UploadAsync("v1 POST", Uploaded(2));
        await ReportFromPumpAsync(2);
        await TakeBackAsync("v1 POST", Uploaded(2, isValid: false));
        (await HeldAsync()).Should().Equal((2, 0));
    }

    private async Task AssertNightscoutHoldsWhatIsStoredAsync(params (double, double)[] doses)
    {
        (await StoredAsync(Treatments)).Select(DoseOf).Should().BeEquivalentTo(doses);
        (await HeldAsync()).Should().BeEquivalentTo(doses);
        await SyncAsync();
        (await StoredAsync(Treatments)).Select(DoseOf).Should().BeEquivalentTo(doses);
        (await HeldAsync()).Should().BeEquivalentTo(doses);
    }

    [Theory]
    [InlineData("v1 POST", "v1")]
    [InlineData("v1 POST", "v4")]
    [InlineData("v1 PUT", "v1")]
    [InlineData("v3 POST", "v1")]
    public async Task ADoseSentAgain_LeavesThePumpsDoseThatAPersonEditedInNightscout(string over, string editedOver)
    {
        await LeaveADocumentForThePumpAsync();
        if (editedOver == "v1")
            await EditAsync(Treatments, 3);
        else
            await V4Async(HttpMethod.Put, $"{Boluses}/{await BolusIdAsync("pump-copy")}", OfThePump(3));
        (await HeldAsync()).Should().Equal((3, 0));

        await UploadAsync(over, Uploaded(2));
        await AssertNightscoutHoldsWhatIsStoredAsync((3, 0), (2, 0));

        await V4Async(HttpMethod.Put, $"{Boluses}/{await BolusIdAsync("pump-copy")}", OfThePump(4));
        await AssertNightscoutHoldsWhatIsStoredAsync((4, 0), (2, 0));

        await UploadAsync("v1 POST", Uploaded(2, isValid: false));
        await AssertNightscoutHoldsWhatIsStoredAsync((4, 0));

        // Up to 15.0.6 Nightscout holds one document of a time and type.
        JsonObject OfThePump(double units) => And(BolusOf(units), d => d["timestamp"] = Iso(_at.AddSeconds(5)));
    }

    /// <summary>The app sends another amount, which is another dose than the pump's.</summary>
    [Fact]
    public async Task ADoseSentAgainWithAnotherAmount_LeavesThePumpsInNightscout()
    {
        await LeaveADocumentForThePumpAsync();

        await UploadAsync("v1 POST", Uploaded(5));

        await AssertNightscoutHoldsWhatIsStoredAsync((2, 0), (5, 0));
    }

    [Fact]
    public async Task ADoseSentAgainAsItWas_IsInNightscoutOnce()
    {
        await LeaveADocumentForThePumpAsync();

        await UploadAsync("v1 POST", Uploaded(2));

        await AssertNightscoutHoldsWhatIsStoredAsync((2, 0));
    }

    /// <summary>The dose of the document that stayed, with carbs, as another app reports it.</summary>
    private JsonObject MealOfALoop(string id, bool? isValid = null) => And(Uploaded(2, 30, isValid), d =>
    {
        var at = _at.AddSeconds(7);
        (d["_id"], d["identifier"], d["created_at"], d["date"]) = (id, id, Iso(at), at.ToUnixTimeMilliseconds());
        (d["app"], d["enteredBy"], d["data_source"]) = ("Loop", "loop://phone", DataSources.Loop);
    });

    [Theory]
    [InlineData("v1 POST")]
    [InlineData("v1 PUT")]
    [InlineData("socket")]
    public async Task AMealWrittenOntoADocumentThatStayed_TakesItsCarbsOutWhenItIsTakenBack(string over)
    {
        await LeaveADocumentForThePumpAsync();
        var id = MongoObjectId.NewObjectId();
        await UploadAsync("v1 POST", MealOfALoop(id));
        await AssertTotalAsync(2, 30);
        (await HeldAsync()).Should().ContainSingle();

        await TakeBackAsync(over, MealOfALoop(id, isValid: false));

        await AssertNightscoutHoldsWhatIsStoredAsync((2, 0));
    }

    /// <summary>The meal's bolus is hidden behind the pump's, so its carbs are served alone.</summary>
    [Theory]
    [InlineData("v1 edit")]
    [InlineData("v4 edit")]
    [InlineData("v1 delete")]
    [InlineData("v4 delete")]
    public async Task AChangeOfTheCarbsOfAMealWrittenOntoADocumentThatStayed_IsHeldOnce(string change)
    {
        await LeaveADocumentForThePumpAsync();
        await UploadAsync("v1 POST", And(MealOfALoop(MongoObjectId.NewObjectId()), d => d["notes"] = "lunch"));
        await AssertTotalAsync(2, 30);
        var carbs = await OneV4Async(Carbs);
        var served = (await StoredAsync(Treatments)).Single(d => DoseOf(d).Carbs > 0);

        switch (change)
        {
            case "v1 edit":
                served["carbs"] = 40;
                await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", served);
                break;
            case "v4 edit":
                await EditCarbsAsync(carbs, 40);
                break;
            case "v1 delete":
                await DeleteAsync($"/api/v1/treatments/{(string)served["_id"]!}");
                break;
            default:
                await DeleteAsync($"/api/v4/{Carbs}/{(string)carbs["id"]!}");
                break;
        }

        var isEdit = change.EndsWith("edit", StringComparison.Ordinal);
        await AssertTotalAsync(2, isEdit ? 40 : 0);
        if (isEdit)
            (await TreatmentsUpstreamAsync()).Should().ContainSingle(d => (string?)d["notes"] == "lunch");
    }

    /// <summary>Nightscout holds more carbs of a meal in a document of their own.</summary>
    [Theory]
    [InlineData(5, false, false)]
    [InlineData(50, false, false)]
    [InlineData(5, true, false)]
    [InlineData(5, false, true)]
    public async Task CarbsAddedToAMealWrittenOntoADocumentThatStayed_AreHeldBesideIt(double grams, bool edited, bool sentAgain)
    {
        await LeaveADocumentForThePumpAsync();
        await UploadAsync("v1 POST", MealOfALoop(MongoObjectId.NewObjectId()));
        var meal = await OneV4Async(Carbs);
        var group = Guid.Parse((string)meal["correlationId"]!);
        if (edited)
            await EditCarbsAsync(meal, 40);
        if (sentAgain)
            await UploadAsync("v1 POST", Uploaded(2));

        var added = await CreateV4Async(Carbs, And(CarbsOf(grams, group), d => d["timestamp"] = Iso(_at.AddSeconds(20))));
        await AssertTotalAsync(2, (edited ? 40 : 30) + grams);

        await DeleteAsync($"/api/v4/{Carbs}/{added}");
        await AssertTotalAsync(2, edited ? 40 : 30);
    }

    /// <summary>The meal has a document of its own beside the pulled one, and stays in it.</summary>
    [Fact]
    public async Task AnEditOfTheCarbsOfAMealBesideAPulledCopy_LeavesThatCopyAlone()
    {
        await WriteUpstreamAsync(Treatments, Uploaded(2));
        await SyncAsync();
        await ReportFromPumpAsync(2);
        await UploadAsync("v1 POST", MealOfALoop(MongoObjectId.NewObjectId()));
        (await HeldAsync()).Sum(d => d.Carbs).Should().Be(30);

        await EditCarbsAsync(await OneV4Async(Carbs), 40);

        var held = await HeldAsync();
        held.Sum(d => d.Carbs).Should().Be(40);
        held.Should().Contain((2, 0));
    }

    /// <summary>
    /// Another app's document holds the dose, which a pump reports too, and a person enters it again. Nothing had stayed, so
    /// their bolus is no second dose, and only carbs of theirs are new.
    /// </summary>
    [Fact]
    public async Task ADoseEnteredAgainBesideAPulledCopy_SendsOnlyItsCarbs()
    {
        await WriteUpstreamAsync(Treatments, Uploaded(2));
        await SyncAsync();
        await ReportFromPumpAsync(2);
        var group = Guid.CreateVersion7();

        await CreateV4Async(Boluses, And(BolusOf(2, group), d => d["timestamp"] = Iso(_at.AddSeconds(7))));
        await AssertTotalAsync(2, 0);

        await CreateV4Async(Carbs, And(CarbsOf(30, group), d => d["timestamp"] = Iso(_at.AddSeconds(7))));
        await AssertTotalAsync(2, 30);
    }

    private Task EditCarbsAsync(JsonObject carbs, double grams) => V4Async(
        HttpMethod.Put, $"{Carbs}/{(string)carbs["id"]!}",
        And(CarbsOf(grams, Guid.Parse((string)carbs["correlationId"]!)), d => d["timestamp"] = Iso(_at.AddSeconds(7))));

    /// <summary>The app sends the dose of the document again, which holds a meal of another app by then.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ADoseSentAgain_LeavesTheCarbsOfTheMealWrittenOntoItsDocument(bool edited, bool doseStays)
    {
        await LeaveADocumentForThePumpAsync();
        var id = MongoObjectId.NewObjectId();
        await UploadAsync("v1 POST", MealOfALoop(id));
        var grams = edited ? 40 : 30;
        if (edited)
        {
            await EditCarbsAsync(await OneV4Async(Carbs), grams);
            await AssertTotalAsync(2, grams);
        }

        await UploadAsync("v1 POST", Uploaded(2));
        await AssertTotalAsync(2, grams);

        if (!doseStays)
        {
            await TakeBackAsync("v1 POST", Uploaded(2, isValid: false));
            await AssertTotalAsync(2, grams);
        }

        await TakeBackAsync("v1 POST", MealOfALoop(id, isValid: false));
        await AssertTotalAsync(2, 0);
    }

    /// <summary>The app's own dose took the document back, so the carbs of the meal have one of their own.</summary>
    [Theory]
    [InlineData("v1", true)]
    [InlineData("v4", true)]
    [InlineData("v1", false)]
    [InlineData("v4", false)]
    public async Task TheCarbsThatADoseSentAgainLeftOut_LeaveNightscoutWhenTheyAreDeleted(string over, bool doseStays)
    {
        await LeaveADocumentForThePumpAsync();
        await UploadAsync("v1 POST", MealOfALoop(MongoObjectId.NewObjectId()));
        await UploadAsync("v1 POST", Uploaded(2));
        if (!doseStays)
            await TakeBackAsync("v1 POST", Uploaded(2, isValid: false));
        await EditCarbsAsync(await OneV4Async(Carbs), 40);
        await AssertTotalAsync(2, 40);

        await DeleteAsync(over == "v4"
            ? $"/api/v4/{Carbs}/{(string)(await OneV4Async(Carbs))["id"]!}"
            : $"/api/v1/treatments/{(string)(await StoredAsync(Treatments)).Single(d => DoseOf(d).Carbs > 0)["_id"]!}");

        await AssertTotalAsync(2, 0);
    }

    /// <summary>
    /// Reads show the dose of a pump, which is not sent, so that Nightscout has it from the app's meal alone, or that of
    /// another app, which has a document of its own. The meal's document loses its carbs alone, and Nightscout goes on
    /// holding what each app sent it. Of a dose that Nightscout had before, the meal brought its carbs alone.
    /// </summary>
    [Theory]
    [MemberData(nameof(DeletesOfHiddenCarbs))]
    public async Task ADeleteOfTheCarbsOfAHiddenMeal_LeavesItsInsulin(string over, string behind, bool edited, bool withANote)
    {
        await HideTheNextMealAsync(behind);
        await UploadAsync("v1 POST", And(MealOfALoop(MongoObjectId.NewObjectId()), d => d["notes"] = withANote ? "lunch" : null));
        if (edited)
            await EditCarbsAsync(await OneV4Async(Carbs), 40);

        await DeleteAsync(over == "v4"
            ? $"/api/v4/{Carbs}/{(string)(await OneV4Async(Carbs))["id"]!}"
            : $"/api/v1/treatments/{(string)(await StoredAsync(Treatments)).Single(d => DoseOf(d).Carbs > 0)["_id"]!}");
        await AssertHeldAsync();
        await SyncAsync();
        await AssertHeldAsync();

        async Task AssertHeldAsync()
        {
            (await StoredAsync(Treatments)).Select(DoseOf).Where(dose => dose != (0, 0)).Should().Equal((2, 0));
            (await HeldAsync()).Should().Equal(behind == "app" ? [(2d, 0d), (2d, 0d)] : [(2d, 0d)]);
        }
    }

    public static IEnumerable<object[]> DeletesOfHiddenCarbs() =>
        Cross(["v1", "v4"], ["pump", "app", "pulled and pump"], [true, false], [true, false]);

    /// <summary>What a delete left in the meal's document stays in it, and what comes back goes there.</summary>
    [Theory]
    [InlineData("app", "restore")]
    [InlineData("app", "note")]
    [InlineData("app", "more carbs")]
    [InlineData("pulled and pump", "restore")]
    [InlineData("pulled and pump", "note")]
    [InlineData("pulled and pump", "more carbs")]
    [InlineData("pump", "restore")]
    [InlineData("pump", "note")]
    [InlineData("pump", "more carbs")]
    public async Task AHiddenMealThatLostItsCarbs_TakesWhatIsWrittenNext(string behind, string then)
    {
        await HideTheNextMealAsync(behind);
        await UploadAsync("v1 POST", And(MealOfALoop(MongoObjectId.NewObjectId()), d => d["notes"] = "lunch"));
        var carbs = await OneV4Async(Carbs);
        await DeleteAsync($"/api/v4/{Carbs}/{(string)carbs["id"]!}");

        if (then == "restore")
            await V4Async(HttpMethod.Post, $"{Carbs}/{(string)carbs["id"]!}/restore", new JsonObject());
        else if (then == "note")
            await EditNoteAsync("late lunch");
        else
            await CreateV4Async(Carbs, And(CarbsOf(35, Guid.Parse((string)carbs["correlationId"]!)), d => d["timestamp"] = Iso(_at.AddSeconds(7))));

        var grams = then switch { "restore" => 30, "note" => 0, _ => 35 };
        var held = await HeldAsync();
        (held.Sum(d => d.Insulin), held.Sum(d => d.Carbs)).Should().Be((behind == "app" ? 4 : 2, grams));
    }

    /// <summary>
    /// Somebody deletes the meal's document in Nightscout, and what is changed in Nocturne still gets there. The insulin
    /// comes back with it only when no other document has it.
    /// </summary>
    [Theory]
    [MemberData(nameof(ChangesOfAMealWhoseDocumentIsGone))]
    public async Task AChangeOfAHiddenMeal_ArrivesWithoutASecondDose_WhenItsDocumentIsGone(string behind, string change)
    {
        await HideTheNextMealAsync(behind);
        var others = await HeldAsync();
        await UploadAsync("v1 POST", And(MealOfALoop(MongoObjectId.NewObjectId()), d => d["notes"] = "lunch"));
        await DeleteUpstreamAsync(d => DoseOf(d).Carbs > 0);
        (await HeldAsync()).Should().Equal(others);

        if (change == "edit")
        {
            await EditCarbsAsync(await OneV4Async(Carbs), 40);
            await AssertHeldAsync(40);
            await SyncAsync();
            await EditCarbsAsync(await OneV4Async(Carbs), 50);
            await AssertHeldAsync(50);
        }
        else if (change == "note")
        {
            await EditNoteAsync("late lunch");
            await AssertHeldAsync(30);
        }
        else
        {
            await DeleteAsync(change == "v4 delete"
                ? $"/api/v4/{Carbs}/{(string)(await OneV4Async(Carbs))["id"]!}"
                : $"/api/v1/treatments/{(string)(await StoredAsync(Treatments)).Single(d => DoseOf(d).Carbs > 0)["_id"]!}");
            await AssertHeldAsync(0);
        }

        async Task AssertHeldAsync(double carbs)
        {
            var held = await HeldAsync();
            (held.Sum(d => d.Insulin), held.Sum(d => d.Carbs)).Should().Be((2, carbs));
        }
    }

    public static IEnumerable<object[]> ChangesOfAMealWhoseDocumentIsGone() =>
        Cross(["pump", "app", "pulled and pump"], ["edit", "note", "v1 delete", "v4 delete"]);

    /// <summary>
    /// The carbs have a pulled copy and the dose has none, so each half has a document of its own. That holds also when
    /// somebody deleted that of the dose in Nightscout.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEditOfTheCarbsOfAHiddenMeal_BesideAPulledCopyOfThoseCarbs_LeavesEachHalfInItsDocument(bool isThere)
    {
        await WriteUpstreamAsync(Treatments, And(Without(Uploaded(2, 30), "insulin"), d => d["eventType"] = "Carb Correction"));
        await SyncAsync();
        await ReportFromPumpAsync(2);
        await UploadAsync("v1 POST", MealOfALoop(MongoObjectId.NewObjectId()));
        (await HeldAsync()).Should().BeEquivalentTo([(0d, 30d), (2d, 0d)]);
        if (!isThere)
            await DeleteUpstreamAsync(d => DoseOf(d) == (2, 0));

        foreach (var grams in new[] { 40, 50 })
        {
            await EditCarbsAsync(await OneV4Async(Carbs), grams);
            (await HeldAsync()).Should().BeEquivalentTo([(0d, (double)grams), (2d, 0d)]);
            await SyncAsync();
            await AssertTotalAsync(2, grams);
        }
    }

    /// <summary>Two apps report the meal, and what the one that takes it back had sent leaves Nightscout.</summary>
    [Theory]
    [InlineData("pump")]
    [InlineData("pulled and pump")]
    public async Task AMealTakenBack_ThatAnotherAppReportsToo_LeavesTheOthersWhole(string behind)
    {
        await HideTheNextMealAsync(behind);
        var first = MongoObjectId.NewObjectId();
        await UploadAsync("v1 POST", FromAnotherApp(null));
        await UploadAsync("v1 POST", MealOfALoop(MongoObjectId.NewObjectId()));

        await TakeBackAsync("v1 POST", FromAnotherApp(false));
        await AssertHeldAsync(30);
        await EditCarbsAsync(await OneV4Async(Carbs), 40);
        await AssertHeldAsync(40);

        JsonObject FromAnotherApp(bool? isValid) => And(MealOfALoop(first, isValid), d =>
        {
            var at = _at.AddSeconds(3);
            (d["created_at"], d["date"], d["data_source"]) = (Iso(at), at.ToUnixTimeMilliseconds(), DataSources.AndroidAps);
        });

        async Task AssertHeldAsync(double carbs)
        {
            (double, double)[] expected = behind == "pump" ? [(2, carbs)] : [(2, 0), (0, carbs)];
            (await HeldAsync()).Should().BeEquivalentTo(expected);
        }
    }

    /// <summary>
    /// A meal is on the document that had stayed for the dose, which a pump and another app report too, the app without
    /// those carbs. Its carbs leave that document with it.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(45d)]
    public async Task CarbsTakenBack_LeaveADocumentThatStayed_WhenAnotherAppHasTheDoseWithoutThem(double? othersCarbs)
    {
        await ReportFromPumpAsync(2);
        await UploadAsync("v1 POST", And(MealOfALoop(MongoObjectId.NewObjectId()), d =>
        {
            var at = _at.AddSeconds(3);
            (d["created_at"], d["date"], d["data_source"], d["carbs"]) = (Iso(at), at.ToUnixTimeMilliseconds(), DataSources.AndroidAps, othersCarbs);
            if (othersCarbs is null)
                d["eventType"] = "Correction Bolus";
        }));
        await UploadAsync("v1 POST", Uploaded(2));
        await TakeBackAsync("v1 POST", Uploaded(2, isValid: false));
        var meal = MongoObjectId.NewObjectId();
        await UploadAsync("v1 POST", MealOfALoop(meal));

        await TakeBackAsync("v1 POST", MealOfALoop(meal, isValid: false));

        (await StoredAsync(Treatments)).Sum(d => DoseOf(d).Carbs).Should().Be(othersCarbs ?? 0);
        (await HeldAsync()).Sum(d => d.Carbs).Should().Be(othersCarbs ?? 0);
    }

    /// <summary>
    /// Somebody deletes the one document that <paramref name="which"/> picks in Nightscout. Up to 15.0.6 it does not find a
    /// document by the string _id that write-back gave it.
    /// </summary>
    private async Task DeleteUpstreamAsync(Func<JsonObject, bool> which)
    {
        var identifier = (string)(await TreatmentsUpstreamAsync()).Single(which)["identifier"]!;
        (await Nightscout.Client.DeleteAsync($"/api/v1/treatments?find[identifier][$in][]={identifier}&{AnyCreatedAt}")).EnsureSuccessStatusCode();
    }

    /// <summary>The meal goes whole, as Nightscout got it, also when another app's document has the same dose.</summary>
    [Theory]
    [InlineData("pump")]
    [InlineData("app")]
    [InlineData("pulled and pump")]
    public async Task AnEditOfTheCarbsOfAHiddenMeal_LeavesItsInsulinInItsDocument(string behind)
    {
        await HideTheNextMealAsync(behind);
        await UploadAsync("v1 POST", And(MealOfALoop(MongoObjectId.NewObjectId()), d => d["notes"] = "lunch"));
        (double, double)[] ofTheOther = behind == "pump" ? [] : [(2, 0)];
        var insulin = behind == "pulled and pump" ? 0d : 2d;
        (await HeldAsync()).Should().BeEquivalentTo([.. ofTheOther, (insulin, 30d)]);

        foreach (var grams in new[] { 40, 20 })
        {
            await EditCarbsAsync(await OneV4Async(Carbs), grams);

            await AssertHeldAsync();
            await SyncAsync();
            await AssertHeldAsync();

            async Task AssertHeldAsync()
            {
                (await HeldAsync()).Should().BeEquivalentTo([.. ofTheOther, (insulin, (double)grams)]);
                (await StoredAsync(Treatments)).Select(DoseOf).Should().BeEquivalentTo([(2d, 0d), (0d, (double)grams)]);
            }
        }

        (await TreatmentsUpstreamAsync()).Should().ContainSingle(d => (string?)d["notes"] == "lunch");
    }

    /// <summary>The carbs keep the id they were sent under with the bolus, so they stay in its document.</summary>
    [Fact]
    public async Task CarbsThatLeaveAHiddenMeal_LeaveItsInsulinInItsDocument()
    {
        await ReportFromPumpAsync(2);
        await UploadAsync("v1 POST", MealOfALoop(MongoObjectId.NewObjectId()));

        await V4Async(HttpMethod.Put, $"{Carbs}/{(string)(await OneV4Async(Carbs))["id"]!}",
            And(CarbsOf(40, Guid.CreateVersion7()), d => d["timestamp"] = Iso(_at.AddSeconds(7))));

        await AssertTotalAsync(2, 40);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEditOfTheNoteOfAHiddenDose_LeavesItsInsulinInItsDocument(bool withCarbs)
    {
        await ReportFromPumpAsync(2);
        await UploadAsync("v1 POST", And(MealOfALoop(MongoObjectId.NewObjectId()), d =>
        {
            d["notes"] = "lunch";
            if (!withCarbs)
            {
                d["eventType"] = "Correction Bolus";
                d.Remove("carbs");
            }
        }));
        await EditNoteAsync("late lunch");

        await AssertTotalAsync(2, withCarbs ? 30 : 0);
        (await TreatmentsUpstreamAsync()).Should().ContainSingle(d => (string?)d["notes"] == "late lunch");
    }

    /// <summary>Reads serve the added carbs with the meal's bolus when they are the larger ones, and Nightscout holds them apart.</summary>
    [Theory]
    [InlineData("pump", 50, true)]
    [InlineData("pump", 50, false)]
    [InlineData("pump", 5, true)]
    [InlineData("pump", 5, false)]
    [InlineData("none", 50, true)]
    [InlineData("none", 50, false)]
    [InlineData("app", 50, true)]
    [InlineData("app", 50, false)]
    public async Task AnEditBesideCarbsAddedToAMeal_TakesThePlaceOfNeither(string behind, double added, bool editsTheMeals)
    {
        if (behind != "none")
            await HideTheNextMealAsync(behind);
        await UploadAsync("v1 POST", MealOfALoop(MongoObjectId.NewObjectId()));
        var meal = await OneV4Async(Carbs);
        var other = await CreateV4Async(Carbs, And(CarbsOf(added, Guid.Parse((string)meal["correlationId"]!)), d => d["timestamp"] = Iso(_at.AddSeconds(20))));
        (double, double)[] ofTheOther = behind == "app" ? [(2, 0)] : [];
        (await HeldAsync()).Should().BeEquivalentTo([.. ofTheOther, (2d, 30d), (0d, added)]);

        if (editsTheMeals)
            await EditCarbsAsync(meal, 40);
        else
            await V4Async(HttpMethod.Put, $"{Carbs}/{other}", And(CarbsOf(added + 1, Guid.Parse((string)meal["correlationId"]!)), d => d["timestamp"] = Iso(_at.AddSeconds(20))));

        (double, double)[] expected = [.. ofTheOther, (2, editsTheMeals ? 40 : 30), (0, editsTheMeals ? added : added + 1)];
        (await HeldAsync()).Should().BeEquivalentTo(expected);
        await SyncAsync();
        (await HeldAsync()).Should().BeEquivalentTo(expected);

        await DeleteAsync($"/api/v4/{Carbs}/{other}");
        (await HeldAsync()).Should().BeEquivalentTo([.. ofTheOther, (2d, editsTheMeals ? 40d : 30d)]);
    }

    /// <summary>The meal's document is another app's, which Nocturne pulled, and an edit is the first that Nocturne writes there.</summary>
    [Fact]
    public async Task AnEditOfTheCarbsOfAPulledMealBehindAPumpsDose_LeavesItsInsulinInItsDocument()
    {
        await ReportFromPumpAsync(2);
        await WriteUpstreamAsync(Treatments, MealOfALoop(MongoObjectId.NewObjectId()));
        await SyncAsync();

        await EditCarbsAsync(await OneV4Async(Carbs), 40);

        await AssertTotalAsync(2, 40);
        (await HeldAsync()).Should().Equal((2, 40));
    }

    /// <summary>
    /// The app sends the meal to both sites. The edit goes onto the document it sent to Nightscout, beside which Nightscout
    /// has the one Nocturne sent, if it did.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEditOfTheCarbsOfAMealSentToBothSites_LeavesItsInsulinInItsDocument(bool sentByNocturne)
    {
        // Up to 15.0.6 Nightscout refuses a second document of that time and type under another _id.
        if (IsOldest && sentByNocturne)
            return;

        await ReportFromPumpAsync(2);
        var meal = MealOfALoop(MongoObjectId.NewObjectId());
        await SetWriteBackAsync(sentByNocturne);
        await UploadAsync("v1 POST", meal);
        await SetWriteBackAsync(true);
        var id = MongoObjectId.NewObjectId();
        await WriteUpstreamAsync(Treatments, And(Without(meal, "identifier"), d => d["_id"] = id));
        await SyncAsync();
        var held = await HeldAsync();
        held.Distinct().Should().Equal((2, 30));

        await EditCarbsAsync(await OneV4Async(Carbs), 40);

        (await HeldAsync()).Should().BeEquivalentTo([.. held.Skip(1), (2d, 40d)]);
    }

    /// <summary>Another copy of the dose is stored first, which reads serve in place of the one of the next meal.</summary>
    private async Task HideTheNextMealAsync(string behind)
    {
        if (behind == "app")
            await UploadAsync("v1 POST", Uploaded(2));
        if (behind == "pulled and pump")
        {
            await WriteUpstreamAsync(Treatments, Uploaded(2));
            await SyncAsync();
        }

        if (behind != "app")
            await ReportFromPumpAsync(2);
    }

    private async Task EditNoteAsync(string text) => await V4Async(
        HttpMethod.Put, $"observations/notes/{(string)(await OneV4Async("observations/notes"))["id"]!}",
        V4(d => (d["text"], d["timestamp"]) = (text, Iso(_at.AddSeconds(7)))));

    /// <summary>
    /// A third app reports the dose too, in a document of its own. The meal's carbs are on the first app's document, which
    /// that app writes over, or which is the last to hold them when the meal is taken back.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheCarbsOfAMealOnADocumentThatStayed_AreHeldAsLongAsTheyAreStored_BesideAThirdAppsDose(bool sentAgain)
    {
        await UploadAsync("v1 POST", Uploaded(2));
        await UploadAsync("v1 POST", And(MealOfALoop(MongoObjectId.NewObjectId()), d =>
        {
            var at = _at.AddSeconds(3);
            (d["created_at"], d["date"], d["eventType"], d["data_source"]) = (Iso(at), at.ToUnixTimeMilliseconds(), "Correction Bolus", DataSources.AndroidAps);
            d.Remove("carbs");
        }));
        await TakeBackAsync("v1 POST", Uploaded(2, isValid: false));
        var id = MongoObjectId.NewObjectId();
        await UploadAsync("v1 POST", MealOfALoop(id));
        (await HeldAsync()).Sum(d => d.Carbs).Should().Be(30);

        if (sentAgain)
        {
            await UploadAsync("v1 POST", Uploaded(2));
            (await HeldAsync()).Sum(d => d.Carbs).Should().Be(30);
        }

        await TakeBackAsync("v1 POST", MealOfALoop(id, isValid: false));
        (await StoredAsync(Treatments)).Sum(d => DoseOf(d).Carbs).Should().Be(0);
        var held = await HeldAsync();
        held.Sum(d => d.Carbs).Should().Be(0);
        // Nightscout holds what each of two apps sent it.
        held.Sum(d => d.Insulin).Should().Be(sentAgain ? 4 : 2);
    }

    private async Task AssertTotalAsync(double insulin, double carbs)
    {
        var (held, served) = (await HeldAsync(), (await StoredAsync(Treatments)).Select(DoseOf).ToList());
        (served.Sum(d => d.Insulin), served.Sum(d => d.Carbs)).Should().Be((insulin, carbs));
        (held.Sum(d => d.Insulin), held.Sum(d => d.Carbs)).Should().Be((insulin, carbs));
    }
}

[Collection(ApiIntegrationShards.Twelve)]
public sealed class WriteBackUploadedTreatmentsPinnedNightscoutIntegrationTests(
    ApiIntegrationTestFixture fixture, PinnedWriteBackFingerprintNightscout nightscout, ITestOutputHelper output)
    : WriteBackUploadedTreatmentsNightscoutIntegrationTests<PinnedWriteBackFingerprintNightscout>(fixture, nightscout, output);

[Collection(ApiIntegrationShards.Thirteen)]
public sealed class WriteBackUploadedTreatmentsOldestNightscoutIntegrationTests(
    ApiIntegrationTestFixture fixture, OldestWriteBackNightscout nightscout, ITestOutputHelper output)
    : WriteBackUploadedTreatmentsNightscoutIntegrationTests<OldestWriteBackNightscout>(fixture, nightscout, output);
