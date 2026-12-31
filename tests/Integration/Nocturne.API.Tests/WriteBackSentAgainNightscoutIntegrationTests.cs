using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// An app took back a dose that a pump still reports, so its document stayed for the pump's dose, and the app writes there
/// again.
/// </summary>
public abstract partial class WriteBackTreatmentsNightscoutIntegrationTests<TNightscout>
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
    /// another app, which has a document of its own.
    /// </summary>
    [Theory]
    [InlineData("v1", true)]
    [InlineData("v4", true)]
    [InlineData("v1", false)]
    [InlineData("v4", false)]
    public async Task ADeleteOfTheCarbsOfAHiddenMeal_LeavesItsInsulinOnce(string over, bool behindAPump)
    {
        if (behindAPump)
            await ReportFromPumpAsync(2);
        else
            await UploadAsync("v1 POST", Uploaded(2));
        await UploadAsync("v1 POST", And(MealOfALoop(MongoObjectId.NewObjectId()), d => d["notes"] = "lunch"));
        // Nightscout holds what each of two apps sent it.
        (await HeldAsync()).Sum(d => d.Insulin).Should().Be(behindAPump ? 2 : 4);
        await EditCarbsAsync(await OneV4Async(Carbs), 40);

        await DeleteAsync(over == "v4"
            ? $"/api/v4/{Carbs}/{(string)(await OneV4Async(Carbs))["id"]!}"
            : $"/api/v1/treatments/{(string)(await StoredAsync(Treatments)).Single(d => DoseOf(d).Carbs > 0)["_id"]!}");

        await AssertTotalAsync(2, 0);
    }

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
