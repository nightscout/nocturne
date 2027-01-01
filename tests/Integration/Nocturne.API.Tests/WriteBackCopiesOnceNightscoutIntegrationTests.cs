using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// An app sends a dose to Nightscout, and the same dose reaches Nocturne another way. Nightscout counts it once, as
/// Nocturne does, and loses none of it.
/// </summary>
public abstract partial class WriteBackTreatmentsNightscoutIntegrationTests<TNightscout>
{
    private readonly string _pulledId = MongoObjectId.NewObjectId();

    /// <summary>The dose as the app wrote it at Nightscout.</summary>
    private JsonObject HeldThere(double? insulin, double? carbs) => And(Dated(_at), d =>
    {
        d["_id"] = _pulledId;
        d["eventType"] = (insulin, carbs) switch
        {
            (null, _) => "Carb Correction",
            (_, null) => "Correction Bolus",
            _ => "Meal Bolus",
        };
        if (insulin is not null)
            d["insulin"] = insulin;
        if (carbs is not null)
            d["carbs"] = carbs;
        d["notes"] = "written there";
    });

    private async Task PullAsync(double? insulin, double? carbs)
    {
        await WriteUpstreamAsync(Treatments, HeldThere(insulin, carbs));
        await SyncAsync();
    }

    /// <summary>The dose as it reaches Nocturne, <paramref name="seconds"/> after the other.</summary>
    private async Task SendHereAsync(string over, double? insulin, double? carbs, int seconds)
    {
        var at = _at.AddSeconds(seconds);
        if (over != "v4")
        {
            await UploadAsync(over, SentHere(insulin, carbs, at));
            return;
        }

        var group = Guid.CreateVersion7();
        if (insulin is { } units)
            await CreateV4Async(Boluses, And(BolusOf(units, group), d => d["timestamp"] = Iso(at)));
        if (carbs is { } grams)
            await CreateV4Async(Carbs, And(CarbsOf(grams, group), d => d["timestamp"] = Iso(at)));
    }

    private JsonObject SentHere(double? insulin, double? carbs, DateTimeOffset at) => And(HeldThere(insulin, carbs), d =>
    {
        (d["_id"], d["identifier"]) = (_uploadId, _uploadId);
        (d["created_at"], d["date"]) = (Iso(at), at.ToUnixTimeMilliseconds());
        (d["app"], d["enteredBy"], d["data_source"]) = ("Loop", "loop://phone", DataSources.Loop);
        d.Remove("notes");
    });

    public static IEnumerable<object[]> DosesNightscoutHolds() =>
        Cross(["v1 POST", "v1 PUT", "v3 POST", "v4"], [(2d, (double?)null), (2d, (double?)24d)], [0, 20]);

    [Theory]
    [MemberData(nameof(DosesNightscoutHolds))]
    public async Task ADoseThatNightscoutHolds_IsNotSent_AndItsEditGoesOntoThatDocument(string over, (double, double?) dose, int seconds)
    {
        var (insulin, carbs) = dose;
        await PullAsync(insulin, carbs);

        await SendHereAsync(over, insulin, carbs, seconds);

        _upstream.Writes.Should().BeEmpty();
        await AssertTotalAsync(2, carbs ?? 0);

        await EditServedAsync("v1", "insulin", 3);

        await AssertTotalAsync(3, carbs ?? 0);
        var document = await TreatmentUpstreamAsync();
        ((string?)document["_id"], (string?)document["notes"]).Should().Be((_pulledId, "written there"));
        await AssertPullsBackAsEchoAsync();
    }

    [Theory]
    [InlineData("v1 POST")]
    [InlineData("v4")]
    public async Task ADoseMinutesAfterTheOneNightscoutHolds_IsSent(string over)
    {
        await PullAsync(2, null);

        await SendHereAsync(over, 2, null, 8 * 60);

        await AssertTotalAsync(4, 0);
    }

    /// <summary>Of the meal, Nightscout holds the bolus or the carbs alone.</summary>
    [Theory]
    [InlineData("v1 POST", true)]
    [InlineData("v1 POST", false)]
    [InlineData("v4", true)]
    [InlineData("v4", false)]
    public async Task AMealOfWhichNightscoutHoldsOneHalf_BringsTheOther(string over, bool holdsTheBolus)
    {
        await PullAsync(holdsTheBolus ? 2 : null, holdsTheBolus ? null : 24);

        await SendHereAsync(over, 2, 24, 7);

        await AssertTotalAsync(2, 24);
        await SyncAsync();
        await AssertTotalAsync(2, 24);
    }

