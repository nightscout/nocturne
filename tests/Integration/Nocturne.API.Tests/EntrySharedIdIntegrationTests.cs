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
/// A client may upload a reading under an id that also names another stored reading: its own uuid, or the 24-hex
/// prefix it is served by. An edit by that id changes the reading a GET of it serves, and no other.
/// </summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class EntrySharedIdIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly DateTimeOffset _first = At(-180);
    private readonly DateTimeOffset _second = At(-60);

    private static DateTimeOffset At(int minutes) =>
        DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddMinutes(minutes).ToUnixTimeMilliseconds());

    [Theory]
    [InlineData("v3 put")]
    [InlineData("v3 patch")]
    public async Task An_edit_by_a_readings_uuid_leaves_the_reading_uploaded_under_that_uuid(string edit)
    {
        var id = await StoreUnkeyedAsync();
        await UploadAsync(id.ToString(), "sgv", 202);

        (await SgvOfAsync(id.ToString())).Should().Be(101);
        await EditAsync(edit, id.ToString(), "sgv", 111, _first);

        (await LiveAsync()).Should().BeEquivalentTo([("sgv", 111d, _first), ("sgv", 202d, _second)]);
        (await SgvOfAsync(id.ToString())).Should().Be(111);
    }

    [Theory]
    [InlineData("v1 put")]
    [InlineData("v3 put")]
    [InlineData("v3 patch")]
    public async Task An_edit_of_a_meter_reading_leaves_the_sensor_reading_its_id_prefixes(string edit)
    {
        var served = MongoObjectId.FromGuid(await StoreUnkeyedAsync());
        await UploadAsync(served, "mbg", 150);

        await EditAsync(edit, served, "mbg", 155, _second);

        (await LiveAsync()).Should().BeEquivalentTo([("sgv", 101d, _first), ("mbg", 155d, _second)]);
    }

    /// <summary>The moved reading may not take the id the other one holds, which would write over it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_move_to_the_table_of_a_reading_that_holds_the_id_keeps_both(bool uploadedUnderTheServedId)
    {
        var id = await StoreUnkeyedAsync();
        await UploadAsync(uploadedUnderTheServedId ? MongoObjectId.FromGuid(id) : id.ToString(), "mbg", 150);

        await EditAsync("v3 put", id.ToString(), "mbg", 111, _first);

        (await LiveAsync()).Should().BeEquivalentTo([("mbg", 111d, _first), ("mbg", 150d, _second)]);
    }

    [Fact]
    public async Task A_v3_resend_matched_by_its_time_updates_that_reading_and_not_the_one_its_id_names()
    {
        var id = await StoreUnkeyedAsync();
        await UploadAsync(id.ToString(), "sgv", 202);

        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v3/entries", new JsonObject
        {
            ["type"] = "sgv",
            ["sgv"] = 205,
            ["date"] = _second.ToUnixTimeMilliseconds(),
            ["device"] = "other",
            ["app"] = "test",
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await LiveAsync()).Should().BeEquivalentTo([("sgv", 101d, _first), ("sgv", 205d, _second)]);
    }

    [Fact]
    public async Task A_move_to_the_table_of_a_reading_uploaded_under_the_same_id_keeps_both()
    {
        var id = MongoObjectId.NewObjectId();
        await UploadAsync(id, "sgv", 101, _first);
        await UploadAsync(id, "mbg", 150);

        await EditAsync("v1 put", id, "mbg", 111, _first);

        (await LiveAsync()).Should().BeEquivalentTo([("mbg", 111d, _first), ("mbg", 150d, _second)]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_edit_that_marks_a_reading_invalid_deletes_that_one_alone(bool namesTheMeterReading)
    {
        var id = await StoreUnkeyedAsync();
        var served = MongoObjectId.FromGuid(id);
        await UploadAsync(namesTheMeterReading ? served : id.ToString(), "mbg", 150);

        var response = await AuthenticatedClient.PutAsJsonAsync($"/api/v1/entries/{served}", new JsonObject
        {
            ["type"] = "mbg",
            ["mbg"] = 150,
            ["date"] = _second.ToUnixTimeMilliseconds(),
            ["isValid"] = false,
        });

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        (await LiveAsync()).Should().Equal(namesTheMeterReading ? ("sgv", 101d, _first) : ("mbg", 150d, _second));
    }

    /// <summary>Stores a sensor reading with no legacy id, as a connector may, and returns its own id.</summary>
    private async Task<Guid> StoreUnkeyedAsync() => await WithTenantScopeAsync(async sp =>
    {
        var stored = await sp.GetRequiredService<ISensorGlucoseRepository>().CreateAsync(
            new SensorGlucose { Timestamp = _first.UtcDateTime, Mgdl = 101, Device = "sensor" }, WriteOrigin.Live);
        return stored.Id;
    });

    private async Task UploadAsync(string id, string type, double value, DateTimeOffset? at = null)
    {
        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/entries", new JsonArray(new JsonObject
        {
            ["_id"] = id,
            ["type"] = type,
            [type] = value,
            ["date"] = (at ?? _second).ToUnixTimeMilliseconds(),
            ["device"] = "other",
        }));
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task EditAsync(string edit, string id, string type, double value, DateTimeOffset at)
    {
        var document = new JsonObject
        {
            ["type"] = type,
            [type] = value,
            ["date"] = at.ToUnixTimeMilliseconds(),
            ["device"] = at == _first ? "sensor" : "other",
            ["app"] = "test",
        };
        var response = edit switch
        {
            "v1 put" => await AuthenticatedClient.PutAsJsonAsync($"/api/v1/entries/{id}", document),
            "v3 put" => await AuthenticatedClient.PutAsJsonAsync($"/api/v3/entries/{id}", document),
            _ => await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/entries/{id}", new JsonObject { [type] = value }),
        };
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task<double> SgvOfAsync(string id)
    {
        var response = await AuthenticatedClient.GetAsync($"/api/v3/entries/{id}");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["result"]!["sgv"]!.GetValue<double>();
    }

    private async Task<List<(string Type, double Value, DateTimeOffset At)>> LiveAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var sensor = await db.SensorGlucose.AsNoTracking().Select(r => new { r.Mgdl, r.Timestamp }).ToListAsync();
        var meter = await db.MeterGlucose.AsNoTracking().Select(r => new { r.Mgdl, r.Timestamp }).ToListAsync();
        return
        [
            .. sensor.Select(r => ("sgv", r.Mgdl, new DateTimeOffset(r.Timestamp))),
            .. meter.Select(r => ("mbg", r.Mgdl, new DateTimeOffset(r.Timestamp))),
        ];
    }
}
