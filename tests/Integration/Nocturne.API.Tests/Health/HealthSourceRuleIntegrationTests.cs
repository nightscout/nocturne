using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Models.Responses;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Health;

/// <summary>
/// Steps and heart rate of several sources over HTTP: each local day shows the records of one source, in every read but
/// the legacy one, and the choice of the source changes the days that are already stored.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class HealthSourceRuleIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Google = DataSources.GoogleHealthConnector;
    private const string Glooko = DataSources.GlookoConnector;

    /// <summary>Midnight of 2 March 2026 in Auckland, 13 hours ahead of UTC.</summary>
    private static readonly DateTime Monday = new(2026, 3, 1, 11, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime Tuesday = Monday.AddDays(1);
    private static readonly DateTime Wednesday = Monday.AddDays(2);

    [Fact]
    public async Task ADayShowsTheFirstSource_AndADayWithoutItShowsTheOther()
    {
        await SetZoneAsync("Pacific/Auckland");
        await PostStepsAsync(
            (Google, Monday.AddHours(8), 2000), (Google, Monday.AddHours(15), 3000), (Glooko, Monday, 6000), (Glooko, Tuesday, 6000));

        (await StepsAsync(AuthenticatedClient, Monday, Wednesday)).Should().Equal((Google, 2000), (Google, 3000), (Glooko, 6000));
        (await DayTotalsAsync(AuthenticatedClient, Monday, Wednesday)).Should().Equal(5000, 6000);
    }

    /// <summary>The steps of one watch reach Nocturne from the watch's own upload and through Google Health.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneWatchOnTwoWays_CountsOnce_WhicheverArrivesFirst(bool googleFirst)
    {
        const string watch = "pebble";
        await SetZoneAsync("Pacific/Auckland");
        var morning = Monday.AddHours(8);
        foreach (var source in googleFirst ? new[] { Google, watch } : [watch, Google])
        {
            await PostStepsAsync((source, morning, 40), (source, morning.AddMinutes(1), 60));
            await PostHeartRatesAsync((source, morning, 70));
        }

        (await StepsAsync(AuthenticatedClient, Monday, Tuesday)).Should().Equal((Google, 40), (Google, 60));
        (await DayTotalsAsync(AuthenticatedClient, Monday, Tuesday)).Should().Equal(100);
        (await JsonAsync(AuthenticatedClient, $"/api/v4/heartrate?{Range(Monday, Tuesday)}")).GetArrayLength().Should().Be(1);

        await ChooseAsync(new { steps = watch });
        (await StepsAsync(AuthenticatedClient, Monday, Tuesday)).Should().Equal((watch, 40), (watch, 60));
    }

    [Fact]
    public async Task TheChosenSourceOwnsEachDayItHasARecordFor_AlsoWhenItHasLess()
    {
        await SetZoneAsync("Pacific/Auckland");
        await PostStepsAsync(
            (Google, Monday.AddHours(8), 9000), (Glooko, Monday, 100), (Google, Tuesday.AddHours(8), 7000));

        await ChooseAsync(new { steps = Glooko });
        (await DayTotalsAsync(AuthenticatedClient, Monday, Wednesday)).Should().Equal(100, 7000);

        await ChooseAsync(new { steps = (string?)null });
        (await DayTotalsAsync(AuthenticatedClient, Monday, Wednesday)).Should().Equal(9000, 7000);
    }

    [Fact]
    public async Task TheDayIsTheLocalDay()
    {
        await SetZoneAsync("Pacific/Auckland");
        await PostStepsAsync((Google, Monday.AddMinutes(-30), 500), (Glooko, Monday.AddHours(1), 600));

        (await StepsAsync(AuthenticatedClient, Monday.AddDays(-1), Tuesday))
            .Should().Equal([(Google, 500), (Glooko, 600)], "both are on 1 March in UTC, but on two days in Auckland");
    }

    [Fact]
    public async Task AReadOfAPartOfTheDay_NamesTheOwnerOfTheWholeDay()
    {
        await SetZoneAsync("Pacific/Auckland");
        await PostStepsAsync((Google, Monday.AddHours(8), 2000), (Glooko, Monday.AddHours(20), 6000));

        (await StepsAsync(AuthenticatedClient, Monday.AddHours(18), Tuesday)).Should().BeEmpty();
    }

    [Fact]
    public async Task ARunningCounterNeverOwnsADay()
    {
        await SetZoneAsync("Pacific/Auckland");
        var counters = new[] { new { type = "steps-total", steps = 4000, created_at = Monday.AddHours(9).ToString("O", CultureInfo.InvariantCulture) } };
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/activity", counters)).EnsureSuccessStatusCode();
        await PostStepsAsync((Glooko, Monday, 6000));
        await ChooseAsync(new { steps = DataSources.XDrip });

        (await StepsAsync(AuthenticatedClient, Monday, Tuesday)).Should().Equal((Glooko, 6000));
        var sources = await JsonAsync(AuthenticatedClient, "/api/v4/stepcount/sources");
        sources.GetProperty("chosen").GetString().Should().Be(DataSources.XDrip);
        sources.GetProperty("sources").EnumerateArray()
            .Select(s => (s.GetProperty("dataSource").GetString(), s.GetProperty("isChosen").GetBoolean(),
                s.GetProperty("isPreferred").GetBoolean(), s.GetProperty("counts").GetBoolean()))
            .Should().Equal((DataSources.XDrip, true, false, false), (Glooko, false, true, true));
    }

    [Fact]
    public async Task HeartRateHasItsOwnChoice_AndItsAveragesReadOneSource()
    {
        await SetZoneAsync("Pacific/Auckland");
        await PostStepsAsync((Google, Monday.AddHours(8), 2000), (DataSources.XDrip, Monday.AddHours(8), 1000));
        var noon = Monday.AddHours(12);
        await PostHeartRatesAsync((Google, noon, 60), (DataSources.XDrip, noon.AddSeconds(5), 90), (DataSources.XDrip, noon.AddSeconds(10), 100), (null, noon.AddMinutes(2), 200));

        await ChooseAsync(new { heartRate = DataSources.XDrip });

        (await StepsAsync(AuthenticatedClient, Monday, Tuesday)).Should().Equal((Google, 2000));
        var records = await JsonAsync(AuthenticatedClient, $"/api/v4/heartrate?{Range(Monday, Tuesday)}");
        records.EnumerateArray().Select(r => r.GetProperty("bpm").GetInt32()).Should().Equal(90, 100);
        var report = await ReportAsync(AuthenticatedClient, Monday, Tuesday);
        report.GetProperty("heartRates").EnumerateArray().Select(r => r.GetProperty("bpm").GetInt32()).Should().Equal(95);
    }

    [Fact]
    public async Task ThePageAndTheActivityListAgree_AndTheLegacyReadKeepsEveryRecord()
    {
        await SetZoneAsync("Pacific/Auckland");
        await PostStepsAsync(
            (Google, Monday.AddHours(8), 1), (Google, Monday.AddHours(9), 2), (Glooko, Monday.AddHours(10), 3), (Glooko, Tuesday, 4));

        var page = await JsonAsync(AuthenticatedClient, "/api/v4/stepcount?count=2&skip=1");
        page.EnumerateArray().Select(r => r.GetProperty("metric").GetInt32()).Should().Equal(2, 1);

        var shown = await JsonAsync(AuthenticatedClient, "/api/v4/activity?limit=50");
        shown.GetProperty("data").GetArrayLength().Should().Be(3);
        shown.GetProperty("pagination").GetProperty("total").GetInt32().Should().Be(3);

        var legacy = await JsonAsync(AuthenticatedClient, "/api/v1/activity?count=50&find[created_at][$gte]=2026-02-01T00:00:00Z");
        legacy.GetArrayLength().Should().Be(4);
    }

    [Fact]
    public async Task AShareSeesTheSourceTheTenantChose()
    {
        await SetZoneAsync("Pacific/Auckland");
        await PostStepsAsync((Google, Monday.AddMinutes(-30), 500), (Google, Monday.AddHours(8), 2000), (Glooko, Monday, 6000));
        await ChooseAsync(new { steps = Glooko });
        using var share = await CreateShareClientAsync(fullHistory: true);

        (await StepsAsync(share, Monday.AddDays(-1), Tuesday)).Should().Equal((Google, 500), (Glooko, 6000));
        (await share.GetAsync("/api/v4/stepcount/sources")).StatusCode
            .Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
    }

    /// <summary>8 March 2026 has 23 hours in New York: it ends at 04:00 UTC, not at 05:00.</summary>
    [Fact]
    public async Task ADayWithAClockChangeEndsAtItsOwnMidnight()
    {
        await SetZoneAsync("America/New_York");
        var sunday = new DateTime(2026, 3, 8, 5, 0, 0, DateTimeKind.Utc);
        await PostStepsAsync((Google, sunday.AddHours(1), 100), (Glooko, sunday.AddHours(22.5), 200), (Glooko, sunday.AddHours(23.5), 300));

        (await StepsAsync(AuthenticatedClient, sunday, sunday.AddDays(1))).Should().Equal((Google, 100), (Glooko, 300));
    }

    [Fact]
    public async Task TheDashboardAndTheCustomReportsShowTheOwnerToo()
    {
        var now = DateTime.UtcNow;
        await SetZoneAsync(ZoneWithNoonAt(now));
        await PostStepsAsync((Google, now.AddHours(-3), 2000), (Glooko, now.AddMinutes(-30), 6000));

        var chart = await JsonAsync(AuthenticatedClient, $"/api/v4/chartdata/dashboard?startTime={Mills(now.AddHours(-6))}&endTime={Mills(now)}");
        chart.GetRawText().Should().Contain("\"steps\":2000").And.NotContain("\"steps\":6000");
        (await StepsStateAsync(6)).Should().Be("data");
        (await StepsStateAsync(1)).Should().Be("none", "the only record of the last hour is hidden");
    }

    /// <remarks>
    /// The zone puts now at noon, so 30 hours ago and 23 hours ago are on yesterday, and only the second is in reach.
    /// </remarks>
    [Fact]
    public async Task AReaderOfTheLastDayOnly_DoesNotGetARecordThatTheWholeDayHides()
    {
        var now = DateTime.UtcNow;
        await SetZoneAsync(ZoneWithNoonAt(now));
        await PostStepsAsync((Google, now.AddHours(-30), 2000), (Glooko, now.AddHours(-23), 6000), (Glooko, now.AddHours(-1), 700));
        using var share = await CreateShareClientAsync(fullHistory: false);

        (await StepsAsync(share, now.AddDays(-3), now)).Should().Equal((Glooko, 700));
    }

    [Fact]
    public async Task AMemberLimitedToTheLastDay_GetsTheSourcesWithARecordInReach()
    {
        var now = DateTime.UtcNow;
        await PostStepsAsync((Google, now.AddHours(-30), 2000), (Glooko, now.AddHours(-2), 6000));
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Reader");

        var (all, leavesOutOfAll) = await SourcesAsync(AuthenticatedClient);
        all.Should().Equal((Google, true), (Glooko, false));
        leavesOutOfAll.Should().BeFalse();
        var (recent, leavesOutOfRecent) = await SourcesAsync(clamped);
        recent.Should().Equal((Glooko, false));
        leavesOutOfRecent.Should().BeTrue();

        static async Task<(List<(string?, bool)> Sources, bool LeavesOut)> SourcesAsync(HttpClient client)
        {
            var list = await JsonAsync(client, "/api/v4/stepcount/sources");
            return ([.. list.GetProperty("sources").EnumerateArray()
                .Select(s => (s.GetProperty("dataSource").GetString(), s.GetProperty("isPreferred").GetBoolean()))],
                list.GetProperty("leavesOutOlder").GetBoolean());
        }
    }

    [Fact]
    public async Task TheReadOfEverySource_GivesTheHiddenRecordsToo_ButNotToAShare()
    {
        await SetZoneAsync("Pacific/Auckland");
        await PostStepsAsync((Google, Monday.AddHours(8), 2000), (Glooko, Monday.AddHours(9), 6000));
        await PostHeartRatesAsync((Google, Monday.AddHours(8), 60), (Glooko, Monday.AddHours(9), 90));

        foreach (var path in new[] { "stepcount", "heartrate" })
        {
            (await JsonAsync(AuthenticatedClient, $"/api/v4/{path}/all-sources?{Range(Monday, Tuesday)}")).EnumerateArray()
                .Select(r => r.GetProperty("data_source").GetString()).Should().Equal(Google, Glooko);
            (await JsonAsync(AuthenticatedClient, $"/api/v4/{path}/all-sources?{Range(Monday, Tuesday)}&count=1&skip=1")).EnumerateArray()
                .Select(r => r.GetProperty("data_source").GetString()).Should().Equal(Glooko);
            (await AuthenticatedClient.GetAsync($"/api/v4/{path}/all-sources")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using var share = await CreateShareClientAsync(fullHistory: true);
        foreach (var path in new[] { "stepcount", "heartrate" })
            (await share.GetAsync($"/api/v4/{path}/all-sources?{Range(Monday, Tuesday)}")).StatusCode
                .Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
    }

    /// <summary>A mirror stores the copies of every source under its connector, and the rule tells them apart by origin.</summary>
    [Fact]
    public async Task ADayOfCopiesShowsOneOrigin_AndTheChoiceNamesIt()
    {
        await SetZoneAsync("Pacific/Auckland");
        await CopyStepsAsync((null, Monday.AddHours(7), 1), (Google, Monday.AddHours(8), 2000), (Glooko, Monday.AddHours(9), 6000));

        (await DayTotalsAsync(AuthenticatedClient, Monday, Tuesday)).Should().Equal(2000);
        var sources = await JsonAsync(AuthenticatedClient, "/api/v4/stepcount/sources");
        sources.GetProperty("sources").EnumerateArray().Select(s => s.GetProperty("dataSource").GetString())
            .Should().Equal($"{Remote}/{Google}", $"{Remote}/{Glooko}", Remote);

        await ChooseAsync(new { steps = $"{Remote}/{Glooko}" });
        (await DayTotalsAsync(AuthenticatedClient, Monday, Tuesday)).Should().Equal(6000);

        await ChooseAsync(new { steps = Remote });
        (await DayTotalsAsync(AuthenticatedClient, Monday, Tuesday)).Should().Equal(1);

        await ChooseAsync(new { steps = (string?)null });
        await PostStepsAsync((Google, Monday.AddHours(8), 2100));
        (await DayTotalsAsync(AuthenticatedClient, Monday, Tuesday)).Should().Equal([2100], "the source itself comes before a copy of it");
    }

    /// <summary>A copy from before the origins is found by the same id, and gets its origin when it is read again.</summary>
    [Fact]
    public async Task ACopyReadAgainWithItsOrigin_IsTheSameRecord_AndKeepsTheOriginWhenAPersonEditsIt()
    {
        await SetZoneAsync("Pacific/Auckland");
        var id = Guid.CreateVersion7().ToString();
        await CopyStepsAsync(id, null, Monday.AddHours(8), 2000);
        await CopyStepsAsync(id, Google, Monday.AddHours(8), 2000);
        (await AuthenticatedClient.PutAsJsonAsync($"/api/v4/stepcount/{id}", new { timestamp = Monday.AddHours(8), metric = 2500 }))
            .EnsureSuccessStatusCode();

        var copy = (await JsonAsync(AuthenticatedClient, $"/api/v4/stepcount?{Range(Monday, Tuesday)}")).EnumerateArray().Should().ContainSingle().Subject;
        copy.GetProperty("data_source").GetString().Should().Be(Remote);
        copy.GetProperty("originSource").GetString().Should().Be(Google);
        copy.GetProperty("metric").GetInt32().Should().Be(2500);
    }

    /// <summary>Only the connector gives an origin: an upload that names one stays under its own source.</summary>
    [Fact]
    public async Task AnUploadCannotNameAnOrigin()
    {
        await SetZoneAsync("Pacific/Auckland");
        (await AuthenticatedClient.PostAsJsonAsync("/api/v4/stepcount",
            new[] { new { timestamp = Monday.AddHours(8), metric = 10, dataSource = Remote, originSource = Google } })).EnsureSuccessStatusCode();

        (await JsonAsync(AuthenticatedClient, "/api/v4/stepcount/sources")).GetProperty("sources").EnumerateArray()
            .Select(s => s.GetProperty("dataSource").GetString()).Should().Equal(Remote);
    }

    private const string Remote = DataSources.NocturneRemoteConnector;

    private Task CopyStepsAsync(params (string? Origin, DateTime Time, int Steps)[] records) =>
        CopyStepsAsync([.. records.Select(r => Copy(Guid.CreateVersion7().ToString(), r.Origin, r.Time, r.Steps))]);

    private Task CopyStepsAsync(string id, string? origin, DateTime time, int steps) => CopyStepsAsync([Copy(id, origin, time, steps)]);

    private static StepCount Copy(string id, string? origin, DateTime time, int steps) =>
        new() { Id = id, DataSource = Remote, OriginSource = origin, Timestamp = time, Metric = steps };

    private async Task CopyStepsAsync(StepCount[] records)
    {
        await using var scope = Fixture.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(
            new TenantContext(Fixture.TenantId, "default", "Default", true, false));
        (await scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Metadata
            .PublishStepCountsAsync(records, Remote, WriteOrigin.Live)).Should().BeTrue();
    }

    private static string ZoneWithNoonAt(DateTime now) =>
        now.Hour == 12 ? "Etc/GMT" : string.Create(CultureInfo.InvariantCulture, $"Etc/GMT{now.Hour - 12:+0;-0}");

    private async Task<string?> StepsStateAsync(int hours) =>
        (await JsonAsync(AuthenticatedClient, $"/api/v4/reports/custom/catalogue/availability?hours={hours}")).GetProperty("signals").EnumerateArray()
            .Single(s => s.GetProperty("signal").GetString() == "steps").GetProperty("state").GetString();

    private async Task SetZoneAsync(string zone)
    {
        var profile = new
        {
            defaultProfile = "Default",
            store = new Dictionary<string, object>
            {
                ["Default"] = new
                {
                    dia = 4,
                    carbratio = new[] { new { time = "00:00", value = 10, timeAsSeconds = 0 } },
                    sens = new[] { new { time = "00:00", value = 50, timeAsSeconds = 0 } },
                    basal = new[] { new { time = "00:00", value = 0.85, timeAsSeconds = 0 } },
                    target_low = new[] { new { time = "00:00", value = 80, timeAsSeconds = 0 } },
                    target_high = new[] { new { time = "00:00", value = 120, timeAsSeconds = 0 } },
                    units = "mg/dl",
                    timezone = zone,
                },
            },
            startDate = "2026-01-01T00:00:00Z",
        };
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/profile", profile)).EnsureSuccessStatusCode();
        ((MemoryCache)Fixture.Services.GetRequiredService<IMemoryCache>()).Clear();
    }

    private async Task PostStepsAsync(params (string? Source, DateTime Time, int Steps)[] records) =>
        (await AuthenticatedClient.PostAsJsonAsync("/api/v4/stepcount",
            records.Select(r => new { timestamp = r.Time, metric = r.Steps, dataSource = r.Source }))).EnsureSuccessStatusCode();

    private async Task PostHeartRatesAsync(params (string? Source, DateTime Time, int Bpm)[] records) =>
        (await AuthenticatedClient.PostAsJsonAsync("/api/v4/heartrate",
            records.Select(r => new { timestamp = r.Time, bpm = r.Bpm, dataSource = r.Source }))).EnsureSuccessStatusCode();

    private async Task ChooseAsync(object choice) =>
        (await AuthenticatedClient.PatchAsync("/api/v4/ui-settings/dataQuality",
            new StringContent(JsonSerializer.Serialize(new { healthSources = choice }), Encoding.UTF8, "application/json")))
            .EnsureSuccessStatusCode();

    private static async Task<List<(string?, int)>> StepsAsync(HttpClient client, DateTime from, DateTime to) =>
        (await JsonAsync(client, $"/api/v4/stepcount?{Range(from, to)}")).EnumerateArray()
            .Select(r => (r.GetProperty("data_source").GetString(), r.GetProperty("metric").GetInt32())).ToList();

    private static async Task<List<int>> DayTotalsAsync(HttpClient client, DateTime from, DateTime to) =>
        (await ReportAsync(client, from, to)).GetProperty("stepDayTotals").EnumerateObject()
            .OrderBy(day => day.Name, StringComparer.Ordinal).Select(day => day.Value.GetInt32()).ToList();

    private static Task<JsonElement> ReportAsync(HttpClient client, DateTime from, DateTime to) =>
        JsonAsync(client, $"/api/v4/actogram?startTime={Mills(from)}&endTime={Mills(to)}");

    private static string Range(DateTime from, DateTime to) => $"from={from:yyyy-MM-ddTHH:mm:ssZ}&to={to:yyyy-MM-ddTHH:mm:ssZ}";

    private static long Mills(DateTime time) => new DateTimeOffset(time).ToUnixTimeMilliseconds();

    private static async Task<JsonElement> JsonAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue($"{(int)response.StatusCode} {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    private async Task<HttpClient> CreateShareClientAsync(bool fullHistory)
    {
        using var owner = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
        var link = await (await owner.PostAsync("/api/v4/share/rotate", null))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ShareLinkDto>();
        (await owner.PutAsJsonAsync("/api/v4/share/scopes", new { scopes = new[] { Scope.StepCountRead } })).EnsureSuccessStatusCode();
        (await owner.PutAsJsonAsync("/api/v4/share/full-history", new { fullHistory })).EnsureSuccessStatusCode();

        var client = Fixture.CreateApexClient();
        client.DefaultRequestHeaders.Host = new Uri(link!.Url!).Authority;
        return client;
    }
}
