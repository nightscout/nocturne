using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A reading dated too far ahead (<see cref="FutureDatedReadings"/>) is refused alone, whoever sends it, and the owner
/// finds the cause and the count in the rejected uploads.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class FutureDatedReadingIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Source = "test-connector";

    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    private Entry Reading(DateTimeOffset at) => new()
    {
        Id = MongoObjectId.NewObjectId(),
        Type = "sgv",
        Sgv = 120,
        Mills = at.ToUnixTimeMilliseconds(),
        Device = "G7",
        DataSource = Source,
    };

    [Theory]
    [InlineData("synced entries")]
    [InlineData("synced readings")]
    [InlineData("import")]
    public async Task A_refused_reading_is_listed_with_its_cause(string path)
    {
        DateTimeOffset[] times = [_now.AddYears(2), _now.AddMinutes(-5), _now.AddYears(3)];
        await WithTenantScopeAsync(async sp =>
        {
            switch (path)
            {
                case "synced entries":
                    await sp.GetRequiredService<IGlucosePublisher>().PublishEntriesAsync(times.Select(Reading), Source, WriteOrigin.Live);
                    break;
                case "synced readings":
                    await sp.GetRequiredService<IGlucosePublisher>().PublishSensorGlucoseAsync(
                        times.Select(at => new SensorGlucose { Timestamp = at.UtcDateTime, Mgdl = 120, Device = "G7", DataSource = Source }),
                        Source, WriteOrigin.Live);
                    break;
                default:
                    var imported = await sp.GetRequiredService<IEntryService>().ImportEntriesAsync([.. times.Select(Reading)]);
                    (imported.RefusedAlone, imported.SkippedUnsupported).Should().Be((2, 0));
                    break;
            }

            return true;
        });

        await ShouldListAsync(Source, 2);
    }

    [Fact]
    public async Task An_uploader_reads_why_its_reading_is_not_stored()
    {
        JsonObject Upload(DateTimeOffset at) => new()
        {
            ["type"] = "sgv",
            ["sgv"] = 120,
            ["date"] = at.ToUnixTimeMilliseconds(),
            ["device"] = "G7",
        };

        var response = await AuthenticatedClient.PostAsJsonAsync(
            "/api/v1/entries", new JsonArray(Upload(_now.AddYears(2)), Upload(_now.AddMinutes(-5))));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var echoed = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray();
        echoed.Select(e => e!["nocturneError"]?.GetValue<string>()).Should().Equal(FutureDatedReadings.Message, null);
        await ShouldListAsync("api", 1);
    }

    [Theory]
    [InlineData("v1 PUT")]
    [InlineData("socket dbUpdate")]
    public async Task An_edit_that_dates_a_reading_too_far_ahead_changes_nothing(string path)
    {
        var id = MongoObjectId.NewObjectId();
        var stored = _now.AddMinutes(-5).ToUnixTimeMilliseconds();
        JsonObject Dated(long date) => new()
        {
            ["type"] = "sgv",
            ["sgv"] = 120,
            ["date"] = date,
            ["device"] = "G7",
        };
        var posted = Dated(stored);
        posted["_id"] = id;
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/entries", new JsonArray(posted))).StatusCode.Should().Be(HttpStatusCode.OK);

        var ahead = _now.AddYears(5).ToUnixTimeMilliseconds();
        if (path == "v1 PUT")
        {
            var response = await AuthenticatedClient.PutAsJsonAsync($"/api/v1/entries/{id}", Dated(ahead));
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).Should().Contain(FutureDatedReadings.Message);
        }
        else
        {
            var response = await AuthenticatedClient.PostAsJsonAsync("/api/v4/legacy-socket", new JsonObject
            {
                ["event"] = "dbUpdate",
                ["message"] = new JsonObject
                {
                    ["collection"] = "entries",
                    ["_id"] = id,
                    ["data"] = new JsonObject { ["date"] = ahead },
                },
                ["authorized"] = true,
            });
            (await response.Content.ReadAsStringAsync()).Should().Contain("Unable to process update");
        }

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.SensorGlucose.SingleAsync()).Timestamp.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(stored).UtcDateTime);
        await ShouldListAsync("api", 1);
    }

    [Theory]
    [InlineData("sensor", "mgdl")]
    [InlineData("meter", "mgdl")]
    [InlineData("calibrations", "slope")]
    public async Task A_v4_write_of_a_reading_past_the_margin_is_refused_whole(string readings, string value)
    {
        var route = $"/api/v4/glucose/{readings}";
        JsonObject At(DateTimeOffset at) => new() { ["timestamp"] = at.ToString("O"), [value] = 120 };
        var client = AuthenticatedClient;

        var created = await client.PostAsJsonAsync(route, At(_now.AddHours(23)));
        created.StatusCode.Should().Be(HttpStatusCode.Created, "the margin leaves room for a wrong time zone");
        var stored = JsonNode.Parse(await created.Content.ReadAsStringAsync())!["id"]!.GetValue<string>();

        HttpResponseMessage[] refused =
        [
            await client.PostAsJsonAsync(route, At(_now.AddYears(2))),
            await client.PostAsJsonAsync($"{route}/bulk", new JsonArray(At(_now), At(_now.AddYears(2)))),
            await client.PutAsJsonAsync($"{route}/{stored}", At(_now.AddYears(2))),
        ];

        foreach (var response in refused)
        {
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).Should().Contain(FutureDatedReadings.Message);
        }

        (await refused[1].Content.ReadAsStringAsync()).Should().Contain("at index 1 is invalid");
        var listed = JsonNode.Parse(await client.GetStringAsync(route))!["data"]!.AsArray();
        listed.Should().ContainSingle();
        DateTimeOffset.Parse(listed[0]!["timestamp"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture)
            .Should().BeCloseTo(_now.AddHours(23), TimeSpan.FromSeconds(1));
    }

    private async Task ShouldListAsync(string origin, int occurrences)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.SensorGlucose.CountAsync()).Should().Be(1);
        var kept = await db.RejectedUploads.SingleAsync();
        (kept.RecordType, kept.Reason, kept.Origin, kept.Device, kept.Occurrences)
            .Should().Be(("entry", FutureDatedReadings.Message, origin, "G7", occurrences));
        kept.Payload.Should().Be("{}", "the list keeps no glucose value");
    }
}
