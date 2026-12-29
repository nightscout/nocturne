using System.Text.Json.Nodes;
using FluentAssertions;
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
            await V4Async(HttpMethod.Put, $"{Boluses}/{await BolusIdAsync("pump-copy")}", BolusOf(3));
        (await HeldAsync()).Should().Equal((3, 0));

        await UploadAsync(over, Uploaded(2));
        await AssertNightscoutHoldsWhatIsStoredAsync((3, 0), (2, 0));

        await V4Async(HttpMethod.Put, $"{Boluses}/{await BolusIdAsync("pump-copy")}", BolusOf(4));
        await AssertNightscoutHoldsWhatIsStoredAsync((4, 0), (2, 0));

        await UploadAsync("v1 POST", Uploaded(2, isValid: false));
        await AssertNightscoutHoldsWhatIsStoredAsync((4, 0));
    }

    /// <summary>The app sends another amount, which is another dose. The pump's, that nobody edited, is as little sent as any of a connector.</summary>
    [Fact]
    public async Task ADoseSentAgainWithAnotherAmount_TakesItsDocumentBack()
    {
        await LeaveADocumentForThePumpAsync();

        await UploadAsync("v1 POST", Uploaded(5));

        (await StoredAsync(Treatments)).Select(DoseOf).Should().BeEquivalentTo([(2d, 0d), (5d, 0d)]);
        (await HeldAsync()).Should().Equal((5, 0));
    }

    [Fact]
    public async Task ADoseSentAgainAsItWas_IsInNightscoutOnce()
    {
        await LeaveADocumentForThePumpAsync();

        await UploadAsync("v1 POST", Uploaded(2));

        await AssertNightscoutHoldsWhatIsStoredAsync((2, 0));
    }

    /// <summary>A meal with the dose of the document that stayed, from the app that took it back or from another.</summary>
    private JsonObject MealUnderANewId(string id, bool sameApp, bool? isValid = null) => And(Uploaded(2, 30, isValid), d =>
    {
        (d["_id"], d["identifier"]) = (id, id);
        if (sameApp)
            return;
        var at = _at.AddSeconds(7);
        (d["app"], d["enteredBy"], d["created_at"], d["date"]) = ("third-app", "third-app", Iso(at), at.ToUnixTimeMilliseconds());
    });

    [Theory]
    [InlineData("v1 POST", true)]
    [InlineData("v1 PUT", true)]
    [InlineData("socket", true)]
    [InlineData("v1 POST", false)]
    public async Task AMealWrittenOntoADocumentThatStayed_TakesItsCarbsOutWhenItIsTakenBack(string over, bool sameApp)
    {
        await LeaveADocumentForThePumpAsync();
        var id = MongoObjectId.NewObjectId();
        await UploadAsync("v1 POST", MealUnderANewId(id, sameApp));
        await AssertNightscoutHoldsWhatIsStoredAsync((2, 30));

        await TakeBackAsync(over, MealUnderANewId(id, sameApp, isValid: false));

        await AssertNightscoutHoldsWhatIsStoredAsync((2, 0));
    }

    /// <summary>The meal takes the document that stayed with it when the app sends the dose of that document again.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADoseSentAgain_LeavesTheCarbsOfTheMealWrittenOntoItsDocument(bool sameApp)
    {
        await LeaveADocumentForThePumpAsync();
        await UploadAsync("v1 POST", MealUnderANewId(MongoObjectId.NewObjectId(), sameApp));

        await UploadAsync("v1 POST", Uploaded(2));

        await AssertNightscoutHoldsWhatIsStoredAsync((2, 30));
    }
}