    /// <summary>The document holds more than what is sent here.</summary>
    [Theory]
    [InlineData("v1 POST", true)]
    [InlineData("v1 POST", false)]
    [InlineData("v4", true)]
    [InlineData("v4", false)]
    public async Task HalfOfAMealThatNightscoutHolds_LeavesTheOtherThere(string over, bool isTheBolus)
    {
        await PullAsync(2, 24);

        await SendHereAsync(over, isTheBolus ? 2 : null, isTheBolus ? null : 24, 7);

        _upstream.Writes.Should().BeEmpty();
        await AssertTotalAsync(2, 24);

        await EditServedAsync("v1", isTheBolus ? "insulin" : "carbs", isTheBolus ? 3 : 30);

        await AssertTotalAsync(isTheBolus ? 3 : 2, isTheBolus ? 24 : 30);
    }

    [Theory]
    [InlineData("v1 POST", null)]
    [InlineData("v1 POST", 24d)]
    [InlineData("v4", null)]
    [InlineData("v4", 24d)]
    public async Task ADoseWhoseDocumentIsGone_IsSent(string over, double? carbs)
    {
        await PullAsync(2, carbs);
        (await Nightscout.Client.DeleteAsync($"/api/v1/treatments/{_pulledId}")).EnsureSuccessStatusCode();
        (await HeldAsync()).Should().BeEmpty();

        await SendHereAsync(over, 2, carbs, 7);

        await AssertTotalAsync(2, carbs ?? 0);
    }

    /// <summary>Somebody gave the document another amount, which Nocturne has not pulled.</summary>
    [Fact]
    public async Task ADoseWhoseDocumentHoldsAnotherAmount_IsSent()
    {
        await PullAsync(2, null);
        await SendAsync(Nightscout.Client, HttpMethod.Put, "/api/v1/treatments", And(HeldThere(0.5, null), _ => { }));

        await SendHereAsync("v1 POST", 2, null, 7);

        (await HeldAsync()).Should().BeEquivalentTo([(0.5, 0d), (2d, 0d)]);
    }

    [Theory]
    [InlineData("v1 POST")]
    [InlineData("v3 POST")]
    public async Task ADoseSentTwice_ThatNightscoutHolds_StaysThereOnce(string over)
    {
        await PullAsync(2, 24);

        await SendHereAsync(over, 2, 24, 7);
        await SendHereAsync(over, 2, 24, 7);

        await AssertTotalAsync(2, 24);
        (await HeldAsync()).Should().ContainSingle();
    }

    /// <summary>Nightscout refuses the write of the carbs its document lacks, and takes them with the next edit.</summary>
    [Theory]
    [InlineData("v1 POST")]
    [InlineData("v4")]
    public async Task AMealWhoseWriteNightscoutRefused_LosesNoInsulin_AndTheNextEditBringsTheRest(string over)
    {
        await PullAsync(2, null);
        _upstream.Refuses = _ => true;

        await SendHereAsync(over, 2, 24, 7);
        (await HeldAsync()).Should().Equal((2, 0));
        _upstream.Refuses = null;

        await EditCarbsAsync(await OneV4Async(Carbs), 30);
        await AssertTotalAsync(2, 30);
    }

    /// <summary>A pump connector, whose records are not sent, stored the dose first.</summary>
    [Theory]
    [InlineData("v1 POST", null)]
    [InlineData("v1 POST", 30d)]
    [InlineData("v4", null)]
    [InlineData("v4", 30d)]
    public async Task ADoseOnlyAPumpReports_IsSentOnce(string over, double? carbs)
    {
        await ReportFromPumpAsync(2);

        await SendHereAsync(over, 2, carbs, 7);

        await AssertTotalAsync(2, carbs ?? 0);
        (await HeldAsync()).Should().Equal((2, carbs ?? 0));
        await SyncAsync();
        (await HeldAsync()).Should().Equal((2, carbs ?? 0));
        await AssertTotalAsync(2, carbs ?? 0);
    }
}
