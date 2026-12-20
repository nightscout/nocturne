using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A reading stored under a uuid legacy id is served under the 24-hex prefix of that uuid, and that id
/// reaches it for every read, edit and delete, as the id Nightscout serves a document under does.
/// </summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class EntryUuidLegacyIdIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly DateTimeOffset _at = DateTimeOffset.UtcNow.AddMinutes(-30);

    [Theory]
    [InlineData("sgv")]
    [InlineData("mbg")]
    public async Task The_served_id_reads_the_reading(string type)
    {
        var (_, served) = await StoreAsync(type);

        (await GetAsync($"/api/v1/entries/{served}")).AsArray().Should().ContainSingle()
            .Which!["_id"]!.GetValue<string>().Should().Be(served);
        (await GetAsync($"/api/v3/entries/{served}"))["result"]!["identifier"]!.GetValue<string>().Should().Be(served);
    }

    [Theory]
    [InlineData("sgv", "v1 put")]
    [InlineData("sgv", "v3 put")]
    [InlineData("sgv", "v3 patch")]
    [InlineData("mbg", "v1 put")]
    [InlineData("mbg", "v3 patch")]
    public async Task An_edit_by_the_served_id_updates_the_reading(string type, string edit)
    {
        var (legacyId, served) = await StoreAsync(type);
        var document = new JsonObject
        {
            ["type"] = type,
            ["date"] = _at.ToUnixTimeMilliseconds(),
            ["device"] = "xDrip-DexcomG6",
            [type] = 150,
        };

        var response = edit switch
        {
            "v1 put" => await AuthenticatedClient.PutAsJsonAsync($"/api/v1/entries/{served}", document),
            "v3 put" => await AuthenticatedClient.PutAsJsonAsync($"/api/v3/entries/{served}", document),
            _ => await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/entries/{served}", new JsonObject { [type] = 150 }),
        };

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        (await LiveRowsAsync()).Should().ContainSingle("the edit names the stored reading, not a new one")
            .Which.Should().Be((legacyId, 150d));
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    public async Task A_delete_by_the_served_id_deletes_the_reading(string version)
    {
        var (_, served) = await StoreAsync("sgv");

        var response = await AuthenticatedClient.DeleteAsync($"/api/{version}/entries/{served}");

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        (await LiveRowsAsync()).Should().BeEmpty();
    }

    private async Task<(string LegacyId, string Served)> StoreAsync(string type)
    {
        var uuid = Guid.NewGuid();
        var legacyId = uuid.ToString();
        await WithTenantScopeAsync(async sp =>
        {
            if (type == "sgv")
            {
                await sp.GetRequiredService<ISensorGlucoseRepository>().BulkCreateAsync(
                    [new SensorGlucose { LegacyId = legacyId, Timestamp = _at.UtcDateTime, Mgdl = 120, Device = "xDrip-DexcomG6" }],
                    WriteOrigin.Live);
            }
            else
            {
                await sp.GetRequiredService<IMeterGlucoseRepository>().BulkCreateAsync(
                    [new MeterGlucose { LegacyId = legacyId, Timestamp = _at.UtcDateTime, Mgdl = 120, Device = "xDrip-DexcomG6" }],
                    WriteOrigin.Live);
            }

            return true;
        });
        return (legacyId, MongoObjectId.FromGuid(uuid));
    }

    private async Task<JsonNode> GetAsync(string url)
    {
        var response = await AuthenticatedClient.GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    private async Task<List<(string?, double)>> LiveRowsAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var sensor = await db.SensorGlucose.AsNoTracking().Select(r => new { r.LegacyId, r.Mgdl }).ToListAsync();
        var meter = await db.MeterGlucose.AsNoTracking().Select(r => new { r.LegacyId, r.Mgdl }).ToListAsync();
        return [.. sensor.Concat(meter).Select(r => (r.LegacyId, r.Mgdl))];
    }
}
