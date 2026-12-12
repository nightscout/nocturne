using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Database;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The startup pass (<see cref="ConnectorDurationPass"/>) over rows as the Nightscout connector stored them before it
/// stopped keeping their uploaded duration: each is written by an uploader, which keeps it, then given the
/// connector's source. On real PostgreSQL under the runtime role and Row Level Security.
/// </summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class ConnectorDurationPassIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const double Uploaded = 29.999999966;
    private const double Rounded = 30;

    private const string UploaderTempBasal = "5f0c00000000000000005741";
    private const string ConnectorTempBasal = "5f0c00000000000000005742";
    private const string ConnectorTempTarget = "5f0c00000000000000005743";
    private const string ConnectorProfileSwitch = "5f0c00000000000000005744";

    private static readonly DateTimeOffset Anchor = new(2024, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static string At(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private static string At(long mills) => At(DateTimeOffset.FromUnixTimeMilliseconds(mills));

    /// <summary>Each row's table, the columns holding the key, its legacy id and its source.</summary>
    private static readonly (string Id, string Table, string Column, string LegacyId, string Source)[] Rows =
    [
        (UploaderTempBasal, "temp_basals", "additional_properties", "legacy_id", "data_source"),
        (ConnectorTempBasal, "temp_basals", "additional_properties", "legacy_id", "data_source"),
        (ConnectorTempTarget, "state_spans", "metadata", "original_id", "source"),
        (ConnectorProfileSwitch, "profile_activations", "additional_properties", "legacy_id", "data_source"),
    ];

    private static readonly string[] ConnectorIds = [ConnectorTempBasal, ConnectorTempTarget, ConnectorProfileSwitch];

    /// <summary>Each row's time, by which a read is matched to it: a span or an activation is served under an id of its own.</summary>
    private static readonly Dictionary<string, long> Times = new()
    {
        [UploaderTempBasal] = Anchor.ToUnixTimeMilliseconds(),
        [ConnectorTempBasal] = Anchor.AddHours(1).ToUnixTimeMilliseconds(),
        [ConnectorTempTarget] = Anchor.AddHours(2).ToUnixTimeMilliseconds(),
        [ConnectorProfileSwitch] = Anchor.AddHours(3).ToUnixTimeMilliseconds(),
    };

    [Fact]
    public async Task AConnectorRowServesItsDurationWhole_AndAnUploadersKeepsItsFraction()
    {
        await StoreAsync();

        await using (var conn = await OpenPostgresAsync())
        {
            foreach (var row in Rows)
                (await KeepsKeyAsync(conn, row.Id)).Should().BeTrue($"{row.Id} is stored with the duration it was uploaded with");
        }
        await ClearCachesAsync();
        (await V1Async())[ConnectorTempBasal].Should().Be(Uploaded, "the key is what serves the fraction");

        var summary = await ConnectorDurationPass.RunAsync(Fixture.Services);
        await ClearCachesAsync();

        (summary.Rows, summary.FailedTenants.Count).Should().Be((ConnectorIds.Length, 0));
        foreach (var read in new Func<Task<Dictionary<string, double>>>[] { V1Async, DDataAsync })
        {
            var served = await read();
            served[UploaderTempBasal].Should().Be(Uploaded);
            foreach (var id in ConnectorIds)
                served[id].Should().Be(Rounded, $"{id} is the connector's");
        }
    }

    [Fact]
    public async Task ASecondRunChangesNothing()
    {
        await StoreAsync();
        await ConnectorDurationPass.RunAsync(Fixture.Services);
        var before = await StoredJsonAsync();

        var again = await ConnectorDurationPass.RunAsync(Fixture.Services);

        again.Rows.Should().Be(0);
        (await StoredJsonAsync()).Should().Equal(before);
    }

    [Fact]
    public async Task ATenantsRunLeavesAnotherTenantsRows_AndTheWholeRunReachesThem()
    {
        await StoreAsync();
        var other = Guid.CreateVersion7();
        await using var conn = await OpenPostgresAsync();
        await conn.SeedTenantAsync(other);
        await conn.ExecuteAsync(
            """
            INSERT INTO temp_basals
            SELECT (jsonb_populate_record(NULL::temp_basals, to_jsonb(t) || jsonb_build_object(
                'id', @id, 'tenant_id', @tenant, 'device_id', NULL, 'patient_device_id', NULL,
                'aps_snapshot_id', NULL, 'writer_grant_id', NULL))).*
            FROM temp_basals t WHERE legacy_id = @legacyId
            """,
            ("id", Guid.CreateVersion7()), ("tenant", other), ("legacyId", ConnectorTempBasal));

        var contexts = Fixture.Services.GetRequiredService<INocturneDbContextFactory>();
        (await ConnectorDurationPass.RunForTenantAsync(contexts, Fixture.TenantId, CancellationToken.None))
            .Should().Be(ConnectorIds.Length);

        (await OtherTenantKeepsKeyAsync(conn, other)).Should().BeTrue("a tenant's run writes through a context pinned to it");

        var summary = await ConnectorDurationPass.RunAsync(Fixture.Services);

        summary.Rows.Should().Be(1);
        (await OtherTenantKeepsKeyAsync(conn, other)).Should().BeFalse();
    }

    private async Task StoreAsync()
    {
        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new object[]
        {
            new { _id = UploaderTempBasal, eventType = "Temp Basal", created_at = At(Times[UploaderTempBasal]), absolute = 0.5, duration = Uploaded, enteredBy = "test" },
            new { _id = ConnectorTempBasal, eventType = "Temp Basal", created_at = At(Times[ConnectorTempBasal]), absolute = 0.5, duration = Uploaded, enteredBy = "test" },
            new { _id = ConnectorTempTarget, eventType = "Temporary Target", created_at = At(Times[ConnectorTempTarget]), targetTop = 140, targetBottom = 120, units = "mg/dl", duration = Uploaded, enteredBy = "test" },
            new { _id = ConnectorProfileSwitch, eventType = "Profile Switch", created_at = At(Times[ConnectorProfileSwitch]), profile = "Default", duration = Uploaded, enteredBy = "test" },
        });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        await using var conn = await OpenPostgresAsync();
        foreach (var row in Rows.Where(r => ConnectorIds.Contains(r.Id)))
        {
            (await conn.ExecuteAsync(
                $"UPDATE {row.Table} SET {row.Source} = @source WHERE {row.LegacyId} = @id",
                ("source", DataSources.NightscoutConnector), ("id", row.Id)))
                .Should().Be(1, $"{row.Id} is stored as one row of {row.Table}");
        }
    }

    private static async Task<bool> KeepsKeyAsync(NpgsqlConnection conn, string id)
    {
        var row = Rows.Single(r => r.Id == id);
        return await conn.ScalarAsync<bool>(
            $"SELECT coalesce({row.Column} ? 'duration', false) FROM {row.Table} WHERE {row.LegacyId} = @id",
            ("id", id));
    }

    private static Task<bool> OtherTenantKeepsKeyAsync(NpgsqlConnection conn, Guid tenant) =>
        conn.ScalarAsync<bool>(
            "SELECT additional_properties ? 'duration' FROM temp_basals WHERE tenant_id = @tenant",
            ("tenant", tenant));

    private async Task<List<string>> StoredJsonAsync()
    {
        await using var conn = await OpenPostgresAsync();
        var stored = new List<string>();
        foreach (var row in Rows)
        {
            stored.Add(await conn.ScalarAsync<string>(
                $"SELECT {row.Column}::text FROM {row.Table} WHERE {row.LegacyId} = @id", ("id", row.Id)));
        }
        return stored;
    }

    private Task ClearCachesAsync() => ApiIntegrationTestFixture.ClearApiCachesAsync(Fixture.Services, Fixture.TenantId);

    private Task<Dictionary<string, double>> V1Async() =>
        DurationsAsync(
            $"/api/v1/treatments?find[created_at][$gte]={At(Anchor.AddMinutes(-1))}&find[created_at][$lte]={At(Anchor.AddHours(4))}&count=100",
            body => body.AsArray());

    private Task<Dictionary<string, double>> DDataAsync() =>
        DurationsAsync(
            $"/api/v2/ddata/at/{Anchor.AddHours(4).ToUnixTimeMilliseconds()}",
            body => body["treatments"]!.AsArray());

    private async Task<Dictionary<string, double>> DurationsAsync(string path, Func<JsonNode, JsonArray> treatments)
    {
        var response = await AuthenticatedClient.GetAsync(path);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return treatments(JsonNode.Parse(text)!)
            .Where(t => Times.ContainsValue(t!["mills"]!.GetValue<long>()))
            .ToDictionary(t => Times.Single(time => time.Value == t!["mills"]!.GetValue<long>()).Key, t => t!["duration"]!.GetValue<double>());
    }
}
