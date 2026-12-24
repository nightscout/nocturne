using System.Net;
using System.Text;
using System.Text.Json;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.GoogleHealth.Services;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Health;
using Xunit;

namespace Nocturne.Connectors.GoogleHealth.Tests.Services;

public class GoogleHealthClientTests
{
    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"invalid\"")]
    [InlineData("{\"minutesAsleep\":null}")]
    [InlineData("{\"minutesAsleep\":\"invalid\"}")]
    [InlineData("{\"minutesAsleep\":-1}")]
    [InlineData("{\"minutesAsleep\":1.5}")]
    [InlineData("{\"minutesAsleep\":481}")]
    [InlineData("{\"minutesAsleep\":9223372036854775807}")]
    [InlineData("{\"minutesAwake\":null}")]
    [InlineData("{\"minutesAwake\":\"invalid\"}")]
    [InlineData("{\"minutesAwake\":-1}")]
    [InlineData("{\"minutesAwake\":481}")]
    [InlineData("{\"minutesAwake\":9223372036854775807}")]
    [InlineData("{\"minutesToFallAsleep\":null}")]
    [InlineData("{\"minutesToFallAsleep\":\"invalid\"}")]
    [InlineData("{\"minutesToFallAsleep\":-1}")]
    [InlineData("{\"minutesToFallAsleep\":481}")]
    [InlineData("{\"minutesToFallAsleep\":9223372036854775807}")]
    [InlineData("{\"minutesAsleep\":400,\"minutesAwake\":100}")]
    public async Task Invalid_sleep_summaries_fail_the_page_before_yielding_sessions(string summary)
    {
        var client = new GoogleHealthClient(new HttpClient(new StubHandler(_ => Json($$$"""
            {"dataPoints":[{"name":"night-1","sleep":{
              "interval":{"startTime":"2026-09-01T00:00:00Z","endTime":"2026-09-01T08:00:00Z"},
              "summary":{{{summary}}}
            }}]}
            """))), timeProvider: TimeProvider.System);
        var from = DateTimeOffset.Parse("2026-09-01T00:00:00Z");
        var yielded = 0;
        var error = await Assert.ThrowsAsync<GoogleHealthException>(async () =>
        {
            await foreach (var page in client.ReadSleepPagesAsync("token", from, from.AddDays(1), default))
                yielded += page.Count;
        });
        Assert.Equal("invalid_google_data", error.Message);
        Assert.Equal("data_parse", error.Stage);
        Assert.Equal("sleep", error.DataType);
        Assert.Equal(0, yielded);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(480)]
    public void Valid_sleep_summary_boundaries_preserve_explicit_totals(int minutes)
    {
        using var document = JsonDocument.Parse($$$"""
            {"sleep":{
              "interval":{"startTime":"2026-09-01T00:00:00Z","endTime":"2026-09-01T08:00:00Z"},
              "summary":{"minutesAsleep":"{{{minutes}}}","minutesAwake":0,"minutesToFallAsleep":0}
            }}
            """);
        var session = GoogleHealthClient.ParseSleep(document.RootElement);
        Assert.Equal(minutes * 60_000L, session.TotalSleepMs);
        Assert.Equal(0, session.TotalAwakeMs);
        Assert.Equal(0, session.SleepLatencyMs);
    }

    [Fact]
    public void Partial_sleep_summary_deducts_known_awake_time_from_interval_fallback()
    {
        using var document = JsonDocument.Parse("""
            {"sleep":{
              "interval":{"startTime":"2026-09-01T00:00:00Z","endTime":"2026-09-01T08:00:00Z"},
              "summary":{"minutesAwake":60}
            }}
            """);
        var session = GoogleHealthClient.ParseSleep(document.RootElement);
        Assert.Equal(420 * 60_000L, session.TotalSleepMs);
        Assert.Equal(60 * 60_000L, session.TotalAwakeMs);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("42")]
    [InlineData("\"malformed\"")]
    [InlineData("false")]
    public async Task Sleep_reader_rejects_non_array_stages_before_yielding_a_session(string value)
    {
        var client = new GoogleHealthClient(new HttpClient(new StubHandler(_ => Json($$$"""
            {"dataPoints":[{"name":"night-1","sleep":{
              "interval":{"startTime":"2026-09-01T00:00:00Z","endTime":"2026-09-01T08:00:00Z"},
              "stages":{{{value}}}
            }}]}
            """))), timeProvider: TimeProvider.System);
        var from = DateTimeOffset.Parse("2026-09-01T00:00:00Z");
        var yielded = 0;

        var error = await Assert.ThrowsAsync<GoogleHealthException>(async () =>
        {
            await foreach (var page in client.ReadSleepPagesAsync("token", from, from.AddDays(1), default))
                yielded += page.Count;
        });

        Assert.Equal("invalid_google_data", error.Message);
        Assert.Equal("sleep", error.DataType);
        Assert.Equal(0, yielded);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("42")]
    [InlineData("\"malformed\"")]
    [InlineData("true")]
    public async Task Inventory_rejects_non_array_data_points(string value)
    {
        var client = new GoogleHealthClient(new HttpClient(new StubHandler(_ =>
            Json($$"""{"dataPoints":{{value}}}"""))), timeProvider: TimeProvider.System);
        var from = DateTimeOffset.Parse("2026-09-01T00:00:00Z");

        var error = await Assert.ThrowsAsync<GoogleHealthException>(() =>
            client.CountAsync("token", "heart-rate", from, from.AddDays(1), default));

        Assert.Equal("invalid_google_response", error.Message);
        Assert.Equal("inventory", error.Stage);
        Assert.Equal("heart-rate", error.DataType);
    }

    [Theory]
    [InlineData("weight", "{\"weight\":{\"sampleTime\":{\"physicalTime\":\"2026-09-01T10:00:00Z\",\"utcOffset\":\"7200s\"},\"weightGrams\":72500}}", "kg", 72.5)]
    [InlineData("heart-rate", "{\"heartRate\":{\"sampleTime\":{\"physicalTime\":\"2026-09-01T10:00:00Z\"},\"beatsPerMinute\":\"67\"}}", "bpm", 67)]
    [InlineData("steps", "{\"steps\":{\"interval\":{\"startTime\":\"2026-09-01T10:00:00Z\",\"endTime\":\"2026-09-01T10:01:00Z\"},\"count\":\"42\"}}", "steps", 42)]
    public void Maps_supported_measurements(
        string type,
        string json,
        string unit,
        decimal expected)
    {
        using var document = JsonDocument.Parse(json);

        var reading = GoogleHealthClient.Parse(type, document.RootElement);

        Assert.Equal(expected, reading.Value);
        Assert.Equal(unit, reading.Unit);
        Assert.Equal(DateTimeOffset.Parse("2026-09-01T10:00:00Z").ToUnixTimeMilliseconds(), reading.Mills);
    }

    [Theory]
    [InlineData("weight", "null")]
    [InlineData("heart-rate", "null")]
    [InlineData("steps", "null")]
    [InlineData("weight", "7200")]
    [InlineData("weight", "\"7200\"")]
    [InlineData("heart-rate", "\"7200ss\"")]
    [InlineData("steps", "\"7200ss\"")]
    [InlineData("weight", "\"7,200s\"")]
    [InlineData("weight", "\"7200 s\"")]
    [InlineData("weight", "\"s\"")]
    [InlineData("weight", "true")]
    [InlineData("weight", "{}")]
    [InlineData("weight", "[]")]
    public void Invalid_utc_offsets_are_reported_as_provider_data_errors(string type, string offset)
    {
        var time = type == "steps"
            ? $$"""{"startTime":"2026-09-01T10:00:00Z","endTime":"2026-09-01T10:01:00Z","startUtcOffset":{{offset}}}"""
            : $$"""{"physicalTime":"2026-09-01T10:00:00Z","utcOffset":{{offset}}}""";
        var payload = type == "heart-rate" ? "heartRate" : type;
        var timeName = type == "steps" ? "interval" : "sampleTime";
        var measure = type switch { "steps" => "count", "heart-rate" => "beatsPerMinute", _ => "weightGrams" };
        using var document = JsonDocument.Parse($$$"""{"{{{payload}}}":{"{{{timeName}}}":{{{time}}},"{{{measure}}}":60}}""");

        var error = Assert.Throws<GoogleHealthException>(() => GoogleHealthClient.Parse(type, document.RootElement));

        Assert.Equal("invalid_google_data", error.Message);
        Assert.Equal("data_parse", error.Stage);
        Assert.Equal(type, error.DataType);
    }

    [Theory]
    [InlineData("0s", 0)]
    [InlineData("7200s", 120)]
    [InlineData("-19800s", -330)]
    [InlineData("7200.000s", 120)]
    [InlineData("50400s", 840)]
    public void Valid_duration_utc_offsets_preserve_minute_values(string duration, int expected)
    {
        using var document = JsonDocument.Parse($$$"""{"weight":{"sampleTime":{"physicalTime":"2026-09-01T10:00:00Z","utcOffset":"{{{duration}}}"},"weightGrams":60}}""");

        Assert.Equal(expected, GoogleHealthClient.Parse("weight", document.RootElement).UtcOffsetMinutes);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("dataPointName")]
    public void Retains_the_provider_resource_id_for_same_timestamp_readings(string identityField)
    {
        using var firstDocument = JsonDocument.Parse($$$"""
            {"{{{identityField}}}":"users/me/dataTypes/heart-rate/dataPoints/watch","heartRate":{"sampleTime":{"physicalTime":"2026-09-01T10:00:00Z"},"beatsPerMinute":"72"}}
            """);
        using var secondDocument = JsonDocument.Parse($$$"""
            {"{{{identityField}}}":"users/me/dataTypes/heart-rate/dataPoints/phone","heartRate":{"sampleTime":{"physicalTime":"2026-09-01T10:00:00Z"},"beatsPerMinute":"72"}}
            """);

        var first = GoogleHealthClient.Parse("heart-rate", firstDocument.RootElement);
        var second = GoogleHealthClient.Parse("heart-rate", secondDocument.RootElement);

        Assert.NotEqual(GoogleHealthClient.Key(first), GoogleHealthClient.Key(second));
    }

    [Fact]
    public async Task Rejects_a_mixed_malformed_page_before_reconciliation_can_use_it()
    {
        var handler = new StubHandler(_ => Json("""
            {"dataPoints":[
              {"heartRate":{"sampleTime":{"physicalTime":"2026-09-01T10:00:00Z"},"beatsPerMinute":"72.5"}},
              {"heartRate":{"sampleTime":{"physicalTime":"2026-09-01T10:01:00Z"},"beatsPerMinute":"73"}}
            ]}
            """));
        var client = new GoogleHealthClient(new HttpClient(handler), timeProvider: TimeProvider.System);

        var error = await Assert.ThrowsAsync<GoogleHealthException>(() => ReadAllAsync(client.ReadPagesAsync("token", "heart-rate",
            DateTimeOffset.Parse("2026-09-01T00:00:00Z"), DateTimeOffset.Parse("2026-09-02T00:00:00Z"), default)));
        Assert.Equal("invalid_google_data", error.Message);
    }

    [Fact]
    public async Task Rejects_unrepresentable_samples_before_reconciliation()
    {
        var handler = new StubHandler(_ => Json("""
            {"dataPoints":[
              {"name":"overflow-heart","heartRate":{"sampleTime":{"physicalTime":"2026-09-01T10:00:00Z"},"beatsPerMinute":"2147483648"}},
              {"name":"overflow-steps","steps":{"interval":{"startTime":"2026-09-01T10:00:00Z","endTime":"2026-09-01T10:01:00Z"},"count":"2147483648"}}
            ]}
            """));
        var client = new GoogleHealthClient(new HttpClient(handler), timeProvider: TimeProvider.System);

        foreach (var type in new[] { "heart-rate", "steps" })
        {
            var error = await Assert.ThrowsAsync<GoogleHealthException>(() => ReadAllAsync(client.ReadPagesAsync("token", type,
                DateTimeOffset.Parse("2026-09-01T00:00:00Z"), DateTimeOffset.Parse("2026-09-02T00:00:00Z"), default)));
            Assert.Equal("invalid_google_data", error.Message);
        }
    }

    [Fact]
    public async Task Pagination_returns_all_valid_pages()
    {
        var calls = 0;
        var handler = new StubHandler(_ => Json(++calls == 1
            ? """{"dataPoints":[{"weight":{"sampleTime":{"physicalTime":"2026-09-01T10:00:00Z"},"weightGrams":70000}}],"nextPageToken":"next"}"""
            : """{"dataPoints":[{"weight":{"sampleTime":{"physicalTime":"2026-09-01T11:00:00Z"},"weightGrams":71000}}]}"""));
        var client = new GoogleHealthClient(new HttpClient(handler), timeProvider: TimeProvider.System);

        var readings = await ReadAllAsync(client.ReadPagesAsync("token", "weight",
            DateTimeOffset.Parse("2026-09-01T00:00:00Z"), DateTimeOffset.Parse("2026-09-02T00:00:00Z"), default));

        Assert.Equal(2, readings.Count);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(0, 120, "DEEP")]
    [InlineData(60, 180, "REM")]
    [InlineData(30, 60, "UNSPECIFIED")]
    [InlineData(30, 60, "RESTLESS")]
    public async Task Overlapping_sleep_stages_fail_before_yielding_sessions(int secondStartMinutes, int secondEndMinutes, string secondType)
    {
        var start = DateTimeOffset.Parse("2026-09-01T00:00:00Z");
        var payload = JsonSerializer.Serialize(new
        {
            dataPoints = new[] { new
            {
                name = "overlapping-night",
                sleep = new
                {
                    interval = new { startTime = start, endTime = start.AddHours(8) },
                    stages = new[]
                    {
                        new { startTime = start.AddMinutes(secondStartMinutes), endTime = start.AddMinutes(secondEndMinutes), type = secondType },
                        new { startTime = start, endTime = start.AddHours(2), type = "DEEP" }
                    }
                }
            } }
        });
        var client = new GoogleHealthClient(new HttpClient(new StubHandler(_ => Json(payload))), timeProvider: TimeProvider.System);
        var yielded = 0;

        var error = await Assert.ThrowsAsync<GoogleHealthException>(async () =>
        {
            await foreach (var page in client.ReadSleepPagesAsync("token", start, start.AddDays(1), default))
                yielded += page.Count;
        });

        Assert.Equal("invalid_google_data", error.Message);
        Assert.Equal("data_parse", error.Stage);
        Assert.Equal("sleep", error.DataType);
        Assert.Equal(0, yielded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unordered_sleep_stages_allow_adjacency_and_gaps(bool adjacent)
    {
        var start = DateTimeOffset.Parse("2026-09-01T00:00:00Z");
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            sleep = new
            {
                interval = new { startTime = start, endTime = start.AddHours(8) },
                stages = new[]
                {
                    new { startTime = start.AddHours(4), endTime = start.AddHours(8), type = "REM" },
                    new { startTime = start, endTime = start.AddHours(adjacent ? 4 : 2), type = "DEEP" }
                }
            }
        }));

        var session = GoogleHealthClient.ParseSleep(document.RootElement);

        Assert.Equal((adjacent ? 8 : 6) * 60 * 60 * 1000L, session.TotalSleepMs);
        Assert.Equal(2, session.Stages!.Count);
        Assert.Equal([0, 1], session.Stages.Select(stage => stage.Ordinal));
    }

    [Fact]
    public void Maps_sleep_sessions_and_stages()
    {
        using var document = JsonDocument.Parse("""
        {
          "dataPointName":"users/me/dataTypes/sleep/dataPoints/night-1",
          "sleep":{
            "interval":{"startTime":"2026-09-04T22:00:00Z","endTime":"2026-09-05T06:00:00Z"},
            "stages":[
              {"startTime":"2026-09-04T22:00:00Z","endTime":"2026-09-05T02:00:00Z","type":"DEEP"},
              {"startTime":"2026-09-05T02:00:00Z","endTime":"2026-09-05T06:00:00Z","type":"REM"}
            ]
          }
        }
        """);

        var session = GoogleHealthClient.ParseSleep(document.RootElement);

        Assert.Equal(SleepSource.Google, session.Source);
        Assert.StartsWith("googlehealth:sleep:", session.OriginalId);
        Assert.Equal(session.OriginalId, GoogleHealthClient.ParseSleep(document.RootElement).OriginalId);
        Assert.Equal(8 * 60 * 60 * 1000, session.TotalSleepMs);
        Assert.Equal(2, session.Stages!.Count);
    }

    [Theory]
    [InlineData("\"dataPointName\":\"shared-night\",", "")]
    [InlineData("", "\"metadata\":{\"externalId\":\"shared-night\"},")]
    [InlineData("", "\"metadata\":{\"externalId\":\" \"},")]
    [InlineData("", "")]
    public void Sleep_identifiers_are_stable_and_namespaced_for_every_identity_source(string name, string metadata)
    {
        using var document = JsonDocument.Parse($$"""
            { {{name}} "sleep":{ {{metadata}}
              "interval":{"startTime":"2026-09-04T22:00:00Z","endTime":"2026-09-05T06:00:00Z"}
            } }
            """);
        var first = GoogleHealthClient.ParseSleep(document.RootElement).OriginalId;
        var second = GoogleHealthClient.ParseSleep(document.RootElement).OriginalId;
        Assert.StartsWith("googlehealth:sleep:", first);
        Assert.Equal(first, second);
        Assert.NotEqual("shared-night", first);
        Assert.True(first!.Length < 100);
    }

    [Fact]
    public async Task Pagination_keeps_the_requested_window_and_rejects_cycles()
    {
        var from = DateTimeOffset.Parse("2026-09-01T00:00:00Z");
        var to = from.AddDays(1);
        var calls = 0;
        var handler = new StubHandler(request =>
        {
            Assert.Contains("2026-09-01", Uri.UnescapeDataString(request.RequestUri!.Query));
            calls++;
            return Json(calls == 1
                ? "{\"dataPoints\":[],\"nextPageToken\":\"repeat\"}"
                : "{\"dataPoints\":[],\"nextPageToken\":\"repeat\"}");
        });
        var client = new GoogleHealthClient(new HttpClient(handler), timeProvider: TimeProvider.System);

        var exception = await Assert.ThrowsAsync<GoogleHealthException>(() =>
            ReadAllAsync(client.ReadPagesAsync("token", "weight", from, to, default)));

        Assert.Equal("pagination_failed", exception.Message);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("ACCOUNT_NOT_LINKED", "account_not_linked")]
    [InlineData("MISSING_OAUTH_SCOPE", "permission_denied")]
    [InlineData("INVALID_PAGE_TOKEN", "invalid_google_request")]
    [InlineData("API_PRIVATE_PREVIEW_ACCESS_DENIED", "preview_access_denied")]
    [InlineData("DISALLOWED_OAUTH_SCOPES", "permission_denied")]
    [InlineData("DATA_ACCESS_DENIED", "data_access_denied")]
    [InlineData("RESOURCE_PERMISSION_DENIED", "data_access_denied")]
    [InlineData("RESOURCE_NOT_FOUND", "google_resource_not_found")]
    [InlineData("INVALID_TIME_RANGE", "invalid_time_range")]
    [InlineData("INVALID_DATA_POINT_FILTER_RESTRICTION_COMPARATOR", "invalid_filter_operator")]
    [InlineData("INVALID_DATA_POINT_FILTER_MEMBER", "invalid_google_filter")]
    [InlineData("INVALID_FILTER", "invalid_google_filter")]
    [InlineData("INVALID_PARENT_DATA_TYPE_COLLECTION_FORMAT", "invalid_google_data_type")]
    [InlineData("INVALID_PARENT_DATA_TYPE_COLLECTION", "invalid_google_data_type")]
    [InlineData("INVALID_DATA_TYPE_FORMAT", "invalid_google_data_type")]
    [InlineData("INVALID_DATA_POINT_DATA_SOURCE_FAMILY", "invalid_source_family")]
    [InlineData("INTERNAL_ERROR", "google_unavailable")]
    public async Task Provider_errors_are_reduced_to_safe_codes(string reason, string expected)
    {
        var body = JsonSerializer.Serialize(new
        {
            error = new
            {
                message = "sensitive provider detail",
                details = new[] { new { reason } }
            }
        });
        var client = new GoogleHealthClient(new HttpClient(new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            })), timeProvider: TimeProvider.System);

        var exception = await Assert.ThrowsAsync<GoogleHealthException>(() => ReadAllAsync(client.ReadPagesAsync(
            "token", "weight", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow, default)));

        Assert.Equal(expected, exception.Message);
        Assert.DoesNotContain("sensitive", exception.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sleep_scan_and_import_use_end_time_filters_on_every_page(bool inventory)
    {
        var calls = 0;
        var client = new GoogleHealthClient(new HttpClient(new StubHandler(request =>
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Assert.Equal("sleep.interval.end_time >= \"2026-09-05T00:00:00Z\" AND sleep.interval.end_time < \"2026-09-06T00:00:00Z\"", query["filter"]);
            Assert.Equal("25", query["pageSize"]);
            Assert.Equal("/v4/users/me/dataTypes/sleep/dataPoints:reconcile", request.RequestUri.AbsolutePath);
            Assert.Equal(calls == 0 ? null : "next", query["pageToken"]);
            calls++;
            return Json(calls == 1 ? "{\"dataPoints\":[],\"nextPageToken\":\"next\"}" : "{\"dataPoints\":[]}");
        })), timeProvider: TimeProvider.System);
        var from = DateTimeOffset.Parse("2026-09-05T00:00:00Z");
        if (inventory)
            Assert.Equal(0, await client.CountAsync("token", "sleep", from, from.AddDays(1), default));
        else
            await foreach (var page in client.ReadSleepPagesAsync("token", from, from.AddDays(1), default))
                Assert.Empty(page);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("2026-09-04T22:00:00Z", "2026-09-05T06:00:00Z", true)]
    [InlineData("2026-09-04T22:00:00Z", "2026-09-05T00:00:00Z", true)]
    [InlineData("2026-09-04T20:00:00Z", "2026-09-04T23:59:59Z", false)]
    [InlineData("2026-09-05T22:00:00Z", "2026-09-06T00:00:00Z", false)]
    [InlineData("2026-09-05T22:00:00Z", "2026-09-06T06:00:00Z", false)]
    public async Task Sleep_import_checks_the_session_end_against_the_half_open_window(string start, string end, bool included)
    {
        var body = JsonSerializer.Serialize(new
        {
            dataPoints = new[] { new { sleep = new { interval = new { startTime = start, endTime = end } } } }
        });
        var client = new GoogleHealthClient(new HttpClient(new StubHandler(_ => Json(body))), timeProvider: TimeProvider.System);
        var sessions = new List<SleepSession>();
        var from = DateTimeOffset.Parse("2026-09-05T00:00:00Z");
        await foreach (var page in client.ReadSleepPagesAsync("token", from, from.AddDays(1), default))
            sessions.AddRange(page);
        Assert.Equal(included ? 1 : 0, sessions.Count);
    }

    [Fact]
    public void Nutrition_log_keeps_every_nutrient_with_its_unit()
    {
        using var document = JsonDocument.Parse("""
            {"name":"users/me/dataTypes/nutrition-log/dataPoints/a1","nutritionLog":{
              "interval":{"startTime":"2026-09-01T07:30:00Z","startUtcOffset":"36000s","endTime":"2026-09-01T07:45:00Z"},
              "foodDisplayName":"Porridge","food":"users/me/foods/f1","mealType":"BREAKFAST",
              "serving":{"foodMeasurementUnit":"CUP","foodMeasurementUnitDisplayName":"cup","amount":1.5},
              "energy":{"kcal":320},"energyFromFat":{"kcal":54},
              "totalCarbohydrate":{"grams":54.2},"totalFat":{"grams":6},
              "nutrients":[
                {"nutrient":"PROTEIN","quantity":{"grams":11.5}},
                {"nutrient":"DIETARY_FIBER","quantity":{"grams":8.1}},
                {"nutrient":"SODIUM","quantity":{"grams":0.12}},
                {"nutrient":"NUTRIENT_UNSPECIFIED","quantity":{"grams":3}}
              ]}}
            """);

        var log = GoogleHealthClient.ParseNutrition(document.RootElement);

        Assert.Equal("users/me/dataTypes/nutrition-log/dataPoints/a1", log.OriginalId);
        Assert.Equal(DateTimeOffset.Parse("2026-09-01T07:30:00Z").ToUnixTimeMilliseconds(), log.StartMills);
        Assert.Equal(600, log.UtcOffsetMinutes);
        Assert.Equal("BREAKFAST", log.MealType);
        Assert.Equal("Porridge", log.FoodName);
        Assert.Equal("users/me/foods/f1", log.FoodResource);
        Assert.Equal(1.5m, log.ServingAmount);
        Assert.Equal("cup", log.ServingUnit);
        Assert.Equal(320m, log.EnergyKcal);
        Assert.Equal(54.2m, log.CarbsGrams);
        Assert.Equal(6m, log.FatGrams);
        Assert.Equal(11.5m, log.ProteinGrams);
        Assert.Equal(8.1m, log.FiberGrams);
        Assert.Equal(
            [("PROTEIN", 11.5m, "g"), ("DIETARY_FIBER", 8.1m, "g"), ("SODIUM", 0.12m, "g"), ("ENERGY_FROM_FAT", 54m, "kcal")],
            log.Nutrients.Select(n => (n.Nutrient, n.Amount, n.Unit)));
    }

    [Fact]
    public void Nutrition_log_without_total_carbohydrate_reads_the_carbohydrate_nutrient()
    {
        using var document = JsonDocument.Parse("""
            {"nutritionLog":{"interval":{"startTime":"2026-09-01T12:00:00Z"},"mealType":"MEAL_TYPE_UNSPECIFIED",
              "nutrients":[{"nutrient":"CARBOHYDRATES","quantity":{"grams":30}}]}}
            """);

        var log = GoogleHealthClient.ParseNutrition(document.RootElement);

        Assert.Equal(30m, log.CarbsGrams);
        Assert.Null(log.MealType);
        Assert.Null(log.OriginalId);
        Assert.Equal(log.StartMills, log.EndMills);
    }

    [Theory]
    [InlineData("\"totalCarbohydrate\":{\"grams\":-1}")]
    [InlineData("\"totalCarbohydrate\":{\"grams\":100001}")]
    [InlineData("\"nutrients\":[{\"nutrient\":\"CARBOHYDRATES\",\"quantity\":{\"grams\":\"many\"}}]")]
    public void Nutrition_log_with_impossible_carbs_is_refused(string field)
    {
        using var document = JsonDocument.Parse(
            "{\"nutritionLog\":{" + field + ",\"interval\":{\"startTime\":\"2026-09-01T12:00:00Z\"}}}");

        var error = Assert.Throws<GoogleHealthException>(() => GoogleHealthClient.ParseNutrition(document.RootElement));

        Assert.Equal("invalid_google_data", error.Message);
        Assert.Equal("nutrition-log", error.DataType);
    }

    [Fact]
    public void Nutrition_log_keeps_its_carbs_and_leaves_out_an_impossible_part()
    {
        using var document = JsonDocument.Parse("""
            {"nutritionLog":{"interval":{"startTime":"2026-09-01T12:00:00Z"},"foodDisplayName":"Rice",
              "totalCarbohydrate":{"grams":45},"totalFat":{"grams":-3},"energy":{"kcal":"lots"},
              "serving":{"foodMeasurementUnit":"GRAM","amount":-2},
              "nutrients":[{"nutrient":"SUGAR","quantity":{"grams":"many"}},{"nutrient":7,"quantity":{"grams":1}},
                           {"nutrient":"PROTEIN","quantity":{"grams":4}}]}}
            """);

        var log = GoogleHealthClient.ParseNutrition(document.RootElement);

        Assert.Equal((45m, (decimal?)null, (decimal?)null, (decimal?)null, "GRAM"),
            (log.CarbsGrams!.Value, log.FatGrams, log.EnergyKcal, log.ServingAmount, log.ServingUnit));
        Assert.Equal([("PROTEIN", 4m)], log.Nutrients.Select(n => (n.Nutrient, n.Amount)));
    }

    [Theory]
    [InlineData("nutrition-log")]
    [InlineData("hydration-log")]
    public async Task A_malformed_log_is_skipped_and_the_logs_beside_it_are_read(string type)
    {
        var payload = type == "nutrition-log" ? "nutritionLog" : "hydrationLog";
        var amount = type == "nutrition-log" ? "\"totalCarbohydrate\":{\"grams\":20}" : "\"amountConsumed\":{\"milliliters\":200}";
        var bad = type == "nutrition-log" ? "\"totalCarbohydrate\":{\"grams\":-5}" : "\"amountConsumed\":{\"milliliters\":-5}";
        string Point(string start, string body, string name = "") =>
            "{" + (name == "" ? "" : "\"name\":\"" + name + "\",") + "\"" + payload + "\":{\"interval\":{\"startTime\":\"" + start + "\"}," + body + "}}";
        using var http = new HttpClient(new StubHandler(_ => Json(
            $$"""{"dataPoints":[{{Point("2026-09-05T08:00:00Z", amount)}},{{Point("2026-09-05T09:00:00Z", bad, "bad-1")}},{{Point("not a time", amount)}},{{Point("2026-09-05T10:00:00Z", amount)}}]}""")));
        var client = new GoogleHealthClient(http, timeProvider: TimeProvider.System);
        var from = DateTimeOffset.Parse("2026-09-05T00:00:00Z");

        var count = 0;
        var unreadable = new UnreadableLogs();
        if (type == "nutrition-log")
            await foreach (var page in client.ReadNutritionPagesAsync("token", from, from.AddDays(1), default, unreadable: unreadable)) count += page.Count;
        else
            count = (await ReadAllAsync(client.ReadPagesAsync("token", type, from, from.AddDays(1), default, unreadable: unreadable))).Count;

        Assert.Equal(2, count);
        Assert.Equal([DateTime.Parse("2026-09-05T09:00:00Z").ToUniversalTime(), null], unreadable.Records.Select(r => r.At));
        var storedKey = type == "nutrition-log"
            ? GoogleHealthClient.NutritionKey(new GoogleHealthNutritionLog { OriginalId = "bad-1" })
            : GoogleHealthClient.Key(new GoogleHealthReading { DataType = type, OriginalId = "bad-1" });
        Assert.Equal([storedKey], unreadable.Keys);
    }

    [Fact]
    public void Nutrition_key_is_the_resource_name_and_else_the_time_and_food()
    {
        var named = new GoogleHealthNutritionLog { OriginalId = "users/me/dataTypes/nutrition-log/dataPoints/a1", StartMills = 1, FoodName = "A" };
        var renamed = new GoogleHealthNutritionLog { OriginalId = named.OriginalId, StartMills = 2, FoodName = "B" };
        var anonymous = new GoogleHealthNutritionLog { StartMills = 1, EndMills = 1, FoodName = "A" };
        var other = new GoogleHealthNutritionLog { StartMills = 1, EndMills = 1, FoodName = "B" };

        Assert.Equal(GoogleHealthClient.NutritionKey(named), GoogleHealthClient.NutritionKey(renamed));
        Assert.NotEqual(GoogleHealthClient.NutritionKey(anonymous), GoogleHealthClient.NutritionKey(other));
        Assert.NotEqual(GoogleHealthClient.NutritionKey(named), GoogleHealthClient.NutritionKey(anonymous));
    }

    [Fact]
    public void Hydration_log_is_a_reading_in_milliliters_at_the_start_of_its_interval()
    {
        using var document = JsonDocument.Parse("""
            {"name":"h1","hydrationLog":{
              "interval":{"startTime":"2026-09-01T10:00:00Z","startUtcOffset":"-18000s","endTime":"2026-09-01T10:00:00Z"},
              "amountConsumed":{"milliliters":250,"userProvidedUnit":"CUP"}}}
            """);

        var reading = GoogleHealthClient.Parse("hydration-log", document.RootElement);

        Assert.Equal(250m, reading.Value);
        Assert.Equal("mL", reading.Unit);
        Assert.Equal(-300, reading.UtcOffsetMinutes);
        Assert.Equal(DateTimeOffset.Parse("2026-09-01T10:00:00Z").ToUnixTimeMilliseconds(), reading.Mills);
    }

    [Theory]
    [InlineData("{\"milliliters\":-1}")]
    [InlineData("{}")]
    public void Hydration_log_without_a_volume_is_refused(string amount)
    {
        using var document = JsonDocument.Parse(
            "{\"hydrationLog\":{\"interval\":{\"startTime\":\"2026-09-01T10:00:00Z\"},\"amountConsumed\":" + amount + "}}");

        var error = Assert.Throws<GoogleHealthException>(() => GoogleHealthClient.Parse("hydration-log", document.RootElement));

        Assert.Equal("invalid_google_data", error.Message);
    }

    [Theory]
    [InlineData("nutrition-log")]
    [InlineData("hydration-log")]
    public async Task Log_reads_filter_on_local_start_time_and_keep_only_the_window(string type)
    {
        string? filter = null;
        var payload = type == "nutrition-log" ? "nutritionLog" : "hydrationLog";
        var amount = type == "nutrition-log" ? "\"foodDisplayName\":\"Tea\"" : "\"amountConsumed\":{\"milliliters\":200}";
        string Point(string start) =>
            "{\"" + payload + "\":{\"interval\":{\"startTime\":\"" + start + "\"}," + amount + "}}";
        using var http = new HttpClient(new StubHandler(request =>
        {
            filter = Uri.UnescapeDataString(request.RequestUri!.Query);
            return Json($$"""{"dataPoints":[{{Point("2026-09-04T23:59:59Z")}},{{Point("2026-09-05T08:00:00Z")}},{{Point("2026-09-06T00:00:00Z")}}]}""");
        }));
        var client = new GoogleHealthClient(http, timeProvider: TimeProvider.System);
        var from = DateTimeOffset.Parse("2026-09-05T00:00:00Z");

        var count = 0;
        if (type == "nutrition-log")
            await foreach (var page in client.ReadNutritionPagesAsync("token", from, from.AddDays(1), default)) count += page.Count;
        else
            count = (await ReadAllAsync(client.ReadPagesAsync("token", type, from, from.AddDays(1), default))).Count;

        Assert.Equal(1, count);
        Assert.Contains($"{type.Replace('-', '_')}.interval.civil_start_time >= \"2026-09-04T10:00:00\"", filter);
        Assert.Contains($"{type.Replace('-', '_')}.interval.civil_start_time < \"2026-09-06T14:00:00\"", filter);
    }

    [Fact]
    public void Sleep_keeps_the_time_in_each_stage_and_its_efficiency_in_percent()
    {
        using var document = JsonDocument.Parse("""
            {"sleep":{"type":"STAGES","interval":{"startTime":"2026-09-05T00:00:00+02:00","endTime":"2026-09-05T08:00:00+02:00"},
              "stages":[
                {"startTime":"2026-09-04T22:00:00Z","endTime":"2026-09-04T23:00:00Z","type":"AWAKE"},
                {"startTime":"2026-09-04T23:00:00Z","endTime":"2026-09-05T02:00:00Z","type":"LIGHT"},
                {"startTime":"2026-09-05T02:00:00Z","endTime":"2026-09-05T02:15:00Z","type":"RESTLESS"},
                {"startTime":"2026-09-05T02:15:00Z","endTime":"2026-09-05T03:15:00Z","type":"DEEP"},
                {"startTime":"2026-09-05T03:15:00Z","endTime":"2026-09-05T04:45:00Z","type":"REM"},
                {"startTime":"2026-09-05T04:45:00Z","endTime":"2026-09-05T05:15:00Z","type":"ASLEEP"},
                {"startTime":"2026-09-05T05:15:00Z","endTime":"2026-09-05T05:30:00Z","type":"RESTLESS"},
                {"startTime":"2026-09-05T05:30:00Z","endTime":"2026-09-05T06:00:00Z","type":"NEW_STAGE"}
              ]}}
            """);

        var session = GoogleHealthClient.ParseSleep(document.RootElement);

        const long minute = 60_000;
        Assert.Equal(DateTimeOffset.Parse("2026-09-04T22:00:00Z").ToUnixTimeMilliseconds(), session.StartMills);
        Assert.Equal(DateTimeOffset.Parse("2026-09-05T06:00:00Z").ToUnixTimeMilliseconds(), session.EndMills);
        Assert.Equal(
            [SleepStageType.Awake, SleepStageType.Light, SleepStageType.Restless, SleepStageType.Deep,
                SleepStageType.Rem, SleepStageType.Asleep, SleepStageType.Restless, SleepStageType.Unknown],
            session.Stages!.Select(stage => stage.Stage));
        Assert.Equal((480 * minute, 360 * minute, 60 * minute), (session.DurationMs, session.TotalSleepMs, session.TotalAwakeMs));
        Assert.Equal((180 * minute, 60 * minute, 90 * minute), (session.LightSleepMs, session.DeepSleepMs, session.RemSleepMs));
        Assert.Equal(75f, session.Efficiency);
        Assert.Equal(2, session.RestlessPeriods);
    }

    [Fact]
    public void Sleep_without_stages_or_a_summary_leaves_what_they_tell_unknown()
    {
        using var document = JsonDocument.Parse("""
            {"sleep":{"interval":{"startTime":"2026-09-04T22:00:00Z","endTime":"2026-09-05T06:00:00Z"},"stages":[]}}
            """);

        var session = GoogleHealthClient.ParseSleep(document.RootElement);

        Assert.Equal(session.DurationMs, session.TotalSleepMs);
        Assert.Equal(((long?)null, (long?)null, (long?)null), (session.LightSleepMs, session.DeepSleepMs, session.RemSleepMs));
        Assert.Null(session.TotalAwakeMs);
        Assert.Null(session.SleepLatencyMs);
        Assert.Null(session.RestlessPeriods);
    }

    [Theory]
    [InlineData("", SleepSessionType.Overnight, SleepDetectionMethod.AutoTentative)]
    [InlineData("\"metadata\":{\"nap\":false,\"processed\":false,\"manuallyEdited\":false},", SleepSessionType.Overnight, SleepDetectionMethod.AutoTentative)]
    [InlineData("\"metadata\":{\"processed\":true},", SleepSessionType.Overnight, SleepDetectionMethod.AutoFinal)]
    [InlineData("\"metadata\":{\"nap\":true,\"processed\":true,\"manuallyEdited\":true},", SleepSessionType.Nap, SleepDetectionMethod.Manual)]
    public void Sleep_says_whether_it_is_a_nap_and_how_final_its_times_are(string metadata, SleepSessionType type, SleepDetectionMethod method)
    {
        using var document = JsonDocument.Parse(
            "{\"sleep\":{" + metadata + "\"interval\":{\"startTime\":\"2026-09-05T12:00:00Z\",\"endTime\":\"2026-09-05T13:00:00Z\"}}}");

        var session = GoogleHealthClient.ParseSleep(document.RootElement);

        Assert.Equal((type, type == SleepSessionType.Overnight, method), (session.Type, session.IsMainSleep, session.DetectionMethod));
    }

    [Theory]
    [InlineData("22:00", "22:00", "", "")]
    [InlineData("22:00", "21:00", "", "")]
    [InlineData("22:00", "23:00", "21:59", "22:30")]
    [InlineData("22:00", "23:00", "22:30", "23:01")]
    [InlineData("22:00", "23:00", "22:30", "22:30")]
    public void Sleep_whose_times_cannot_be_right_is_refused(string start, string end, string stageStart, string stageEnd)
    {
        static string Times(string from, string to) =>
            $"\"startTime\":\"2026-09-04T{from}:00Z\",\"endTime\":\"2026-09-04T{to}:00Z\"";
        var stages = stageStart == "" ? "" : ",\"stages\":[{" + Times(stageStart, stageEnd) + ",\"type\":\"DEEP\"}]";
        using var document = JsonDocument.Parse("{\"sleep\":{\"interval\":{" + Times(start, end) + "}" + stages + "}}");

        var error = Assert.Throws<GoogleHealthException>(() => GoogleHealthClient.ParseSleep(document.RootElement));

        Assert.Equal(("invalid_google_data", "sleep"), (error.Message, error.DataType));
    }

    [Theory]
    [InlineData("\"name\":\"night\",", "", true)]
    [InlineData("", "\"metadata\":{\"externalId\":\"night\"},", true)]
    [InlineData("", "\"metadata\":{\"externalId\":\" \"},", false)]
    [InlineData("", "", false)]
    public void A_night_whose_end_was_corrected_replaces_the_stored_one_when_Google_names_it(string name, string metadata, bool same)
    {
        string? Id(string end, string point, string details)
        {
            using var document = JsonDocument.Parse(
                "{" + point + "\"sleep\":{" + details + "\"interval\":{\"startTime\":\"2026-09-04T22:00:00Z\",\"endTime\":\"" + end + "\"}}}");
            return GoogleHealthClient.ParseSleep(document.RootElement).OriginalId;
        }

        var first = Id("2026-09-05T06:00:00Z", name, metadata);

        Assert.Equal(same, first == Id("2026-09-05T06:30:00Z", name, metadata));
        if (same)
            Assert.NotEqual(first, Id("2026-09-05T06:00:00Z", name.Replace("night", "other"), metadata.Replace("night", "other")));
    }

    [Theory]
    [InlineData("weight", "{\"weight\":{\"sampleTime\":{\"physicalTime\":\"2026-09-01T12:00:00+02:00\"},\"weightGrams\":72562.5}}", 72.5625, null)]
    [InlineData("steps", "{\"steps\":{\"interval\":{\"startTime\":\"2026-09-01T12:00:00+02:00\",\"endTime\":\"2026-09-01T12:15:00+02:00\"},\"count\":\"0\"}}", 0, 15)]
    [InlineData("hydration-log", "{\"hydrationLog\":{\"interval\":{\"startTime\":\"2026-09-01T10:00:00Z\"},\"amountConsumed\":{\"milliliters\":236.5}}}", 236.5, 0)]
    [InlineData("hydration-log", "{\"hydrationLog\":{\"interval\":{\"startTime\":\"2026-09-01T10:00:00Z\",\"endTime\":\"2026-09-01T10:05:00Z\"},\"amountConsumed\":{\"milliliters\":250}}}", 250, 5)]
    public void A_measurement_keeps_its_exact_amount_and_the_time_it_covers(string type, string json, decimal value, int? minutes)
    {
        using var document = JsonDocument.Parse(json);

        var reading = GoogleHealthClient.Parse(type, document.RootElement);

        Assert.Equal(value, reading.Value);
        Assert.Equal(DateTimeOffset.Parse("2026-09-01T10:00:00Z").ToUnixTimeMilliseconds(), reading.Mills);
        Assert.Equal(minutes, (int?)((reading.EndMills - reading.Mills) / 60_000));
    }

    [Theory]
    [InlineData("weight", "\"sampleTime\":{\"physicalTime\":\"2026-09-01T10:00:00Z\"},\"weightGrams\":0")]
    [InlineData("heart-rate", "\"sampleTime\":{\"physicalTime\":\"2026-09-01T10:00:00Z\"},\"beatsPerMinute\":\"0\"")]
    [InlineData("steps", "\"interval\":{\"startTime\":\"2026-09-01T10:00:00Z\",\"endTime\":\"2026-09-01T10:01:00Z\"},\"count\":\"-1\"")]
    [InlineData("steps", "\"interval\":{\"startTime\":\"2026-09-01T10:00:00Z\",\"endTime\":\"2026-09-01T10:00:00Z\"},\"count\":\"5\"")]
    [InlineData("hydration-log", "\"interval\":{\"startTime\":\"2026-09-01T10:00:00Z\",\"endTime\":\"2026-09-01T09:59:00Z\"},\"amountConsumed\":{\"milliliters\":5}")]
    [InlineData("nutrition-log", "\"interval\":{\"startTime\":\"2026-09-01T10:00:00Z\",\"endTime\":\"2026-09-01T09:59:00Z\"},\"totalCarbohydrate\":{\"grams\":5}")]
    public void A_measurement_no_person_can_have_is_refused(string type, string body)
    {
        var payload = type switch { "heart-rate" => "heartRate", "hydration-log" => "hydrationLog", "nutrition-log" => "nutritionLog", _ => type };
        using var document = JsonDocument.Parse("{\"" + payload + "\":{" + body + "}}");

        var error = Assert.Throws<GoogleHealthException>(() =>
        {
            if (type == "nutrition-log") GoogleHealthClient.ParseNutrition(document.RootElement);
            else GoogleHealthClient.Parse(type, document.RootElement);
        });

        Assert.Equal(("invalid_google_data", type), (error.Message, error.DataType));
    }

    [Fact]
    public void Nutrition_log_tells_a_zero_from_an_amount_Google_did_not_send()
    {
        using var nothing = JsonDocument.Parse("""{"nutritionLog":{"interval":{"startTime":"2026-09-01T12:00:00Z"}}}""");
        using var zero = JsonDocument.Parse("""
            {"nutritionLog":{"interval":{"startTime":"2026-09-01T12:00:00Z"},
              "energy":{"kcal":0},"totalCarbohydrate":{"grams":0},"totalFat":{"grams":0},
              "nutrients":[{"nutrient":"PROTEIN","quantity":{"grams":0}},{"nutrient":"DIETARY_FIBER","quantity":{"grams":0}}]}}
            """);

        var unknown = GoogleHealthClient.ParseNutrition(nothing.RootElement);
        var none = GoogleHealthClient.ParseNutrition(zero.RootElement);

        Assert.Equal(new decimal?[] { null, null, null, null, null },
            [unknown.EnergyKcal, unknown.CarbsGrams, unknown.FatGrams, unknown.ProteinGrams, unknown.FiberGrams]);
        Assert.Equal(new decimal?[] { 0, 0, 0, 0, 0 },
            [none.EnergyKcal, none.CarbsGrams, none.FatGrams, none.ProteinGrams, none.FiberGrams]);
        Assert.Equal("", unknown.FoodName);
    }

    [Fact]
    public void Reading_key_is_the_type_and_resource_name_and_else_the_type_and_time()
    {
        static string Key(string type, string? name, long at, decimal value = 1) =>
            GoogleHealthClient.Key(new GoogleHealthReading { DataType = type, OriginalId = name, Mills = at, Value = value });

        Assert.Equal(Key("weight", "a", 1, 70), Key("weight", "a", 2, 71));
        Assert.Equal(Key("weight", null, 1, 70), Key("weight", null, 1, 71));
        Assert.Equal(5, new[] { Key("weight", "a", 1), Key("weight", "b", 1), Key("weight", null, 1), Key("weight", null, 2), Key("steps", null, 1) }
            .Distinct().Count());
    }

    [Theory]
    [InlineData("steps")]
    [InlineData("weight")]
    [InlineData("hydration-log")]
    [InlineData("nutrition-log")]
    public async Task A_window_holds_its_first_millisecond_and_not_its_end(string type)
    {
        var from = DateTimeOffset.Parse("2026-09-05T00:00:00Z");
        var to = from.AddDays(1);
        string Point(DateTimeOffset at) => type switch
        {
            "steps" => $$$"""{"steps":{"interval":{"startTime":"{{{at:O}}}","endTime":"{{{at.AddMinutes(1):O}}}"},"count":"5"}}""",
            "weight" => $$$"""{"weight":{"sampleTime":{"physicalTime":"{{{at:O}}}"},"weightGrams":70000}}""",
            "hydration-log" => $$$$"""{"hydrationLog":{"interval":{"startTime":"{{{{at:O}}}}"},"amountConsumed":{"milliliters":200}}}""",
            _ => $$$"""{"nutritionLog":{"interval":{"startTime":"{{{at:O}}}"},"foodDisplayName":"Tea"}}"""
        };
        var millisecond = TimeSpan.FromMilliseconds(1);
        var body = "{\"dataPoints\":[" + string.Join(',', Point(from - millisecond), Point(from), Point(to - millisecond), Point(to)) + "]}";
        var client = new GoogleHealthClient(new HttpClient(new StubHandler(_ => Json(body))), timeProvider: TimeProvider.System);

        var read = new List<long>();
        if (type == "nutrition-log")
            await foreach (var page in client.ReadNutritionPagesAsync("token", from, to, default)) read.AddRange(page.Select(log => log.StartMills));
        else
            read.AddRange((await ReadAllAsync(client.ReadPagesAsync("token", type, from, to, default))).Select(reading => reading.Mills));

        Assert.Equal([from.ToUnixTimeMilliseconds(), to.ToUnixTimeMilliseconds() - 1], read);
    }

    [Theory]
    [InlineData("steps", "steps.interval.start_time")]
    [InlineData("heart-rate", "heart_rate.sample_time.physical_time")]
    [InlineData("weight", "weight.sample_time.physical_time")]
    public async Task Measurements_are_asked_for_by_their_physical_start_in_utc(string type, string field)
    {
        HttpRequestMessage? sent = null;
        var client = new GoogleHealthClient(new HttpClient(new StubHandler(request =>
        {
            sent = request;
            return Json("{}");
        })), timeProvider: TimeProvider.System);
        var from = DateTimeOffset.Parse("2026-09-05T00:00:00+02:00");

        Assert.Empty(await ReadAllAsync(client.ReadPagesAsync("access", type, from, from.AddDays(1), default)));

        Assert.Equal($"/v4/users/me/dataTypes/{type}/dataPoints:reconcile", sent!.RequestUri!.AbsolutePath);
        Assert.Equal($"{field} >= \"2026-09-04T22:00:00Z\" AND {field} < \"2026-09-05T22:00:00Z\"",
            System.Web.HttpUtility.ParseQueryString(sent.RequestUri.Query)["filter"]);
        Assert.Equal("Bearer access", sent.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task The_scan_counts_the_points_of_every_page()
    {
        var calls = 0;
        var client = new GoogleHealthClient(new HttpClient(new StubHandler(_ => Json(++calls == 1
            ? "{\"dataPoints\":[{},{}],\"nextPageToken\":\"next\"}"
            : "{\"dataPoints\":[{}]}"))), timeProvider: TimeProvider.System);
        var from = DateTimeOffset.Parse("2026-09-05T00:00:00Z");

        Assert.Equal(3, await client.CountAsync("token", "weight", from, from.AddDays(1), default));
    }

    [Fact]
    public async Task A_list_Google_never_ends_is_refused_as_too_large()
    {
        var calls = 0;
        var client = new GoogleHealthClient(new HttpClient(new StubHandler(_ =>
            Json("{\"nextPageToken\":\"" + ++calls + "\"}"))), timeProvider: TimeProvider.System);
        var from = DateTimeOffset.Parse("2026-09-05T00:00:00Z");

        var error = await Assert.ThrowsAsync<GoogleHealthException>(() =>
            client.CountAsync("token", "weight", from, from.AddDays(1), default));

        Assert.Equal(("history_too_large", "weight"), (error.Message, error.DataType));
        Assert.Equal(GoogleHealthClient.MaximumHistoryPages, calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limited")]
    [InlineData(HttpStatusCode.Unauthorized, "access_token_rejected")]
    [InlineData(HttpStatusCode.Forbidden, "permission_denied")]
    [InlineData(HttpStatusCode.BadRequest, "invalid_google_request")]
    [InlineData(HttpStatusCode.NotFound, "google_resource_not_found")]
    [InlineData(HttpStatusCode.InternalServerError, "google_unavailable")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "google_unavailable")]
    public async Task A_refusal_without_a_known_reason_is_classed_by_its_status(HttpStatusCode status, string expected)
    {
        foreach (var body in new[] { "", "<html>", "[]", """{"error":{"details":[{"reason":"SOMETHING_NEW"}]}}""" })
        {
            var error = await RefusalAsync(status, body);

            Assert.Equal((expected, (int?)status, (TimeSpan?)TimeSpan.FromSeconds(30)), (error.Message, error.ProviderStatus, error.RetryAfter));
        }
    }

    [Theory]
    [InlineData("""{"metadata":{"detailedReasons":"ACCOUNT_NOT_LINKED"}}""")]
    [InlineData("""{"metadata":{"reason":"[OTHER, ACCOUNT_NOT_LINKED]"}}""")]
    [InlineData("""{"metadata":{"detailedReasons":["OTHER","account_not_linked"]}}""")]
    [InlineData("""{"reason":"OTHER"},{"metadata":"none"},{"reason":"ACCOUNT_NOT_LINKED"}""")]
    public async Task A_reason_is_found_wherever_Google_puts_it(string details)
    {
        var error = await RefusalAsync(HttpStatusCode.Forbidden, "{\"error\":{\"details\":[" + details + "]}}");

        Assert.Equal("account_not_linked", error.Message);
    }

    [Theory]
    [InlineData("SOME_reason_09", true)]
    [InlineData("a person's name", false)]
    [InlineData("name@example.test", false)]
    public async Task Only_a_plain_reason_word_is_kept_of_what_Google_says(string text, bool kept)
    {
        var reason = "INVALID_" + text;

        var error = await RefusalAsync(HttpStatusCode.BadRequest, JsonSerializer.Serialize(new { error = new { details = new[] { new { reason } } } }));
        var tooLong = await RefusalAsync(HttpStatusCode.BadRequest, JsonSerializer.Serialize(new { error = new { details = new[] { new { reason = "INVALID_" + new string('A', 100) } } } }));

        Assert.Equal(kept ? reason : null, error.ProviderReason);
        Assert.Null(tooLong.ProviderReason);
    }

    [Theory]
    [InlineData(SyncDataType.Steps, "steps", GoogleHealthClient.ActivityScope)]
    [InlineData(SyncDataType.HeartRate, "heart-rate", GoogleHealthClient.MetricsScope)]
    [InlineData(SyncDataType.BodyWeight, "weight", GoogleHealthClient.MetricsScope)]
    [InlineData(SyncDataType.Sleep, "sleep", GoogleHealthClient.SleepScope)]
    [InlineData(SyncDataType.Food, "nutrition-log", GoogleHealthClient.NutritionScope)]
    [InlineData(SyncDataType.Hydration, "hydration-log", GoogleHealthClient.NutritionScope)]
    public void A_type_that_can_be_imported_is_offered_with_the_access_it_needs(SyncDataType type, string name, string scope)
    {
        Assert.True(GoogleHealthClient.TryGetDataType(type, out var offered));
        Assert.Equal(name, offered);
        Assert.Contains(name, GoogleHealthClient.SupportedTypes);
        Assert.Equal(scope, GoogleHealthClient.ScopeFor(name));
    }

    /// <summary>What a weight read fails with when Google answers <paramref name="status"/> and asks to wait 30 seconds.</summary>
    private static async Task<GoogleHealthException> RefusalAsync(HttpStatusCode status, string body)
    {
        var client = new GoogleHealthClient(new HttpClient(new StubHandler(_ =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body) };
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(30));
            return response;
        })), timeProvider: TimeProvider.System);
        var from = DateTimeOffset.Parse("2026-09-05T00:00:00Z");
        return await Assert.ThrowsAsync<GoogleHealthException>(() =>
            ReadAllAsync(client.ReadPagesAsync("token", "weight", from, from.AddDays(1), default)));
    }

    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(text, Encoding.UTF8, "application/json")
    };

    private static async Task<List<GoogleHealthReading>> ReadAllAsync(
        IAsyncEnumerable<IReadOnlyCollection<GoogleHealthReading>> pages)
    {
        var readings = new List<GoogleHealthReading>();
        await foreach (var page in pages) readings.AddRange(page);
        return readings;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(responder(request));
    }
}
