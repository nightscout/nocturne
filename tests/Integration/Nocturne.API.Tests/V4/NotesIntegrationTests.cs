using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Auth;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.V4;

/// <summary>
/// A member's notes from entry to the chart and the search: linked to a dose, named, unchanged for v1 clients, and
/// kept from a share link that shows treatments.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class NotesIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly string _linked = $"pizza {Guid.NewGuid():N}";
    private readonly string _alone = $"stressed {Guid.NewGuid():N}";
    private readonly DateTimeOffset _at = DateTimeOffset.UtcNow.AddMinutes(-20);
    private HttpClient _member = null!;
    private HttpClient? _share;

    private string Chart =>
        $"/api/v4/ChartData/dashboard?startTime={_at.AddHours(-1).ToUnixTimeMilliseconds()}&endTime={_at.AddHours(1).ToUnixTimeMilliseconds()}";

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await using var conn = await OpenPostgresAsync();
        var (id, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, "Anna");
        _member = AuthTestHelpers.CreateBearerClient(Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, id));

        var bolus = await PostAsync("/api/v4/insulin/boluses", new { timestamp = _at, insulin = 4.5 });
        var note = await PostAsync(
            "/api/v4/observations/notes", new { timestamp = _at, text = _linked, correlationId = bolus["correlationId"]!.GetValue<Guid>() });
        note["correlationId"]!.GetValue<Guid>().Should().Be(bolus["correlationId"]!.GetValue<Guid>());
        await PostAsync("/api/v4/observations/notes", new { timestamp = _at.AddMinutes(5), text = _alone });
    }

    public override async Task DisposeAsync()
    {
        if (_share is not null)
        {
            _share.Dispose();
            using var disable = await _member.DeleteAsync("/api/v4/share");
            disable.EnsureSuccessStatusCode();
        }

        _member.Dispose();
        await base.DisposeAsync();
    }

    [Fact]
    public async Task A_member_reads_the_notes_with_their_writer_on_the_chart_and_by_a_search()
    {
        var notes = (await GetAsync(_member, Chart))["notes"]!.AsArray();

        notes.Select(n => (n!["text"]!.GetValue<string>(), n["standsAlone"]!.GetValue<bool>(), n["author"]!.GetValue<string>()))
            .Should().BeEquivalentTo([(_linked, false, "Anna"), (_alone, true, "Anna")]);

        var found = (await GetAsync(_member, $"/api/v4/observations/notes/search?query={Uri.EscapeDataString(_alone.ToUpperInvariant())}"))["data"]!.AsArray();
        found.Should().ContainSingle();
        found[0]!["author"]!.GetValue<string>().Should().Be("Anna");
        found[0]!.AsObject().Select(p => p.Key).Should().NotContain("createdBySubjectId");
    }

    [Fact]
    public async Task A_v1_client_reads_the_linked_note_as_a_treatment_of_its_own()
    {
        var treatments = JsonNode.Parse(await _member.GetStringAsync("/api/v1/treatments?count=5"))!.AsArray();

        var note = treatments.Should().ContainSingle(t => t!["notes"] != null && t["notes"]!.GetValue<string>() == _linked).Subject!;
        note["eventType"]!.GetValue<string>().Should().Be("Note");
        note["insulin"]?.GetValue<double?>().Should().BeNull();
        note.ToJsonString().Should().NotContain("Anna");
        treatments.Should().ContainSingle(t => t!["insulin"] != null && t["insulin"]!.GetValue<double>() == 4.5)
            .Which!["notes"]?.GetValue<string>().Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task A_share_link_that_shows_treatments_gets_no_note()
    {
        var share = await ShareTreatmentsAsync();

        var chart = await GetAsync(share, Chart);
        chart["bolusMarkers"]!.AsArray().Should().NotBeEmpty("the share was granted treatments.read");
        chart["notes"]!.AsArray().Should().BeEmpty();
        using var search = await share.GetAsync("/api/v4/observations/notes/search");
        search.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private async Task<JsonObject> PostAsync(string path, object body)
    {
        using var response = await _member.PostAsJsonAsync(path, body);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    private static async Task<JsonObject> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    private async Task<HttpClient> ShareTreatmentsAsync()
    {
        using var rotate = await _member.PostAsync("/api/v4/share/rotate", null);
        rotate.StatusCode.Should().Be(HttpStatusCode.OK, await rotate.Content.ReadAsStringAsync());
        var url = (await rotate.Content.ReadFromJsonAsync<JsonObject>())!["url"]!.GetValue<string>();
        using (var scopes = await _member.PutAsJsonAsync("/api/v4/share/scopes", new { scopes = new[] { "glucose.read", "treatments.read" } }))
            scopes.StatusCode.Should().Be(HttpStatusCode.OK, await scopes.Content.ReadAsStringAsync());

        _share = Fixture.CreateApexClient();
        _share.DefaultRequestHeaders.Host = new Uri(url).Authority;
        var share = _share;
        await Eventually.UntilAsync(
            "the share host to serve treatments",
            async () => (await share.GetAsync("/api/v1/treatments?count=5")).IsSuccessStatusCode);
        return share;
    }
}
