using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// Glucose uploads without a processing hint after the source rules were saved. Each upload is its own
/// request, so the rules are read back from the database.
/// </summary>
[Collection(ApiIntegrationShards.One)]
[Trait("Category", "Integration")]
public class GlucoseSourceRulesUploadIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Rules = "/api/v4/settings/glucose-processing/source-defaults";
    private const string RulesKey = "glucoseProcessingSourceDefaults";
    private const string Device = "RuleCgm G7";

    private static readonly object MatchingRule = new { match = "RuleCgm", field = "device", processing = "Smoothed" };

    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    [InlineData("v4")]
    public async Task AfterRulesAreSaved_AnUploadIsStoredWithTheRuleApplied(string version)
    {
        await SaveRulesAsync(MatchingRule);

        await UploadAsync(version);

        (await StoredProcessingAsync()).Should().Equal("Smoothed");
        var served = await AuthenticatedClient.GetFromJsonAsync<JsonElement>(Rules);
        served.GetProperty("rules").EnumerateArray().Single().GetProperty("match").GetString().Should().Be("RuleCgm");
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    [InlineData("v4")]
    public async Task AfterAnEmptyListIsSaved_AnUploadIsStoredWithoutProcessing(string version)
    {
        await SaveRulesAsync();

        await UploadAsync(version);

        (await StoredProcessingAsync()).Should().Equal([null]);
    }

    [Theory]
    [InlineData("v1", "\"not a list\"")]
    [InlineData("v3", "\"not a list\"")]
    [InlineData("v4", "\"not a list\"")]
    [InlineData("v1", "{\"match\":\"RuleCgm\"}")]
    [InlineData("v1", "not json")]
    public async Task WithAnUnreadableStoredValue_AnUploadIsStoredWithoutProcessing(string version, string stored)
    {
        await SaveRulesAsync(MatchingRule);
        await StoreAsync(stored);

        await UploadAsync(version);

        (await StoredProcessingAsync()).Should().Equal([null]);
    }

    [Fact]
    public async Task WithAStoredJsonList_AnUploadIsStoredWithTheRuleApplied()
    {
        await SaveRulesAsync();
        await StoreAsync("""[{"match":"RuleCgm","field":"device","processing":"Smoothed"}]""");

        await UploadAsync("v1");

        (await StoredProcessingAsync()).Should().Equal("Smoothed");
    }

    private async Task SaveRulesAsync(params object[] rules)
    {
        var response = await AuthenticatedClient.PutAsJsonAsync(Rules, new { rules });
        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }

    private async Task StoreAsync(string value)
    {
        await using var conn = await OpenPostgresAsync();
        await using var command = conn.CreateCommand();
        command.CommandText = "UPDATE settings SET value = @value WHERE tenant_id = @tenant AND key = @key";
        command.Parameters.AddWithValue("value", value);
        command.Parameters.AddWithValue("tenant", Fixture.TenantId);
        command.Parameters.AddWithValue("key", RulesKey);
        (await command.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private async Task UploadAsync(string version)
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var date = at.ToUnixTimeMilliseconds();
        var response = version switch
        {
            "v1" => await AuthenticatedClient.PostAsJsonAsync("/api/v1/entries", new[]
            {
                new { type = "sgv", sgv = 120, date, dateString = at.ToString("o"), device = Device },
            }),
            "v3" => await AuthenticatedClient.PostAsJsonAsync("/api/v3/entries", new
            {
                type = "sgv",
                sgv = 120,
                date,
                utcOffset = 0,
                app = "rule-test",
                device = Device,
            }),
            "v4" => await AuthenticatedClient.PostAsJsonAsync("/api/v4/glucose/sensor", new
            {
                timestamp = at,
                mgdl = 120,
                device = Device,
                app = "rule-test",
            }),
            _ => throw new ArgumentOutOfRangeException(nameof(version)),
        };
        response.IsSuccessStatusCode.Should().BeTrue(
            $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    private async Task<List<string?>> StoredProcessingAsync()
    {
        await using var conn = await OpenPostgresAsync();
        await using var command = conn.CreateCommand();
        command.CommandText = "SELECT glucose_processing FROM sensor_glucose WHERE tenant_id = @tenant AND device = @device";
        command.Parameters.AddWithValue("tenant", Fixture.TenantId);
        command.Parameters.AddWithValue("device", Device);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string?>();
        while (await reader.ReadAsync())
            values.Add(reader.IsDBNull(0) ? null : reader.GetString(0));
        return values;
    }
}
