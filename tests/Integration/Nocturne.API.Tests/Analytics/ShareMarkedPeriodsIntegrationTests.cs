using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Models.Responses;
using Nocturne.API.Reports;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Analytics;

/// <summary>
/// A public share with glucose access reads when each marked period was and what kind it is, so its statistics are the
/// owner's, and nothing else about it.
/// </summary>
/// <remarks>
/// The fixture is an hour of readings in range and, before it, one run of false readings under a period of each kind.
/// Each run has a value of its own, so a statistic that still counts one of them reads that value.
/// </remarks>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class ShareMarkedPeriodsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const int Run = 12;
    private const double InRange = 120;

    private const string Source = "secret-source";
    private const string OriginalId = "secret-original-id";
    private const string Maker = "secret-maker";
    private static readonly DateTime Written = new(2019, 3, 4, 5, 6, 7, DateTimeKind.Utc);

    private static readonly string[] ShareScopes = [.. Scope.PublicShareScopes.Where(s => s != Scope.AlertsRead)];

    private static readonly (DataExclusionState Kind, double Mgdl)[] Marked =
    [
        (DataExclusionState.SensorError, 45),
        (DataExclusionState.CompressionLow, 50),
        (DataExclusionState.UserMarked, 310),
    ];

    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private HttpClient _owner = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _owner = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));

        (await _owner.PostAsJsonAsync("/api/v1/profile", new
        {
            defaultProfile = "Default",
            startDate = "2024-01-01T00:00:00.000Z",
            mills = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            units = "mg/dl",
            store = new Dictionary<string, object> { ["Default"] = new { dia = 4, timezone = "UTC", units = "mg/dl" } },
        })).EnsureSuccessStatusCode();
    }

    public override async Task DisposeAsync()
    {
        _owner.Dispose();
        await base.DisposeAsync();
    }

    /// <summary>The <paramref name="i"/>th reading back from now, five minutes apart.</summary>
    private DateTimeOffset At(int i) => _now.AddMinutes(-5 * i);

    private async Task<List<Guid>> SeedMarkedRunsAsync()
    {
        double[] values = [InRange, .. Marked.Select(m => m.Mgdl)];
        var entries = values
            .SelectMany((mgdl, run) => Enumerable.Range(1, Run).Select(i => new
            {
                type = "sgv",
                sgv = mgdl,
                date = At(run * Run + i).ToUnixTimeMilliseconds(),
            }))
            .ToArray();
        (await _owner.PostAsJsonAsync("/api/v1/entries", entries)).EnsureSuccessStatusCode();

        var ids = new List<Guid>();
        for (var run = 1; run <= Marked.Length; run++)
        {
            ids.Add(await MarkAsync(
                Marked[run - 1].Kind, At((run + 1) * Run).AddMinutes(-1), At(run * Run).AddMinutes(-1)));
        }

        return ids;
    }

    private async Task<Guid> MarkAsync(DataExclusionState kind, DateTimeOffset from, DateTimeOffset? to)
    {
        var span = new StateSpanEntity
        {
            Id = Guid.NewGuid(),
            Category = nameof(StateSpanCategory.DataExclusion),
            State = kind.ToString(),
            StartTimestamp = from.UtcDateTime,
            EndTimestamp = to?.UtcDateTime,
            Source = Source,
            LegacyId = $"{OriginalId}-{Guid.NewGuid():N}",
            MetadataJson = $$"""{"markedBy":"{{Maker}}"}""",
        };
        await WithTenantScopeAsync(async services =>
        {
            await using var db = await services.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
            db.StateSpans.Add(span);
            await db.SaveChangesAsync();
            return true;
        });
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        await conn.ScalarAsync<object>(
            "UPDATE state_spans SET created_at = @at, updated_at = @at, sys_created_at = @at WHERE id = @id RETURNING id;",
            ("at", Written), ("id", span.Id));
        return span.Id;
    }

    private async Task<HttpClient> CreateShareAsync(bool fullHistory, params string[] scopes)
    {
        var link = await (await _owner.PostAsync("/api/v4/share/rotate", null))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ShareLinkDto>();
        (await _owner.PutAsJsonAsync("/api/v4/share/scopes", new { scopes = scopes.Length > 0 ? scopes : ShareScopes }))
            .EnsureSuccessStatusCode();
        (await _owner.PutAsJsonAsync("/api/v4/share/full-history", new { fullHistory })).EnsureSuccessStatusCode();
        ClearCaches();

        var client = Fixture.CreateApexClient();
        client.DefaultRequestHeaders.Host = new Uri(link!.Url!).Authority;
        return client;
    }

    private void ClearCaches() => ((MemoryCache)Fixture.Services.GetRequiredService<IMemoryCache>()).Clear();

    private static async Task<string> BodyAsync(HttpClient client, string path, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected, $"{path}: {body}");
        return body;
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string path) =>
        JsonDocument.Parse(await BodyAsync(client, path)).RootElement.Clone();

    private string ChartPath(TimeSpan back) =>
        $"/api/v4/chartdata/dashboard?startTime={(_now - back).ToUnixTimeMilliseconds()}&endTime={_now.ToUnixTimeMilliseconds()}";

    private string RangeQuery(TimeSpan back) =>
        $"startDate={(_now - back).UtcDateTime:O}&endDate={_now.UtcDateTime:O}";

    private static async Task<List<JsonElement>> ShadedAsync(HttpClient client, string path) =>
        [.. (await GetAsync(client, path)).GetProperty("dataExclusionSpans").EnumerateArray()];

    private static string Untimed(JsonElement figures) =>
        Regex.Replace(figures.GetRawText(), "\"timeOfAnalysis\":\\d+", "");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_shares_statistics_are_the_owners(bool fullHistory)
    {
        await SeedMarkedRunsAsync();
        using var share = await CreateShareAsync(fullHistory);
        var day = TimeSpan.FromHours(6);
        var punchCard = $"/api/v4/statistics/punch-card?startDate={_now.AddDays(-1):yyyy-MM-dd}&endDate={_now.AddDays(1):yyyy-MM-dd}";
        (string Path, Func<JsonElement, JsonElement> Figures)[] reads =
        [
            ("/api/v4/statistics/periods", r => r.GetProperty("lastDay").GetProperty("analytics")),
            ($"/api/v4/statistics/range-analytics?{RangeQuery(day)}", r => r.GetProperty("analysis")),
            ($"/api/v4/statistics/range-analytics?{RangeQuery(day)}", r => r.GetProperty("averagedStats")),
            ($"/api/v4/statistics/excluded-time?{RangeQuery(day)}", r => r),
            (punchCard, r => r.GetProperty("months")),
        ];

        using var scope = new AssertionScope();
        foreach (var (path, figures) in reads)
        {
            var shared = Untimed(figures(await GetAsync(share, path)));
            ClearCaches();
            var owned = Untimed(figures(await GetAsync(_owner, path)));
            ClearCaches();
            shared.Should().Be(owned, path);
        }

        var lastDay = (await GetAsync(share, "/api/v4/statistics/periods")).GetProperty("lastDay");
        lastDay.GetProperty("entryCount").GetInt32().Should().Be(Run, "a kind it counted would add its run of readings");
        var basic = lastDay.GetProperty("analytics").GetProperty("basicStats");
        basic.GetProperty("min").GetDouble().Should().Be(InRange);
        basic.GetProperty("max").GetDouble().Should().Be(InRange);

        var days = (await GetAsync(share, punchCard)).GetProperty("months").EnumerateArray()
            .SelectMany(m => m.GetProperty("days").EnumerateArray());
        days.Sum(d => d.GetProperty("totalReadings").GetInt32()).Should().Be(Run);

        var excluded = await GetAsync(share, $"/api/v4/statistics/excluded-time?{RangeQuery(day)}");
        excluded.GetProperty("minutes").GetDouble().Should().Be(5 * Run * Marked.Length);
    }

    [Fact]
    public async Task A_share_without_glucose_reads_no_period()
    {
        await SeedMarkedRunsAsync();
        using var share = await CreateShareAsync(fullHistory: true, Scope.TreatmentsRead, Scope.ReportsRead);

        (await ShadedAsync(share, ChartPath(TimeSpan.FromHours(6)))).Should().BeEmpty();
        await BodyAsync(share, $"/api/v4/statistics/excluded-time?{RangeQuery(TimeSpan.FromHours(6))}", HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_shares_chart_shades_every_kind()
    {
        await SeedMarkedRunsAsync();
        using var share = await CreateShareAsync(fullHistory: false);

        var shaded = await ShadedAsync(share, ChartPath(TimeSpan.FromHours(6)));

        shaded.Select(s => s.GetProperty("state").GetString())
            .Should().BeEquivalentTo(Marked.Select(m => m.Kind.ToString()));
        shaded.Should().OnlyContain(s =>
            s.GetProperty("startMills").GetInt64() >= At((Marked.Length + 1) * Run).AddMinutes(-1).ToUnixTimeMilliseconds());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_period_that_began_before_a_limited_shares_window_starts_at_the_window(bool fullHistory)
    {
        var start = _now.AddHours(-30);
        await MarkAsync(DataExclusionState.UserMarked, start, _now.AddHours(-20));
        using var share = await CreateShareAsync(fullHistory);

        var before = DateTimeOffset.UtcNow.AddHours(-24).ToUnixTimeMilliseconds();
        var first = (await ShadedAsync(share, ChartPath(TimeSpan.FromHours(48)))).Should().ContainSingle().Subject;
        var second = (await ShadedAsync(share, ChartPath(TimeSpan.FromHours(48)))).Should().ContainSingle().Subject;
        var after = DateTimeOffset.UtcNow.AddHours(-24).ToUnixTimeMilliseconds();

        if (fullHistory)
            first.GetProperty("startMills").GetInt64().Should().Be(start.ToUnixTimeMilliseconds());
        else
            first.GetProperty("startMills").GetInt64().Should().BeInRange(before, after);
        first.GetProperty("endMills").GetInt64().Should().Be(_now.AddHours(-20).ToUnixTimeMilliseconds());
        second.GetProperty("id").GetString().Should().NotBeNullOrEmpty()
            .And.Be(first.GetProperty("id").GetString(), "the chart merges the two loads by it");
    }

    [Fact]
    public async Task A_period_that_ended_before_a_limited_shares_window_is_not_shown_to_it()
    {
        await MarkAsync(DataExclusionState.UserMarked, _now.AddHours(-30), _now.AddHours(-25));
        var path = ChartPath(TimeSpan.FromHours(48));

        using (var limited = await CreateShareAsync(fullHistory: false))
            (await ShadedAsync(limited, path)).Should().BeEmpty();
        using var full = await CreateShareAsync(fullHistory: true);
        (await ShadedAsync(full, path)).Should().ContainSingle();
    }

    [Fact]
    public async Task No_response_to_a_share_holds_anything_of_a_period_but_its_time_and_kind()
    {
        var ids = await SeedMarkedRunsAsync();
        using var share = await CreateShareAsync(fullHistory: true);
        var day = TimeSpan.FromHours(6);
        var mills = $"startTime={(_now - day).ToUnixTimeMilliseconds()}&endTime={_now.ToUnixTimeMilliseconds()}";
        string[] paths =
        [
            ChartPath(day),
            $"/api/v4/actogram?{mills}",
            $"/api/v4/retrospective/at?time={_now.ToUnixTimeMilliseconds()}",
            "/api/v4/year-overview/years",
            $"/api/v4/year-overview/daily-summary?year={_now.Year}",
            $"/api/v4/year-overview/summary?year={_now.Year}",
            $"/api/v4/statistics/excluded-time?{RangeQuery(day)}",
            $"/api/v4/statistics/range-analytics?{RangeQuery(day)}",
            "/api/v4/statistics/periods",
            "/api/v1/treatments.json?count=100",
            "/api/v1/activity.json?count=100",
            "/api/v3/treatments?limit=100",
            "/api/v3/lastModified",
            .. ReportTemplates.All.Select(t => $"/api/v4/reports/custom/templates/{t.Id}/run"),
        ];

        using var scope = new AssertionScope();
        foreach (var path in paths)
            HoldsNothingOf(ids, await BodyAsync(share, path), path);
        var years = await GetAsync(share, "/api/v4/year-overview/years");
        years.GetProperty("availableDataSources").EnumerateArray().Select(s => s.GetString()).Should().NotContain(Source);
        var counts = (await GetAsync(share, $"/api/v4/year-overview/daily-summary?year={_now.Year}")).GetRawText();
        counts.Should().NotContain("StateSpans", "the day a period began is its real start");
        (await GetAsync(share, "/api/v3/lastModified")).GetProperty("result").GetProperty("collections")
            .TryGetProperty("treatments", out _).Should().BeFalse("only the periods changed");
        ClearCaches();
        (await BodyAsync(_owner, "/api/v4/year-overview/years")).Should().Contain(Source, "the owner's own overview names it");
    }

    private static void HoldsNothingOf(IEnumerable<Guid> ids, string body, string path)
    {
        body.Should().NotContain("secret", path).And.NotContain("2019-03-04", path)
            .And.NotContain(new DateTimeOffset(Written).ToUnixTimeMilliseconds().ToString(), path);
        foreach (var id in ids)
            body.Should().NotContain(id.ToString(), path);
    }

    [Fact]
    public async Task The_state_span_erroneous_readings_and_glucose_gap_endpoints_refuse_a_share()
    {
        var ids = await SeedMarkedRunsAsync();
        using var share = await CreateShareAsync(fullHistory: true);
        string[] paths =
        [
            "/api/v4/state-spans?category=DataExclusion",
            $"/api/v4/state-spans/{ids[0]}",
            $"/api/v4/erroneous-readings?{RangeQuery(TimeSpan.FromHours(6))}",
            $"/api/v4/erroneous-readings/day?date={_now.UtcDateTime:yyyy-MM-dd}",
            $"/api/v4/glucose-gaps?{RangeQuery(TimeSpan.FromHours(6))}",
        ];

        using var scope = new AssertionScope();
        foreach (var path in paths)
        {
            await BodyAsync(_owner, path);
            HoldsNothingOf(ids, await BodyAsync(share, path, HttpStatusCode.Unauthorized), path);
        }
    }

    [Fact]
    public async Task A_share_reads_no_compression_low_suggestion()
    {
        var suggestion = new CompressionLowSuggestionEntity
        {
            Id = Guid.NewGuid(),
            StartMills = At(3).ToUnixTimeMilliseconds(),
            EndMills = At(1).ToUnixTimeMilliseconds(),
            Confidence = 0.9,
            NightOf = DateOnly.FromDateTime(_now.UtcDateTime),
        };
        await WithTenantScopeAsync(async services =>
        {
            await using var db = await services.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
            db.CompressionLowSuggestions.Add(suggestion);
            await db.SaveChangesAsync();
            return true;
        });
        using var share = await CreateShareAsync(fullHistory: true);
        const string list = "/api/v4/compression-lows/suggestions";

        (await GetAsync(_owner, list)).GetArrayLength().Should().Be(1);
        (await GetAsync(share, list)).GetArrayLength().Should().Be(0);
        await BodyAsync(_owner, $"{list}/{suggestion.Id}");
        await BodyAsync(share, $"{list}/{suggestion.Id}", HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_shares_socket_is_sent_no_period()
    {
        using var share = await CreateShareAsync(fullHistory: true);
        var received = new List<string>();
        var shareHub = Hub(options => options.Headers["X-Forwarded-Host"] = share.DefaultRequestHeaders.Host!);
        shareHub.On<JsonElement>("create", payload => received.Add(payload.GetRawText()));
        await shareHub.StartAsync();

        var subscribe = () => shareHub.InvokeAsync<JsonElement>("Subscribe", new { collections = RealtimeCategories.All });
        await subscribe.Should().ThrowAsync<HubException>();

        var ownerSaw = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownerHub = Hub(options =>
        {
            options.Headers["X-Forwarded-Host"] = Fixture.TenantHost;
            options.Headers["api-secret"] = TestApiSecret;
        });
        ownerHub.On<JsonElement>("create", payload => ownerSaw.TrySetResult(payload.GetRawText()));
        await ownerHub.StartAsync();
        await ownerHub.InvokeAsync<JsonElement>("Subscribe", new { collections = RealtimeCategories.All });
        (await _owner.PostAsJsonAsync("/api/v4/erroneous-readings/marks", new
        {
            startMills = At(3).ToUnixTimeMilliseconds(),
            endMills = At(1).ToUnixTimeMilliseconds(),
        })).EnsureSuccessStatusCode();

        (await ownerSaw.Task.WaitAsync(Eventually.DefaultPatience)).Should().Contain("stateSpan");
        received.Should().BeEmpty();
    }

    private HubConnection Hub(Action<HttpConnectionOptions> configure)
    {
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(ApiClient.BaseAddress!, $"hubs/{ServiceNames.DataHub}"), HttpTransportType.LongPolling, configure)
            .Build();
        HubConnections.Add(connection);
        return connection;
    }
}
