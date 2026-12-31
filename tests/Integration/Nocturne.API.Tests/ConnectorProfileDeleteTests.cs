using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A connector's profile reaches the five profile tables under the connector's data source, so deleting the
/// connector's data removes every row, and no other path can name one.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class ConnectorProfileDeleteTests : ApiIntegrationTestBase
{
    private static readonly string[] Tables =
        ["therapy_settings", "basal_schedules", "carb_ratio_schedules", "sensitivity_schedules", "target_range_schedules"];

    private const string DocumentId = "5f8d0c1e8a7b4c3d9e5f7301";

    public ConnectorProfileDeleteTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    public static TheoryData<string, string, string, bool> Connectors()
    {
        var data = new TheoryData<string, string, string, bool>();
        foreach (var (connector, source, enteredBy) in new[]
        {
            ("mylife", DataSources.MyLifeConnector, "MyLife"),
            ("glooko", DataSources.GlookoConnector, "Glooko"),
            ("nightscout", DataSources.NightscoutConnector, "Loop"),
        })
            foreach (var allowReimport in new[] { false, true })
                data.Add(connector, source, enteredBy, allowReimport);
        return data;
    }

    [Theory]
    [MemberData(nameof(Connectors))]
    public async Task DeletingAConnectorsData_RemovesItsProfileRowsInAllFiveTables(
        string connector, string source, string enteredBy, bool allowReimport)
    {
        await PublishAsync(source, enteredBy);
        var written = await RowsAsync();
        foreach (var table in Tables)
        {
            written[table].Should().ContainSingle($"{table} holds the published store");
            written[table][0]["data_source"]!.GetValue<string>().Should().Be(source);
            written[table][0]["device"]!.GetValue<string>().Should().Be(enteredBy, "the document's entered by is unchanged");
        }

        var summary = await AuthenticatedClient.GetFromJsonAsync<JsonElement>($"/api/v4/services/connectors/{connector}/data-summary");
        var counts = summary.GetProperty("recordCounts");
        counts.GetProperty(SourceDataTypes.Profiles).GetInt64().Should().Be(1, $"the summary counts the one store {connector} published once, not each of its five rows");

        var deleted = await AuthenticatedClient.DeleteAsync($"/api/v4/services/connectors/{connector}/data?allowReimport={allowReimport.ToString().ToLowerInvariant()}");
        deleted.IsSuccessStatusCode.Should().BeTrue(await deleted.Content.ReadAsStringAsync());
        (await deleted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("deletedCounts").GetProperty(SourceDataTypes.Profiles)
            .GetInt64().Should().Be(1, "the result counts the store once, as the summary did");

        var after = await RowsAsync();
        foreach (var table in Tables)
            after[table].Should().OnlyContain(row => row["deleted_at"] != null, $"{table} lost the connector's row");

        await PublishAsync(source, enteredBy);

        var resent = await RowsAsync();
        foreach (var table in Tables)
        {
            if (allowReimport)
                resent[table].Should().Contain(row => row["deleted_at"] == null, $"{table} takes the next sync's row back");
            else
                resent[table].Should().OnlyContain(row => row["deleted_at"] != null, $"{table} keeps the deleted row out");
        }
    }

    [Theory]
    [InlineData("/api/v1/profile")]
    [InlineData("/api/v3/profile")]
    public async Task ADataSourceInAnUploadedBody_DoesNotReachAnyProfileRow(string endpoint)
    {
        var response = await AuthenticatedClient.PostAsync(endpoint, Json(Upload(DocumentId, "Loop", DataSources.GlookoConnector)));
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());

        var rows = await RowsAsync();
        foreach (var table in Tables)
        {
            rows[table].Should().NotBeEmpty();
            rows[table].Should().OnlyContain(row => row["data_source"] == null, $"{table} takes no source from a body");
        }

        rows["therapy_settings"].Should().OnlyContain(
            row => !(row["additional_properties"] ?? "").ToString().Contains("data_source"),
            "the uploaded source is not kept as an uploader field");

        foreach (var read in new[] { "/api/v1/profile", "/api/v3/profile" })
        {
            var body = await (await AuthenticatedClient.GetAsync(read)).Content.ReadAsStringAsync();
            body.Should().NotContain("data_source", $"{read} does not serve a source a body named");
            body.Should().NotContain(DataSources.GlookoConnector);
        }
    }

    /// <summary>
    /// The mylife connector sends a basal program it could not read as the default with no rates, so no other
    /// program stands in for it, and takes the versions it falls back to from this read.
    /// </summary>
    [Fact]
    public async Task ADefaultProgramSentWithNoRates_GivesNoBasalRate_AndTheStoredVersionsReadAreTheConnectorsOwn()
    {
        static Profile Document(string id, params (string Name, double[] Rates)[] programs) => new()
        {
            Id = id,
            DefaultProfile = "Day",
            StartDate = "2026-04-01T10:00:00.000Z",
            Store = programs.ToDictionary(
                program => program.Name,
                program => new ProfileData { Basal = [.. program.Rates.Select(rate => new TimeValue { Time = "00:00", Value = rate })] }),
        };

        await WithTenantScopeAsync(async sp =>
        {
            var publisher = sp.GetRequiredService<IConnectorPublisher>().Metadata;
            var document = Document("readout-1", ("Day", []), ("Sick", [1.5]));
            document.PublishedBy(DataSources.MyLifeConnector);
            (await publisher.PublishProfilesAsync([document], DataSources.MyLifeConnector, WriteOrigin.Live)).Should().BeTrue();
            return true;
        });

        await WithTenantScopeAsync(async sp =>
        {
            var at = DateTimeOffset.Parse("2026-04-02T10:00:00Z").ToUnixTimeMilliseconds();
            (await sp.GetRequiredService<IBasalRateResolver>().GetBasalRateAsync(at)).Should().BeNull();

            var publisher = sp.GetRequiredService<IConnectorPublisher>().Metadata;
            var own = await publisher.GetStoredBasalSchedulesAsync(DataSources.MyLifeConnector, ["Sick"]);
            own.Should().ContainSingle().Which.LegacyId.Should().Be("readout-1:Sick");
            own[0].Entries.Select(entry => entry.Value).Should().Equal(1.5);
            (await publisher.GetStoredBasalSchedulesAsync(DataSources.GlookoConnector, ["Sick"])).Should().BeEmpty();
            return true;
        });
    }

    /// <summary>
    /// The Glooko connector sends every settings snapshot again on each sync, so one stored in mmol/L with the label
    /// mg/dL is right after the next sync, for now and for the days it was in force.
    /// </summary>
    [Fact]
    public async Task SettingsSentAgainInTheirOwnUnit_ReplaceTheOnesStoredAsMgdl()
    {
        static Profile Document(string units) => new()
        {
            Id = "glooko_1775037600000",
            DefaultProfile = "Day",
            StartDate = "2026-04-01T10:00:00.000Z",
            Mills = 1775037600000,
            Units = units,
            IsExternallyManaged = true,
            Store = new()
            {
                ["Day"] = new()
                {
                    Units = units,
                    Sens = [new() { Time = "00:00", Value = 3.5 }],
                    TargetLow = [new() { Time = "00:00", Value = 6 }],
                    TargetHigh = [new() { Time = "00:00", Value = 6 }],
                },
            },
        };

        (await SettingsAfterAsync(Document("mg/dL"))).Should().Be((3.5, 6, 6));
        var wrong = await RowsAsync();
        (await SettingsAfterAsync(Document("mmol/L"))).Should().Be((63, 108, 108));

        var rows = await RowsAsync();
        foreach (var table in new[] { "sensitivity_schedules", "target_range_schedules" })
            rows[table].Should().ContainSingle().Which["id"]!.ToString().Should().Be(wrong[table][0]["id"]!.ToString());

        Task<(double?, double?, double?)> SettingsAfterAsync(Profile document) => WithTenantScopeAsync(async sp =>
        {
            document.PublishedBy(DataSources.GlookoConnector);
            (await sp.GetRequiredService<IConnectorPublisher>().Metadata
                .PublishProfilesAsync([document], DataSources.GlookoConnector, WriteOrigin.Live)).Should().BeTrue();
            return await SettingsAsync();
        });

        Task<(double?, double?, double?)> SettingsAsync() => WithTenantScopeAsync(async sp =>
        {
            var at = DateTimeOffset.Parse("2026-04-02T10:00:00Z").ToUnixTimeMilliseconds();
            var target = await sp.GetRequiredService<ITargetRangeResolver>().FindBGTargetRangeAsync(at);
            return (await sp.GetRequiredService<ISensitivityResolver>().FindSensitivityAsync(at), target?.Low, target?.High);
        });
    }

    [Fact]
    public async Task AV1Put_OverAConnectorsProfile_KeepsItsSource()
    {
        await PublishAsync(DataSources.GlookoConnector, "Glooko");

        var put = await AuthenticatedClient.PutAsync("/api/v1/profile", Json(Upload(DocumentId, "someone", DataSources.MyLifeConnector)));
        put.IsSuccessStatusCode.Should().BeTrue(await put.Content.ReadAsStringAsync());

        var rows = await RowsAsync();
        foreach (var table in Tables)
        {
            rows[table].Should().ContainSingle(row => row["deleted_at"] == null);
            rows[table].Single(row => row["deleted_at"] == null)["data_source"]!.GetValue<string>()
                .Should().Be(DataSources.GlookoConnector, $"{table} keeps the stored source");
        }
    }

    [Fact]
    public async Task ANightscoutImportedRowWithNoSource_IsNotRemovedByDeletingTheNightscoutConnectorsData()
    {
        var response = await AuthenticatedClient.PostAsync("/api/v1/profile", Json(Upload(DocumentId, "Loop", null)));
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());

        var deleted = await AuthenticatedClient.DeleteAsync("/api/v4/services/connectors/nightscout/data");
        deleted.IsSuccessStatusCode.Should().BeTrue(await deleted.Content.ReadAsStringAsync());

        var rows = await RowsAsync();
        foreach (var table in Tables)
            rows[table].Should().OnlyContain(row => row["deleted_at"] == null, $"{table} keeps the row with no source");

        await PublishAsync(DataSources.NightscoutConnector, "Loop");

        var claimed = await RowsAsync();
        foreach (var table in Tables)
        {
            claimed[table].Should().ContainSingle().Which["data_source"]!.GetValue<string>()
                .Should().Be(DataSources.NightscoutConnector, $"{table} is claimed by the connector that sends it again");
        }

        var second = await AuthenticatedClient.DeleteAsync("/api/v4/services/connectors/nightscout/data");
        second.IsSuccessStatusCode.Should().BeTrue(await second.Content.ReadAsStringAsync());
        foreach (var table in Tables)
            (await RowsAsync())[table].Should().OnlyContain(row => row["deleted_at"] != null);
    }

    private Task PublishAsync(string source, string enteredBy) =>
        WithTenantScopeAsync(async services =>
        {
            var profile = JsonSerializer.Deserialize<Profile>(Upload(DocumentId, enteredBy, null))!;
            profile.PublishedBy(source);
            (await services.GetRequiredService<IMetadataPublisher>()
                .PublishProfilesAsync([profile], source, WriteOrigin.Live)).Should().BeTrue();
            return true;
        });

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static string Upload(string id, string enteredBy, string? dataSource)
    {
        var upload = new JsonObject
        {
            ["_id"] = id,
            ["defaultProfile"] = "Default",
            ["startDate"] = "2026-06-01T00:00:00.000Z",
            ["units"] = "mg/dl",
            ["enteredBy"] = enteredBy,
            ["store"] = new JsonObject
            {
                ["Default"] = new JsonObject
                {
                    ["dia"] = 5,
                    ["carbs_hr"] = 20,
                    ["delay"] = 0,
                    ["timezone"] = "Europe/Berlin",
                    ["units"] = "mg/dl",
                    ["basal"] = new JsonArray(new JsonObject { ["time"] = "00:00", ["value"] = 0.9, ["timeAsSeconds"] = 0 }),
                    ["carbratio"] = new JsonArray(new JsonObject { ["time"] = "00:00", ["value"] = 10, ["timeAsSeconds"] = 0 }),
                    ["sens"] = new JsonArray(new JsonObject { ["time"] = "00:00", ["value"] = 50, ["timeAsSeconds"] = 0 }),
                    ["target_low"] = new JsonArray(new JsonObject { ["time"] = "00:00", ["value"] = 90, ["timeAsSeconds"] = 0 }),
                    ["target_high"] = new JsonArray(new JsonObject { ["time"] = "00:00", ["value"] = 120, ["timeAsSeconds"] = 0 }),
                },
            },
        };
        if (dataSource is not null)
            upload["data_source"] = dataSource;
        return upload.ToJsonString();
    }

    private async Task<Dictionary<string, List<JsonObject>>> RowsAsync()
    {
        await using var conn = await OpenPostgresAsync();
        var rows = new Dictionary<string, List<JsonObject>>();
        foreach (var table in Tables)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT row_to_json(t)::text FROM {table} t WHERE tenant_id = @tenant";
            cmd.Parameters.AddWithValue("tenant", Fixture.TenantId);
            await using var reader = await cmd.ExecuteReaderAsync();
            var list = new List<JsonObject>();
            while (await reader.ReadAsync())
                list.Add(JsonNode.Parse(reader.GetString(0))!.AsObject());
            rows[table] = list;
        }

        return rows;
    }
}
