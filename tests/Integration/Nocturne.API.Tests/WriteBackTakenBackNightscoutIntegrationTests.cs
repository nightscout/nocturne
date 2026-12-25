using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>A bolus an upload with <c>isValid: false</c> takes back, which Nocturne had sent to Nightscout.</summary>
public abstract partial class WriteBackPulledRecordsNightscoutIntegrationTests<TNightscout>
{
    private readonly string _uploadId = MongoObjectId.NewObjectId();

    private JsonObject Uploaded(double insulin, double? carbs = null, bool? isValid = null) => And(Dated(_at), d =>
    {
        d["_id"] = _uploadId;
        d["identifier"] = _uploadId;
        d["app"] = OtherApp;
        d["date"] = _at.ToUnixTimeMilliseconds();
        d["eventType"] = carbs is null ? "Correction Bolus" : "Meal Bolus";
        d["insulin"] = insulin;
        if (carbs is not null)
            d["carbs"] = carbs;
        if (isValid is not null)
            d["isValid"] = isValid;
    });

    /// <summary>Uploads over v1's POST or PUT, or v3's POST.</summary>
    private Task UploadAsync(string over, JsonObject document) => over switch
    {
        "v1 PUT" => SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", document),
        "v3 POST" => SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v3/treatments", Without(document, "_id")),
        _ => SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(document.DeepClone())),
    };

    /// <summary>Adds carbs to the one bolus stored, which an upload of that bolus then leaves alone.</summary>
    private async Task<string> AddCarbsAsAnotherPersonAsync(double grams)
    {
        var group = Guid.Parse((string)(await OneV4Async(Boluses))["correlationId"]!);
        await using var connection = await OpenPostgresAsync();
        var (_, token) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(connection, Fixture.TenantId, "Another Person");
        using var person = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, token);
        using var response = await person.PostAsJsonAsync($"/api/v4/{Carbs}", CarbsOf(grams, group));
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        return (string)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["id"]!;
    }

    private Task ReportFromPumpAsync(double insulin) => WithTenantScopeAsync(services =>
        services.GetRequiredService<IBolusRepository>().CreateAsync(
            new Bolus { Timestamp = _at.UtcDateTime.AddSeconds(5), Insulin = insulin, LegacyId = "pump-copy", DataSource = Pump, Device = Pump },
            WriteOrigin.Live));

    private async Task<List<(double Insulin, double Carbs)>> HeldAsync() => [.. (await TreatmentsUpstreamAsync()).Select(DoseOf)];

    [Theory]
    [InlineData("v1 POST")]
    [InlineData("v1 PUT")]
    [InlineData("v3 POST")]
    public async Task ABolusTakenBack_LeavesNightscout_AndComesBackWhenItIsSentAgain(string over)
    {
        await UploadAsync(over == "v3 POST" ? over : "v1 POST", Uploaded(2));
        (await HeldAsync()).Should().Equal((2, 0));

        await UploadAsync(over, Uploaded(2, isValid: false));

        (await HeldAsync()).Should().BeEmpty();
        await AssertPullsBackAsEchoAsync();

        await UploadAsync("v1 POST", Uploaded(2));
        (await HeldAsync()).Should().Equal((2, 0));
    }

    [Theory]
    [InlineData("v1 POST")]
    [InlineData("v1 PUT")]
    [InlineData("v3 POST")]
    public async Task CarbsThatStayWhenTheirBolusIsTakenBack_AreHeldOnce_BeforeAndAfterAnEdit(string over)
    {
        await UploadAsync("v1 POST", Uploaded(2));
        var carbs = await AddCarbsAsAnotherPersonAsync(30);
        (await HeldAsync()).Should().Equal((2, 30));

        await UploadAsync(over, Uploaded(2, isValid: false));

        (await HeldAsync()).Should().Equal((0, 30));
        await AssertPullsBackAsEchoAsync();

        await V4Async(HttpMethod.Put, $"{Carbs}/{carbs}", CarbsOf(35));
        (await HeldAsync()).Should().Equal((0, 35));
        await AssertPullsBackAsEchoAsync();
    }

    [Theory]
    [InlineData("v1 POST")]
    [InlineData("v1 PUT")]
    public async Task ABolusTakenBackThatAPumpStillReports_StaysInNightscout(string over)
    {
        await UploadAsync("v1 POST", And(Uploaded(2), d => d["notes"] = "with a note"));
        await ReportFromPumpAsync(2);
        var writes = _upstream.Writes.Count;

        await UploadAsync(over, Uploaded(2, isValid: false));

        (await HeldAsync()).Should().Equal((2, 0));
        _upstream.Writes.Should().HaveCount(writes);
        await SyncAsync();
        (await HeldAsync()).Should().Equal((2, 0));
        (await StoredAsync(Treatments)).Sum(d => DoseOf(d).Insulin).Should().Be(2);
    }

    [Fact]
    public async Task CarbsThatStay_BesideABolusAPumpStillReports_AreHeldOnce_BeforeAndAfterAnEdit()
    {
        await UploadAsync("v1 POST", Uploaded(2));
        var carbs = await AddCarbsAsAnotherPersonAsync(30);
        await ReportFromPumpAsync(2);
        (await HeldAsync()).Should().Equal((2, 30));

        await UploadAsync("v1 POST", Uploaded(2, isValid: false));

        await AssertHeldAsync(2, 30);
        await SyncAsync();
        await AssertHeldAsync(2, 30);

        await V4Async(HttpMethod.Put, $"{Carbs}/{carbs}", CarbsOf(35));
        await AssertHeldAsync(2, 35);
        await SyncAsync();
        await AssertHeldAsync(2, 35);
        var served = (await StoredAsync(Treatments)).Select(DoseOf).ToList();
        (served.Sum(d => d.Insulin), served.Sum(d => d.Carbs)).Should().Be((2, 35));
    }

    [Fact]
    public async Task AMealTakenBack_WhoseBolusAPumpStillReports_LeavesTheBolusAloneInNightscout()
    {
        await UploadAsync("v1 POST", Uploaded(2, carbs: 30));
        await ReportFromPumpAsync(2);
        (await HeldAsync()).Should().Equal((2, 30));

        await UploadAsync("v1 POST", Uploaded(2, carbs: 30, isValid: false));

        (await HeldAsync()).Should().Equal((2, 0));
    }

    [Fact]
    public async Task AMealTakenBack_LeavesNightscoutWhole()
    {
        await UploadAsync("v1 POST", Uploaded(2, carbs: 30));

        await UploadAsync("v1 POST", Uploaded(2, carbs: 30, isValid: false));

        (await HeldAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("v1 POST")]
    [InlineData("v1 PUT")]
    public async Task AMealWithAPreBolusTimeTakenBack_LeavesNightscoutWithTheCarbsItWasSplitFrom(string over)
    {
        JsonObject Meal(bool? isValid = null) => And(Uploaded(2, carbs: 30, isValid), d => d["preBolus"] = 15);
        await UploadAsync("v1 POST", Meal());
        (await HeldAsync()).Should().BeEquivalentTo([(2d, 0d), (0d, 30d)]);

        await UploadAsync(over, Meal(isValid: false));

        (await StoredAsync(Treatments)).Should().BeEmpty();
        (await HeldAsync()).Should().BeEmpty();
    }

    /// <summary>The document is the other app's own, which takes it back there itself.</summary>
    [Fact]
    public async Task ABolusPulledFromNightscout_ThatAnUploadTakesBack_KeepsItsDocument()
    {
        await WriteUpstreamAsync(Treatments, Uploaded(2));
        await SyncAsync();
        var pulled = await OneServedAsync();
        pulled["isValid"] = false;

        await UploadAsync("v1 POST", pulled);

        (await StoredAsync(Treatments)).Should().BeEmpty();
        _upstream.Writes.Should().BeEmpty();
        (await HeldAsync()).Should().Equal((2, 0));
    }

    /// <summary>The carbs went into the other app's document, which stays without them.</summary>
    [Fact]
    public async Task CarbsAddedToABolusPulledFromNightscout_AreHeldOnce_WhenAnUploadTakesTheBolusBack()
    {
        await WriteUpstreamAsync(Treatments, Uploaded(2));
        await SyncAsync();
        var pulled = await OneServedAsync();
        var carbs = await AddCarbsAsAnotherPersonAsync(30);
        (await HeldAsync()).Should().Equal((2, 30));
        pulled["isValid"] = false;

        await UploadAsync("v1 POST", pulled);

        (await HeldAsync()).Should().BeEquivalentTo([(2d, 0d), (0d, 30d)]);
        await V4Async(HttpMethod.Put, $"{Carbs}/{carbs}", CarbsOf(35));
        (await HeldAsync()).Should().BeEquivalentTo([(2d, 0d), (0d, 35d)]);
    }

    [Fact]
    public async Task ABolusTakenBackInNightscout_SendsNothingWhenItIsPulled()
    {
        await UploadAsync("v1 POST", Uploaded(2));
        await AddCarbsAsAnotherPersonAsync(30);
        var held = And(await TreatmentUpstreamAsync(), d => d["isValid"] = false);
        var writes = _upstream.Writes.Count;

        await PullAsync(Treatments, [held]);

        (await StoredAsync(Treatments)).Where(d => DoseOf(d).Insulin > 0).Should().BeEmpty();
        _upstream.Writes.Should().HaveCount(writes);
    }

    [Fact]
    public async Task ABolusWrittenThroughV4_ThatAnUploadTakesBack_LeavesNightscout()
    {
        await CreateV4Async(Boluses, BolusOf(2));
        var served = await OneServedAsync();
        (await HeldAsync()).Should().Equal((2, 0));
        served["isValid"] = false;

        await UploadAsync("v1 POST", served);

        (await StoredAsync(Treatments)).Should().BeEmpty();
        (await HeldAsync()).Should().BeEmpty();
    }

    /// <summary>The replacement is of the time and type of what it replaces, as an app that corrects a dose sends it.</summary>
    [Fact]
    public async Task ABolusTakenBack_InTheUploadThatReplacesIt_LeavesTheReplacement()
    {
        await UploadAsync("v1 POST", Uploaded(2));

        await SendAsync(
            AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments",
            new JsonArray(Uploaded(2, isValid: false), And(Uploaded(3), d => d["_id"] = MongoObjectId.NewObjectId())));

        (await HeldAsync()).Should().Equal((3, 0));
    }

    /// <summary>An edit of the meal went to the other app's document, whose own carbs are others and stay in it.</summary>
    [Fact]
    public async Task AMealTakenBack_WhoseEditWentToAnotherAppsMeal_LeavesThatMealItsCarbs()
    {
        await UploadAsync("v1 POST", Uploaded(2, carbs: 30));
        await WriteUpstreamAsync(Treatments, And(Dated(_at.AddSeconds(5)), d =>
        {
            d["eventType"] = "Meal Bolus";
            d["insulin"] = 2;
            d["carbs"] = 60;
        }));
        await SyncAsync();
        await UploadAsync("v1 PUT", And(Uploaded(2, carbs: 30), d => d["notes"] = "edited"));

        await UploadAsync("v1 POST", Uploaded(2, carbs: 30, isValid: false));

        (await HeldAsync()).Should().BeEquivalentTo([(2d, 0d), (2d, 60d)]);
    }

    /// <summary>Nightscout never got the bolus, so the take-back leaves only the other app's document of it.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(40d)]
    public async Task CarbsThatStay_BesideABolusOnlyAnotherAppsDocumentHolds_AreHeldOnce(double? carbsOfTheOther)
    {
        _upstream.Refuses = _ => true;
        await UploadAsync("v1 POST", Uploaded(2));
        _upstream.Refuses = null;
        await WriteUpstreamAsync(Treatments, And(Dated(_at.AddSeconds(5)), d =>
        {
            d["eventType"] = carbsOfTheOther is null ? "Correction Bolus" : "Meal Bolus";
            d["insulin"] = 2;
            if (carbsOfTheOther is not null)
                d["carbs"] = carbsOfTheOther;
        }));
        await SyncAsync();
        if (carbsOfTheOther is null)
            await AddCarbsAsAnotherPersonAsync(30);

        await UploadAsync("v1 POST", Uploaded(2, isValid: false));

        (await HeldAsync()).Should().BeEquivalentTo(carbsOfTheOther is { } own ? new[] { (2d, own) } : [(2d, 0d), (0d, 30d)]);
    }

    /// <summary>Write-back holds the carbs of a meal with a pre-bolus time in a document of their own.</summary>
    [Fact]
    public async Task CarbsThatStay_OfABolusWithAPreBolusTime_AreHeldOnce()
    {
        await UploadAsync("v1 POST", And(Uploaded(2), d =>
        {
            d["eventType"] = "Meal Bolus";
            d["preBolus"] = 15;
        }));
        await AddCarbsAsAnotherPersonAsync(30);
        (await HeldAsync()).Should().BeEquivalentTo([(2d, 0d), (0d, 30d)]);

        await UploadAsync("v1 POST", Uploaded(2, isValid: false));

        (await HeldAsync()).Should().Equal((0, 30));
        await AssertPullsBackAsEchoAsync();
    }

    /// <summary>Another app wrote the same dose at Nightscout: its document is neither lost nor given the carbs.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task CarbsThatStay_BesideABolusAnotherAppsDocumentReports_AreHeldOnce(bool pulledBeforeTheCarbs, bool fromThePumpToo)
    {
        await UploadAsync("v1 POST", Uploaded(2));
        if (!pulledBeforeTheCarbs)
            await AddCarbsAsAnotherPersonAsync(30);
        await WriteUpstreamAsync(Treatments, And(Treatments.Document(_at.AddSeconds(5), 2), d => d["enteredBy"] = "third-app"));
        await SyncAsync();
        if (pulledBeforeTheCarbs)
            await AddCarbsAsAnotherPersonAsync(30);
        if (fromThePumpToo)
            await ReportFromPumpAsync(2);
        await AssertHeldAsync(4, 30);

        await UploadAsync("v1 POST", Uploaded(2, isValid: false));

        (await HeldAsync()).Should().BeEquivalentTo([(2d, 0d), (2d, 0d), (0d, 30d)]);
    }

    /// <summary>
    /// Up to 15.0.6 a document whose event type changes is removed and written again, so the refusal leaves none, and the
    /// next edit of the carbs sends them.
    /// </summary>
    [Fact]
    public async Task CarbsThatStay_BesideAReportedBolusWhoseRewriteNightscoutRefused_StayInItsDocument()
    {
        await UploadAsync("v1 POST", Uploaded(2));
        await AddCarbsAsAnotherPersonAsync(30);
        await ReportFromPumpAsync(2);
        var refused = false;
        _upstream.Refuses = write => write.Method != "DELETE" && !refused && (refused = true);

        await UploadAsync("v1 POST", Uploaded(2, isValid: false));

        refused.Should().BeTrue();
        (await HeldAsync()).Should().Equal(IsOldest ? [] : new[] { (2d, 30d) });
    }

    /// <summary>A Combo Bolus of 1.5 U over 90 minutes, with <paramref name="insulin"/> given at once.</summary>
    private JsonObject Combo(double insulin, bool? isValid = null) => And(Uploaded(insulin, isValid: isValid), d =>
    {
        d["eventType"] = "Combo Bolus";
        if (insulin == 0)
            d.Remove("insulin");
        d["enteredinsulin"] = insulin + 1.5;
        d["splitNow"] = 100 * insulin / (insulin + 1.5);
        d["splitExt"] = 150 / (insulin + 1.5);
        d["relative"] = 1;
        d["duration"] = 90;
    });

    private async Task<(double Insulin, double Minutes, double Rate)> OneHeldComboAsync()
    {
        var document = await TreatmentUpstreamAsync();
        return (Number(document, "insulin") ?? 0, Number(document, "duration") ?? 0, Number(document, "relative") ?? 0);
    }

    [Theory]
    [InlineData("v1 POST", 0)]
    [InlineData("v1 PUT", 0)]
    [InlineData("v3 POST", 0)]
    [InlineData("v1 POST", 1.5)]
    public async Task AComboBolusTakenBack_LeavesNightscout_AlsoWhenNothingWasGivenAtOnce(string over, double insulin)
    {
        await UploadAsync("v1 POST", Combo(insulin));
        (await OneHeldComboAsync()).Should().Be((insulin, 90, 1));

        await UploadAsync(over, Combo(insulin, isValid: false));

        (await StoredAsync(Treatments)).Should().BeEmpty();
        (await HeldAsync()).Should().BeEmpty();
        await AssertPullsBackAsEchoAsync();
    }

    [Fact]
    public async Task AComboBolusTakenBack_WhoseBolusAPumpStillReports_LeavesThatBolusAloneInNightscout()
    {
        await UploadAsync("v1 POST", Combo(1.5));
        await ReportFromPumpAsync(1.5);

        await UploadAsync("v1 POST", Combo(1.5, isValid: false));

        (await OneHeldComboAsync()).Should().Be((1.5, 0, 0));
    }

    /// <summary>Both parts are in the other app's document, which stays whole.</summary>
    [Fact]
    public async Task CarbsAddedToAComboBolusPulledFromNightscout_LeaveItWhole_WhenAnUploadTakesItBack()
    {
        await WriteUpstreamAsync(Treatments, Combo(1.5));
        await SyncAsync();
        var pulled = await OneServedAsync();
        await AddCarbsAsAnotherPersonAsync(30);
        pulled["isValid"] = false;

        await UploadAsync("v1 POST", pulled);

        var documents = await TreatmentsUpstreamAsync();
        documents.Sum(d => Number(d, "carbs") ?? 0).Should().Be(30);
        var combo = documents.Should().ContainSingle(d => (Number(d, "insulin") ?? 0) > 0).Subject;
        (Number(combo, "insulin"), Number(combo, "duration"), Number(combo, "relative")).Should().Be((1.5, 90, 1));
    }

    [Theory]
    [InlineData("v3 length", 60)]
    [InlineData("v3 length", 0)]
    [InlineData("v4 delete", 0)]
    public async Task AnEditOfTheLengthOfAnExtendedBolus_IsWhatNightscoutHolds(string edit, int minutes)
    {
        await UploadAsync("v1 POST", Combo(1.5));
        var part = (string)(await OneV4Async("insulin/temp-basals"))["id"]!;

        await (edit switch
        {
            "v3 length" => SendAsync(
                AuthenticatedClient, HttpMethod.Patch, $"/api/v3/treatments/{_uploadId}", new JsonObject { ["duration"] = minutes }),
            _ => AuthenticatedClient.DeleteAsync($"/api/v4/insulin/temp-basals/{part}"),
        });

        (await OneHeldComboAsync()).Should().Match<(double Insulin, double Minutes, double Rate)>(
            held => held.Insulin == 1.5 && held.Minutes == minutes && (minutes == 0 || held.Rate > 0));
        await AssertPullsBackAsEchoAsync();
    }
}
