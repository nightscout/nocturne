using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.Core.Constants;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// An upload v1 serves as two treatments, a dose and the temp basal or the other event it was sent as, is one document at
/// Nightscout. Whatever changes either, Nightscout holds the insulin and the carbs Nocturne serves, once.
/// </summary>
public abstract partial class WriteBackTreatmentsNightscoutIntegrationTests<TNightscout>
{
    private const string TempBasal = TreatmentTypes.TempBasal;
    private const string TempBasals = "insulin/temp-basals";
    private const string BgChecks = "observations/bg-checks";

    private JsonObject SentWithDose(string eventType, double insulin, double? carbs) => And(Dated(_at), d =>
    {
        d["_id"] = "6a1f0000000000000000d002";
        d["eventType"] = eventType;
        d["insulin"] = insulin;
        d["carbs"] = carbs;
        d["notes"] = "synthetic text";
        d["duration"] = 30;
        if (eventType == TempBasal)
            (d["absolute"], d["rate"], d["temp"]) = (1.2, 1.2, "absolute");
        if (eventType == TreatmentTypes.BgCheck)
            (d["glucose"], d["glucoseType"], d["units"]) = (120, "Finger", "mg/dl");
    });

    private Task UploadWithDoseAsync(string eventType, double insulin, double? carbs) => SendAsync(
        AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(SentWithDose(eventType, insulin, carbs)));

    /// <summary>What an app or a person changes of the upload, and the event type and doses that are left of it.</summary>
    public static TheoryData<string, string, string?, double, double> ChangesOfAnUploadWithADose() => new()
    {
        { TempBasal, "sent once", TempBasal, 2, 24 },
        { TempBasal, "sent again as it was", TempBasal, 2, 24 },
        { TempBasal, "sent again", TempBasal, 3, 30 },
        { TempBasal, "notes over v3", TempBasal, 2, 24 },
        { TempBasal, "insulin over v3", TempBasal, 3, 24 },
        { TempBasal, "temp basal alone over v1", TempBasal, 0, 0 },
        { TempBasal, "bolus over v4", TempBasal, 3, 24 },
        { TempBasal, "carbs over v4", TempBasal, 2, 30 },
        { TempBasal, "event over v4", TempBasal, 2, 24 },
        { TempBasal, "canceled over v4", TempBasal, 2, 24 },
        { TempBasal, "bolus deleted", TempBasal, 0, 24 },
        { TempBasal, "carbs deleted", TempBasal, 2, 0 },
        { TempBasal, "carbs deleted, then notes over v3", TempBasal, 2, 0 },
        { TempBasal, "both doses deleted", TempBasal, 0, 0 },
        { TempBasal, "event deleted", TreatmentTypes.MealBolus, 2, 24 },
        { TempBasal, "event deleted, then sent again", TreatmentTypes.MealBolus, 3, 30 },
        { TempBasal, "event deleted, then sent again without carbs", TreatmentTypes.CorrectionBolus, 2, 0 },
        { TreatmentTypes.BgCheck, "event deleted, then sent again without carbs", TreatmentTypes.CorrectionBolus, 2, 0 },
        { TreatmentTypes.Exercise, "event deleted, then sent again without carbs", TreatmentTypes.CorrectionBolus, 2, 0 },
        { TempBasal, "deleted", null, 0, 0 },
        { TreatmentTypes.BgCheck, "bolus over v4", TreatmentTypes.BgCheck, 3, 24 },
        { TreatmentTypes.BgCheck, "event over v4", TreatmentTypes.BgCheck, 2, 24 },
        { TreatmentTypes.BgCheck, "bolus deleted", TreatmentTypes.BgCheck, 0, 24 },
        { TreatmentTypes.BgCheck, "both doses deleted", TreatmentTypes.BgCheck, 0, 0 },
        { TreatmentTypes.Exercise, "bolus over v4", TreatmentTypes.Exercise, 3, 24 },
        { TreatmentTypes.Exercise, "event over v4", TreatmentTypes.Exercise, 2, 24 },
        { TreatmentTypes.Exercise, "bolus deleted", TreatmentTypes.Exercise, 0, 24 },
        { TreatmentTypes.Exercise, "both doses deleted", TreatmentTypes.Exercise, 0, 0 },
        { TreatmentTypes.Exercise, "event deleted", TreatmentTypes.MealBolus, 2, 24 },
    };

