using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// AAPS sends where a cannula or sensor went as <c>location</c> and <c>arrow</c> on its "Site Change"
/// and "Sensor Change" treatments, kept in a <see cref="SitePlacement"/> and read back from v1 and v3.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class SitePlacementRoundTripIntegrationTests : ApiIntegrationTestBase
{
    public SitePlacementRoundTripIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private const string Id = "66f0a1b2c3d4e0f6a7b8c9d0";

    private static readonly long Date = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds();

    private static JsonObject SiteChange(
        string? location = "Front Left Lower Abdomen", string? arrow = "Up Left", string eventType = "Site Change")
    {
        var treatment = new JsonObject
        {
            ["_id"] = Id,
            ["eventType"] = eventType,
            ["date"] = Date,
            ["created_at"] = DateTimeOffset.FromUnixTimeMilliseconds(Date).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            ["enteredBy"] = "openaps://AAPS",
        };
        if (location is not null)
            treatment["location"] = location;
        if (arrow is not null)
            treatment["arrow"] = arrow;
        return treatment;
    }

    private static async Task PostV1Async(HttpClient client, JsonObject treatment)
    {
        var post = await client.PostAsJsonAsync("/api/v1/treatments", new[] { treatment });
        post.StatusCode.Should().Be(HttpStatusCode.OK, await post.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_site_change_uploaded_on_v1_is_served_its_location_and_arrow_on_v1_and_v3()
    {
        var client = CreateAuthenticatedClient();
        await PostV1Async(client, SiteChange());

        foreach (var served in await ReadAsync(client))
        {
            ((string?)served["location"]).Should().Be("Front Left Lower Abdomen");
            ((string?)served["arrow"]).Should().Be("Up Left");
        }

        var placement = (await PlacementsAsync()).Should().ContainSingle().Subject;
        placement.Kind.Should().Be(nameof(SitePlacementKind.InfusionSite));
        placement.BodySite.Should().Be(nameof(BodySite.FrontLeftLowerAbdomen));
        placement.Arrow.Should().Be(nameof(SiteArrow.UpLeft));
        placement.Timestamp.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(Date).UtcDateTime);
        placement.DeviceEventId.Should().Be(await DeviceEventIdAsync());
    }

    [Fact]
    public async Task A_sensor_change_created_on_v3_is_served_its_location_and_arrow_on_v1_and_v3()
    {
        var client = CreateAuthenticatedClient();
        var treatment = SiteChange("Back Right Upper Arm", "Center", "Sensor Change");
        treatment.Remove("_id");
        treatment.Remove("created_at");
        treatment["identifier"] = "aaps-sensor-1";
        treatment["utcOffset"] = 0;
        treatment["app"] = "AAPS";
        var post = await client.PostAsJsonAsync("/api/v3/treatments", treatment);
        post.IsSuccessStatusCode.Should().BeTrue(await post.Content.ReadAsStringAsync());

        foreach (var served in await ReadAsync(client))
        {
            ((string?)served["location"]).Should().Be("Back Right Upper Arm");
            ((string?)served["arrow"]).Should().Be("Center");
        }

        (await PlacementsAsync()).Should().ContainSingle().Which.Kind.Should().Be(nameof(SitePlacementKind.Sensor));
    }

    [Fact]
    public async Task A_resend_with_only_a_new_location_moves_the_placement_keeps_its_arrow_and_reaches_v3_history()
    {
        var client = CreateAuthenticatedClient();
        await PostV1Async(client, SiteChange());
        await SettleHistoryAsync();
        var before = await DeviceEventStampAsync();

        await PostV1Async(client, SiteChange("Front Right Lower Abdomen", arrow: null));

        foreach (var served in await ReadAsync(client))
        {
            ((string?)served["location"]).Should().Be("Front Right Lower Abdomen");
            ((string?)served["arrow"]).Should().Be("Up Left");
        }

        (await PlacementsAsync()).Should().ContainSingle("a resent treatment updates its placement, never adds a second");
        (await DeviceEventStampAsync()).Should().BeAfter(before, "the event's row is touched so v3 history serves it again");

        var since = new DateTimeOffset(before, TimeSpan.Zero).ToUnixTimeMilliseconds() + 1;
        var history = await GetAsync(client, $"/api/v3/treatments/history/{since}");
        history["result"]!.AsArray().Select(t => (string?)t!["location"])
            .Should().Contain("Front Right Lower Abdomen");
    }

    [Fact]
    public async Task A_v3_patch_with_only_a_location_moves_the_placement()
    {
        var client = CreateAuthenticatedClient();
        await PostV1Async(client, SiteChange());
        var identifier = await IdentifierAsync(client);

        var patch = await client.PatchAsync($"/api/v3/treatments/{identifier}",
            new StringContent("""{"location":"Side Left Upper Thigh"}""", Encoding.UTF8, "application/json"));
        patch.IsSuccessStatusCode.Should().BeTrue(await patch.Content.ReadAsStringAsync());

        foreach (var served in await ReadAsync(client))
        {
            ((string?)served["location"]).Should().Be("Side Left Upper Thigh");
            ((string?)served["arrow"]).Should().Be("Up Left");
        }
    }

    [Fact]
    public async Task A_whole_document_v1_put_without_location_or_arrow_keeps_the_placement()
    {
        var client = CreateAuthenticatedClient();
        await PostV1Async(client, SiteChange());

        var edited = SiteChange(location: null, arrow: null);
        edited["notes"] = "edited";
        var put = await client.PutAsJsonAsync("/api/v1/treatments", edited);
        put.IsSuccessStatusCode.Should().BeTrue(await put.Content.ReadAsStringAsync());

        foreach (var served in await ReadAsync(client))
        {
            ((string?)served["notes"]).Should().Be("edited");
            ((string?)served["location"]).Should().Be("Front Left Lower Abdomen");
            ((string?)served["arrow"]).Should().Be("Up Left");
        }
    }

    [Fact]
    public async Task None_removes_a_placement_in_a_zone_aaps_knows_as_an_audited_soft_delete()
    {
        var client = CreateAuthenticatedClient();
        await PostV1Async(client, SiteChange());

        await PostV1Async(client, SiteChange("<none>", "<none>"));

        foreach (var served in await ReadAsync(client))
            served.AsObject().Select(p => p.Key).Should().NotContain(["location", "arrow"]);

        var placement = (await PlacementsAsync()).Should().ContainSingle().Subject;
        placement.DeletedAt.Should().NotBeNull();
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<MutationAuditLogEntity>().IgnoreQueryFilters()
                .Where(a => a.EntityId == placement.Id).Select(a => a.Action).ToListAsync())
            .Should().Contain("delete");
    }

    [Theory]
    [InlineData("Front Left Forearm")]
    [InlineData("Back Right Calf")]
    [InlineData("Other")]
    [InlineData("Left Earlobe")]
    public async Task None_is_an_echo_for_a_zone_aaps_cannot_hold(string zone)
    {
        var client = CreateAuthenticatedClient();
        await PostV1Async(client, SiteChange(zone));

        await PostV1Async(client, SiteChange("<none>", arrow: null));

        foreach (var served in await ReadAsync(client))
            ((string?)served["location"]).Should().Be(zone);
        (await PlacementsAsync()).Should().ContainSingle().Which.DeletedAt.Should().BeNull();
    }

    [Theory]
    [InlineData("FrontRightForearm", "Front Right Forearm")]
    [InlineData("FrontLeftForearm", "Front Left Forearm")]
    [InlineData("BackRightCalf", "Back Right Calf")]
    [InlineData("BackLeftCalf", "Back Left Calf")]
    public async Task A_row_that_an_earlier_version_stored_in_a_zone_the_map_dropped_is_served_and_kept(string stored, string zone)
    {
        var client = CreateAuthenticatedClient();
        await PostV1Async(client, SiteChange());
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            await db.SitePlacements.ExecuteUpdateAsync(s => s.SetProperty(p => p.BodySite, stored));

        foreach (var served in await ReadAsync(client))
            ((string?)served["location"]).Should().Be(zone);

        await PostV1Async(client, SiteChange("<none>", arrow: null));
        await PostV1Async(client, SiteChange(zone, "Down"));

        foreach (var served in await ReadAsync(client))
            ((string?)served["location"], (string?)served["arrow"]).Should().Be((zone, "Down"));
        var placement = (await PlacementsAsync()).Should().ContainSingle().Subject;
        (placement.BodySite, placement.RawBodySite, placement.DeletedAt).Should().Be((nameof(BodySite.Other), zone, null));
    }

    [Fact]
    public async Task An_unknown_location_and_arrow_are_served_back_unchanged()
    {
        var client = CreateAuthenticatedClient();
        await PostV1Async(client, SiteChange("Left Earlobe", "Sideways"));

        foreach (var served in await ReadAsync(client))
        {
            ((string?)served["location"]).Should().Be("Left Earlobe");
            ((string?)served["arrow"]).Should().Be("Sideways");
        }

        var placement = (await PlacementsAsync()).Should().ContainSingle().Subject;
        (placement.BodySite, placement.RawBodySite, placement.Arrow, placement.RawArrow)
            .Should().Be((nameof(BodySite.Other), "Left Earlobe", (string?)null, "Sideways"));
    }

    [Fact]
    public async Task A_site_change_without_a_location_or_arrow_has_no_placement_and_serves_neither()
    {
        var client = CreateAuthenticatedClient();
        await PostV1Async(client, SiteChange(location: null, arrow: null));

        foreach (var served in await ReadAsync(client))
            served.AsObject().Select(p => p.Key).Should().NotContain(["location", "arrow"]);
        (await PlacementsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_location_on_another_device_event_makes_no_placement()
    {
        var client = CreateAuthenticatedClient();
        await PostV1Async(client, SiteChange(eventType: "Insulin Change"));

        (await PlacementsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_arrow_alone_updates_a_placement_and_writes_nothing_without_one()
    {
        var client = CreateAuthenticatedClient();
        await PostV1Async(client, SiteChange(location: null, arrow: "Up"));
        (await PlacementsAsync()).Should().BeEmpty("an arrow with no location on an event with no placement writes nothing");

        await PostV1Async(client, SiteChange(arrow: "Up"));
        await PostV1Async(client, SiteChange(location: null, arrow: "Down"));
        foreach (var served in await ReadAsync(client))
            ((string?)served["arrow"]).Should().Be("Down");

        await PostV1Async(client, SiteChange(location: null, arrow: "<none>"));
        foreach (var served in await ReadAsync(client))
        {
            ((string?)served["location"]).Should().Be("Front Left Lower Abdomen");
            served.AsObject().Select(p => p.Key).Should().NotContain("arrow");
        }
    }

    [Fact]
    public async Task Purging_a_source_deletes_its_placements()
    {
        const string source = "a-connector";
        await SeedPlacementAsync(source);

        await InScopeAsync(s => s.GetRequiredService<ISourceOwnedDataPurge>()
            .SoftDeleteAsync(RecordSelector.ForSource(source), CancellationToken.None));

        (await PlacementsAsync()).Should().ContainSingle().Which.DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task The_demo_purge_deletes_demo_placements_and_keeps_others()
    {
        await SeedPlacementAsync(DataSources.DemoService);
        var real = await SeedPlacementAsync("real-connector");

        await InScopeAsync(s => s.GetRequiredService<IDemoDataPurge>().PurgeTreatmentsAsync(
            new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
            CancellationToken.None));

        (await PlacementsAsync()).Select(p => p.Id).Should().Equal(real);
    }

    [Fact]
    public async Task A_non_string_location_or_arrow_is_read_leniently_and_the_rest_of_the_body_is_stored()
    {
        var client = CreateAuthenticatedClient();
        var note = SiteChange(eventType: "Note");
        note["location"] = new JsonObject { ["lat"] = 1, ["lon"] = 2 };
        note["arrow"] = 3;
        note["notes"] = "kept";

        await PostV1Async(client, note);

        var served = (await GetAsync(client, "/api/v1/treatments")).AsArray().Should().ContainSingle().Subject!;
        ((string?)served["eventType"], (string?)served["notes"], (string?)served["enteredBy"])
            .Should().Be(("Note", "kept", "openaps://AAPS"));
        (await PlacementsAsync()).Should().BeEmpty();
    }

    /// <remarks>
    /// The table lock lets both uploads read the event with no placement and holds each at its write
    /// until both wait there. One then inserts; the unique live placement refuses the other's insert,
    /// which reads again and applies its edit to that row, so the edit written last is the one kept.
    /// </remarks>
    [Fact]
    public async Task Two_concurrent_first_placements_of_one_event_both_store_one_whole_placement()
    {
        var client = CreateAuthenticatedClient();
        await PostV1Async(client, SiteChange(location: null, arrow: null));
        await using var holder = await OpenPostgresAsync();
        var hold = await holder.BeginTransactionAsync();
        await using (var take = new NpgsqlCommand("LOCK TABLE site_placements IN SHARE ROW EXCLUSIVE MODE", holder, hold))
            await take.ExecuteNonQueryAsync();

        var first = client.PostAsJsonAsync("/api/v1/treatments", new[] { SiteChange("Front Left Lower Abdomen", "Up") });
        var second = client.PostAsJsonAsync("/api/v1/treatments", new[] { SiteChange("Side Right Upper Thigh", "Down") });
        await Eventually.UntilAsync("both uploads to wait at their placement write", async () =>
        {
            await using var waiting = new NpgsqlCommand(
                """
                SELECT count(DISTINCT l.pid) FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid
                WHERE NOT l.granted AND a.datname = current_database()
                """, holder, hold);
            return (long)(await waiting.ExecuteScalarAsync())! == 2;
        });
        await hold.CommitAsync();

        foreach (var answer in await Task.WhenAll(first, second))
            answer.StatusCode.Should().Be(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync());
        var live = (await PlacementsAsync()).Should().ContainSingle().Subject;
        live.DeletedAt.Should().BeNull();
        (live.BodySite, live.Arrow).Should().BeOneOf(
            (nameof(BodySite.FrontLeftLowerAbdomen), nameof(SiteArrow.Up)),
            (nameof(BodySite.SideRightUpperThigh), nameof(SiteArrow.Down)));
        var location = live.BodySite == nameof(BodySite.FrontLeftLowerAbdomen) ? "Front Left Lower Abdomen" : "Side Right Upper Thigh";
        foreach (var served in await ReadAsync(client))
            ((string?)served["location"]).Should().Be(location);
    }

    private async Task<Guid> SeedPlacementAsync(string source)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var placement = new SitePlacementEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Fixture.TenantId,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Date).UtcDateTime,
            Kind = nameof(SitePlacementKind.InfusionSite),
            BodySite = nameof(BodySite.BackLeftButtock),
            DataSource = source,
        };
        db.SitePlacements.Add(placement);
        await db.SaveChangesAsync();
        return placement.Id;
    }

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(
            new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false));
        return await action(scope.ServiceProvider);
    }

    private async Task<List<SitePlacementEntity>> PlacementsAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.SitePlacements.IgnoreQueryFilters().AsNoTracking().OrderBy(p => p.Id).ToListAsync();
    }

    private async Task<Guid> DeviceEventIdAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.DeviceEvents.AsNoTracking().Select(e => e.Id).SingleAsync();
    }

    private async Task<DateTime> DeviceEventStampAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.DeviceEvents.AsNoTracking().Select(e => e.SysUpdatedAt).SingleAsync();
    }

    private static async Task<string> IdentifierAsync(HttpClient client)
    {
        var list = await GetAsync(client, "/api/v3/treatments");
        return list["result"]!.AsArray().Should().ContainSingle().Subject!["identifier"]!.GetValue<string>();
    }

    private async Task<JsonNode[]> ReadAsync(HttpClient client)
    {
        await SettleHistoryAsync();
        var v1 = await GetAsync(client, "/api/v1/treatments");
        var byId = await GetAsync(client, $"/api/v3/treatments/{await IdentifierAsync(client)}");
        return [v1.AsArray().Should().ContainSingle().Subject!, byId["result"]!];
    }

    private static async Task<JsonNode> GetAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }
}
