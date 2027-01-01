using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Migration;

/// <summary>
/// <see cref="ConvertGlookoMmolProfiles"/> leaves the settings of a mmol/L account as the connector stores them itself:
/// the same Glooko answer is mapped as mg/dL, as an earlier build did for every account, converted, and synced again.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class ConvertedGlookoProfileSyncTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly string[] Tables =
        ["therapy_settings", "basal_schedules", "carb_ratio_schedules", "sensitivity_schedules", "target_range_schedules"];

    /// <summary>Every value with one decimal that the connector stores as a target, up to 22.2 mmol/L.</summary>
    private static readonly double[] Band = [.. Enumerable.Range(13, 210).Select(tenths => tenths / 10.0)];

    [Fact]
    public async Task TheNextSyncOfTheSameSettings_ChangesNoRow()
    {
        await SyncAsync(Answer(Band), GlucoseUnit.MgDl);
        await ConvertAsync();
        var converted = await RowsAsync();
        foreach (var bound in new[] { "Low", "High" })
            Entries(converted["target_range_schedules"], bound).Should().Contain(400).And.NotContain(5.5);

        await SyncAsync(Answer(Band), GlucoseUnit.Mmol);

        (await RowsAsync()).Should().Equal(converted);
    }

    [Fact]
    public async Task ASyncWithOtherSettings_ChangesTheConvertedRows()
    {
        await SyncAsync(Answer([5.5]), GlucoseUnit.MgDl);
        await ConvertAsync();

        await SyncAsync(Answer([6]), GlucoseUnit.Mmol);

        var rows = await RowsAsync();
        Entries(rows["target_range_schedules"], "Low").Should().Contain(108).And.NotContain(99);
        Entries(rows["sensitivity_schedules"], "Value").Should().Contain(108).And.NotContain(99);
    }

    [Fact]
    public async Task AClientThatReadsTheV3History_GetsTheConvertedProfile()
    {
        await SyncAsync(Answer([5.5]), GlucoseUnit.MgDl);
        var lastRead = (await HistoryAsync(1)).Max(profile => profile.GetProperty("srvModified").GetInt64());
        (await HistoryAsync(lastRead)).Should().BeEmpty();

        await ConvertAsync();

        var store = (await HistoryAsync(lastRead)).Should().ContainSingle().Which.GetProperty("store").GetProperty("Day");
        store.GetProperty("units").GetString().Should().Be("mmol/L");
        store.GetProperty("sens")[0].GetProperty("value").GetDouble().Should().Be(5.5);
        store.GetProperty("target_low")[0].GetProperty("value").GetDouble().Should().Be(5.5);
    }

    private static GlookoV3DeviceSettingsResponse Answer(double[] values)
    {
        var length = 24.0 / values.Length;
        GlookoV3SegmentData[] Segments(Func<double, double> value) =>
            [.. values.Select((v, i) => new GlookoV3SegmentData { SegmentStart = i * length, Duration = length, Value = value(v) })];

        return new()
        {
            DeviceSettings = new()
            {
                Pumps = new()
                {
                    ["pump"] = new()
                    {
                        ["2026-04-01T10:00:00.000Z"] = new()
                        {
                            SyncTimestamp = "2026-04-01T10:00:00.000Z",
                            BasalSettings = new() { ActiveBasalProgram = "Day" },
                            PumpProfilesBasal =
                            [
                                new() { Segments = new() { ProfileName = "Day", Current = true, Data = Segments(_ => 0.8) } },
                                new() { Segments = new() { ProfileName = "Rest", Data = Segments(_ => 0.5) } },
                            ],
                            ProfilesBolus =
                            [
                                new()
                                {
                                    IsfSegments = new() { ProfileName = "Day", Current = true, Data = Segments(v => v) },
                                    InsulinToCarbRatioSegments = new() { ProfileName = "Day", Current = true, Data = Segments(_ => 9) },
                                    TargetBgSegments = new()
                                    {
                                        ProfileName = "Day",
                                        Current = true,
                                        Data = [.. values.Select((v, i) => new GlookoV3TargetBgSegmentData { SegmentStart = i * length, Duration = length, Value = v })],
                                    },
                                },
                            ],
                        },
                    },
                },
            },
        };
    }

    private Task SyncAsync(GlookoV3DeviceSettingsResponse answer, GlucoseUnit unit) => WithTenantScopeAsync(async services =>
    {
        var profiles = new GlookoProfileMapper(DataSources.GlookoConnector, NullLogger.Instance)
            .TransformDeviceSettingsToProfiles(answer, unit);
        foreach (var profile in profiles)
            profile.PublishedBy(DataSources.GlookoConnector);
        (await services.GetRequiredService<IConnectorPublisher>().Metadata
            .PublishProfilesAsync(profiles, DataSources.GlookoConnector, WriteOrigin.Live)).Should().BeTrue();
        return true;
    });

    private Task ConvertAsync() =>
        NpgsqlTestCommands.ExecuteAsync(Fixture.MigratorConnectionString, ConvertGlookoMmolProfiles.ConvertSql);

    private async Task<List<JsonElement>> HistoryAsync(long since)
    {
        var body = await (await AuthenticatedClient.GetAsync($"/api/v3/profile/history/{since}")).Content.ReadAsStringAsync();
        return [.. JsonDocument.Parse(body).RootElement.GetProperty("result").EnumerateArray()];
    }

    /// <summary>The <paramref name="field"/> of each schedule entry in <paramref name="rows"/>. The text of a row also holds the times it was stored.</summary>
    private static List<double> Entries(string rows, string field) =>
        [.. rows.Split('\n').SelectMany(row => JsonDocument.Parse(row).RootElement.GetProperty("entries_json").EnumerateArray())
            .Select(entry => entry.GetProperty(field).GetDouble())];

    private async Task<Dictionary<string, string>> RowsAsync()
    {
        await using var conn = await OpenPostgresAsync();
        var rows = new Dictionary<string, string>();
        foreach (var table in Tables)
        {
            rows[table] = string.Join("\n", await conn.QueryAsync(
                $"SELECT to_jsonb(r)::text FROM {table} r WHERE r.tenant_id = '{Fixture.TenantId}' ORDER BY r.id", r => r.GetString(0)));
            rows[table].Should().NotBeEmpty();
        }

        return rows;
    }
}
