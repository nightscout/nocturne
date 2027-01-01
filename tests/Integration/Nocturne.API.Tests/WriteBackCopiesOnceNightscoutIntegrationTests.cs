using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// An app sends a dose to Nightscout, and the same dose reaches Nocturne another way. Nightscout counts it once, as
/// Nocturne does, and loses none of it.
/// </summary>
public abstract partial class WriteBackTreatmentsNightscoutIntegrationTests<TNightscout>
{
    /// <summary>The dose as the app wrote it at Nightscout.</summary>
    private JsonObject HeldThere(double? insulin, double? carbs) => And(Dated(_at), d =>
    {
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

    /// <returns>The <c>_id</c> Nightscout gave it.</returns>
    private async Task<string> PullAsync(double? insulin, double? carbs)
    {
        await WriteUpstreamAsync(Treatments, HeldThere(insulin, carbs));
        await SyncAsync();
        return (string)(await TreatmentUpstreamAsync())["_id"]!;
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

    /// <summary>Changes one amount of the treatment v1 serves it in, beside which the note of a hidden copy is one of its own.</summary>
    private async Task EditDoseAsync(string field, double value)
    {
        var served = (await StoredAsync(Treatments)).Should().ContainSingle(d => Number(d, field) > 0).Subject;
        served[field] = value;
        await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", served);
    }

    public static IEnumerable<object[]> DosesNightscoutHolds() =>
        Cross(["v1 POST", "v1 PUT", "v3 POST", "v4"], [(2d, (double?)null), (2d, (double?)24d)], [0, 20]);

    [Theory]
    [MemberData(nameof(DosesNightscoutHolds))]
    public async Task ADoseThatNightscoutHolds_IsNotSent_AndItsEditGoesOntoThatDocument(string over, (double, double?) dose, int seconds)
    {
        var (insulin, carbs) = dose;
        var pulled = await PullAsync(insulin, carbs);

        await SendHereAsync(over, insulin, carbs, seconds);

        _upstream.Writes.Should().BeEmpty();
        await AssertTotalAsync(2, carbs ?? 0);

        await EditDoseAsync("insulin", 3);

        await AssertTotalAsync(3, carbs ?? 0);
        var document = await TreatmentUpstreamAsync();
        ((string?)document["_id"], (string?)document["notes"]).Should().Be((pulled, "written there"));
        await AssertPullsBackAsEchoAsync();
    }

    /// <summary>Up to 15.0.6 Nightscout keeps the id an app gives as a string, which it finds another way.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task AnEditOfADoseHeldUnderAnIdItsAppGave_GoesOntoThatDocument(int seconds)
    {
        var id = MongoObjectId.NewObjectId();
        await WriteUpstreamAsync(Treatments, And(HeldThere(2, 24), d => d["_id"] = id));
        await SyncAsync();
        await SendHereAsync("v1 POST", 2, 24, seconds);

        await EditDoseAsync("insulin", 3);

        await AssertTotalAsync(3, 24);
        var document = await TreatmentUpstreamAsync();
        ((string?)document["_id"], (string?)document["notes"]).Should().Be((id, "written there"));
    }

    /// <summary>Nocturne counts it as a second dose, unless two apps that name themselves report the one amount minutes apart.</summary>
    [Theory]
    [InlineData(null, 4)]
    [InlineData(DataSources.Loop, 2)]
    public async Task ADoseMinutesAfterTheOneNightscoutHolds_IsSentWhenItIsASecondOne(string? source, double insulin)
    {
        await PullAsync(2, null);

        await UploadAsync("v1 POST", And(SentHere(2, null, _at.AddMinutes(8)), d =>
        {
            if (source is null)
                d.Remove("data_source");
        }));

        await AssertTotalAsync(insulin, 0);
    }

    [Fact]
    public async Task ADoseEnteredMinutesAfterTheOneNightscoutHolds_IsSent()
    {
        await PullAsync(2, null);

        await SendHereAsync("v4", 2, null, 8 * 60);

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

    /// <summary>The bolus stays in the other app's document and the carbs in Nocturne's, whatever changes either.</summary>
    /// <param name="sentBefore">Whether Nocturne sent the meal whole, before it knew of the other document.</param>
    [Theory]
    [InlineData("v1 POST", false)]
    [InlineData("v1 POST", true)]
    [InlineData("v4", false)]
    [InlineData("v4", true)]
    public async Task EachChangeOfAMealWhoseBolusNightscoutHolds_ArrivesThere(string over, bool sentBefore)
    {
        if (sentBefore)
            await SendHereAsync(over, 2, 24, 7);
        await WriteUpstreamAsync(Treatments, HeldThere(2, null));
        await SyncAsync();
        if (!sentBefore)
            await SendHereAsync(over, 2, 24, 7);

        await EditDoseAsync("carbs", 40);
        await AssertTotalAsync(2, 40);
        await EditDoseAsync("insulin", 3);
        await AssertTotalAsync(3, 40);
        await EditDoseAsync("carbs", 50);
        await AssertTotalAsync(3, 50);
        await SyncAsync();
        await AssertTotalAsync(3, 50);

        await DeleteAsync($"/api/v4/{Carbs}/{(string)(await OneV4Async(Carbs))["id"]!}");
        await AssertTotalAsync(3, 0);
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

        await EditDoseAsync(isTheBolus ? "insulin" : "carbs", isTheBolus ? 3 : 30);

        await AssertTotalAsync(isTheBolus ? 3 : 2, isTheBolus ? 24 : 30);
    }

    /// <summary>The document holds the bolus with other carbs.</summary>
    [Theory]
    [InlineData("v1 POST")]
    [InlineData("v4")]
    public async Task AMealWhoseBolusNightscoutHoldsWithOtherCarbs_LeavesThoseThere(string over)
    {
        await PullAsync(2, 24);

        await SendHereAsync(over, 2, 40, 7);

        await AssertTotalAsync(2, 64);

        await EditDoseAsync("insulin", 3);
        await AssertTotalAsync(3, 64);
    }

    /// <summary>Another app logged the carbs alone, and somebody corrects them here.</summary>
    [Theory]
    [InlineData("v1 POST")]
    [InlineData("v4")]
    public async Task AChangedAmountOfCarbsAnotherDocumentHolds_ReachesIt(string over)
    {
        await PullAsync(null, 24);
        await SendHereAsync(over, 2, 24, 7);
        await AssertTotalAsync(2, 24);

        await EditDoseAsync("carbs", 40);

        await AssertTotalAsync(2, 40);
        await SyncAsync();
        await AssertTotalAsync(2, 40);
    }

    [Fact]
    public async Task AMealWithAPreBolus_LeavesItsCarbsToTheDocumentThatHoldsThem()
    {
        await WriteUpstreamAsync(Treatments, And(HeldThere(null, 24), d => d["created_at"] = Iso(_at.AddMinutes(15))));
        await SyncAsync();

        await UploadAsync("v1 POST", And(SentHere(2, 24, _at), d => d["preBolus"] = 15));

        await AssertTotalAsync(2, 24);
    }

    [Theory]
    [MemberData(nameof(DeletedDocuments))]
    public async Task ADoseWhoseDocumentIsGone_IsSent(string over, double? insulin, double? carbs, bool overV3, bool fromThePumpToo)
    {
        var pulled = await PullAsync(insulin, carbs);
        if (fromThePumpToo)
            await ReportFromPumpAsync(2);
        if (overV3)
            await SendAsync(Nightscout.Client, HttpMethod.Put, "/api/v1/treatments", And(HeldThere(insulin, carbs), d => (d["_id"], d["isValid"]) = (pulled, false)));
        else
            (await Nightscout.Client.DeleteAsync($"/api/v1/treatments/{pulled}")).EnsureSuccessStatusCode();

        await SendHereAsync(over, insulin, carbs, 7);

        (await TreatmentsUpstreamAsync()).Where(d => (bool?)d["isValid"] != false).Select(DoseOf).Should().Equal((insulin ?? 0, carbs ?? 0));
    }

    public static IEnumerable<object?[]> DeletedDocuments() =>
    [
        .. Cross(["v1 POST", "v4"], [2d], [null!, 24d], [true, false], [true, false]),
        .. Cross(["v1 POST", "v4"], [null!], [24d], [true, false], [false]),
    ];

    /// <summary>A connector that is not sent reports the same carbs.</summary>
    [Fact]
    public async Task CarbsOfAnAppThatAConnectorReportsToo_AreSent()
    {
        await WithTenantScopeAsync(services => services.GetRequiredService<ICarbIntakeRepository>().CreateAsync(
            new CarbIntake { Timestamp = _at.UtcDateTime.AddSeconds(5), Carbs = 24, LegacyId = "pump-carbs", DataSource = Pump, Device = Pump },
            WriteOrigin.Live));

        await SendHereAsync("v1 POST", null, 24, 7);

        await AssertTotalAsync(0, 24);
    }

    /// <summary>The app sends a meal with a pre-bolus time to both sites, which Nightscout splits into two documents.</summary>
    [Fact]
    public async Task AMealWithAPreBolusSentToBothSites_KeepsItsCarbsWhenItsInsulinIsEdited()
    {
        await WriteUpstreamAsync(Treatments, And(Without(HeldThere(2, 24), "enteredBy"), d => d["preBolus"] = 15));
        await SyncAsync();
        await UploadAsync("v1 POST", And(SentHere(2, 24, _at), d => d["preBolus"] = 15));
        _upstream.Writes.Should().BeEmpty();

        await EditDoseAsync("insulin", 3);

        await AssertTotalAsync(3, 24);
    }

    /// <summary>The person enters more carbs of the same meal minutes later, which are as many as the document has.</summary>
    [Fact]
    public async Task EqualCarbsEnteredMinutesAfterThoseNightscoutHolds_AreSent()
    {
        await PullAsync(2, 24);
        var group = Guid.CreateVersion7();
        await CreateV4Async(Boluses, And(BolusOf(2, group), d => d["timestamp"] = Iso(_at.AddSeconds(7))));

        await CreateV4Async(Carbs, And(CarbsOf(24, group), d => d["timestamp"] = Iso(_at.AddMinutes(5))));

        await AssertTotalAsync(2, 48);
    }

    /// <summary>The edit would leave the carbs alone in the meal's own document, and Nightscout refuses it once.</summary>
    [Fact]
    public async Task ARefusedEditOfAMealWhoseBolusNightscoutHolds_LosesNoCarbs()
    {
        await SendHereAsync("v1 POST", 2, 24, 7);
        await WriteUpstreamAsync(Treatments, HeldThere(2, null));
        await SyncAsync();
        var refused = false;
        _upstream.Refuses = write => write.Method != "DELETE" && !refused && (refused = true);

        await EditDoseAsync("carbs", 40);

        refused.Should().BeTrue();
        (await HeldAsync()).Sum(d => d.Carbs).Should().Be(24);

        await EditDoseAsync("carbs", 50);
        await AssertTotalAsync(2, 50);
    }

    /// <summary>The carbs were edited over v1 before they had a bolus, which gives them the id of their own document.</summary>
    [Fact]
    public async Task ABolusNightscoutHolds_AddedToCarbsOfThisSite_LeavesThemInTheirDocument()
    {
        await PullAsync(2, null);
        var group = Guid.CreateVersion7();
        await CreateV4Async(Carbs, And(CarbsOf(24, group), d => d["timestamp"] = Iso(_at.AddSeconds(7))));
        await EditDoseAsync("carbs", 30);

        await CreateV4Async(Boluses, And(BolusOf(2, group), d => d["timestamp"] = Iso(_at.AddSeconds(7))));
        await AssertTotalAsync(2, 30);

        await EditDoseAsync("carbs", 40);
        await AssertTotalAsync(2, 40);
        await EditDoseAsync("insulin", 3);
        await AssertTotalAsync(3, 40);
    }

    /// <summary>Nightscout refuses the edit that moves the document, which up to 15.0.6 is removed first.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(15)]
    public async Task ARefusedEditOfADoseHeldUnderAnIdItsAppGave_LeavesItThere(int? preBolus)
    {
        await WriteUpstreamAsync(Treatments, And(Without(HeldThere(2, 24), "enteredBy"), d => (d["_id"], d["preBolus"]) = (MongoObjectId.NewObjectId(), preBolus)));
        await SyncAsync();
        await UploadAsync("v1 POST", And(SentHere(2, 24, _at.AddSeconds(20)), d => d["preBolus"] = preBolus));
        var refused = false;
        _upstream.Refuses = write => write.Method != "DELETE" && !refused && (refused = true);

        await EditDoseAsync("insulin", 3);

        refused.Should().BeTrue();
        var held = await HeldAsync();
        (held.Sum(d => d.Insulin), held.Sum(d => d.Carbs)).Should().Be((2, 24));
    }

    /// <summary>Somebody gave the document another amount, which Nocturne has not pulled.</summary>
    [Fact]
    public async Task ADoseWhoseDocumentHoldsAnotherAmount_IsSent()
    {
        var pulled = await PullAsync(2, null);
        await SendAsync(Nightscout.Client, HttpMethod.Put, "/api/v1/treatments", And(HeldThere(0.5, null), d => d["_id"] = pulled));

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

    /// <summary>Reads go on showing the pump's amount after an edit of the hidden copy.</summary>
    [Theory]
    [InlineData("edit", 2)]
    [InlineData("delete", 0)]
    public async Task ADoseSentBesideAPumps_FollowsItsChange(string change, double left)
    {
        await ReportFromPumpAsync(2);
        var id = await CreateV4Async(Boluses, And(BolusOf(2), d => d["timestamp"] = Iso(_at.AddSeconds(7))));
        (await HeldAsync()).Should().Equal((2, 0));

        if (change == "edit")
            await V4Async(HttpMethod.Put, $"{Boluses}/{id}", And(BolusOf(3), d => d["timestamp"] = Iso(_at.AddSeconds(7))));
        else
            await DeleteAsync($"/api/v4/{Boluses}/{id}");

        await AssertTotalAsync(left, 0);
    }

    /// <summary>Changes the one bolus or carb intake the person entered or the app sent, over v4.</summary>
    private async Task EditRowAsync(string route, string legacyId, string field, double value)
    {
        var rows = JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v4/{route}"))!["data"]!.AsArray();
        var row = rows.Single(r => legacyId.Length == 0 ? (string?)r!["dataSource"] != DataSources.NightscoutConnector : (string?)r!["legacyId"] == legacyId)!
            .DeepClone().AsObject();
        row[field] = value;
        await V4Async(HttpMethod.Put, $"{route}/{(string)row["id"]!}", row);
    }

    /// <summary>
    /// Nocturne sent the dose before it pulled the other app's document of it. An edit goes onto that one, and the
    /// document of the dose goes with it.
    /// </summary>
    [Theory]
    [MemberData(nameof(EditsOfADoseHeldTwice))]
    public async Task AnEditOfADoseThatNightscoutHoldsTwice_LeavesItThereOnce(string over, double? carbs, string edit)
    {
        await SendHereAsync(over, 2, carbs, 7);
        await WriteUpstreamAsync(Treatments, HeldThere(2, null));
        await SyncAsync();
        var (insulin, grams) = (2d, carbs ?? 0);

        switch (edit)
        {
            case "insulin over v1":
                await EditDoseAsync("insulin", insulin = 3);
                break;
            case "insulin over v4":
                await EditRowAsync(Boluses, await IdOfTheSentBolusAsync(), "insulin", insulin = 3);
                break;
            case "carbs over v1":
                await EditDoseAsync("carbs", grams = 40);
                break;
            case "carbs over v4":
                await EditRowAsync(Carbs, "", "carbs", grams = 40);
                break;
            default:
                await DeleteAsync($"/api/v4/{Carbs}/{(string)(await OneV4Async(Carbs))["id"]!}");
                grams = 0;
                break;
        }

        await AssertTotalAsync(insulin, grams);
        await SyncAsync();
        await AssertTotalAsync(insulin, grams);
    }

    [Theory]
    [InlineData("v1 POST", "v1")]
    [InlineData("v1 POST", "v4")]
    [InlineData("v4", "v1")]
    [InlineData("v4", "v4")]
    public async Task AnEditOfCarbsAloneThatNightscoutHoldsTwice_LeavesThemThereOnce(string over, string editedOver)
    {
        await SendHereAsync(over, null, 24, 7);
        await WriteUpstreamAsync(Treatments, HeldThere(null, 24));
        await SyncAsync();

        foreach (var grams in new[] { 40, 50 })
        {
            if (editedOver == "v1")
                await EditDoseAsync("carbs", grams);
            else
                await EditRowAsync(Carbs, "", "carbs", grams);
            await AssertTotalAsync(0, grams);
        }
    }

    private async Task<string> IdOfTheSentBolusAsync()
    {
        var rows = JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v4/{Boluses}"))!["data"]!.AsArray();
        return (string?)rows.Single(r => (string?)r!["dataSource"] != DataSources.NightscoutConnector)!["legacyId"] ?? "";
    }

    public static IEnumerable<object[]> EditsOfADoseHeldTwice() =>
    [
        .. Cross(["v1 POST", "v4"], [24d], ["insulin over v1", "insulin over v4", "carbs over v1", "carbs over v4", "carbs deleted"]),
        .. Cross(["v1 POST", "v4"], [null!], ["insulin over v1", "insulin over v4"]),
    ];

    /// <summary>A meal that lost its carbs gets others, seconds after its bolus.</summary>
    [Theory]
    [InlineData("pump", 0)]
    [InlineData("pump", 13)]
    [InlineData("none", 13)]
    [InlineData("pulled and pump", 13)]
    public async Task NewCarbsInAMealThatLostItsOwn_AreHeldOnce(string behind, int seconds)
    {
        if (behind != "none")
            await HideTheNextMealAsync(behind);
        await UploadAsync("v1 POST", MealOfALoop(MongoObjectId.NewObjectId()));
        var carbs = await OneV4Async(Carbs);
        await DeleteAsync($"/api/v4/{Carbs}/{(string)carbs["id"]!}");

        await CreateV4Async(Carbs, And(
            CarbsOf(35, Guid.Parse((string)carbs["correlationId"]!)), d => d["timestamp"] = Iso(_at.AddSeconds(7 + seconds))));

        await AssertTotalAsync(2, 35);
    }

    /// <summary>Nightscout has the dose, and the meal came while write-back was off.</summary>
    [Fact]
    public async Task AMealStoredWhileWriteBackWasOff_IsHeldOnceAfterItIsSentAgainAndEdited()
    {
        await HideTheNextMealAsync("pulled and pump");
        await SetWriteBackAsync(false);
        var id = MongoObjectId.NewObjectId();
        await UploadAsync("v1 POST", MealOfALoop(id));
        await SetWriteBackAsync(true);

        await UploadAsync("v1 POST", And(MealOfALoop(id), d => d["carbs"] = 45));
        await AssertTotalAsync(2, 45);

        await EditCarbsAsync(await OneV4Async(Carbs), 50);
        await AssertTotalAsync(2, 50);
        await EditCarbsAsync(await OneV4Async(Carbs), 55);
        await AssertTotalAsync(2, 55);
    }

    /// <summary>Two apps and a pump report the meal of which Nightscout has the dose, and an edit is undone by a delete.</summary>
    [Fact]
    public async Task ADeleteOfEditedCarbsThatTwoAppsReport_LeavesNoneOfThem()
    {
        await HideTheNextMealAsync("pulled and pump");
        await UploadAsync("v1 POST", And(MealOfALoop(MongoObjectId.NewObjectId()), d =>
        {
            var at = _at.AddSeconds(3);
            (d["created_at"], d["date"], d["data_source"]) = (Iso(at), at.ToUnixTimeMilliseconds(), DataSources.AndroidAps);
        }));
        await UploadAsync("v1 POST", MealOfALoop(MongoObjectId.NewObjectId()));
        await EditCarbsAsync(await OneV4Async(Carbs), 40);

        await DeleteAsync($"/api/v1/treatments/{(string)(await StoredAsync(Treatments)).Single(d => DoseOf(d).Carbs > 0)["_id"]!}");

        await AssertTotalAsync(2, 0);
    }

    /// <summary>The document of the dose goes, and what only it had is in the other app's with the edit.</summary>
    [Fact]
    public async Task AnEditOfADoseThatNightscoutHoldsTwice_KeepsItsNoteAndItsExtendedPart()
    {
        await UploadAsync("v1 POST", And(Combo(2), d => d["notes"] = "sent here"));
        await WriteUpstreamAsync(Treatments, And(Without(HeldThere(2, null), "notes"), d => d["created_at"] = Iso(_at.AddSeconds(7))));
        await SyncAsync();

        await EditDoseAsync("insulin", 3);

        var document = await TreatmentUpstreamAsync();
        (Number(document, "insulin"), Number(document, "relative"), Number(document, "duration"), (string?)document["notes"])
            .Should().Be((3, 1, 90, "sent here"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(24d)]
    public async Task ARefusedEditOfADoseThatNightscoutHoldsTwice_LosesNothing(double? carbs)
    {
        await SendHereAsync("v1 POST", 2, carbs, 7);
        await WriteUpstreamAsync(Treatments, HeldThere(2, null));
        await SyncAsync();
        _upstream.Refuses = write => write.Method != "DELETE" && write.Body.Contains("\"insulin\":3");

        await EditDoseAsync("insulin", 3);

        var held = await HeldAsync();
        held.Sum(d => d.Carbs).Should().Be(carbs ?? 0);
        held.Sum(d => d.Insulin).Should().BeGreaterThanOrEqualTo(2);
        if (carbs is null)
            held.Should().BeEquivalentTo([(2d, 0d), (2d, 0d)]);

        _upstream.Refuses = null;
        await EditDoseAsync("insulin", 4);
        await AssertTotalAsync(4, carbs ?? 0);
    }

    /// <summary>More carbs of the meal have a document of their own.</summary>
    [Fact]
    public async Task AnEditOfAMealWithMoreCarbsThatNightscoutHoldsTwice_LeavesItThereOnce()
    {
        var group = Guid.CreateVersion7();
        await CreateV4Async(Boluses, BolusOf(2, group));
        await CreateV4Async(Carbs, CarbsOf(24, group));
        await CreateV4Async(Carbs, And(CarbsOf(10, group), d => d["timestamp"] = Iso(_at.AddSeconds(20))));
        await AssertTotalAsync(2, 34);
        await WriteUpstreamAsync(Treatments, And(HeldThere(2, null), d => d["created_at"] = Iso(_at.AddSeconds(7))));
        await SyncAsync();

        await EditRowAsync(Boluses, "", "insulin", 3);

        await AssertTotalAsync(3, 34);
    }

    /// <summary>A pump reports the insulin of an upload with a temp basal, of which Nightscout has nothing yet.</summary>
    [Fact]
    public async Task AnEditOfTheCarbsOfATempBasalWhoseDoseAPumpReports_LeavesItATempBasal()
    {
        await ReportFromPumpAsync(2);
        await SetWriteBackAsync(false);
        await UploadWithDoseAsync(TempBasal, 2, 24);
        await SetWriteBackAsync(true);

        await EditRowAsync(Carbs, "", "carbs", 45);

        var held = await TreatmentsUpstreamAsync();
        held.Sum(d => Number(d, "carbs") ?? 0).Should().Be(45);
        held.Should().ContainSingle(d => (string?)d["eventType"] == TempBasal);
    }
}
