using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// An upload v1 serves as two treatments, a dose and the temp basal or the other event it was sent as, is one document at
/// Nightscout. Whatever changes either, Nightscout counts the insulin and the carbs Nocturne serves, once.
/// </summary>
public abstract partial class WriteBackTreatmentsNightscoutIntegrationTests<TNightscout>
{
    private const string TempBasals = "insulin/temp-basals";
    private const string SplitId = "6a1f0000000000000000d002";

    private JsonObject SentWithDose(string eventType, double insulin = 2, double carbs = 24) => And(Dated(_at), d =>
    {
        d["_id"] = SplitId;
        d["eventType"] = eventType;
        d["insulin"] = insulin;
        d["carbs"] = carbs;
        d["notes"] = "synthetic text";
        d["duration"] = 30;
        if (eventType == "Temp Basal")
            (d["absolute"], d["rate"], d["temp"]) = (1.2, 1.2, "absolute");
        if (eventType == "BG Check")
            (d["glucose"], d["glucoseType"], d["units"]) = (120, "Finger", "mg/dl");
    });

    private async Task UploadSplitAsync(string eventType, double insulin = 2, double carbs = 24)
    {
        await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(SentWithDose(eventType, insulin, carbs)));
        (await StoredAsync(Treatments)).Should().HaveCount(2);
    }

    private async Task<string> ServedIdAsync(bool dose) =>
        (string)(await StoredAsync(Treatments)).Single(t => Number(t, "insulin") is not null == dose)["_id"]!;

    /// <summary>Nightscout holds one document of the event type sent, with the doses reads serve.</summary>
    private async Task AssertOneDocumentAsync(string? eventType, double insulin, double carbs)
    {
        var served = (await StoredAsync(Treatments)).Select(DoseOf).ToList();
        (served.Sum(d => d.Insulin), served.Sum(d => d.Carbs)).Should().Be((insulin, carbs));
        var held = await TreatmentUpstreamAsync();
        DoseOf(held).Should().Be((insulin, carbs));
        if (eventType is not null)
            ((string?)held["eventType"]).Should().Be(eventType);
    }

    public static TheoryData<string, string> ChangesOfASplitUpload()
    {
        var data = new TheoryData<string, string>();
        foreach (var type in new[] { "Temp Basal", "BG Check", "Exercise" })
            foreach (var change in new[]
                     {
                         "create", "resend", "v3 event", "v3 dose", "v1 event", "v1 dose", "v4 bolus", "v4 carbs", "v4 event",
                         "delete event", "delete dose", "v4 delete bolus", "v4 delete carbs", "v4 delete event", "v4 delete doses",
                     })
                data.Add(type, change);
        return data;
    }

    [Theory]
    [MemberData(nameof(ChangesOfASplitUpload))]
    public async Task Probe(string type, string change)
    {
        await UploadSplitAsync(type);
        var before = string.Join(" | ", (await TreatmentsUpstreamAsync()).Select(d => $"{d["eventType"]} i={d["insulin"]} c={d["carbs"]} abs={d["absolute"]} g={d["glucose"]} dur={d["duration"]} n={d["notes"]} id={d["_id"]}/{d["identifier"]}"));
        var error = "";
        try { await ChangeSplitAsync(type, change); } catch (Exception ex) { error = ex.Message.Split('\n')[0]; }
        string Show(IEnumerable<JsonObject> docs) => string.Join(" | ", docs.Select(d => $"{d["eventType"]} i={d["insulin"]} c={d["carbs"]} abs={d["absolute"]} g={d["glucose"]} dur={d["duration"]} n={d["notes"]}"));
        var line = $"PROBE {type}/{change}\n  sent   {before}\n  served {Show(await StoredAsync(Treatments))}\n  held   {Show(await TreatmentsUpstreamAsync())}\n  {error}";
        await File.AppendAllTextAsync("/tmp/probe.txt", line + "\n");
    }

    private async Task ChangeSplitAsync(string type, string change)
    {
        async Task<string> RowAsync(string route) => (string)(await OneV4Async(route))["id"]!;
        async Task<Guid> SpanAsync()
        {
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            return db.StateSpans.Single().Id;
        }

        async Task PutV4Async(string route, Action<JsonObject> with)
        {
            var row = await OneV4Async(route);
            with(row);
            await V4Async(HttpMethod.Put, $"{route}/{(string)row["id"]!}", row);
        }

        var isEvent = change.EndsWith("event", StringComparison.Ordinal);
        switch (change)
        {
            case "create": break;
            case "resend": await UploadSplitAsync(type, 3, 30); break;
            case "v3 event" or "v3 dose":
                await SendAsync(AuthenticatedClient, HttpMethod.Patch, $"/api/v3/treatments/{await ServedIdAsync(!isEvent)}",
                    isEvent ? new JsonObject { ["notes"] = "changed" } : new JsonObject { ["insulin"] = 3 });
                break;
            case "v1 event" or "v1 dose":
                var id = await ServedIdAsync(!isEvent);
                var document = (await StoredAsync(Treatments)).Single(t => (string)t["_id"]! == id);
                if (isEvent)
                    document["notes"] = "changed";
                else
                    document["insulin"] = 3;
                await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", document);
                break;
            case "v4 bolus": await PutV4Async(Boluses, d => d["insulin"] = 3); break;
            case "v4 carbs": await PutV4Async(Carbs, d => d["carbs"] = 30); break;
            case "v4 event" when type == "Temp Basal": await PutV4Async(TempBasals, d => (d["rate"], d["timestamp"]) = (0.6, Iso(_at))); break;
            case "v4 event" when type == "BG Check": await PutV4Async("observations/bg-checks", d => d["glucose"] = 140); break;
            case "v4 event":
                await V4Async(HttpMethod.Put, $"state-spans/{await SpanAsync()}", new JsonObject { ["endMills"] = _at.AddMinutes(20).ToUnixTimeMilliseconds() });
                break;
            case "v4 delete event" when type == "Exercise": await DeleteAsync($"/api/v4/state-spans/{await SpanAsync()}"); break;
            case "v4 delete doses":
                await DeleteAsync($"/api/v4/{Boluses}/{await RowAsync(Boluses)}");
                await DeleteAsync($"/api/v4/{Carbs}/{await RowAsync(Carbs)}");
                break;
            case "delete event" or "delete dose": await DeleteAsync($"/api/v1/treatments/{await ServedIdAsync(!isEvent)}"); break;
            case "v4 delete bolus": await DeleteAsync($"/api/v4/{Boluses}/{await RowAsync(Boluses)}"); break;
            case "v4 delete carbs": await DeleteAsync($"/api/v4/{Carbs}/{await RowAsync(Carbs)}"); break;
            case "v4 delete event" when type == "Temp Basal": await DeleteAsync($"/api/v4/{TempBasals}/{await RowAsync(TempBasals)}"); break;
            case "v4 delete event" when type == "BG Check": await DeleteAsync($"/api/v4/observations/bg-checks/{await RowAsync("observations/bg-checks")}"); break;
        }
    }
}
