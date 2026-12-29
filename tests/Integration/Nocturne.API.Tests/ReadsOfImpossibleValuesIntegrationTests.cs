using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A stored number no body or pump can have (<see cref="ValueLimits"/>) is one record's fault: every read still
/// answers. The V1 to V3 writes store what they are sent, so such a number can be in any record table.
/// </summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class ReadsOfImpossibleValuesIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly string[] RecordTables =
    [
        "aps_snapshots", "basal_injections", "body_weights", "bolus_calculations", "boluses", "calibrations", "carb_intakes",
        "foods", "meter_glucose", "patient_insulins", "pump_snapshots", "sensor_glucose", "temp_basals", "therapy_settings",
        "uploader_snapshots",
    ];

    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    [Theory]
    [InlineData("1e300")]
    [InlineData("-1e300")]
    [InlineData("'Infinity'")]
    [InlineData("3e9")]
    public async Task Every_read_answers(string number)
    {
        await SetPrimaryBolusInsulinAsync();
        await SeedAsync();
        await OverwriteNumbersAsync(number);
        if (Fixture.Services.GetRequiredService<IMemoryCache>() is MemoryCache local)
            local.Compact(1.0);

        var failed = new List<string>();
        foreach (var url in ReadUrls())
        {
            using var response = await AuthenticatedClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            if ((int)response.StatusCode == 500)
                failed.Add($"{url}: {Truncated(await response.Content.ReadAsStringAsync())}");
        }

        failed.Should().BeEmpty();
    }

    /// <summary>
    /// An upload stored as a dose and a fingerstick is edited as one document, whichever of the two holds the number and
    /// whichever names it. The number stays as it is until an edit names its field, which corrects it.
    /// </summary>
    [Theory]
    [InlineData("bg_checks", "glucose", "boluses")]
    [InlineData("bg_checks", "glucose", "bg_checks")]
    [InlineData("boluses", "insulin", "boluses")]
    [InlineData("boluses", "insulin", "bg_checks")]
    [InlineData("carb_intakes", "carbs", "carb_intakes")]
    [InlineData("carb_intakes", "carbs", "bg_checks")]
    [InlineData("carb_intakes", "fat_grams", "bg_checks")]
    [InlineData("carb_intakes", "protein_grams", "bg_checks")]
    public async Task An_upload_with_such_a_number_is_edited_and_keeps_it_until_it_is_corrected(string table, string column, string named)
    {
        var key = Guid.NewGuid().ToString("N")[..24];
        await PostAsync("/api/v1/treatments", new JsonArray(new JsonObject
        {
            ["_id"] = key, ["eventType"] = "BG Check", ["glucose"] = 120, ["units"] = "mg/dl",
            ["insulin"] = 2, ["carbs"] = 20, ["fat"] = 5.4, ["protein"] = 6.3,
            ["created_at"] = _now.AddHours(-3).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture), ["enteredBy"] = "edit-test",
        }));
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        async Task<object?> ScalarAsync(string sql)
        {
            await using var command = conn.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("key", key);
            return await command.ExecuteScalarAsync();
        }
        await ScalarAsync($"UPDATE {table} SET {column} = 'Infinity' WHERE legacy_id = @key");
        var id = await ScalarAsync($"SELECT id FROM {named} WHERE legacy_id = @key");
        var held = new Dictionary<string, double>
        {
            ["bg_checks.glucose"] = 120, ["boluses.insulin"] = 2, ["carb_intakes.carbs"] = 20,
            ["carb_intakes.fat_grams"] = 5.4, ["carb_intakes.protein_grams"] = 6.3, [$"{table}.{column}"] = double.PositiveInfinity,
        };

        await EditAsync(new JsonObject { ["notes"] = "edited" });
        await CorrectAsync("carb_intakes", column == "fat_grams" ? "protein_grams" : "fat_grams", 7.6);
        await CorrectAsync(table, column, 3);

        async Task CorrectAsync(string place, string field, double value)
        {
            held[$"{place}.{field}"] = value;
            await EditAsync(new JsonObject { [field.Replace("_grams", "")] = value });
        }

        async Task EditAsync(JsonObject patch)
        {
            using var response = await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{id}", patch);

            ((int)response.StatusCode).Should().Be(200, await response.Content.ReadAsStringAsync());
            foreach (var (place, value) in held)
            {
                var (from, amount) = (place.Split('.')[0], place.Split('.')[1]);
                (await ScalarAsync($"SELECT string_agg({amount}::text, ',') FROM {from} WHERE legacy_id = @key AND deleted_at IS NULL"))
                    .Should().Be(value.ToString("R", CultureInfo.InvariantCulture), $"{place} after {patch.ToJsonString()}");
            }
        }
    }

    [Fact]
    public void The_hubs_send_a_number_that_is_not_finite_as_null() =>
        JsonSerializer.Serialize(
                new { delta = double.PositiveInfinity },
                Fixture.Services.GetRequiredService<IOptions<JsonHubProtocolOptions>>().Value.PayloadSerializerOptions)
            .Should().Be("""{"delta":null}""");

    private async Task SeedAsync()
    {
        string At(int minutes) => _now.AddMinutes(-minutes).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        await PostAsync("/api/v4/glucose/sensor/bulk", new JsonArray(
            new JsonObject { ["timestamp"] = At(11), ["mgdl"] = 140, ["trendRate"] = 0.1, ["delta"] = 1, ["utcOffset"] = 0 },
            new JsonObject { ["timestamp"] = At(1), ["mgdl"] = 141, ["trendRate"] = 0.1, ["delta"] = 1, ["utcOffset"] = 0 }));
        await PostAsync("/api/v4/glucose/meter", new JsonObject { ["timestamp"] = At(10), ["mgdl"] = 140, ["utcOffset"] = 0 });
        await PostAsync("/api/v4/glucose/calibrations", new JsonObject { ["timestamp"] = At(10), ["slope"] = 1, ["intercept"] = 1, ["scale"] = 1 });
        var correlation = Guid.CreateVersion7().ToString();
        await PostAsync("/api/v4/insulin/boluses", new JsonObject
        {
            ["timestamp"] = At(30), ["insulin"] = 2, ["programmed"] = 2, ["delivered"] = 2, ["duration"] = 30,
            ["immediateInsulin"] = 1, ["utcOffset"] = 0, ["correlationId"] = correlation,
        });
        await PostAsync("/api/v4/nutrition/carbs", new JsonObject
        {
            ["timestamp"] = At(30), ["carbs"] = 40, ["fatGrams"] = 5, ["proteinGrams"] = 5, ["carbTime"] = 5,
            ["absorptionTime"] = 180, ["utcOffset"] = 0, ["correlationId"] = correlation,
        });
        await PostAsync("/api/v4/insulin/temp-basals", new JsonObject
        {
            ["timestamp"] = At(20), ["rate"] = 1.5, ["scheduledRate"] = 1, ["durationMinutes"] = 60, ["utcOffset"] = 0,
        });
        await PostAsync("/api/v4/insulin/calculations", new JsonObject
        {
            ["timestamp"] = At(30), ["bloodGlucoseInput"] = 140, ["carbInput"] = 40, ["insulinOnBoard"] = 1, ["carbRatio"] = 10,
        });
        await PostAsync("/api/v1/devicestatus", new JsonArray(new JsonObject
        {
            ["device"] = "openaps://phone",
            ["created_at"] = At(2),
            ["pump"] = new JsonObject
            {
                ["clock"] = At(2), ["reservoir"] = 120, ["battery"] = new JsonObject { ["percent"] = 80, ["voltage"] = 1.4 },
            },
            ["uploader"] = new JsonObject { ["battery"] = 80 },
            ["openaps"] = new JsonObject
            {
                ["iob"] = new JsonObject { ["iob"] = 1, ["basaliob"] = 0.2, ["time"] = At(2) },
                ["suggested"] = new JsonObject
                {
                    ["timestamp"] = At(2), ["bg"] = 140, ["eventualBG"] = 120, ["COB"] = 20, ["IOB"] = 1, ["sensitivityRatio"] = 1,
                    ["predBGs"] = new JsonObject { ["IOB"] = new JsonArray(140, 138, 136) },
                },
            },
        }));
        await PostAsync("/api/v4/foods", new JsonObject
        {
            ["type"] = "food", ["name"] = "Bread", ["carbs"] = 20, ["fat"] = 1, ["protein"] = 3, ["portion"] = 40, ["unit"] = "g", ["energy"] = 400,
        });
        static JsonArray Flat(double value) => new(new JsonObject { ["time"] = "00:00", ["value"] = value });
        await PostAsync("/api/v1/profile", new JsonObject
        {
            ["defaultProfile"] = "Default", ["startDate"] = "2024-01-01T00:00:00.000Z", ["units"] = "mg/dl",
            ["store"] = new JsonObject
            {
                ["Default"] = new JsonObject
                {
                    ["timezone"] = "UTC", ["units"] = "mg/dl", ["dia"] = 4, ["carbs_hr"] = 30, ["basal"] = Flat(1),
                    ["carbratio"] = Flat(10), ["sens"] = Flat(50), ["target_low"] = Flat(90), ["target_high"] = Flat(140),
                },
            },
        });
        await PostAsync("/api/v4/body-weight", new JsonObject { ["mills"] = _now.AddHours(-1).ToUnixTimeMilliseconds(), ["weightKg"] = 70 });
    }

    private async Task PostAsync(string url, JsonNode body)
    {
        var response = await AuthenticatedClient.PostAsJsonAsync(url, body);
        response.IsSuccessStatusCode.Should().BeTrue($"{url} answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    /// <summary>Sets every fractional number of the record tables, and every offset from UTC, to a number out of range.</summary>
    private async Task OverwriteNumbersAsync(string number)
    {
        await using var connection = await OpenPostgresAsync();
        var updates = new List<string>();
        var tables = new HashSet<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                SELECT table_name, column_name, data_type FROM information_schema.columns
                WHERE table_schema = 'public' AND table_name = ANY(@tables) AND is_generated = 'NEVER'
                  AND (data_type = 'double precision' OR column_name = 'utc_offset')
                """;
            command.Parameters.AddWithValue("tables", RecordTables);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var value = reader.GetString(2) == "double precision" ? $"{number}::double precision" : int.MinValue.ToString(CultureInfo.InvariantCulture);
                tables.Add(reader.GetString(0));
                updates.Add($"UPDATE \"{reader.GetString(0)}\" SET \"{reader.GetString(1)}\" = {value};");
            }
        }

        tables.Should().BeEquivalentTo(RecordTables);
        await using var write = connection.CreateCommand();
        write.CommandText = string.Concat(updates);
        (await write.ExecuteNonQueryAsync()).Should().BePositive("the rows are seeded");
    }

    /// <summary>Every GET with no id in its route, over the last day.</summary>
    private List<string> ReadUrls()
    {
        var urls = Fixture.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.Parameters.Count == 0
                        && e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET") == true)
            .Select(e => (Route: e.RoutePattern.RawText!.TrimStart('/'), Action: e.Metadata.GetMetadata<ControllerActionDescriptor>()))
            .Select(e => $"/{e.Route}?{string.Join('&', e.Action?.MethodInfo.GetParameters().Select(p => QueryOf(p.Name!, p.ParameterType)).OfType<string>() ?? [])}")
            .Distinct()
            .ToList();
        urls.Should().Contain(url => url.StartsWith("/api/v4/ChartData/dashboard", StringComparison.OrdinalIgnoreCase));
        return urls;
    }

    private string? QueryOf(string name, Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        var isEnd = name.Contains("to", StringComparison.OrdinalIgnoreCase) || name.Contains("end", StringComparison.OrdinalIgnoreCase);
        var at = isEnd ? _now : _now.AddDays(-1);
        if (type == typeof(DateTime) || type == typeof(DateTimeOffset))
            return $"{name}={at.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)}";
        if (type == typeof(DateOnly))
            return $"{name}={at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        return type == typeof(long) ? $"{name}={at.ToUnixTimeMilliseconds()}" : null;
    }

    private static string Truncated(string text) => text.Length <= 300 ? text : text[..300];
}
