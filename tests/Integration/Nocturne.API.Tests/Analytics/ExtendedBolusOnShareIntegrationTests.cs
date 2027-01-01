using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
/// The schedule is <see cref="Under"/> U/h in the hours of an extended bolus and <see cref="Elsewhere"/> in all others.
/// The rate under such a bolus is its basal part, which every reader gets, so the search is for the rest of the schedule.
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

    /// <summary>What temp basals are set to, in percent over the schedule: with the rate beside it, it is the schedule.</summary>
    private const double InPercent = -37.25;

    /// <summary>The insulin an oref algorithm asks for: with the temp it sets, it is the schedule.</summary>
    private const double Asked = 0.3131;

    private const double Ratio = 11.37;
    private const double Sensitivity = 47.31;
    private const double TargetLow = 97.3;
    private const double TargetHigh = 113.7;

    /// <summary>What an app computes from those, as it is on a record.</summary>
    private const double Computed = 3.1713;
    private const int ComputedCarbs = 313;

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
        using var share = await CreateShareClientAsync([Scope.GlucoseRead, Scope.TreatmentsRead, Scope.ReportsRead]);

        var owner = await FiguresAsync(AuthenticatedClient);

        owner["insulin"].Should().Be((2 * Under, 2 * Extended));
        owner["daily"].Should().Be((2 * Under, 2 * Extended));
        owner["hourly"].Should().Be((2 * Under, 2 * Extended));
        owner["analysis"].Should().Be((2 * Under, 0));
        owner["chart"].Should().Be((Under, Extended));
        (await FiguresAsync(member)).Should().Equal(owner);
        (await FiguresAsync(share)).Should().Equal(owner);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task No_answer_to_a_share_link_has_the_schedule_in_it(bool fullHistory)
    {
        var temp = await SeedAsync();
        await SeedOtherKindsAsync();
        await SeedUploadsThatTellTheScheduleAsync();
        using var share = await CreateShareClientAsync([.. ShareDataCategories.GoverningScopes, Scope.ReportsRead], fullHistory);
        var day = _start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string Mills(DateTimeOffset at) => at.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var values = new Dictionary<string, string>
        {
            ["id"] = temp,
            ["correlationId"] = temp,
            ["foodId"] = temp,
            ["date"] = day,
            ["year"] = day[..4],
            ["prefix"] = day[..7],
            ["time"] = Mills(_start.AddHours(1)),
            ["timestamp"] = Mills(_start.AddHours(4)),
            ["lastModified"] = Mills(_start.AddDays(-1)),
            ["count"] = "100",
            ["limit"] = "100",
            ["hours"] = "24",
            ["storage"] = "treatments",
            ["spec"] = "treatments",
            ["echo"] = "treatments",
            ["model"] = "treatments",
            ["field"] = "created_at",
            ["type"] = "Temp%20Basal",
            ["regex"] = ".",
            ["propertyPath"] = "basal",
            ["profileName"] = ProfileName,
            ["dataSource"] = "aaps",
        };
        string[] byId = [$"/api/v1/treatments.json?find[_id]={temp}", $"/api/v3/treatments?identifier$eq={temp}"];
        var urls = ReadEndpoints.Urls(Fixture.Services, _start.AddHours(-4), DateTimeOffset.UtcNow, values)
            .Select(url => url.Contains("/loop-analysis/", StringComparison.Ordinal) ? $"{url}&startDate={day}&endDate={day}"
                : url.Contains("/year-overview/", StringComparison.Ordinal) ? $"{url}&year={day[..4]}" : url)
            .Concat((await TemplateIdsAsync()).Select(id => $"/api/v4/reports/custom/templates/{id}/run?hours=24"))
            .Concat(byId)
            .ToList();

        var (answered, leaks, failed) = (new List<string>(), new List<string>(), new List<string>());
        ClearCaches();
        foreach (var url in urls)
        {
            if (await JsonAsync(share, url, failed) is not { } answer)
                continue;
            answered.Add(url);
            leaks.AddRange(ScheduleIn(answer, "$").Concat(SettingsIn(answer, "$")).Select(found => $"{url}: {found}"));
        }

        leaks.Should().BeEmpty();
        failed.Where(url => !ServeNoDose.Any(route => url.StartsWith(route, StringComparison.OrdinalIgnoreCase)))
            .Should().BeEmpty("a read that is refused for its parameters proves nothing");
        ReadEndpoints.LeftOut(Fixture.Services, values)
            .Where(route => !ServeNoDose.Any(known => $"/{route}".StartsWith(known, StringComparison.OrdinalIgnoreCase)))
            .Should().BeEmpty("a route with a new parameter gets a value above, or a place in the list of those that serve no dose");
        foreach (var read in ReadsOfADose)
            answered.Should().Contain(url => url.StartsWith(read, StringComparison.OrdinalIgnoreCase), read);

        ClearCaches();
        await using var conn = await OpenPostgresAsync();
        using var member = await AuthTestHelpers.CreateTokenClientAsync(
            Fixture, conn, "Member without therapy settings", [.. ShareDataCategories.GoverningScopes, Scope.ReportsRead]);
        foreach (var url in ReadsOfSettings)
        {
            SettingsIn(await AuthenticatedClient.GetFromJsonAsync<JsonNode>(url), "$").Should().NotBeEmpty($"the owner is served them at {url}");
            SettingsIn(await member.GetFromJsonAsync<JsonNode>(url), "$").Should().NotBeEmpty($"a member is served them at {url}");
        }

        foreach (var (url, served) in ReadsOfTheUploads)
        {
            ScheduleIn(await AuthenticatedClient.GetFromJsonAsync<JsonNode>(url), "$").Should().NotBeEmpty($"the owner is served it at {url}");
            ScheduleIn(await member.GetFromJsonAsync<JsonNode>(url), "$").Should().NotBeEmpty($"a member is served it at {url}");
            (await share.GetStringAsync(url)).Should().ContainAll(served);
        }

        ClearCaches();
        var summary = await share.GetFromJsonAsync<JsonNode>("/api/v4/summary");
        ((double)summary!["basal"]!["rate"]!).Should().BeApproximately(Under + Extended, 1e-9, "an extended bolus runs now");
        foreach (var url in byId)
        {
            var served = await share.GetFromJsonAsync<JsonNode>(url);
            (served as JsonArray ?? served!["result"]!.AsArray()).Should().ContainSingle(url);
            ScheduleIn(await AuthenticatedClient.GetFromJsonAsync<JsonNode>(url), "$").Should().NotBeEmpty("the owner is served the rate, so the search finds it where it is");
        }
    }

    /// <summary>
    /// One hour inside a temp basal whose record holds a scheduled rate: the split of its basal is that rate. The total is
    /// the same for everyone.
    /// </summary>
    [Fact]
    public async Task A_share_link_gets_the_basal_total_without_its_scheduled_and_additional_parts()
    {
        await PostAsync("/api/v4/insulin/temp-basals", new JsonObject
        {
            ["timestamp"] = _start.ToString("O"),
            ["rate"] = 2.2,
            ["scheduledRate"] = OnTheRecord,
            ["durationMinutes"] = 120,
            ["utcOffset"] = 0,
        });
        await using var conn = await OpenPostgresAsync();
        using var member = await AuthTestHelpers.CreateTokenClientAsync(
            Fixture, conn, "Reports member", Scope.GlucoseRead, Scope.TreatmentsRead, Scope.ReportsRead);
        using var share = await CreateShareClientAsync([Scope.GlucoseRead, Scope.TreatmentsRead, Scope.ReportsRead]);
        async Task<JsonObject> Insulin(HttpClient client)
        {
            ClearCaches();
            return (await client.GetFromJsonAsync<JsonObject>(
                $"/api/v4/statistics/insulin-delivery-stats?startDate={_start.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}&endDate={_start.UtcDateTime.AddHours(1):yyyy-MM-ddTHH:mm:ssZ}"))!;
        }

        foreach (var reader in new[] { AuthenticatedClient, member })
        {
            var seen = await Insulin(reader);
            ((double?)seen["scheduledBasal"]).Should().Be(OnTheRecord);
            ((double?)seen["additionalBasal"]).Should().BeApproximately(2.2 - OnTheRecord, 1e-9);
            ((double)seen["totalBasal"]!).Should().Be(2.2);
            ((bool)seen["basalSplitWithheld"]!).Should().BeFalse();
        }

        var shared = await Insulin(share);
        shared["scheduledBasal"].Should().BeNull();
        shared["additionalBasal"].Should().BeNull();
        shared["scheduledBasalPerDay"].Should().BeNull();
        ((double)shared["totalBasal"]!).Should().Be(2.2);
        ((bool)shared["basalSplitWithheld"]!).Should().BeTrue();
    }

    /// <summary>
    /// A cancel in percent as it is stored where no profile gives it a rate, beside a temp basal of another source: a share link
    /// gets no rate made up for it, and its percentage, which alone tells that it delivers nothing.
    /// </summary>
    [Fact]
    public async Task A_share_link_is_told_of_a_temp_basal_that_stops_the_delivery()
    {
        await SeedAsync();
        var before = _start.AddDays(-5);
        await PostAsync("/api/v1/treatments", new JsonArray(new JsonObject
        {
            ["eventType"] = "Temp Basal",
            ["created_at"] = before.ToString("O"),
            ["percent"] = -100,
            ["duration"] = 60,
        }));
        await using (var conn = await OpenPostgresAsync())
        await using (var forget = conn.CreateCommand())
        {
            forget.CommandText = "UPDATE temp_basals SET rate = NULL WHERE percent = -100";
            (await forget.ExecuteNonQueryAsync()).Should().Be(1);
        }

        await PostAsync("/api/v4/insulin/temp-basals", new JsonObject
        {
            ["timestamp"] = before.AddMinutes(-30).ToString("O"),
            ["rate"] = 2.2,
            ["durationMinutes"] = 120,
            ["utcOffset"] = 0,
            ["dataSource"] = "glooko-connector",
        });
        using var share = await CreateShareClientAsync([Scope.GlucoseRead, Scope.TreatmentsRead, Scope.ReportsRead]);
        string Window(string from, string to) =>
            $"{from}={before.UtcDateTime.AddMinutes(-30):yyyy-MM-ddTHH:mm:ssZ}&{to}={before.UtcDateTime.AddMinutes(60):yyyy-MM-ddTHH:mm:ssZ}";
        async Task<double> Basal(HttpClient client)
        {
            ClearCaches();
            return (double)(await client.GetFromJsonAsync<JsonObject>(
                $"/api/v4/statistics/insulin-delivery-stats?{Window("startDate", "endDate")}"))!["totalBasal"]!;
        }

        var temps = (await share.GetFromJsonAsync<JsonObject>($"/api/v4/insulin/temp-basals?limit=100&{Window("from", "to")}"))!["data"]!.AsArray();
        var cancel = temps.Should().ContainSingle(temp => (double?)temp!["percent"] == -100).Subject!;
        cancel["rate"].Should().BeNull();
        var owner = await Basal(AuthenticatedClient);
        owner.Should().BeGreaterThan(0);
        (await Basal(share)).Should().Be(owner);
    }

    /// <summary>
    /// Create answers with the row as stored, scheduled rate included, so no share link may get to it, or to another action
    /// for a writer, not even with the owner's own token on the request.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task No_write_of_a_temp_basal_answers_a_share_link(bool withTheOwnersToken)
    {
        var temp = await SeedAsync();
        using var share = await CreateShareClientAsync([.. ShareDataCategories.GoverningScopes, Scope.ReportsRead]);
        if (withTheOwnersToken)
        {
            share.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
        }

        const string Route = "/api/v4/insulin/temp-basals";
        JsonObject Span() => new()
        {
            ["timestamp"] = _start.AddHours(2).ToString("O"),
            ["rate"] = 0.9,
            ["scheduledRate"] = OnTheRecord,
            ["durationMinutes"] = 30,
            ["utcOffset"] = 0,
        };
        (HttpMethod Method, string Url, JsonNode? Body)[] actions =
        [
            (HttpMethod.Post, Route, Span()),
            (HttpMethod.Post, $"{Route}/bulk", new JsonArray(Span())),
            (HttpMethod.Put, $"{Route}/{temp}", Span()),
            (HttpMethod.Delete, $"{Route}/{temp}", null),
            (HttpMethod.Get, $"{Route}/deleted", null),
            (HttpMethod.Post, $"{Route}/{temp}/restore", null),
            (HttpMethod.Post, $"{Route}/restore", new JsonArray(temp)),
        ];

        foreach (var (method, url, body) in actions)
        {
            using var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
            using var response = await share.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, $"{method} {url}");
        }

        (await share.GetAsync($"{Route}/{temp}")).StatusCode.Should().Be(HttpStatusCode.OK, "the link itself works, and the record is still there");
    }

    /// <summary>
    /// Reads that serve the owner and a member what an upload of <see cref="SeedUploadsThatTellTheScheduleAsync"/> tells,
    /// and what a share is served there still.
    /// </summary>
    private static readonly (string Url, string[] Served)[] ReadsOfTheUploads =
    [
        ("/api/v1/devicestatus.json?count=100", ["TempBasalAbsoluteRate", "0.8597", "\"Closed Loop\"", "\"reservoir\":90"]),
        ("/api/v3/devicestatus?limit=100", ["TempBasalAbsoluteRate", "0.8597", "\"Closed Loop\"", "\"reservoir\":90"]),
        ("/api/v2/ddata", ["TempBasalAbsoluteRate", "0.8597", "4.44"]),
        ("/api/v4/device-status/pump?limit=100", ["TempBasalAbsoluteRate", "\"Closed Loop\""]),
        ("/api/v4/device-status/aps?limit=100", ["0.8597", "\"currentBg\":140"]),
        ("/api/v4/observations/device-events?limit=100", ["\"ProfileSwitch\"", "\"Cannula\""]),
        ("/api/v4/insulin/temp-basals?limit=100", ["0.8597"]),
        ("/api/v1/treatments.json?count=100", ["0.8597", "4.44"]),
        ("/api/v3/treatments?limit=100", ["0.8597", "4.44"]),
        ("/api/v4/insulin/boluses?limit=100", ["4.44"]),
    ];

    /// <summary>Reads that serve the owner and a member a sensitivity, a ratio or a target of an upload.</summary>
    private static readonly string[] ReadsOfSettings =
    [
        "/api/v1/devicestatus.json?count=100", "/api/v3/devicestatus?limit=100", "/api/v2/ddata", "/api/v4/device-status/aps?limit=100",
        "/api/v1/treatments.json?count=100", "/api/v3/treatments?limit=100", "/api/v4/insulin/boluses?limit=100",
        "/api/v4/insulin/calculations?limit=100",
    ];

    /// <summary>Reads that must have answered for the search to mean anything.</summary>
    private static readonly string[] ReadsOfADose =
    [
        "/api/v1/treatments?", "/api/v1/treatments/", "/api/v1/treatments.json?find", "/api/v3/treatments?", "/api/v3/treatments/",
        "/api/v3/treatments/history?", "/api/v3/treatments/history/", "/api/v2/ddata", "/api/v2/properties", "/api/v2/summary", "/pebble", "/api/v4/insulin/temp-basals?",
        "/api/v4/insulin/temp-basals/", "/api/v4/summary", "/api/v4/ChartData/dashboard", "/api/v4/ChartData/basal-series",
        "/api/v4/ChartData/basal-delivery-spans", "/api/v4/Retrospective/at", "/api/v4/Retrospective/timeline",
        "/api/v4/Retrospective/basal-timeline", "/api/v4/Statistics/basal-analysis", "/api/v4/Statistics/insulin-delivery-stats",
        "/api/v4/Statistics/hourly-insulin-delivery", "/api/v4/Statistics/daily-basal-bolus-ratios", "/api/v4/Statistics/periods",
        "/api/v4/Statistics/punch-card", "/api/v4/Statistics/period-comparison", "/api/v4/loop-analysis/daily-profile",
        "/api/v1/devicestatus", "/api/v3/devicestatus?", "/api/v3/devicestatus/history", "/api/v4/device-status/pump?", "/api/v4/device-status/aps?",
        "/api/v4/device-status/uploader?", "/api/v4/observations/device-events?", "/api/v4/insulin/boluses?", "/api/v4/insulin/calculations?",
        "/api/v4/year-overview/daily-summary", "/api/v4/year-overview/summary", "/api/v4/reports/custom/templates/",
    ];

    /// <summary>
    /// Routes that serve no dose: sign-in, the server's own settings and lists, conversions, and two sensors compared. A
    /// link to a yearly story is a link of its own, with what its owner chose for it.
    /// </summary>
    private static readonly string[] ServeNoDose =
    [
        "/api/auth/", "/api/oauth/", "/api/v2/authorization/", "/api/v4/admin/", "/api/v4/alert-invites/", "/api/v4/chat-identity/",
        "/api/v4/connectors/config/", "/api/v4/devices/catalog/", "/api/v4/insulins/catalog/", "/api/v4/me/teams/", "/api/v4/member-invites/",
        "/api/v4/migration/", "/api/v4/public/wrapped/", "/api/v4/services/uploaders/", "/api/v4/setup/", "/api/v4/setup-hub/",
        "/api/v4/sleep/report/single-night/", "/api/v4/cgm-comparison?", "/api/v4/Statistics/clinical-targets/",
        "/api/v4/Statistics/convert/", "/api/v4/Statistics/estimated-a1c/", "/api/v4/Statistics/gmi/", "/api/v4/tenant-invites/",
        "/api/v4/ui-settings/", "/openapi/", "/scalar/",
    ];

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
                    || RateInText.IsMatch(text))
                    yield return $"{path} = {text}";
                break;
            case JsonValue value when value.TryGetValue<double>(out var number):
                if (new[] { Elsewhere, OnTheRecord, InPercent, 100 + InPercent, Asked }.Any(rate => Math.Abs(number - rate) < 1e-9))
                    yield return $"{path} = {number}";
                break;
        }
    }

    /// <summary>
    /// Where <paramref name="node"/> has a setting of <see cref="SettingNames"/>, or under any name or in a text one of the
    /// values that the profile and the uploads have of it.
    /// </summary>
    private static IEnumerable<string> SettingsIn(JsonNode? node, string path) => node switch
    {
        JsonObject parts => parts.SelectMany(part =>
            (part.Value is JsonValue or JsonArray && SettingNames.IsMatch(part.Key) && !IsTheRangeOfTheSite(part.Value) ? [$"{path}.{part.Key} = {part.Value.ToJsonString()}"] : Array.Empty<string>())
            .Concat(SettingsIn(part.Value, $"{path}.{part.Key}"))),
        JsonArray items => items.SelectMany((item, i) => SettingsIn(item, $"{path}[{i}]")),
        JsonValue value when value.TryGetValue<double>(out var number) => Settings.Any(setting => Math.Abs(number - setting) < 1e-9) ? [$"{path} = {number}"] : [],
        JsonValue value when value.TryGetValue<string>(out var text) => SettingInText.IsMatch(text) ? [$"{path} = {text}"] : [],
        _ => [],
    };

    /// <summary>70 to 180 mg/dL, which the site counts and colors every reader's glucose by.</summary>
    private static bool IsTheRangeOfTheSite(JsonNode value) =>
        value is JsonValue edge && edge.TryGetValue<double>(out var mgdl) && mgdl is 70 or 180;

    private static readonly double[] Settings = [Ratio, Sensitivity, TargetLow, TargetHigh, Computed, ComputedCarbs];

    private static readonly Regex SettingNames = new(
        "^(isf|ic|cr|sens|sensitivity|variable_sens|isfMgdl.*|insulinSensitivity|carbs?Ratio|target_?bg(low|high)?|current_target|target_?(low|high)|current_?correction_?range)$",
        RegexOptions.IgnoreCase);

    private static readonly Regex SettingInText = new(
        $@"(?<![\d.])({string.Join('|', Settings.Select(setting => Regex.Escape(setting.ToString(CultureInfo.InvariantCulture))))})0*(?!\d)");

    /// <summary>A rate of the schedule as a number of its own, and not as digits of a time.</summary>
    private static readonly Regex RateInText = new(
        string.Create(CultureInfo.InvariantCulture, $@"(?<![\d.])({Elsewhere}|{OnTheRecord})0*(?!\d)").Replace("1.", @"1\.", StringComparison.Ordinal));

    private static async Task<JsonNode?> JsonAsync(HttpClient client, string url, List<string> failed)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (url.Contains("/history?", StringComparison.Ordinal))
        {
            // The v3 history reads its start from this header, which .NET sends only with a content
            request.Content = new ByteArrayContent([]);
            request.Content.Headers.LastModified = DateTimeOffset.UtcNow.AddDays(-2);
        }

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
            failed.Add($"{url}: {(int)response.StatusCode}");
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
        var under = new[] { _start.AddHours(-2), _start, _start.AddHours(1), _start.AddHours(3), Running, Running.AddHours(1) }.Select(at => at.UtcDateTime.Hour).ToHashSet();
        var byHour = Enumerable.Range(0, 24).Select(hour => (JsonNode)new JsonObject
        {
            ["time"] = $"{hour:00}:00",
            ["timeAsSeconds"] = hour * 3600,
            ["value"] = under.Contains(hour) ? Under : Elsewhere,
        });
        await PostAsync("/api/v1/profile", new JsonObject
        {
            ["defaultProfile"] = ProfileName,
            ["startDate"] = _start.AddDays(-3).ToString("O"),
            ["store"] = new JsonObject
            {
                [ProfileName] = new JsonObject
                {
                    ["dia"] = 4,
                    ["units"] = "mg/dl",
                    ["timezone"] = "UTC",
                    ["carbratio"] = Flat(Ratio),
                    ["sens"] = Flat(Sensitivity),
                    ["target_low"] = Flat(TargetLow),
                    ["target_high"] = Flat(TargetHigh),
                    ["basal"] = new JsonArray([.. byHour]),
                },
            },
        });
        await PostExtendedAsync(_start, minutes: 120);
        await PostAsync("/api/v4/glucose/sensor", new JsonObject { ["timestamp"] = _start.AddHours(1).ToString("O"), ["mgdl"] = 140, ["utcOffset"] = 0 });
        var temp = await PostAsync("/api/v4/insulin/temp-basals", new JsonObject
        {
            ["timestamp"] = _start.AddHours(2).ToString("O"),
            ["rate"] = 0.9,
            ["scheduledRate"] = OnTheRecord,
            ["durationMinutes"] = 30,
            ["utcOffset"] = 0,
        });
        return (string)temp!["id"]!;
    }

    /// <summary>When the extended bolus that still runs began.</summary>
    private DateTimeOffset Running { get; } = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds());

    /// <summary>
    /// The other shapes a dose over the schedule is stored in: an extended bolus that runs now, one that another source
    /// reports as a bolus too, one given beside the basal, a temp basal in percent, and one above its schedule for an hour.
    /// </summary>
    private async Task SeedOtherKindsAsync()
    {
        await PostExtendedAsync(Running, minutes: 60);
        await PostExtendedAsync(_start.AddHours(-2), minutes: 60);
        await PostAsync("/api/v4/insulin/boluses", new JsonObject
        {
            ["timestamp"] = _start.AddHours(-2).ToString("O"),
            ["insulin"] = Extended,
            ["bolusType"] = "Square",
            ["duration"] = 60,
            ["utcOffset"] = 0,
            ["dataSource"] = "glooko-connector",
        });
        await PostAsync("/api/v1/treatments", new JsonArray(
            new JsonObject
            {
                ["eventType"] = "Combo Bolus",
                ["created_at"] = _start.AddHours(3).ToString("O"),
                ["enteredinsulin"] = 2,
                ["duration"] = 30,
                ["splitNow"] = 0,
                ["splitExt"] = 100,
                ["relative"] = 4,
                ["enteredBy"] = "Loop",
            },
            new JsonObject { ["eventType"] = "Temp Basal", ["created_at"] = _start.AddHours(-1).ToString("O"), ["percent"] = -40, ["duration"] = 30 }));
        await PostAsync("/api/v4/insulin/temp-basals", new JsonObject
        {
            ["timestamp"] = _start.AddHours(-3).ToString("O"),
            ["rate"] = 2.2,
            ["scheduledRate"] = OnTheRecord,
            ["durationMinutes"] = 60,
            ["utcOffset"] = 0,
        });
    }

    /// <summary>
    /// What apps upload that tells the scheduled rate or the profile in a field of their own, and the same in fields that
    /// no app sends yet.
    /// </summary>
    private async Task SeedUploadsThatTellTheScheduleAsync()
    {
        JsonObject Later() => new() { ["programRate"] = Elsewhere, ["program"] = ProfileName };
        var at = DateTimeOffset.UtcNow.AddMinutes(-4);
        string Iso(int minutes) => at.AddMinutes(minutes).ToString("O");
        JsonObject Oref(int minutes) => new()
        {
            ["bg"] = 140,
            ["temp"] = "absolute",
            ["rate"] = 0.8597,
            ["insulinReq"] = Asked,
            ["duration"] = 30,
            ["timestamp"] = Iso(minutes),
            ["deliverAt"] = Iso(minutes),
            ["reason"] = $"COB: 0; maxBasal 3; setting current basal of {Elsewhere.ToString(CultureInfo.InvariantCulture)} as temp. ",
            ["consoleLog"] = new JsonArray($"Basal unchanged: {Elsewhere.ToString(CultureInfo.InvariantCulture)}"),
            ["ISF"] = Sensitivity,
            ["CR"] = Ratio,
            ["variable_sens"] = Sensitivity,
            ["isfMgdlForCarbs"] = Sensitivity,
            ["targetBG"] = TargetLow,
            ["target_bg"] = TargetLow,
            ["current_target"] = TargetLow,
            ["threshold"] = Computed,
            ["BGI"] = Computed,
            ["deviation"] = Computed,
            ["expectedDelta"] = Computed,
            ["insulinForManualBolus"] = Computed,
            ["carbsReq"] = ComputedCarbs,
            ["TDD"] = Computed,
            ["eventualBG"] = 131,
            ["COB"] = 7,
            ["later"] = Later(),
        };
        await PostAsync("/api/v3/devicestatus", new JsonObject
        {
            ["app"] = "AAPS",
            ["device"] = "openaps://phone",
            ["date"] = at.ToUnixTimeMilliseconds(),
            ["utcOffset"] = 0,
            ["openaps"] = new JsonObject { ["suggested"] = Oref(0), ["enacted"] = Oref(0), ["iob"] = new JsonObject { ["iob"] = 1.1, ["later"] = Later() } },
            ["pump"] = new JsonObject
            {
                ["clock"] = Iso(0),
                ["reservoir"] = 90,
                ["status"] = new JsonObject { ["status"] = "Closed Loop", ["timestamp"] = Iso(0), ["later"] = Later() },
                ["extended"] = new JsonObject
                {
                    ["Version"] = "3.4",
                    ["TempBasalAbsoluteRate"] = 0.8597,
                    ["TempBasalPercent"] = 100 + InPercent,
                    ["BaseBasalRate"] = Elsewhere,
                    ["ActiveProfile"] = ProfileName,
                    ["LaterRate"] = Elsewhere,
                },
                ["later"] = Later(),
            },
            ["configuration"] = new JsonObject { ["syncedPrefs"] = new JsonObject { ["profile"] = ProfileName } },
            ["later"] = Later(),
        });
        await PostAsync("/api/v1/devicestatus", new JsonArray(new JsonObject
        {
            ["device"] = "loop://phone",
            ["created_at"] = Iso(1),
            ["loop"] = new JsonObject
            {
                ["name"] = "Loop",
                ["version"] = "3.8",
                ["timestamp"] = Iso(1),
                ["enacted"] = new JsonObject { ["rate"] = 0.8597, ["duration"] = 30, ["timestamp"] = Iso(1), ["received"] = true },
                ["testingDetails"] = Later(),
                ["recommendedBolus"] = Computed,
                ["currentCorrectionRange"] = new JsonObject { ["minValue"] = TargetLow, ["maxValue"] = TargetHigh },
            },
            ["override"] = new JsonObject
            {
                ["active"] = false,
                ["currentCorrectionRange"] = new JsonObject { ["minValue"] = TargetLow, ["maxValue"] = TargetHigh },
                ["timestamp"] = Iso(1),
                ["later"] = Later()
            },
            ["uploader"] = new JsonObject { ["name"] = "phone", ["battery"] = 80, ["later"] = Later() },
            ["preferences"] = new JsonObject { ["current_basal"] = Elsewhere },
        }));
        await PostAsync("/api/v4/observations/device-events", new JsonObject
        {
            ["timestamp"] = _start.AddHours(2).ToString("O"),
            ["eventType"] = "ProfileSwitch",
            ["notes"] = $"Profile: {ProfileName}",
            ["utcOffset"] = 0,
        });
        await PostAsync("/api/v4/observations/device-events", new JsonObject
        {
            ["timestamp"] = _start.AddHours(2).ToString("O"),
            ["eventType"] = "CannulaChange",
            ["notes"] = "Cannula",
            ["utcOffset"] = 0,
        });
        await PostAsync("/api/v1/treatments", new JsonArray(
            new JsonObject
            {
                ["eventType"] = "Temp Basal",
                ["created_at"] = _start.AddHours(3).AddMinutes(40).ToString("O"),
                ["percent"] = InPercent,
                ["rate"] = 0.8597,
                ["duration"] = 15,
                ["raw_rate"] = new JsonObject { ["temp"] = "percent", ["rate"] = 100 + InPercent },
            },
            new JsonObject { ["eventType"] = "Temp Basal", ["created_at"] = _start.AddHours(4).ToString("O"), ["percent"] = InPercent, ["duration"] = 15 },
            new JsonObject
            {
                ["eventType"] = "Meal Bolus",
                ["created_at"] = _start.AddHours(3).AddMinutes(50).ToString("O"),
                ["insulin"] = 4.44,
                ["carbs"] = 20,
                ["boluscalc"] = new JsonObject
                {
                    ["insulin"] = 4.44,
                    ["profile"] = ProfileName,
                    ["ic"] = Ratio,
                    ["isf"] = Sensitivity,
                    ["targetBGLow"] = TargetLow,
                    ["targetBGHigh"] = TargetHigh,
                    ["insulincarbs"] = Computed,
                    ["insulinbg"] = Computed,
                    ["bgdiff"] = Computed,
                },
                ["bolusCalculatorResult"] = new JsonObject { ["ic"] = Ratio, ["isf"] = Sensitivity, ["targetBGLow"] = TargetLow, ["targetBGHigh"] = TargetHigh, ["carbsInsulin"] = Computed, ["profileName"] = ProfileName, ["superbolusInsulin"] = 2 * Elsewhere }.ToJsonString(),
                ["later"] = Later(),
            }));
        await PostAsync("/api/v4/insulin/calculations", new JsonObject
        {
            ["timestamp"] = _start.AddHours(3).ToString("O"),
            ["utcOffset"] = 0,
            ["bloodGlucoseInput"] = 151,
            ["carbInput"] = 23,
            ["insulinOnBoard"] = 0.7,
            ["carbRatio"] = Ratio,
            ["insulinRecommendation"] = Computed,
            ["insulinRecommendationForCarbs"] = Computed,
            ["insulinRecommendationForCorrection"] = Computed,
            ["insulinProgrammed"] = 2.5,
        });
    }

    /// <summary>An extended bolus as AAPS sends it: a temp basal at the schedule and the bolus together.</summary>
    private Task PostExtendedAsync(DateTimeOffset at, int minutes) => PostAsync("/api/v3/treatments", new JsonObject
    {
        ["eventType"] = "Temp Basal",
        ["app"] = "AAPS",
        ["device"] = "openaps://phone",
        ["identifier"] = Guid.NewGuid().ToString(),
        ["date"] = at.ToUnixTimeMilliseconds(),
        ["utcOffset"] = 0,
        ["isValid"] = true,
        ["type"] = "FAKE_EXTENDED",
        ["rate"] = Under + Extended,
        ["absolute"] = Under + Extended,
        ["duration"] = minutes,
        ["durationInMilliseconds"] = minutes * 60_000,
    });

    private async Task<JsonNode?> PostAsync(string url, JsonNode body)
    {
        using var response = await AuthenticatedClient.PostAsJsonAsync(url, body);
        var text = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue($"{url} answered {(int)response.StatusCode}: {text}");
        return text.Length > 0 ? JsonNode.Parse(text) : null;
    }

    private async Task<HttpClient> CreateShareClientAsync(string[] scopes, bool fullHistory = true)
    {
        using var owner = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
        var link = await (await owner.PostAsync("/api/v4/share/rotate", null))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ShareLinkDto>();
        (await owner.PutAsJsonAsync("/api/v4/share/scopes", new { scopes })).EnsureSuccessStatusCode();
        (await owner.PutAsJsonAsync("/api/v4/share/full-history", new { fullHistory })).EnsureSuccessStatusCode();
        var client = Fixture.CreateApexClient();
        client.DefaultRequestHeaders.Host = new Uri(link!.Url!).Authority;
        return client;
    }

    private void ClearCaches() => ((MemoryCache)Fixture.Services.GetRequiredService<IMemoryCache>()).Clear();
}
