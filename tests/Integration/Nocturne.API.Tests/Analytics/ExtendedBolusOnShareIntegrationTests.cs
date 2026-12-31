using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Models.Responses;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models.Authorization;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Analytics;

/// <summary>
/// An extended bolus that AAPS delivers as a temp basal, seen by the owner, by a member with no access to therapy settings
/// and through a share link: all three get the same basal and bolus, and no answer to the link has the schedule in it.
/// </summary>
/// <remarks>
/// The schedule is <see cref="Elsewhere"/> U/h but for the two hours of the bolus, where it is <see cref="Under"/>, so a
/// number that goes out says which part of the schedule it is.
/// </remarks>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class ExtendedBolusOnShareIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const double Under = 1.23;
    private const double Elsewhere = 1.37;
    private const double OnTheRecord = 1.41;
    private const double Extended = 2.5;
    private const string ProfileName = "ZebraProfile";

    /// <summary>A whole hour 6 to 9 hours ago, so that the bolus is within one day in UTC and over by now.</summary>
    private readonly DateTimeOffset _start = StartOn(DateTimeOffset.UtcNow);

    private static DateTimeOffset StartOn(DateTimeOffset now)
    {
        var hour = DateTimeOffset.FromUnixTimeSeconds(now.AddHours(-5).ToUnixTimeSeconds() / 3600 * 3600);
        return hour.Hour >= 21 ? hour.AddHours(-3) : hour;
    }

    [Fact]
    public async Task Owner_member_and_share_link_get_the_same_basal_and_bolus()
    {
        await SeedAsync();
        await using var conn = await OpenPostgresAsync();
        using var member = await AuthTestHelpers.CreateTokenClientAsync(
            Fixture, conn, "Reports member", Scope.GlucoseRead, Scope.TreatmentsRead, Scope.ReportsRead);
        using var share = await CreateShareClientAsync(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.ReportsRead);

        var owner = await FiguresAsync(AuthenticatedClient);

        owner["insulin"].Should().Be((2 * Under, 2 * Extended));
        owner["daily"].Should().Be((2 * Under, 2 * Extended));
        owner["hourly"].Should().Be((2 * Under, 2 * Extended));
        owner["analysis"].Should().Be((2 * Under, 0));
        owner["chart"].Should().Be((Under, Extended));
        (await FiguresAsync(member)).Should().Equal(owner);
        (await FiguresAsync(share)).Should().Equal(owner);
    }

    [Fact]
    public async Task No_answer_to_a_share_link_has_the_schedule_in_it()
    {
        var temp = await SeedAsync();
        using var share = await CreateShareClientAsync([.. ShareDataCategories.GoverningScopes, Scope.ReportsRead]);
        var values = new Dictionary<string, string>
        {
            ["id"] = temp, ["date"] = _start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["time"] = _start.AddHours(1).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            ["count"] = "100", ["limit"] = "100", ["hours"] = "24",
        };
        var from = _start.AddHours(-3);
        var urls = ReadEndpoints.Urls(Fixture.Services, from, _start.AddHours(4), values)
            .Concat((await TemplateIdsAsync()).Select(id => $"/api/v4/reports/custom/templates/{id}/run?hours=24"))
            .ToList();

        var (answered, leaks, limited, ownersOwn) = (new List<string>(), new List<string>(), new List<string>(), 0);
        ClearCaches();
        foreach (var url in urls)
        {
            if (await JsonAsync(share, url, limited) is not { } answer)
                continue;
            answered.Add(url);
            leaks.AddRange(ScheduleIn(answer, "$").Select(found => $"{url}: {found}"));
            if (await JsonAsync(AuthenticatedClient, url, limited) is { } full && ScheduleIn(full, "$").Any())
                ownersOwn++;
        }

        limited.Should().BeEmpty("a refused read proves nothing");
        leaks.Should().BeEmpty();
        ownersOwn.Should().BeGreaterThan(5, "the search has to find the schedule where it is served");
        foreach (var read in new[]
        {
            "/api/v4/ChartData/dashboard", "/api/v4/ChartData/basal-series", "/api/v4/insulin/temp-basals?", "/api/v4/insulin/temp-basals/",
            "/api/v1/treatments", "/api/v3/treatments", "/api/v4/Statistics/basal-analysis", "/api/v4/Statistics/insulin-delivery-stats",
            "/api/v4/summary", "/api/v4/reports/custom/templates/",
        })
            answered.Should().Contain(url => url.StartsWith(read, StringComparison.OrdinalIgnoreCase), read);
    }

    /// <summary>
    /// Where <paramref name="node"/> has the profile's name, a scheduled rate under any name, or a rate of the schedule
    /// from outside the bolus.
    /// </summary>
    private static IEnumerable<string> ScheduleIn(JsonNode? node, string path)
    {
        switch (node)
        {
            case JsonObject parts:
                foreach (var (name, part) in parts)
                {
                    if (part is JsonValue && name.Contains("scheduledRate", StringComparison.OrdinalIgnoreCase))
                        yield return $"{path}.{name} = {part.ToJsonString()}";
                    if (name.Contains(ProfileName, StringComparison.OrdinalIgnoreCase))
                        yield return $"{path}.{name}";
                    foreach (var found in ScheduleIn(part, $"{path}.{name}"))
                        yield return found;
                }

                break;
            case JsonArray items:
                for (var i = 0; i < items.Count; i++)
                {
                    foreach (var found in ScheduleIn(items[i], $"{path}[{i}]"))
                        yield return found;
                }

                break;
            case JsonValue value when value.TryGetValue<string>(out var text):
                if (text.Contains(ProfileName, StringComparison.OrdinalIgnoreCase)
                    || new[] { Elsewhere, OnTheRecord }.Any(rate => text.Contains(rate.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)))
                    yield return $"{path} = {text}";
                break;
            case JsonValue value when value.TryGetValue<double>(out var number):
                if (new[] { Elsewhere, OnTheRecord }.Any(rate => Math.Abs(number - rate) < 1e-9))
                    yield return $"{path} = {number}";
                break;
        }
    }

    private static async Task<JsonNode?> JsonAsync(HttpClient client, string url, List<string> limited)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError)
            limited.Add($"{url}: {(int)response.StatusCode}");
        return response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType?.EndsWith("json", StringComparison.Ordinal) == true
            ? JsonNode.Parse(await response.Content.ReadAsStringAsync())
            : null;
    }

    private async Task<List<string>> TemplateIdsAsync()
    {
        var catalogue = await AuthenticatedClient.GetFromJsonAsync<JsonNode>("/api/v4/reports/custom/templates");
        List<string> ids = [.. (catalogue as JsonArray ?? catalogue!["templates"]!.AsArray()).Select(t => (string)t!["id"]!)];
        ids.Should().NotBeEmpty();
        return ids;
    }

    /// <summary>The basal and bolus each page gives for the two hours: units, and for the chart the rates.</summary>
    private async Task<Dictionary<string, (double Basal, double Bolus)>> FiguresAsync(HttpClient client)
    {
        ClearCaches();
        var window = $"?startDate={_start.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}&endDate={_start.UtcDateTime.AddHours(2):yyyy-MM-ddTHH:mm:ssZ}";
        async Task<JsonObject> Get(string url) => (await client.GetFromJsonAsync<JsonObject>(url))!;
        double Sum(JsonNode rows, string field) => Math.Round(rows.AsArray().Sum(r => (double)r![field]!), 2);

        var insulin = await Get("/api/v4/statistics/insulin-delivery-stats" + window);
        var daily = (await Get("/api/v4/statistics/daily-basal-bolus-ratios" + window))["dailyData"]!;
        var hours = (await Get("/api/v4/statistics/hourly-insulin-delivery" + window))["hours"]!;
        var analysis = await Get("/api/v4/statistics/basal-analysis" + window);
        var from = _start.ToUnixTimeMilliseconds();
        var point = (await Get($"/api/v4/chartdata/basal-series?startTime={from}&endTime={from + 2 * 3_600_000 - 1}"))["points"]!.AsArray().Single()!;
        var bolus = (double)point["extendedBolusRate"]!;
        return new()
        {
            ["insulin"] = ((double)insulin["totalBasal"]!, (double)insulin["totalBolus"]!),
            ["daily"] = (Sum(daily, "basal"), Sum(daily, "bolus")),
            ["hourly"] = (Sum(hours, "basal"), Sum(hours, "manualBolus")),
            ["analysis"] = ((double)analysis["stats"]!["totalDelivered"]!, 0),
            ["chart"] = (Math.Round((double)point["rate"]! - bolus, 3), bolus),
        };
    }

    /// <summary>The profile, the bolus as AAPS sends it, and a temp basal after it whose record holds a scheduled rate.</summary>
    /// <returns>The id of that temp basal.</returns>
    private async Task<string> SeedAsync()
    {
        JsonArray Flat(double value) => [new JsonObject { ["time"] = "00:00", ["timeAsSeconds"] = 0, ["value"] = value }];
        JsonObject At(int hour, double value) => new() { ["time"] = $"{hour:00}:00", ["timeAsSeconds"] = hour * 3600, ["value"] = value };
        await PostAsync("/api/v1/profile", new JsonObject
        {
            ["defaultProfile"] = ProfileName,
            ["startDate"] = _start.AddDays(-3).ToString("O"),
            ["store"] = new JsonObject
            {
                [ProfileName] = new JsonObject
                {
                    ["dia"] = 4, ["units"] = "mg/dl", ["timezone"] = "UTC", ["carbratio"] = Flat(10), ["sens"] = Flat(50),
                    ["target_low"] = Flat(80), ["target_high"] = Flat(120),
                    ["basal"] = new JsonArray(At(0, Elsewhere), At(_start.UtcDateTime.Hour, Under), At(_start.UtcDateTime.Hour + 2, Elsewhere)),
                },
            },
        });
        await PostAsync("/api/v3/treatments", new JsonObject
        {
            ["eventType"] = "Temp Basal", ["app"] = "AAPS", ["device"] = "openaps://phone", ["identifier"] = Guid.NewGuid().ToString(),
            ["date"] = _start.ToUnixTimeMilliseconds(), ["utcOffset"] = 0, ["isValid"] = true, ["type"] = "FAKE_EXTENDED",
            ["rate"] = Under + Extended, ["absolute"] = Under + Extended, ["duration"] = 120, ["durationInMilliseconds"] = 7_200_000,
        });
        await PostAsync("/api/v4/glucose/sensor", new JsonObject { ["timestamp"] = _start.AddHours(1).ToString("O"), ["mgdl"] = 140, ["utcOffset"] = 0 });
        var temp = await PostAsync("/api/v4/insulin/temp-basals", new JsonObject
        {
            ["timestamp"] = _start.AddHours(2).ToString("O"), ["rate"] = 0.9, ["scheduledRate"] = OnTheRecord, ["durationMinutes"] = 30, ["utcOffset"] = 0,
        });
        return (string)temp!["id"]!;
    }

    private async Task<JsonNode?> PostAsync(string url, JsonNode body)
    {
        using var response = await AuthenticatedClient.PostAsJsonAsync(url, body);
        var text = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue($"{url} answered {(int)response.StatusCode}: {text}");
        return text.Length > 0 ? JsonNode.Parse(text) : null;
    }

    private async Task<HttpClient> CreateShareClientAsync(params string[] scopes)
    {
        using var owner = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
        var link = await (await owner.PostAsync("/api/v4/share/rotate", null))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ShareLinkDto>();
        (await owner.PutAsJsonAsync("/api/v4/share/scopes", new { scopes })).EnsureSuccessStatusCode();
        (await owner.PutAsJsonAsync("/api/v4/share/full-history", new { fullHistory = true })).EnsureSuccessStatusCode();
        var client = Fixture.CreateApexClient();
        client.DefaultRequestHeaders.Host = new Uri(link!.Url!).Authority;
        return client;
    }

    private void ClearCaches() => ((MemoryCache)Fixture.Services.GetRequiredService<IMemoryCache>()).Clear();
}