    [Theory]
    [MemberData(nameof(ChangesOfAnUploadWithADose))]
    public async Task AnUploadWithADose_IsOneDocument_WithTheDosesServed(
        string eventType, string change, string? left, double insulin, double carbs)
    {
        await UploadWithDoseAsync(eventType, 2, 24);
        Sent.Should().ContainSingle();
        DoseOf(await TreatmentUpstreamAsync()).Should().Be((2, 24));

        await ChangeUploadWithDoseAsync(eventType, change);

        var served = (await StoredAsync(Treatments)).Select(DoseOf).ToList();
        (served.Sum(d => d.Insulin), served.Sum(d => d.Carbs)).Should().Be((insulin, carbs));
        var held = await TreatmentsUpstreamAsync();
        if (left is null)
        {
            held.Should().BeEmpty();
            return;
        }

        var document = held.Should().ContainSingle().Subject;
        ((string?)document["eventType"], DoseOf(document)).Should().Be((left, (insulin, carbs)));
        if (left == TempBasal)
            (Number(document, "absolute"), Number(document, "duration")).Should().Be((change is "canceled over v4" or "event over v4" ? 0.6 : 1.2, change == "canceled over v4" ? 0 : 30));
        await AssertPullsBackAsEchoAsync();
    }

    /// <summary>A person took the carbs out and gave the bolus others, which hold an id of their own.</summary>
    [Theory]
    [InlineData(TempBasal, "notes over v3")]
    [InlineData(TempBasal, "bolus over v4")]
    [InlineData(TreatmentTypes.Exercise, "notes over v3")]
    [InlineData(TreatmentTypes.Exercise, "bolus over v4")]
    public async Task ADoseWithCarbsAPersonAdded_StaysInTheDocumentOfItsUpload(string eventType, string change)
    {
        await UploadWithDoseAsync(eventType, 2, 24);
        await ChangeUploadWithDoseAsync(eventType, "carbs deleted");
        await CreateV4Async(Carbs, CarbsOf(15, Guid.Parse((string)(await OneV4Async(Boluses))["correlationId"]!)));
        await AssertHeldAsync(2);

        await ChangeUploadWithDoseAsync(eventType, change);

        await AssertHeldAsync(change == "bolus over v4" ? 3 : 2);

        async Task AssertHeldAsync(double insulin)
        {
            var held = await TreatmentsUpstreamAsync();
            (held.Sum(d => DoseOf(d).Insulin), held.Sum(d => DoseOf(d).Carbs)).Should().Be((insulin, 15));
            held.Should().ContainSingle(d => (string?)d["eventType"] == eventType);
        }
    }

