using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Configuration;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Services.Platform.Releases;
using Nocturne.API.Services.Telemetry;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Telemetry;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Telemetry;

/// <summary>
/// The daily usage report from the job ledger to a receiver on loopback, over a migrated PostgreSQL
/// under the runtime role and Row Level Security. An "instance" is a scheduler with its own services.
/// </summary>
[Trait("Category", "Integration")]
public sealed partial class UsageReportPostgresTests(UsageReportPostgresTests.Database database)
    : IClassFixture<UsageReportPostgresTests.Database>, IAsyncLifetime
{
    public sealed class Database() : MigratedDatabase("usage_report");

    private const string Agp = "/(authenticated)/reports/agp";
    private const string Calendar = "/(authenticated)/calendar";

    private static readonly DateTimeOffset Start = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Day0 = new(2026, 12, 26);

    private readonly FakeTimeProvider _clock = new(Start);
    private readonly List<ServiceProvider> _providers = [];
    private readonly ConcurrentQueue<string> _received = [];
    private readonly LogRecorder _log = new();
    private WebApplication _receiver = null!;
    private Func<HttpContext, Task> _answer = NoContent;

    private static Task NoContent(HttpContext http)
    {
        http.Response.StatusCode = StatusCodes.Status204NoContent;
        return Task.CompletedTask;
    }

    public async Task InitializeAsync()
    {
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await using var reset = new NpgsqlCommand(
                """
                TRUNCATE job_ledger; TRUNCATE usage_report_state; TRUNCATE page_view_counts;
                TRUNCATE platform_settings; TRUNCATE tenants CASCADE;
                """,
                conn);
            await reset.ExecuteNonQueryAsync();
        }

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        _receiver = builder.Build();
        _receiver.Urls.Add("http://127.0.0.1:0");
        _receiver.MapPost("/usage", async http =>
        {
            http.Request.ContentType.Should().StartWith("application/json");
            http.Request.Headers.Should().NotContainKeys("traceparent", "Cookie", "Authorization");
            _received.Enqueue(await new StreamReader(http.Request.Body).ReadToEndAsync());
            await _answer(http);
        });
        await _receiver.StartAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (var provider in _providers)
            await provider.DisposeAsync();
        await _receiver.DisposeAsync();
    }

    [Fact]
    public async Task With_usage_tracking_the_report_is_exactly_this()
    {
        var both = await SeedTenantAsync(connectors: [("dexcom", true), ("glooko", true)]);
        var one = await SeedTenantAsync(connectors: [("dexcom", true), ("glooko", false)]);
        await SeedTenantAsync(isActive: false, connectors: [("dexcom", true)]);
        await SeedTenantAsync(isDemo: true, connectors: [("dexcom", true)]);
        await SeedGlucoseAsync(both, device: "xDrip-DexcomG6 on Jane's phone", dataSource: null);
        await SeedGlucoseAsync(both, device: "loop://Janes-iPhone", dataSource: DataSources.Loop);
        await SeedGlucoseAsync(one, device: "xDrip-LimiTTer", dataSource: null);
        await SeedGlucoseAsync(one, device: "AndroidAPS", dataSource: DataSources.NightscoutConnector);
        await SeedGlucoseAsync(one, device: "Janes-own-script", dataSource: "janes-own-script");
        var api = Instance(settings: new() { ["NOCTURNE_INSTALL_TYPE"] = "docker" });
        await FirstRunAsync(api);
        await CountAsync(api, (Day0.AddDays(1), Agp, 14), (Day0.AddDays(1), Calendar, 2), (Day0.AddDays(1), "/(gone)", 5));

        await NextDayAsync(api, times: 2);

        WithoutId(_received.Last()).Should().Be(
            """
            {
              "schema": 1,
              "id": "ID",
              "version": "0.5.0",
              "activeTenants": 2,
              "installType": "docker",
              "connectors": {
                "dexcom": 2,
                "glooko": 1
              },
              "uploaders": {
                "loop": 1,
                "xdrip": 2
              },
              "pageViews": [
                {
                  "date": "2026-12-27",
                  "page": "/(authenticated)/calendar",
                  "count": 2
                },
                {
                  "date": "2026-12-27",
                  "page": "/(authenticated)/reports/agp",
                  "count": 14
                }
              ]
            }
            """.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Opted_out_the_report_is_exactly_this()
    {
        var tenant = await SeedTenantAsync(connectors: [("dexcom", true)]);
        await SeedGlucoseAsync(tenant, device: "xDrip-DexcomG6", dataSource: null);
        var api = Instance();
        await FirstRunAsync(api);
        await CountAsync(api, (Day0.AddDays(1), Agp, 14));
        await Store(api).SetTrackingAsync(false, default);

        await NextDayAsync(api, times: 2);

        WithoutId(_received.Last()).Should().Be(
            """
            {
              "schema": 1,
              "id": "ID",
              "version": "0.5.0",
              "activeTenants": 1
            }
            """.ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData(20, true, null)]
    [InlineData(21, true, "nocturne.example.com")]
    [InlineData(21, false, "nocturne.example.com")]
    public async Task Only_more_than_twenty_active_tenants_send_the_base_domain_alone(int active, bool tracking, string? domain)
    {
        for (var i = 0; i < active; i++)
            await SeedTenantAsync(slug: $"family{i}", displayName: $"own{i}.example.org");
        await SeedTenantAsync(isActive: false);
        await SeedTenantAsync(isDemo: true);
        var api = Instance(settings: new() { ["BASE_DOMAIN"] = "Nocturne.example.com:8443" });
        await Store(api).SetTrackingAsync(tracking, default);
        await FirstRunAsync(api);

        await NextDayAsync(api);

        var body = _received.Should().ContainSingle().Subject;
        using var report = JsonDocument.Parse(body);
        report.RootElement.GetProperty("activeTenants").GetInt32().Should().Be(active);
        (report.RootElement.TryGetProperty("domain", out var sent) ? sent.GetString() : null).Should().Be(domain);
        body.Should().NotContain("family").And.NotContain("example.org");
    }

    [Fact]
    public async Task The_first_report_goes_out_at_a_random_moment_of_the_first_hour_and_then_one_a_day_at_the_drawn_time()
    {
        var delays = new List<TimeSpan>();
        for (var server = 0; server < 5; server++)
        {
            await using (var reset = TestContexts.Context(database.AppConnectionString))
            {
                await reset.JobLedger.ExecuteDeleteAsync();
                await reset.UsageReportStates.ExecuteDeleteAsync();
            }

            await RunDueAsync(Instance());
            delays.Add(await NextDueAsync() - _clock.GetUtcNow());
        }

        delays.Should().OnlyContain(d => d >= TimeSpan.Zero && d < TimeSpan.FromHours(1));
        delays.Distinct().Should().HaveCountGreaterThan(1);
        _received.Should().BeEmpty();
        var first = await NextDueAsync();
        await using (var db = TestContexts.Context(database.AppConnectionString))
            await db.UsageReportStates.ExecuteUpdateAsync(s => s.SetProperty(r => r.SendSecond, 18 * 60 * 60));

        await Instance().Scheduler.EnrolAsync(default);
        (await NextDueAsync()).Should().Be(first, "a restart keeps the moment");
        _clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(Instance());
        _received.Should().ContainSingle();
        await RunDueAsync(Instance());
        _clock.SetUtcNow(Start.AddHours(6));
        await RunDueAsync(Instance());
        _received.Should().ContainSingle("a restart, and the drawn time later that day, send no second one");

        (await NextDueAsync()).Should().Be(Start.AddDays(1).AddHours(6));
        _clock.SetUtcNow(Start.AddDays(1).AddHours(6));
        await RunDueAsync(Instance());
        _received.Should().HaveCount(2);
    }

    private async Task<DateTimeOffset> NextDueAsync()
    {
        await using var db = TestContexts.Context(database.AppConnectionString);
        var due = await db.JobLedger.Where(j => j.Job == UsageReportJob.JobName).Select(j => j.NextDueAt).SingleAsync();
        return new DateTimeOffset(DateTime.SpecifyKind(due!.Value, DateTimeKind.Utc));
    }

    [Fact]
    public async Task Two_instances_and_a_restart_send_one_report_a_day_under_one_id()
    {
        var one = Instance();
        var two = Instance();
        await FirstRunAsync(one);
        _received.Should().BeEmpty("the first run only draws the id and the times");

        for (var day = 1; day <= 3; day++)
        {
            _clock.Advance(TimeSpan.FromDays(1));
            await Task.WhenAll(RunDueAsync(one), RunDueAsync(two));
            await RunDueAsync(Instance());
            _received.Should().HaveCount(day);
        }

        _received.Select(IdOf).Distinct().Should().ContainSingle().Which.Should().NotBe(Guid.Empty.ToString());
    }

    [Fact]
    public async Task A_server_that_is_off_every_night_at_its_time_sends_every_morning()
    {
        var api = Instance();
        await FirstRunAsync(api, sendSecond: 23 * 60 * 60 + 1800);
        _clock.SetUtcNow(new DateTimeOffset(2026, 12, 27, 8, 0, 0, TimeSpan.Zero));
        await RunDueAsync(api, dueNow: true);

        for (var morning = 2; morning <= 4; morning++)
        {
            _clock.Advance(TimeSpan.FromDays(1));
            await RunDueAsync(api);
            _received.Should().HaveCount(morning);
        }
    }

    [Fact]
    public async Task A_report_just_after_midnight_leaves_the_day_that_ended_to_the_next_one()
    {
        var api = Instance();
        await FirstRunAsync(api, sendSecond: 60);
        await CountAsync(api, (Day0.AddDays(1), Agp, 1), (Day0.AddDays(2), Agp, 2));
        _clock.SetUtcNow(new DateTimeOffset(2026, 12, 29, 0, 1, 0, TimeSpan.Zero));
        await RunDueAsync(api, dueNow: true);
        PagesOf(_received.Last()).Should().Equal(("2026-12-27", 1));

        await CountAsync(api, (Day0.AddDays(2), Agp, 3));
        await NextDayAsync(api);
        PagesOf(_received.Last()).Should().Equal(("2026-12-28", 5));
    }

    [Fact]
    public async Task An_opt_in_while_a_report_starts_still_settles_the_days_before_it()
    {
        Api api = null!;
        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(t => t.ListAsync(true, It.IsAny<CancellationToken>())).Returns(async () =>
        {
            await Store(api).SetTrackingAsync(true, default);
            return [];
        });
        api = Instance(overrides: s => s.AddSingleton(tenants.Object));
        await FirstRunAsync(api);
        await Store(api).SetTrackingAsync(false, default);
        await CountAsync(api, (Day0.AddDays(1), Agp, 7));

        _clock.Advance(TimeSpan.FromDays(1));
        await NextDayAsync(api);

        PagesOf(_received.Single()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_opt_out_empties_a_report_under_way()
    {
        Api api = null!;
        var usage = new Mock<ITenantUsageReader>();
        usage.Setup(u => u.ReadAsync(null, 0, It.IsAny<int>(), It.IsAny<Func<string, TimeSpan>>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await Store(api).SetTrackingAsync(false, default);
                return [];
            });
        api = Instance(overrides: s => s.AddSingleton(usage.Object));
        await FirstRunAsync(api);

        await NextDayAsync(api);

        _received.Single().Should().NotContain("installType").And.NotContain("connectors").And.NotContain("pageViews");
    }

    [Fact]
    public async Task A_tenant_that_cannot_be_read_leaves_the_rest_of_the_report()
    {
        await SeedTenantAsync();
        var readable = await SeedTenantAsync();
        await SeedGlucoseAsync(readable, device: "xDrip-LimiTTer", dataSource: null);
        var api = Instance(overrides: s => s.AddScoped(provider =>
        {
            if (provider.GetRequiredService<ITenantAccessor>().TenantId == readable)
                return (ISourceOwnedDataReader)provider.GetRequiredService<SourceOwnedDataRepository>();

            var broken = new Mock<ISourceOwnedDataReader>();
            broken.Setup(r => r.WriterBucketsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new NpgsqlException("timeout"));
            return broken.Object;
        }));
        await FirstRunAsync(api);

        await NextDayAsync(api);

        using var report = JsonDocument.Parse(_received.Single());
        report.RootElement.GetProperty("activeTenants").GetInt32().Should().Be(2);
        report.RootElement.GetProperty("uploaders").GetProperty("xdrip").GetInt32().Should().Be(1);
    }

    /// <summary>The ledger row lost, or its lease run out with the answer: the day is still claimed.</summary>
    [Fact]
    public async Task A_run_repeated_on_the_day_sends_nothing()
    {
        var api = Instance();
        await FirstRunAsync(api);
        await NextDayAsync(api);

        await api.Services.GetRequiredService<IJobLedger>().RequestAsync(UsageReportJob.JobName, null, default);
        (await RunDueAsync(api)).Should().Be(1);

        _received.Should().ContainSingle();
    }

    [Fact]
    public async Task Each_day_of_page_views_is_delivered_once_and_missed_days_go_with_the_next_report()
    {
        var api = Instance();
        await CountAsync(api, (Day0.AddDays(-1), Agp, 100), (Day0, Agp, 100));
        await FirstRunAsync(api);
        for (var day = 1; day <= 5; day++)
            await CountAsync(api, (Day0.AddDays(day), Agp, day));

        await NextDayAsync(api);
        PagesOf(_received.Last()).Should().BeEmpty("the counts from before the server said that it sends them stay on it");

        _answer = http =>
        {
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return Task.CompletedTask;
        };
        await NextDayAsync(api, times: 2);
        PagesOf(_received.Last()).Should().Equal(("2026-12-27", 1), ("2026-12-28", 2));
        (await Store(api).FindAsync(default))!.LastReport.Should().Be(_received.First(), "a refused report was not sent");

        _answer = NoContent;
        await NextDayAsync(api);
        PagesOf(_received.Last()).Should().Equal(("2026-12-27", 1), ("2026-12-28", 2), ("2026-12-29", 3));
        await NextDayAsync(api);
        PagesOf(_received.Last()).Should().Equal(("2026-12-30", 4));

        var state = (await Store(api).FindAsync(default))!;
        state.LastReport.Should().Be(_received.Last());
        state.LastSentAt.Should().Be(_clock.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task Page_views_of_an_opt_out_are_never_sent_after_it_ends()
    {
        var api = Instance(settings: new() { ["Telemetry:PageCounts:Enabled"] = "true" });
        await FirstRunAsync(api);
        await Store(api).SetTrackingAsync(false, default);
        await NextDayAsync(api, times: 2);
        await CountAsync(api, (Day0.AddDays(1), Agp, 7), (Day0.AddDays(2), Agp, 7), (Day0.AddDays(3), Agp, 3));

        await Store(api).SetTrackingAsync(true, default);
        await NextDayAsync(api, times: 2);

        PagesOf(_received.Last()).Should().Equal(("2026-12-29", 3));
    }

    [Fact]
    public async Task A_server_that_starts_to_send_sends_no_page_views_of_the_days_before()
    {
        var silent = Instance(receives: false);
        await LiveDayAsync(silent, views: 2);
        await LiveDayAsync(silent, views: 3);

        var sending = Instance();
        await LiveDayAsync(sending, views: 5);
        _received.Should().BeEmpty("the first run only draws the id and the times");
        await LiveDayAsync(sending, views: 7);
        PagesOf(_received.Last()).Should().BeEmpty("no whole day passed since the server can send");
        await LiveDayAsync(sending, views: 11);
        PagesOf(_received.Last()).Should().Equal(("2026-12-29", 7));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Page_views_of_a_time_without_reports_are_never_sent(bool optsOutAndIn, bool reportsBeforeFlush)
    {
        var before = Instance();
        await LiveDayAsync(before, views: 1);
        await LiveDayAsync(before, views: 2);
        await LiveDayAsync(before, views: 3);
        PagesOf(_received.Last()).Should().Equal(("2026-12-27", 2));

        var silent = Instance(receives: false);
        await LiveDayAsync(silent, views: 100);
        await LiveDayAsync(silent, views: 100);
        if (optsOutAndIn)
        {
            await Store(silent).SetTrackingAsync(false, default);
            await Store(silent).SetTrackingAsync(true, default);
        }

        var after = Instance();
        await LiveDayAsync(after, views: 5, reportsBeforeFlush);
        PagesOf(_received.Last()).Should().BeEmpty();
        await LiveDayAsync(after, views: 7);
        PagesOf(_received.Last()).Should().BeEmpty("the server sent no report for a part of the day it started again");
        await LiveDayAsync(after, views: 11);
        PagesOf(_received.Last()).Should().Equal(("2027-01-01", 7));
        _received.Should().HaveCount(5);
    }

    [Fact]
    public async Task Days_missed_while_the_receiver_was_down_or_the_server_was_off_are_sent_later()
    {
        var before = Instance();
        await LiveDayAsync(before, views: 1);
        _answer = http =>
        {
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return Task.CompletedTask;
        };
        await LiveDayAsync(before, views: 2);
        await LiveDayAsync(before, views: 3);
        _answer = NoContent;
        _clock.Advance(TimeSpan.FromDays(2));

        await LiveDayAsync(Instance(), views: 5);

        PagesOf(_received.Last()).Should().Equal(("2026-12-27", 2), ("2026-12-28", 3));
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("false", 0)]
    [InlineData("true", 2)]
    public async Task An_opt_out_stops_the_count_of_page_views_unless_the_settings_turn_it_on(string? setting, int afterOptOut)
    {
        var api = Instance(settings: new() { ["Telemetry:PageCounts:Enabled"] = setting });
        var counter = api.Services.GetRequiredService<PageViewCounter>();
        var flusher = ActivatorUtilities.CreateInstance<PageViewCountFlusher>(api.Services);
        await Store(api).SetTrackingAsync(false, default);

        counter.Record(Agp);
        counter.Record(Agp);
        await flusher.FlushAsync(default);
        (await StoredAsync(api)).Should().Be(afterOptOut);

        await Store(api).SetTrackingAsync(true, default);
        counter.Record(Agp);
        await flusher.FlushAsync(default);
        (await StoredAsync(api)).Should().Be(setting == "false" ? 0 : afterOptOut + 1);
    }

    [Fact]
    public async Task A_failed_send_is_logged_at_debug_level_only_and_fails_no_job()
    {
        var api = Instance();
        await FirstRunAsync(api);
        await _receiver.StopAsync();

        await NextDayAsync(api);

        (await Store(api).FindAsync(default))!.LastSentAt.Should().BeNull();
        await using var db = TestContexts.Context(database.AppConnectionString);
        var row = await db.JobLedger.SingleAsync(j => j.Job == UsageReportJob.JobName);
        row.Attempts.Should().Be(0);
        row.LastError.Should().BeNull();
        _log.Records.Should().Contain(r => r.Category.EndsWith(nameof(UsageReportJob)) && r.Level == LogLevel.Debug);
        _log.Records.Where(r => r.Level > LogLevel.Debug).Should().BeEmpty();
    }

    /// <summary>The receiver answers its status and then no more: the body is not waited for.</summary>
    [Fact]
    public async Task An_answer_that_never_ends_does_not_hold_the_job()
    {
        var api = Instance();
        await FirstRunAsync(api);
        using var release = new CancellationTokenSource();
        _answer = async http =>
        {
            http.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await http.Response.Body.FlushAsync();
            await Task.Delay(Timeout.Infinite, release.Token).ContinueWith(_ => { });
        };

        api.Services.GetRequiredService<IHttpClientFactory>().CreateClient(UsageReportJob.HttpClientName).Timeout
            .Should().Be(TimeSpan.FromSeconds(10));
        await NextDayAsync(api).WaitAsync(TimeSpan.FromSeconds(9));

        _received.Should().ContainSingle();
        await release.CancelAsync();
    }

    [Fact]
    public async Task A_setting_cannot_send_the_report_elsewhere()
    {
        var address = new Uri(_receiver.Urls.Single());
        var api = Instance(settings: new()
        {
            [$"services:{address.Host}:http:0"] = "http://127.0.0.1:1",
            [$"services:{address.Host}:default:0"] = "http://127.0.0.1:1",
        });
        await FirstRunAsync(api);

        await NextDayAsync(api);

        _received.Should().ContainSingle();
    }

    [Fact]
    public async Task A_server_with_only_demo_tenants_sends_nothing()
    {
        await SeedTenantAsync(isDemo: true);
        var api = Instance();
        await FirstRunAsync(api);

        await NextDayAsync(api);

        _received.Should().BeEmpty();
    }

    [Fact]
    public async Task A_server_with_no_receiver_draws_no_id()
    {
        var api = Instance(receives: false);
        await FirstRunAsync(api);
        await NextDayAsync(api);

        _received.Should().BeEmpty();
        (await Store(api).FindAsync(default)).Should().BeNull();
    }

    private sealed record Api(ServiceProvider Services, JobScheduler Scheduler);

    private static UsageReportStore Store(Api api) => api.Services.GetRequiredService<UsageReportStore>();

    /// <summary>The run that draws, with the first report put off to noon of the next day.</summary>
    private async Task FirstRunAsync(Api api, int sendSecond = 12 * 60 * 60)
    {
        await RunDueAsync(api);
        if (await Store(api).FindAsync(default) is not { } state)
            return;

        await using var db = TestContexts.Context(database.AppConnectionString);
        // Noon keeps every report on the day the tests name, whatever time of day was drawn.
        await db.UsageReportStates.ExecuteUpdateAsync(s => s.SetProperty(r => r.SendSecond, sendSecond));
        state.PageViewsSettledThrough.Should().Be(Day0);
        await db.JobLedger.Where(j => j.Job == UsageReportJob.JobName)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.NextDueAt, Start.UtcDateTime.AddDays(1)));
    }

    private async Task NextDayAsync(Api api, int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            _clock.Advance(TimeSpan.FromDays(1));
            await RunDueAsync(api);
        }
    }

    /// <summary>A day of a running server from noon: people open a page, the counts are stored, the job runs.</summary>
    private async Task LiveDayAsync(Api api, int views, bool reportsBeforeFlush = false)
    {
        if (reportsBeforeFlush)
            await RunDueAsync(api, dueNow: true);
        for (var i = 0; i < views; i++)
            api.Services.GetRequiredService<PageViewCounter>().Record(Agp);
        await ActivatorUtilities.CreateInstance<PageViewCountFlusher>(api.Services).RunOnceAsync(default);
        if (!reportsBeforeFlush)
            await RunDueAsync(api, dueNow: true);
        _clock.Advance(TimeSpan.FromDays(1));
    }

    private async Task<int> RunDueAsync(Api api, bool dueNow = false)
    {
        if (dueNow)
        {
            await using var db = TestContexts.Context(database.AppConnectionString);
            await db.JobLedger.ExecuteUpdateAsync(s => s.SetProperty(j => j.NextDueAt, _clock.GetUtcNow().UtcDateTime));
        }

        await api.Scheduler.EnrolAsync(default);
        var started = await api.Scheduler.PollAsync(default);
        await api.Scheduler.DrainAsync();
        return started;
    }

    private static Task CountAsync(Api api, params (DateOnly Date, string Page, long Count)[] views) =>
        api.Services.GetRequiredService<IPageViewCountStore>()
            .AddAsync([.. views.Select(v => new PageViewCount(v.Date, v.Page, v.Count))], default);

    private static async Task<long> StoredAsync(Api api) =>
        (await api.Services.GetRequiredService<IPageViewCountStore>().ReadAsync(Day0, Day0, default)).Sum(c => c.Count);

    private static string IdOf(string body) => JsonDocument.Parse(body).RootElement.GetProperty("id").GetString()!;

    private static string WithoutId(string body) => Id().Replace(body, "\"id\": \"ID\"");

    [GeneratedRegex("\"id\": \"[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[0-9a-f]{4}-[0-9a-f]{12}\"")]
    private static partial Regex Id();

    private static List<(string, long)> PagesOf(string body) =>
        [.. JsonDocument.Parse(body).RootElement.GetProperty("pageViews").EnumerateArray()
            .Select(v => (v.GetProperty("date").GetString()!, v.GetProperty("count").GetInt64()))];

    private Api Instance(Dictionary<string, string?>? settings = null, bool receives = true, Action<IServiceCollection>? overrides = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build();
        var services = new ServiceCollection();
        services.AddMetrics();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(_log)
            .AddFilter("Microsoft.EntityFrameworkCore", LogLevel.None));
        services.AddSingleton<IConfiguration>(configuration);
        services.AddDbContextFactory<NocturneDbContext>(o => o.UseTenantInterceptor(database.AppConnectionString));
        services.AddScoped<IAuditContext, AuditContext>();
        services.AddScoped<ITenantAccessor, HttpContextTenantAccessor>();
        services.AddDataServices();
        services.AddScoped(_ => Mock.Of<IStatusOverrideKeeper>());
        services.AddTransient<IJobLedger, JobLedgerRepository>();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddServiceDiscovery();
        services.ConfigureHttpClientDefaults(http => http.AddServiceDiscovery());
        services.Configure<BaseDomainOptions>(o => o.BaseDomain = configuration[BaseDomainOptions.ConfigKey] ?? "");
        services.Configure<PageCountsOptions>(configuration.GetSection(PageCountsOptions.SectionName));
        services.AddSingleton<PageViewCounter>();
        services.AddSingleton(new RunningRelease("0.5.0", true));
        services.AddUsageReports();
        services.AddSingleton(new UsageReportReceiver(receives ? new Uri($"{_receiver.Urls.Single()}/usage") : null));
        overrides?.Invoke(services);
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);

        return new Api(provider, new JobScheduler(
            provider.GetServices<IScheduledJob>(),
            provider.GetRequiredService<IJobLedger>(),
            provider,
            _clock,
            new JobMetrics(provider.GetRequiredService<IMeterFactory>()),
            Options.Create(new JobSchedulerOptions()),
            provider.GetRequiredService<ILogger<JobScheduler>>()));
    }

    private async Task<Guid> SeedTenantAsync(
        string? slug = null,
        string? displayName = null,
        bool isActive = true,
        bool isDemo = false,
        params (string Name, bool Enabled)[] connectors)
    {
        var tenant = Guid.CreateVersion7();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, slug ?? tenant.ToString("N"), displayName ?? "Jane's site");
            await conn.ExecuteAsync(
                "UPDATE tenants SET is_active = @active, is_demo = @demo WHERE id = @id",
                ("active", isActive), ("demo", isDemo), ("id", tenant));
        }

        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        db.ConnectorConfigurations.AddRange(connectors.Select(c => new ConnectorConfigurationEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            ConnectorName = c.Name,
            ConfigurationJson = c.Enabled ? """{"enabled": true}""" : """{"enabled": false}""",
        }));
        await db.SaveChangesAsync();
        return tenant;
    }

    private async Task SeedGlucoseAsync(Guid tenant, string device, string? dataSource)
    {
        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        db.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            Timestamp = Start.UtcDateTime,
            Mgdl = 123,
            Device = device,
            DataSource = dataSource,
        });
        await db.SaveChangesAsync();
    }

    private sealed class LogRecorder : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, LogLevel Level)> Records { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Recorder(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Recorder(LogRecorder owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Records.Enqueue((category, logLevel));
        }
    }
}
