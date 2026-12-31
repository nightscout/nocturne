using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A dose sent as an exercise, a fingerstick, a temp basal or another event is served as two treatments. Clients that follow the site
/// are told of both, and write-back sends the one document that was uploaded.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class DoseSentAsAnotherEventIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Id = "6a1f0000000000000000d001";

    private readonly string _at = DateTime.UtcNow.AddMinutes(-40).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private BroadcastLog Log => Fixture.Services.GetRequiredService<BroadcastLog>();

    public static TheoryData<string> Events =>
        ["Exercise", "Temporary Override", "Temporary Target", "Profile Switch", "BG Check", "Site Change", "Temp Basal"];

    /// <summary>An uploaded profile switch is its app's to delete.</summary>
    public static TheoryData<string> EventsAPersonCanDelete =>
        ["Exercise", "Temporary Override", "Temporary Target", "BG Check", "Site Change", "Temp Basal"];

    [Theory]
    [MemberData(nameof(Events))]
    public async Task An_upload_is_told_of_as_reads_serve_it(string eventType)
    {
        Log.Clear();

        await UploadAsync(eventType, carbs: 24);

        var served = await ServedAsync();
        served.Should().HaveCount(2);
        Told("create").Should().BeEquivalentTo(served);
        Log.Served.Should().HaveCount(2);
        SentUpstream().Should().ContainSingle(t => t.EventType == eventType && t.Insulin == 2 && t.Carbs == 24 && t.Notes == "synthetic text");
    }

    [Theory]
    [MemberData(nameof(Events))]
    public async Task An_upload_sent_again_is_told_of_as_reads_serve_it(string eventType)
    {
        await UploadAsync(eventType, carbs: 24);
        Log.Clear();

        await UploadAsync(eventType, carbs: 30);

        Told("update").Should().BeEquivalentTo(await ServedAsync());
        Told("create").Should().BeEmpty();
    }

    /// <summary>Clients hold the bolus, so a create of it would count its insulin twice.</summary>
    [Theory]
    [MemberData(nameof(Events))]
    public async Task A_stored_bolus_sent_again_as_another_event_with_carbs_is_updated(string eventType)
    {
        await UploadAsync("Correction Bolus", carbs: null);
        Log.Clear();

        await UploadAsync(eventType, carbs: 24);

        var served = await ServedAsync();
        served.Should().HaveCount(2);
        Told("update").Should().BeEquivalentTo(served.Where(t => t.Insulin is not null));
        Told("create").Should().BeEquivalentTo(served.Where(t => t.Insulin is null));
    }

    /// <summary>
    /// A person deleted the event and kept the dose. The app that sends the upload again without one half of the dose
    /// takes back that half alone.
    /// </summary>
    [Theory]
    [MemberData(nameof(EventsAPersonCanDelete))]
    public async Task An_upload_whose_event_was_deleted_keeps_the_half_of_its_dose_that_is_sent_again(string eventType)
    {
        await UploadAsync(eventType, carbs: 24);
        await DeleteEventAsync(eventType);
        (await DosesAsync()).Should().Be((2, 24));

        await UploadAsync(eventType, carbs: null);

        (await DosesAsync()).Should().Be((2, 0), "the insulin was sent again");
        (await ServedAsync()).Should().NotContain(t => t.EventType == eventType);

        await UploadAsync(eventType, carbs: 30, insulin: null);

        (await DosesAsync()).Should().Be((0, 30));
        (await ServedAsync()).Should().NotContain(t => t.EventType == eventType);
    }

    /// <summary>
    /// A person made the event a data exclusion, which stays, and is no treatment that reads serve. The half of the dose
    /// that is sent again stays as beside an event that a person deleted.
    /// </summary>
    [Theory]
    [InlineData("Exercise", false)]
    [InlineData("Temporary Override", false)]
    [InlineData("Temporary Target", false)]
    [InlineData("Exercise", true)]
    public async Task An_upload_whose_event_was_made_another_record_keeps_the_half_of_its_dose_that_is_sent_again(string eventType, bool deleted)
    {
        await UploadAsync(eventType, carbs: 24);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var span = $"/api/v4/state-spans/{db.StateSpans.Single().Id}";
        (await AuthenticatedClient.PutAsJsonAsync(span, new { category = "DataExclusion", state = "Moved" })).EnsureSuccessStatusCode();
        if (deleted)
            (await AuthenticatedClient.DeleteAsync(span)).EnsureSuccessStatusCode();

        await UploadAsync(eventType, carbs: null);

        (await DosesAsync()).Should().Be((2, 0), "the insulin was sent again");

        await UploadAsync(eventType, carbs: 30, insulin: null);

        (await DosesAsync()).Should().Be((0, 30));
        (await db.StateSpans.AsNoTracking().Select(s => s.Category).ToListAsync()).Should().Equal(deleted ? [] : ["DataExclusion"]);
    }

    private async Task<(double Insulin, double Carbs)> DosesAsync()
    {
        var served = await ServedAsync();
        return (served.Sum(t => t.Insulin ?? 0), served.Sum(t => t.Carbs ?? 0));
    }

    private async Task DeleteEventAsync(string eventType)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var route = eventType switch
        {
            "BG Check" => $"observations/bg-checks/{db.BGChecks.Single().Id}",
            "Site Change" => $"observations/device-events/{db.DeviceEvents.Single().Id}",
            "Temp Basal" => $"insulin/temp-basals/{db.TempBasals.Single().Id}",
            _ => $"state-spans/{db.StateSpans.Single().Id}",
        };
        (await AuthenticatedClient.DeleteAsync($"/api/v4/{route}")).EnsureSuccessStatusCode();
    }

    private async Task UploadAsync(string eventType, double? carbs, double? insulin = 2)
    {
        var treatment = new JsonObject
        {
            ["_id"] = Id,
            ["eventType"] = eventType,
            ["insulin"] = insulin,
            ["carbs"] = carbs,
            ["created_at"] = _at,
            ["notes"] = "synthetic text",
            ["duration"] = 30,
        };
        switch (eventType)
        {
            case "BG Check": (treatment["glucose"], treatment["glucoseType"], treatment["units"]) = (120, "Finger", "mg/dl"); break;
            case "Temporary Target": (treatment["targetTop"], treatment["targetBottom"]) = (120, 100); break;
            case "Temp Basal": (treatment["absolute"], treatment["rate"]) = (1.2, 1.2); break;
            case "Profile Switch": treatment["profile"] = "Day"; break;
        }

        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new JsonArray(treatment));
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task<List<(string? Id, string? EventType, double? Insulin, double? Carbs)>> ServedAsync() =>
        [.. JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/treatments?count=50"))!.AsArray()
            .Select(t => (t!["_id"]?.GetValue<string>(), t["eventType"]?.GetValue<string>(), t["insulin"]?.GetValue<double>(), t["carbs"]?.GetValue<double>()))];

    private List<(string? Id, string? EventType, double? Insulin, double? Carbs)> Told(string action) =>
        [.. Log.Served.Where(told => told.Action == action).Select(told => told.Treatment)
            .Select(t => (MongoObjectId.Coerce(t.Id), t.EventType, t.Insulin, t.Carbs))];

    /// <summary>What the sinks behind the clients' got as created: write-back sends it as it is.</summary>
    private List<Treatment> SentUpstream() =>
        [.. Log.Sent.Where(json => json.StartsWith('[')).SelectMany(json => JsonSerializer.Deserialize<List<Treatment>>(json)!)];
}
