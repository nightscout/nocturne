using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// Every delete that names stored rows, not one treatment, announces the removal of the treatment v1 and v3
/// clients hold: each v4 delete route, a v1 time range and a pull.
/// </summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class TreatmentRowDeleteIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly DateTimeOffset _at = DateTimeOffset.UtcNow.AddMinutes(-30);

    public static TheoryData<string, string> Routes => new()
    {
        { "Correction Bolus", "insulin/boluses" },
        { "Carb Correction", "nutrition/carbs" },
        { "Temp Basal", "insulin/temp-basals" },
        { "BG Check", "observations/bg-checks" },
        { "Note", "observations/notes" },
        { "Site Change", "observations/device-events" },
        { "Temporary Override", "state-spans" },
    };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_v4_delete_announces_the_removal_of_the_treatment(string eventType, string route)
    {
        await UploadAsync(eventType);
        var row = await SingleRowAsync(route);
        var held = (await InScopeAsync(s => s.GetTreatmentsAsync(find: null, count: 100))).Single().Id;
        var log = Broadcasts();

        (await AuthenticatedClient.DeleteAsync($"/api/v4/{route}/{row}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        log.DeletedTreatments.Should().Equal(held);

        log.Clear();
        (await AuthenticatedClient.PostAsync($"/api/v4/{route}/{row}/restore", null)).StatusCode.Should().Be(HttpStatusCode.OK);

        log.DeletedTreatments.Should().BeEmpty();
        log.Sent.Should().Contain(body => body.Contains($"\"_id\":\"{MongoObjectId.Coerce(held)}\""), "a client that dropped the treatment holds it again");
    }

    [Theory]
    [InlineData("Correction Bolus", "insulin/boluses")]
    [InlineData("Carb Correction", "nutrition/carbs")]
    [InlineData("Note", "observations/notes")]
    [InlineData("Site Change", "observations/device-events")]
    [InlineData("Correction Bolus", "insulin/boluses", "/own")]
    [InlineData("Carb Correction", "nutrition/carbs", "/own")]
    public async Task A_v4_delete_by_sync_id_announces_the_removal_of_the_treatment(string eventType, string route, string own = "")
    {
        await UploadAsync(eventType);
        var row = await SingleRowAsync(route);
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            _ = route switch
            {
                "insulin/boluses" => await db.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.DataSource, "loop").SetProperty(b => b.SyncIdentifier, "sync-1")),
                "nutrition/carbs" => await db.CarbIntakes.ExecuteUpdateAsync(s => s.SetProperty(b => b.DataSource, "loop").SetProperty(b => b.SyncIdentifier, "sync-1")),
                "observations/notes" => await db.Notes.ExecuteUpdateAsync(s => s.SetProperty(b => b.DataSource, "loop").SetProperty(b => b.SyncIdentifier, "sync-1")),
                _ => await db.DeviceEvents.ExecuteUpdateAsync(s => s.SetProperty(b => b.DataSource, "loop").SetProperty(b => b.SyncIdentifier, "sync-1")),
            };
        }

        var log = Broadcasts();
        (await AuthenticatedClient.DeleteAsync($"/api/v4/{route}/by-sync-id{own}?dataSource=loop&syncIdentifier=sync-1"))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        log.DeletedTreatments.Should().Equal(row.ToString());
    }

    [Fact]
    public async Task A_withdrawal_of_the_dose_clients_hold_sends_the_copy_another_source_reported()
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-30);
        await InScopeAsync(s => s.CreateTreatmentsAsync([Bolus(at, "androidaps")]));
        await InScopeAsync(s => s.CreateTreatmentsAsync([Bolus(at.AddMinutes(-2), "tidepool-connector")]));
        var held = (await InScopeAsync(s => s.GetTreatmentsAsync(find: null, count: 100))).Should().ContainSingle().Subject;
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            (await db.Boluses.Where(b => b.Id == Guid.Parse(held.Id!))
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.DataSource, "loop").SetProperty(b => b.SyncIdentifier, "sync-1"))).Should().Be(1);
        }

        var log = Broadcasts();
        (await AuthenticatedClient.DeleteAsync("/api/v4/insulin/boluses/by-sync-id/own?dataSource=loop&syncIdentifier=sync-1"))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var served = (await InScopeAsync(s => s.GetTreatmentsAsync(find: null, count: 100))).Should().ContainSingle().Subject;
        served.Id.Should().NotBe(held.Id);
        log.DeletedTreatments.Should().Equal(held.Id);
        log.Sent.Should().Contain(body => body.Contains($"\"_id\":\"{MongoObjectId.Coerce(served.Id)}\""));
    }

    [Fact]
    public async Task A_v1_time_range_announces_the_removal_of_each_treatment_in_it()
    {
        foreach (var (eventType, _) in Routes.Select(r => ((string)r[0], (string)r[1])))
            await UploadAsync(eventType);
        var served = await InScopeAsync(s => s.GetTreatmentsAsync(find: null, count: 100));
        var log = Broadcasts();

        var from = _at.AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        (await AuthenticatedClient.DeleteAsync($"/api/v1/treatments?find[created_at][$gte]={from}")).StatusCode.Should().Be(HttpStatusCode.OK);

        log.DeletedTreatments.Should().BeEquivalentTo(served.Select(t => t.Id)).And.HaveCount(Routes.Count());
        (await InScopeAsync(s => s.GetTreatmentsAsync(find: null, count: 100))).Should().BeEmpty();
    }

    [Fact]
    public async Task A_pull_announces_the_removal_of_a_treatment_it_deletes()
    {
        var id = await UploadAsync("Temporary Override", "nightscout-connector");
        var row = await SingleRowAsync("state-spans");
        var log = Broadcasts();

        await InScopeAsync(s => s.DeleteFromSourceAsync("nightscout-connector", new HashSet<string> { id }));

        log.DeletedTreatments.Should().Equal(row.ToString());
    }

    /// <summary>
    /// The events go to every client, so the copy served now is sent though the clamp of the member who deleted hides it.
    /// </summary>
    [Fact]
    public async Task A_clamped_members_time_range_sends_the_older_copy_that_is_served_now()
    {
        var day = DateTimeOffset.UtcNow.AddHours(-24);
        await InScopeAsync(s => s.CreateTreatmentsAsync([Bolus(day.AddMinutes(1), "androidaps")]));
        await InScopeAsync(s => s.CreateTreatmentsAsync([Bolus(day.AddMinutes(-2), "tidepool-connector")]));
        var held = (await InScopeAsync(s => s.GetTreatmentsAsync(find: null, count: 100))).Should().ContainSingle().Subject;
        var log = Broadcasts();

        await WithTenantScopeAsync(sp =>
        {
            sp.GetRequiredService<ICategoryReadContext>().ClampMemberHistory();
            return sp.GetRequiredService<ITreatmentService>().DeleteTreatmentsAsync(
                $"find[created_at][$gte]={day:yyyy-MM-ddTHH:mm:ss.fffZ}&find[created_at][$lte]={day.AddMinutes(30):yyyy-MM-ddTHH:mm:ss.fffZ}");
        });

        var served = (await InScopeAsync(s => s.GetTreatmentsAsync(find: null, count: 100))).Should().ContainSingle().Subject;
        served.Id.Should().NotBe(held.Id);
        log.DeletedTreatments.Should().Equal(held.Id);
        log.Sent.Should().Contain(body => body.Contains($"\"_id\":\"{MongoObjectId.Coerce(served.Id)}\""));
    }

    private async Task<string> UploadAsync(string eventType, string? source = null)
    {
        var id = Guid.NewGuid().ToString("N")[..24];
        var treatment = new JsonObject
        {
            ["_id"] = id,
            ["eventType"] = eventType,
            ["created_at"] = _at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        };
        foreach (var (name, value) in eventType switch
        {
            "Correction Bolus" => new JsonObject { ["insulin"] = 1.5 },
            "Carb Correction" => new JsonObject { ["carbs"] = 20 },
            "Temp Basal" => new JsonObject { ["absolute"] = 1.2, ["duration"] = 30 },
            "BG Check" => new JsonObject { ["glucose"] = 120, ["units"] = "mg/dl", ["glucoseType"] = "Finger" },
            "Note" => new JsonObject { ["notes"] = "walk" },
            "Temporary Override" => new JsonObject { ["duration"] = 30, ["reason"] = "run" },
            _ => new JsonObject(),
        })
            treatment[name] = value!.DeepClone();

        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new JsonArray(treatment));
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        if (source is not null)
        {
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            await db.StateSpans.ExecuteUpdateAsync(s => s.SetProperty(e => e.Source, source));
        }

        return id;
    }

    private async Task<Guid> SingleRowAsync(string route)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await (route switch
        {
            "insulin/boluses" => db.Boluses.Select(r => r.Id),
            "nutrition/carbs" => db.CarbIntakes.Select(r => r.Id),
            "insulin/temp-basals" => db.TempBasals.Select(r => r.Id),
            "observations/bg-checks" => db.BGChecks.Select(r => r.Id),
            "observations/notes" => db.Notes.Select(r => r.Id),
            "observations/device-events" => db.DeviceEvents.Select(r => r.Id),
            _ => db.StateSpans.Select(r => r.Id),
        }).SingleAsync();
    }

    private Task<T> InScopeAsync<T>(Func<ITreatmentService, Task<T>> act) =>
        WithTenantScopeAsync(sp => act(sp.GetRequiredService<ITreatmentService>()));

    private BroadcastLog Broadcasts()
    {
        var log = Fixture.Services.GetRequiredService<BroadcastLog>();
        log.Clear();
        return log;
    }

    private static Treatment Bolus(DateTimeOffset at, string source) => new()
    {
        Id = Guid.NewGuid().ToString("N")[..24],
        EventType = "Correction Bolus",
        Insulin = 2.35,
        Mills = at.ToUnixTimeMilliseconds(),
        DataSource = source,
    };
}