    /// <summary>
    /// Nightscout has the dose from the app itself, in the documents named, before the upload reaches Nocturne. Whatever
    /// changes then, it holds each half once. A document of the carbs alone that write-back never wrote onto is that
    /// app's to delete, so Nightscout keeps them.
    /// </summary>
    public static TheoryData<string, string, string, double, double, double> ChangesOfADoseNightscoutHolds()
    {
        var data = new TheoryData<string, string, string, double, double, double>();
        void Add(string type, string held, string change, double insulin, double carbs) =>
            data.Add(type, held, change, insulin, carbs, held == "carbs" || (held == "bolus and carbs" && change != "both doses deleted") ? 24 : carbs);
        foreach (var held in new[] { "upload", "bolus", "carbs", "bolus and carbs", "carbs, edited here" })
        {
            Add(TempBasal, held, "sent once", 2, 24);
            Add(TempBasal, held, "sent again as it was", 2, 24);
            Add(TempBasal, held, "notes over v3", 2, 24);
            Add(TempBasal, held, "bolus over v4", 3, 24);
            Add(TempBasal, held, "bolus deleted", 0, 24);
            Add(TempBasal, held, "carbs deleted", 2, 0);
            Add(TempBasal, held, "event deleted", 2, 24);
            Add(TempBasal, held, "both doses deleted", 0, 0);
            Add(TempBasal, held, "deleted", 0, 0);
        }

        Add(TempBasal, "upload", "taken back", 2, 24);
        Add(TempBasal, "bolus", "taken back", 2, 0);
        foreach (var type in new[] { TreatmentTypes.BgCheck, TreatmentTypes.Exercise })
        {
            Add(type, "upload", "sent again", 3, 30);
            Add(type, "bolus", "bolus deleted", 0, 24);
            Add(type, "bolus", "notes over v3", 2, 24);
            Add(type, "carbs", "notes over v3", 2, 24);
            Add(type, "upload", "bolus deleted", 0, 24);
            Add(type, "bolus", "carbs deleted", 2, 0);
            Add(type, "carbs", "bolus deleted", 0, 24);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ChangesOfADoseNightscoutHolds))]
    public async Task AnUploadWithADose_ThatNightscoutHoldsAlready_CountsEachHalfOnce(
        string eventType, string held, string change, double insulin, double carbs, double carbsHeld)
    {
        if (held == "upload")
            await WriteUpstreamAsync(Treatments, Without(SentWithDose(eventType, 2, 24), "_id"));
        if (held.Contains("bolus"))
            await WriteUpstreamAsync(Treatments, And(Dated(_at), d => (d["eventType"], d["insulin"]) = (TreatmentTypes.CorrectionBolus, 2)));
        if (held.Contains("carbs"))
            await WriteUpstreamAsync(Treatments, And(Dated(_at), d => (d["eventType"], d["carbs"]) = (TreatmentTypes.CarbCorrection, 24)));
        await SyncAsync();
        if (held == "carbs, edited here")
        {
            var pulled = (await StoredAsync(Treatments)).Should().ContainSingle().Subject;
            (await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{pulled["_id"]}", new { fat = 5 })).EnsureSuccessStatusCode();
        }

        await UploadWithDoseAsync(eventType, 2, 24);

        await ChangeUploadWithDoseAsync(eventType, change);

        await AssertHeldAsync();
        await SyncAsync();
        await AssertHeldAsync();

        async Task AssertHeldAsync()
        {
            var (served, documents) = (await StoredAsync(Treatments), await TreatmentsUpstreamAsync());
            string Show(List<JsonObject> treatments) => string.Join(" | ", treatments.Select(t => $"{t["eventType"]} {DoseOf(t)}"));
            (Total(served), Total(documents)).Should().Be(((insulin, carbs), (insulin, carbsHeld)), "served {0}, held {1}", Show(served), Show(documents));
            documents.Count(d => (string?)d["eventType"] == eventType).Should().Be(served.Count(d => (string?)d["eventType"] == eventType));
        }

        static (double, double) Total(List<JsonObject> treatments) =>
            (treatments.Sum(t => DoseOf(t).Insulin), treatments.Sum(t => DoseOf(t).Carbs));
    }

    /// <summary>
    /// The document keeps the carbs, so it is written again without the insulin. A pull before that reads the insulin.
    /// </summary>
    [Theory]
    [InlineData(TreatmentTypes.Exercise, "bolus")]
    [InlineData(TreatmentTypes.Exercise, "upload")]
    [InlineData(TempBasal, "upload")]
    public async Task ABolusDeletedFromAnUpload_WhileNightscoutIsSlow_LeavesItsDocument(string eventType, string held)
    {
        await WriteUpstreamAsync(Treatments, held == "upload"
            ? Without(SentWithDose(eventType, 2, 24), "_id")
            : And(Dated(_at), d => (d["eventType"], d["insulin"]) = (TreatmentTypes.CorrectionBolus, 2)));
        await SyncAsync();
        await UploadWithDoseAsync(eventType, 2, 24);

        await HoldingTheSendAsync(
            () => ChangeUploadWithDoseAsync(eventType, "bolus deleted"),
            async () =>
            {
                await SyncAsync();
                (await HeldAsync()).Should().Equal((2, 24));
            });

        (await HeldAsync()).Should().Equal((0, 24));
        await SyncAsync();
        (await HeldAsync()).Should().Equal((0, 24));
        (await StoredAsync(Treatments)).Sum(d => DoseOf(d).Insulin).Should().Be(0);
    }

    /// <summary>
    /// The document of a dose the app took back stayed for the pump's report, which the pump corrected. The upload holds
    /// that dose, and its document takes the place of the one that stayed.
    /// </summary>
    [Theory]
    [InlineData(TempBasal, "bolus")]
    [InlineData(TempBasal, "carbs")]
    [InlineData(TreatmentTypes.BgCheck, "bolus")]
    public async Task AnUploadWithADose_ThatJoinsOneWhoseDocumentStayed_BringsIt(string eventType, string half)
    {
        var stayed = half == "bolus" ? TreatmentTypes.CorrectionBolus : TreatmentTypes.CarbCorrection;
        await UploadAsync("v1 POST", RecordOf(stayed));
        await ReportFromPumpAsync(stayed);
        await TakeBackAsync("v1 POST", RecordOf(stayed, isValid: false));
        _upstream.Refuses = _ => true;
        (await CorrectByPumpAsync(half, half == "bolus" ? 2 : 30, half == "bolus" ? 3 : 35)).Should().Be(1);
        _upstream.Refuses = null;
        (await HeldAsync()).Should().ContainSingle();

        await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(And(SentWithDose(eventType, 3, 35), d =>
        {
            var at = _at.AddSeconds(7);
            (d["app"], d["created_at"], d["date"]) = (OtherApp, Iso(at), at.ToUnixTimeMilliseconds());
        })));
        await AssertOnceAsync();

        await ChangeUploadWithDoseAsync(eventType, "notes over v3");
        await AssertOnceAsync();

        async Task AssertOnceAsync()
        {
            var served = (await StoredAsync(Treatments)).Select(DoseOf).ToList();
            (served.Sum(d => d.Insulin), served.Sum(d => d.Carbs)).Should().Be((3, 35), "one half is the dose the pump reports");
            (await HeldAsync()).Should().Equal((3, 35));
        }
    }

    /// <summary>One half of the dose was deleted, so the document holds a temp basal or a fingerstick with the other alone.</summary>
    [Theory]
    [InlineData(TempBasal, "carbs deleted", "insulin", 3)]
    [InlineData(TempBasal, "bolus deleted", "carbs", 30)]
    [InlineData(TreatmentTypes.BgCheck, "carbs deleted", "insulin", 3)]
    [InlineData(TreatmentTypes.Exercise, "bolus deleted", "carbs", 30)]
    public async Task AChangeAtNightscout_OfTheHalfOfADoseThatIsLeft_IsApplied(string eventType, string deleted, string field, double value)
    {
        await UploadWithDoseAsync(eventType, 2, 24);
        await ChangeUploadWithDoseAsync(eventType, deleted);
        var document = await TreatmentUpstreamAsync();
        (document[field], document["notes"]) = (value, "changed there");

        await SendAsync(Nightscout.Client, HttpMethod.Put, "/api/v1/treatments", document);
        await SyncAsync();

        var served = (await StoredAsync(Treatments)).Select(DoseOf).ToList();
        (served.Sum(d => d.Insulin), served.Sum(d => d.Carbs)).Should().Be(field == "insulin" ? (value, 0) : (0, value));
    }

    /// <summary>A canceled temp basal says so by its length, which is not the length its insulin and rate would give.</summary>
    [Fact]
    public async Task ADoseSentWithACanceledTempBasal_LeavesItCanceledUpstream()
    {
        var document = SentWithDose(TempBasal, 2, 24);
        (document["duration"], document["absolute"], document["rate"]) = (0, 0.5, 0.5);

        await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(document));

        var held = await TreatmentUpstreamAsync();
        (Number(held, "duration"), Number(held, "absolute"), DoseOf(held)).Should().Be((0, 0.5, (2, 24)));
    }

    /// <summary>
    /// A temp basal that has no rate is sent on with none, as Nightscout would take a rate of 0 for no basal at all, and a
    /// dose sent with it comes back as a dose alone.
    /// </summary>
    [Theory]
    [InlineData(-50.0, "sent once", false)]
    [InlineData(null, "sent once", false)]
    [InlineData(-50.0, "sent once")]
    [InlineData(-50.0, "notes over v3")]
    [InlineData(-50.0, "carbs deleted")]
    [InlineData(-50.0, "carbs deleted, then notes over v3")]
    [InlineData(null, "sent once")]
    [InlineData(null, "carbs deleted")]
    public async Task ATempBasalWithoutARate_HasNoneUpstream(double? percent, string change, bool withDose = true)
    {
        var sent = SentWithDose(TempBasal, 2, 24);
        foreach (var field in new[] { "absolute", "rate", "temp" })
            sent.Remove(field);
        if (percent is not null)
            sent["percent"] = percent;
        if (!withDose)
            (sent["insulin"], sent["carbs"]) = (null, null);
        await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(sent));

        await ChangeUploadWithDoseAsync(TempBasal, change);

        var held = await TreatmentUpstreamAsync();
        AssertNoRate(held);
        (Number(held, "duration"), Number(held, "insulin")).Should().Be((30, withDose ? 2 : null));
        await AssertPullsBackAsEchoAsync();

        held["notes"] = "changed there";
        await SendAsync(Nightscout.Client, HttpMethod.Put, "/api/v1/treatments", held);
        await SyncAsync();

        AssertNoRate(await OneV4Async(TempBasals));
        if (withDose)
            Number(await OneV4Async(Boluses), "insulin").Should().Be(2);

        void AssertNoRate(JsonObject document) => (Number(document, "percent"), Number(document, "absolute"), Number(document, "rate"))
            .Should().Be((percent, null, null));
    }

    /// <summary>
    /// The insulin of a dose that a person deleted stays away from both sites, and gives the temp basal no rate, when the
    /// app or Nightscout has it without its carbs again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeletedDoseOfATempBasalWithoutARate_ComesBackAsNothing(bool changedAtNightscout)
    {
        JsonObject Sent(double? carbs) => And(SentWithDose(TempBasal, 2, carbs), d =>
        {
            foreach (var field in new[] { "absolute", "rate", "temp" })
                d.Remove(field);
            d["percent"] = -50;
        });
        Task UploadAsync(double? carbs) => SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(Sent(carbs)));
        await UploadAsync(24);
        await ChangeUploadWithDoseAsync(TempBasal, "both doses deleted");

        if (changedAtNightscout)
        {
            var document = await TreatmentUpstreamAsync();
            (document["insulin"], document["notes"]) = (2, "changed there");
            await SendAsync(Nightscout.Client, HttpMethod.Put, "/api/v1/treatments", document);
            await SyncAsync();
        }
        else
        {
            await UploadAsync(null);
            DoseOf(await TreatmentUpstreamAsync()).Should().Be((0, 0));
        }

        (await StoredAsync(Treatments)).Select(DoseOf).Should().AllBeEquivalentTo((0.0, 0.0));
        var stored = await OneV4Async(TempBasals);
        (Number(stored, "percent"), Number(stored, "rate")).Should().Be((-50, null));
        await AssertPullsBackAsEchoAsync();
    }

    private async Task ChangeUploadWithDoseAsync(string eventType, string change)
    {
        async Task<string> RowAsync(string route) => (string)(await OneV4Async(route))["id"]!;
        async Task PutAsync(string route, Action<JsonObject> with)
        {
            var row = await OneV4Async(route);
            row["timestamp"] = Iso(_at);
            with(row);
            await V4Async(HttpMethod.Put, $"{route}/{(string)row["id"]!}", row);
        }

        async Task<string> EventRouteAsync()
        {
            if (eventType != TreatmentTypes.Exercise)
                return eventType == TempBasal ? $"{TempBasals}/{await RowAsync(TempBasals)}" : $"{BgChecks}/{await RowAsync(BgChecks)}";
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            return $"state-spans/{db.StateSpans.Single().Id}";
        }

        async Task<JsonObject> ServedEventAsync() => (await StoredAsync(Treatments)).Single(t => (string?)t["eventType"] == eventType);
        async Task PatchAsync(JsonObject fields) => await SendAsync(
            AuthenticatedClient, HttpMethod.Patch, $"/api/v3/treatments/{(string)(await ServedEventAsync())["_id"]!}", fields);

        switch (change)
        {
            case "sent once": break;
            case "sent again as it was": await UploadWithDoseAsync(eventType, 2, 24); break;
            case "sent again": await UploadWithDoseAsync(eventType, 3, 30); break;
            case "notes over v3": await PatchAsync(new JsonObject { ["notes"] = "changed" }); break;
            case "insulin over v3": await PatchAsync(new JsonObject { ["insulin"] = 3 }); break;
            case "temp basal alone over v1": await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", await ServedEventAsync()); break;
            case "bolus over v4": await PutAsync(Boluses, d => d["insulin"] = 3); break;
            case "carbs over v4": await PutAsync(Carbs, d => d["carbs"] = 30); break;
            case "canceled over v4": await PutAsync(TempBasals, d => (d["rate"], d["durationMinutes"], d["endTimestamp"], d["endMills"]) = (0.6, null, null, null)); break;
            case "event over v4" when eventType == TempBasal: await PutAsync(TempBasals, d => (d["rate"], d["durationMinutes"]) = (0.6, 30)); break;
            case "event over v4" when eventType == TreatmentTypes.BgCheck: await PutAsync(BgChecks, d => d["glucose"] = 140); break;
            case "event over v4":
                await V4Async(HttpMethod.Put, await EventRouteAsync(), new JsonObject { ["endMills"] = _at.AddMinutes(20).ToUnixTimeMilliseconds() });
                break;
            case "taken back":
                await SendAsync(
                    AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(And(SentWithDose(eventType, 2, 24), d => d["isValid"] = false)));
                break;
            case "event deleted, then sent again":
                await ChangeUploadWithDoseAsync(eventType, "event deleted");
                await UploadWithDoseAsync(eventType, 3, 30);
                break;
            case "event deleted, then sent again without carbs":
                await ChangeUploadWithDoseAsync(eventType, "event deleted");
                await UploadWithDoseAsync(eventType, 2, null);
                break;
            case "event deleted": await DeleteAsync($"/api/v4/{await EventRouteAsync()}"); break;
            case "deleted": await DeleteAsync($"/api/v1/treatments/{(string)(await ServedEventAsync())["_id"]!}"); break;
            case "bolus deleted": await DeleteAsync($"/api/v4/{Boluses}/{await RowAsync(Boluses)}"); break;
            case "carbs deleted": await DeleteAsync($"/api/v4/{Carbs}/{await RowAsync(Carbs)}"); break;
            case "carbs deleted, then notes over v3":
                await ChangeUploadWithDoseAsync(eventType, "carbs deleted");
                await ChangeUploadWithDoseAsync(eventType, "notes over v3");
                break;
            case "both doses deleted":
                await ChangeUploadWithDoseAsync(eventType, "bolus deleted");
                await ChangeUploadWithDoseAsync(eventType, "carbs deleted");
                break;
            default: throw new ArgumentOutOfRangeException(nameof(change), change, null);
        }
    }
}
