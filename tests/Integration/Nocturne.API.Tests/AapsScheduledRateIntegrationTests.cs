using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Models.Responses;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The scheduled rate that <see cref="AapsScheduledRateJob"/> and <see cref="AapsScheduledRateBackfillJob"/> give the temp
/// basals of AAPS from its pump statuses, and what readers and uploaders see of it.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class AapsScheduledRateIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Phone = "openaps://phone";

    /// <summary>
    /// The start of the temp basals, 5 hours ago on a whole minute, or 7 when the 2 hours after it would go past
    /// midnight: a report by the hour gives the mean of the days it covers.
    /// </summary>
    private readonly DateTimeOffset _start = StartOn(DateTimeOffset.UtcNow.AddHours(-5));

    private static DateTimeOffset StartOn(DateTimeOffset at)
    {
        var minute = DateTimeOffset.FromUnixTimeSeconds(at.ToUnixTimeSeconds() / 60 * 60);
        return minute.Hour >= 22 ? minute.AddHours(-2) : minute;
    }

    private static readonly TimeSpan Settled = TempBasalOriginCorroborationJob.SettlingDelay + TimeSpan.FromMinutes(1);

    private TenantContext Main => new(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false);

    [Fact]
    public async Task An_extended_bolus_splits_by_the_rate_of_the_pump_for_the_owner_and_a_share_link_whatever_the_profile_says()
    {
        await PostStatusAsync(_start.AddMinutes(1), Extended(1.0));
        await PostTempAsync(_start, rate: 2, minutes: 120, type: "FAKE_EXTENDED");
        using var share = await CreateShareClientAsync();
        (await SplitAsync(AuthenticatedClient)).Should().Be((4, 0), "nothing says yet what the schedule was");
        (await ReportsAsync(Main.TenantId)).Should().Equal((1.0, "Day@@@@@1", _start.AddMinutes(1).UtcDateTime));

        await RunJobAsync();

        foreach (var client in new[] { AuthenticatedClient, share })
            (await SplitAsync(client)).Should().Be((2, 2));

        await PostProfileAsync(basal: 0.5);
        ClearCaches();
        foreach (var client in new[] { AuthenticatedClient, share })
        {
            (await SplitAsync(client)).Should().Be((2, 2), "the rate is what the pump had at that time");
            (await DailySplitAsync(client)).Should().Be((2, 2));
            (await ChartBolusRatesAsync(client)).Should().Equal(1.0);
        }

        (await ScheduledRatesAsync(Main)).Should().Equal(1.0);
    }

    /// <summary>No status of the pump is near the bolus, so only the profile says which rate it ran over.</summary>
    [Fact]
    public async Task With_no_rate_of_the_pump_a_member_sees_the_split_of_the_owner_on_every_page_and_a_share_link_sees_none()
    {
        await PostProfileAsync(basal: 1);
        await PostTempAsync(_start, rate: 2, minutes: 120, type: "FAKE_EXTENDED");
        await RunJobAsync();
        (await ScheduledRatesAsync(Main)).Should().OnlyContain(rate => rate == null);
        await using var conn = await OpenPostgresAsync();
        using var member = await AuthTestHelpers.CreateTokenClientAsync(
            Fixture, conn, "Reports member", Scope.GlucoseRead, Scope.TreatmentsRead, Scope.ReportsRead);
        using var share = await CreateShareClientAsync();

        foreach (var (client, split) in new[] { (AuthenticatedClient, (2.0, 2.0)), (member, (2.0, 2.0)), (share, (4.0, 0.0)) })
        {
            ClearCaches();
            (await SplitAsync(client)).Should().Be(split);
            (await DailySplitAsync(client)).Should().Be(split);
            (await HourlySplitAsync(client)).Should().Be(split);
            (await BasalAnalysisAsync(client)).Should().Be(split.Item1);
        }

        (await ScheduledRatesAsync(Main)).Should().OnlyContain(rate => rate == null, "a rate of the profile is not stored");
    }

    [Fact]
    public async Task Both_uploads_are_read_back_as_sent_and_the_temp_basal_gains_its_scheduled_rate()
    {
        await PostStatusAsync(_start.AddMinutes(1), Extended(1.0));
        await PostTempAsync(_start, rate: 2, minutes: 30, type: "NORMAL");
        string[] statuses = ["/api/v1/devicestatus.json?count=5", "/api/v3/devicestatus?limit=5"];
        string[] treatments = ["/api/v1/treatments.json?count=5", "/api/v3/treatments?limit=5"];
        var before = await ReadAllAsync([.. statuses, .. treatments]);
        before[0]["pump"]!["extended"]!.ToJsonString().Should().Be(Extended(1.0).ToJsonString());

        await RunJobAsync();
        ClearCaches();

        var after = await ReadAllAsync([.. statuses, .. treatments]);
        foreach (var temp in after[2..])
        {
            ((double)temp["scheduledRate"]!).Should().Be(1.0);
            temp.Remove("scheduledRate").Should().BeTrue();
            temp.ContainsKey("percent").Should().BeFalse("it marks a temp basal sent as a percentage");
        }

        for (var i = 0; i < before.Count; i++)
            JsonNode.DeepEquals(after[i], before[i]).Should().BeTrue($"{after[i].ToJsonString()} was {before[i].ToJsonString()}");
    }

    [Fact]
    public async Task A_temp_basal_sent_again_keeps_its_rate_and_one_moved_takes_that_of_its_new_start()
    {
        await PostStatusAsync(_start.AddMinutes(1), Extended(1.0));
        await PostStatusAsync(_start.AddMinutes(60), Extended(0.7));
        var id = await PostTempAsync(_start, rate: 2, minutes: 30, type: "NORMAL");
        var through = await RunJobAsync();

        await PostStatusAsync(_start, Extended(1.3));
        await PostTempAsync(_start, rate: 2, minutes: 20, type: "NORMAL", id);
        through = await RunJobAsync(through);
        (await ScheduledRatesAsync(Main)).Should().Equal([1.0], "a stored rate stays though a nearer status came later");

        await MoveTempAsync(_start.AddMinutes(61));
        await RunJobAsync(through);
        (await ScheduledRatesAsync(Main)).Should().Equal(0.7);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_rate_is_filled_whichever_upload_a_run_saw_first(bool tempFirst)
    {
        async Task Temp() => await PostTempAsync(_start, rate: 2, minutes: 30, type: "NORMAL");
        async Task Status() => await PostStatusAsync(_start.AddMinutes(5), Extended(1.0));

        await (tempFirst ? Temp() : Status());
        var through = await RunJobAsync();
        (await ScheduledRatesAsync(Main)).Should().OnlyContain(rate => rate == null);
        await (tempFirst ? Status() : Temp());
        await RunJobAsync(through);

        (await ScheduledRatesAsync(Main)).Should().Equal(1.0);
    }

    [Theory]
    [InlineData(-2, 2)]
    [InlineData(2, -2)]
    public async Task A_late_status_across_the_hour_gives_the_rate_to_a_temp_basal_a_run_has_passed(int tempMinute, int statusMinute)
    {
        var hour = DateTimeOffset.FromUnixTimeSeconds(_start.ToUnixTimeSeconds() / 3600 * 3600);
        await PostTempAsync(hour.AddMinutes(tempMinute), rate: 2, minutes: 30, type: "NORMAL");
        var through = await RunJobAsync();
        await PostStatusAsync(hour.AddMinutes(statusMinute), Extended(1.0));

        await RunJobAsync(through);

        (await ScheduledRatesAsync(Main)).Should().Equal(1.0);
    }

    [Fact]
    public async Task A_temp_basal_moved_while_a_run_reads_it_does_not_take_the_rate_of_its_old_start()
    {
        await PostStatusAsync(_start.AddMinutes(1), Extended(1.0));
        await PostTempAsync(_start, rate: 2, minutes: 30, type: "NORMAL");
        await using var editor = await OpenPostgresAsync();
        await using var edit = await editor.BeginTransactionAsync();
        await editor.PinTenantAsync(Main.TenantId);
        await editor.ExecuteAsync(
            "UPDATE temp_basals SET start_timestamp = start_timestamp + interval '1 hour', sys_updated_at = now() WHERE tenant_id = @tenant",
            ("tenant", Main.TenantId));

        var run = RunJobAsync();
        await PostgresLockWaits.UntilBlockedByAsync((await GetPostgresConnectionStringAsync())!, editor.ProcessID, run);
        await edit.CommitAsync();
        await run;

        (await ScheduledRatesAsync(Main)).Should().Equal([null]);
    }

    [Fact]
    public async Task A_run_that_is_stopped_after_a_page_announces_what_it_wrote()
    {
        await SeedHistoryAsync(Main.TenantId, rate: 1.0);
        var changes = new RecordingRecordChanges();
        await using var scope = TenantJobScope.Open(Fixture.Services, Main, JobScheduler.AuditEndpointOf(AapsScheduledRateBackfillJob.JobName));
        var services = new OverridingServices.Builder().With<IRecordChangePublisher>(changes).On(scope.ServiceProvider);
        var job = new AapsScheduledRateBackfillJob(NullLogger<AapsScheduledRateBackfillJob>.Instance, pageSize: 1);
        using var stop = new CancellationTokenSource();

        var run = job.RunAsync(new JobRun(Main, null, 0, services, DateTimeOffset.UtcNow + Settled), stop.Token);
        await Eventually.UntilAsync(
            "a page of rates", async () => (await SeededRatesAsync(Main.TenantId)).Any(r => r is { Key: not "stored", Value: not null }));
        await stop.CancelAsync();

        await FluentActions.Awaiting(() => run).Should().ThrowAsync<OperationCanceledException>();
        changes.Batches.Should().ContainSingle();
    }

    [Fact]
    public async Task An_upload_waits_for_what_is_uploaded_beside_it_and_the_next_run_takes_it()
    {
        await PostStatusAsync(_start.AddMinutes(4), Extended(0.7));
        await using (var conn = await OpenPostgresAsync())
        {
            await conn.PinTenantAsync(Main.TenantId);
            await conn.ExecuteAsync(
                "UPDATE pump_snapshots SET sys_updated_at = now() - interval '1 hour' WHERE tenant_id = @tenant", ("tenant", Main.TenantId));
        }

        await PostTempAsync(_start, rate: 2, minutes: 30, type: "NORMAL");

        var early = await RunJobAsync(cursor: null, startedAt: DateTimeOffset.UtcNow);
        (await ScheduledRatesAsync(Main)).Should().Equal([null], "a nearer status may still be on its way");
        early.At.Should().BeBefore(DateTimeOffset.UtcNow - TempBasalOriginCorroborationJob.SettlingDelay + TimeSpan.FromSeconds(1));

        await PostStatusAsync(_start.AddMinutes(1), Extended(1.0));
        await RunJobAsync(early);

        (await ScheduledRatesAsync(Main)).Should().Equal(1.0);
    }

    [Fact]
    public async Task A_run_reads_only_what_was_written_since_and_keeps_its_place_when_the_clock_goes_back()
    {
        await PostStatusAsync(_start.AddMinutes(1), Extended(1.0));
        await PostTempAsync(_start, rate: 2, minutes: 30, type: "NORMAL");
        var cursor = new JobCursor(At: DateTimeOffset.UtcNow.AddMinutes(5));

        (await RunJobAsync(cursor, DateTimeOffset.UtcNow.AddMinutes(40))).At.Should().BeAfter(cursor.At!.Value);
        (await RunJobAsync(cursor, DateTimeOffset.UtcNow)).Should().Be(cursor);

        (await ScheduledRatesAsync(Main)).Should().Equal([null], "both uploads were written before the cursor");
    }

    [Fact]
    public async Task A_status_that_an_older_version_stores_without_its_columns_still_gives_the_rate()
    {
        await PostStatusAsync(_start.AddMinutes(1), Extended(1.0));
        await PostTempAsync(_start, rate: 2, minutes: 30, type: "NORMAL");
        await ForgetReportsAsync(Main.TenantId);

        await RunJobAsync();

        (await ScheduledRatesAsync(Main)).Should().Equal(1.0);
    }

    [Fact]
    public async Task Only_a_run_that_filled_a_rate_announces_it_and_drops_the_statistics()
    {
        var changes = new RecordingRecordChanges();
        var cache = new Mock<ITenantCache>();
        var services = new OverridingServices.Builder().With<IRecordChangePublisher>(changes).With(cache.Object);
        await PostTempAsync(_start, rate: 2, minutes: 30, type: "NORMAL");

        var through = await RunJobAsync(services: services);
        changes.Batches.Should().BeEmpty();
        await PostStatusAsync(_start, Extended(1.0));
        await RunJobAsync(through, services: services);

        changes.Batches.Should().ContainSingle();
        cache.Verify(c => c.RemoveFamilyAsync(TenantCacheFamily.Statistics, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task The_backfill_fills_what_was_stored_before_for_each_tenant_alone_and_a_second_run_changes_nothing()
    {
        var other = await OtherTenantAsync();
        await SeedHistoryAsync(Main.TenantId, rate: 1.0);
        await SeedHistoryAsync(other.TenantId, rate: 0.6);
        var written = await WriteTimesAsync(Main.TenantId);

        var (runs, announced) = await RunBackfillAsync(Main);

        runs.Should().BeGreaterThan(2, "a run stops after its pages and the next goes on from there");
        announced.Should().BeGreaterThan(0);
        var filled = await SeededRatesAsync(Main.TenantId);
        filled.Should().Equal(new Dictionary<string, double?>
        {
            ["aaps"] = 1.0, ["aaps-v1"] = 1.0, ["extended"] = 1.0, ["far"] = null, ["stored"] = 9, ["percent"] = null,
            ["suspended"] = null, ["scheduled"] = null, ["other-app"] = null, ["deleted"] = null,
            ["second-phone"] = 4.0, ["two-phones"] = null,
        });
        (await ReportsAsync(Main.TenantId)).Should().Equal(
            (1.0, "Day@@@@@1", _start.AddMinutes(-2).UtcDateTime), (null, null, null), (3.0, "Day@@@@@1", null), (4.0, "Day@@@@@1", null));
        (await WriteTimesAsync(Main.TenantId)).Should().Equal(written, "v3 history does not send the rows again");
        (await SeededRatesAsync(other.TenantId)).Where(r => r.Key is not "stored").Should().OnlyContain(r => r.Value == null);
        (await ReportsAsync(other.TenantId)).Should().OnlyContain(r => r.Rate == null && r.Profile == null && r.Contact == null);

        (await RunBackfillAsync(Main)).Announced.Should().Be(0);
        (await SeededRatesAsync(Main.TenantId)).Should().Equal(filled);

        await RunBackfillAsync(other);
        (await SeededRatesAsync(other.TenantId))["aaps"].Should().Be(0.6);
    }

    private static JsonObject Extended(double rate) => new()
    {
        ["Version"] = "3.3.2",
        ["ActiveProfile"] = "Day@@@@@1",
        ["BaseBasalRate"] = rate,
        ["TempBasalStart"] = "25.12.26 10:00",
    };

    private async Task PostStatusAsync(DateTimeOffset at, JsonObject extended)
    {
        var status = new JsonObject
        {
            ["app"] = "AAPS",
            ["device"] = Phone,
            ["identifier"] = Guid.NewGuid().ToString(),
            ["date"] = at.ToUnixTimeMilliseconds(),
            ["utcOffset"] = 0,
            ["pump"] = new JsonObject
            {
                ["clock"] = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                ["reservoir"] = 120.5,
                ["status"] = new JsonObject { ["status"] = "normal", ["timestamp"] = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ") },
                ["extended"] = extended.DeepClone(),
            },
        };
        await EnsureAsync(await AuthenticatedClient.PostAsJsonAsync("/api/v3/devicestatus", status));
    }

    private async Task<string> PostTempAsync(DateTimeOffset at, double rate, int minutes, string type, string? sentAs = null)
    {
        var id = sentAs ?? Guid.NewGuid().ToString();
        var temp = new JsonObject
        {
            ["eventType"] = "Temp Basal",
            ["app"] = "AAPS",
            ["device"] = Phone,
            ["identifier"] = id,
            ["date"] = at.ToUnixTimeMilliseconds(),
            ["utcOffset"] = 0,
            ["isValid"] = true,
            ["type"] = type,
            ["rate"] = rate,
            ["absolute"] = rate,
            ["duration"] = minutes,
            ["durationInMilliseconds"] = minutes * 60_000,
        };
        await EnsureAsync(await AuthenticatedClient.PostAsJsonAsync("/api/v3/treatments", temp));
        return id;
    }

    /// <summary>Moves the one temp basal over v1; v3 refuses to change a date.</summary>
    private async Task MoveTempAsync(DateTimeOffset to)
    {
        var temp = (await ReadAllAsync(["/api/v1/treatments.json?count=5"])).Single();
        temp["created_at"] = to.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        foreach (var time in new[] { "mills", "date", "timestamp", "srvModified", "srvCreated" })
            temp.Remove(time);
        await EnsureAsync(await AuthenticatedClient.PutAsJsonAsync("/api/v1/treatments", temp));
    }

    private async Task PostProfileAsync(double basal)
    {
        JsonArray Block(double value) => [new JsonObject { ["time"] = "00:00", ["timeAsSeconds"] = 0, ["value"] = value }];
        await EnsureAsync(await AuthenticatedClient.PostAsJsonAsync("/api/v1/profile", new JsonObject
        {
            ["defaultProfile"] = "Default",
            ["startDate"] = _start.AddDays(-2).ToString("O"),
            ["store"] = new JsonObject
            {
                ["Default"] = new JsonObject
                {
                    ["dia"] = 4, ["units"] = "mg/dl", ["timezone"] = "UTC", ["basal"] = Block(basal), ["carbratio"] = Block(10),
                    ["sens"] = Block(50), ["target_low"] = Block(80), ["target_high"] = Block(120),
                },
            },
        }));
    }

    private static async Task EnsureAsync(HttpResponseMessage response) =>
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());

    private string Window => $"?startDate={_start.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}&endDate={_start.UtcDateTime.AddHours(2):yyyy-MM-ddTHH:mm:ssZ}";

    private async Task<(double Basal, double Bolus)> SplitAsync(HttpClient client)
    {
        var statistics = await client.GetFromJsonAsync<JsonObject>("/api/v4/statistics/insulin-delivery-stats" + Window);
        return ((double)statistics!["totalBasal"]!, (double)statistics["totalBolus"]!);
    }

    private async Task<(double Basal, double Bolus)> DailySplitAsync(HttpClient client)
    {
        var statistics = await client.GetFromJsonAsync<JsonObject>("/api/v4/statistics/daily-basal-bolus-ratios" + Window);
        var days = statistics!["dailyData"]!.AsArray();
        return (Math.Round(days.Sum(d => (double)d!["basal"]!) * 100) / 100, Math.Round(days.Sum(d => (double)d!["bolus"]!) * 100) / 100);
    }

    /// <summary>The units of the whole window. The endpoint averages over the days with data, two when the window crosses midnight.</summary>
    private async Task<(double Basal, double Bolus)> HourlySplitAsync(HttpClient client)
    {
        var statistics = await client.GetFromJsonAsync<JsonObject>("/api/v4/statistics/hourly-insulin-delivery" + Window);
        var hours = statistics!["hours"]!.AsArray();
        var days = (int)statistics["daysWithData"]!;
        double Units(string part) => Math.Round(hours.Sum(h => (double)h![part]!) * days, 1);
        return (Units("basal"), Units("manualBolus"));
    }

    private async Task<double> BasalAnalysisAsync(HttpClient client) =>
        (double)(await client.GetFromJsonAsync<JsonObject>("/api/v4/statistics/basal-analysis" + Window))!["stats"]!["totalDelivered"]!;

    /// <summary>The rates of the extended bolus that the chart draws apart from the basal.</summary>
    private async Task<List<double?>> ChartBolusRatesAsync(HttpClient client)
    {
        var from = _start.ToUnixTimeMilliseconds();
        var series = await client.GetFromJsonAsync<JsonObject>(
            $"/api/v4/chartdata/basal-series?startTime={from}&endTime={from + 2 * 3_600_000 - 1}");
        return [.. series!["points"]!.AsArray().Select(p => (double?)p!["extendedBolusRate"]).Where(r => r is not null).Distinct()];
    }

    private async Task<List<JsonObject>> ReadAllAsync(string[] urls)
    {
        var read = new List<JsonObject>();
        foreach (var url in urls)
        {
            var body = JsonNode.Parse(await AuthenticatedClient.GetStringAsync(url))!;
            read.Add((body as JsonArray ?? body["result"]!.AsArray()).Should().ContainSingle(url).Subject!.AsObject());
        }

        return read;
    }

    private async Task<HttpClient> CreateShareClientAsync()
    {
        using var owner = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
        var link = await (await owner.PostAsync("/api/v4/share/rotate", null))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ShareLinkDto>();
        await EnsureAsync(await owner.PutAsJsonAsync(
            "/api/v4/share/scopes", new { scopes = new[] { Scope.GlucoseRead, Scope.TreatmentsRead, Scope.ReportsRead } }));
        await EnsureAsync(await owner.PutAsJsonAsync("/api/v4/share/full-history", new { fullHistory = true }));
        var client = Fixture.CreateApexClient();
        client.DefaultRequestHeaders.Host = new Uri(link!.Url!).Authority;
        return client;
    }

    private void ClearCaches() =>
        ((Microsoft.Extensions.Caching.Memory.MemoryCache)Fixture.Services
            .GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>()).Clear();

    private async Task<TenantContext> OtherTenantAsync()
    {
        var slug = "rate-" + Guid.NewGuid().ToString("N")[..8];
        return new TenantContext(await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Rate"), slug, "Rate", true, false);
    }

    /// <summary>Runs the job as of a time when every upload so far has settled, and answers the cursor it left.</summary>
    private async Task<JobCursor> RunJobAsync(
        JobCursor? cursor = null, DateTimeOffset? startedAt = null, OverridingServices.Builder? services = null)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, Main, JobScheduler.AuditEndpointOf(AapsScheduledRateJob.JobName));
        var started = startedAt ?? DateTimeOffset.UtcNow + Settled;
        var outcome = await new AapsScheduledRateJob(NullLogger<AapsScheduledRateJob>.Instance).RunAsync(
            new JobRun(Main, cursor, 0, services?.On(scope.ServiceProvider) ?? scope.ServiceProvider, started), default);
        var left = outcome.Should().BeOfType<JobOutcome.Resumed>().Subject.Cursor!;
        // The settled time is ahead of the clock here, and a later run has to see what is written after this one
        return startedAt is null ? new JobCursor(At: DateTimeOffset.UtcNow) : left;
    }

    private async Task<(int Runs, int Announced)> RunBackfillAsync(TenantContext tenant)
    {
        var changes = new RecordingRecordChanges();
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(AapsScheduledRateBackfillJob.JobName));
        var services = new OverridingServices.Builder().With<IRecordChangePublisher>(changes).On(scope.ServiceProvider);
        var job = new AapsScheduledRateBackfillJob(NullLogger<AapsScheduledRateBackfillJob>.Instance, pageSize: 2, pagesPerRun: 1);
        JobCursor? cursor = null;
        for (var runs = 1; ; runs++)
        {
            var outcome = await job.RunAsync(new JobRun(tenant, cursor, 0, services, DateTimeOffset.UtcNow + Settled), default);
            if (outcome == JobOutcome.Done)
                return (runs, changes.Batches.Count());
            cursor = outcome.Should().BeOfType<JobOutcome.Resumed>().Subject.Cursor;
        }
    }

    /// <summary>
    /// Rows as an older version stored them: one status of AAPS at <paramref name="rate"/> and one of another uploader
    /// hours after, then two phones a minute apart at 3 and 4 U/h, and temp basals of every kind, each named by its
    /// legacy id.
    /// </summary>
    private async Task SeedHistoryAsync(Guid tenant, double rate)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(tenant);
        await conn.ExecuteAsync($$"""
            INSERT INTO pump_snapshots (id, tenant_id, timestamp, device, additional_properties, sys_created_at, sys_updated_at)
            VALUES
              ('{{Guid.CreateVersion7()}}', '{{tenant}}', '{{_start:O}}', '{{Phone}}',
               '{"BaseBasalRate": {{rate}}, "ActiveProfile": "Day@@@@@1",
                 "uploaded:pump": {"status": {"timestamp": "{{_start.AddMinutes(-2):O}}"} } }', '{{_start:O}}', '{{_start:O}}'),
              ('{{Guid.CreateVersion7()}}', '{{tenant}}', '{{_start.AddHours(2):O}}', 'loop://phone', NULL, '{{_start:O}}', '{{_start:O}}'),
              ('{{Guid.CreateVersion7()}}', '{{tenant}}', '{{_start.AddHours(3):O}}', '{{Phone}}',
               '{"BaseBasalRate": 3, "ActiveProfile": "Day@@@@@1"}', '{{_start:O}}', '{{_start:O}}'),
              ('{{Guid.CreateVersion7()}}', '{{tenant}}', '{{_start.AddMinutes(181):O}}', 'openaps://second',
               '{"BaseBasalRate": 4, "ActiveProfile": "Day@@@@@1"}', '{{_start:O}}', '{{_start:O}}');
            """);
        (string Name, int Minute, string Origin, string? App, string Device, string Scheduled, string Percent, string Deleted)[] temps =
        [
            ("aaps", 0, "Algorithm", "AAPS", Phone, "NULL", "NULL", "NULL"),
            ("aaps-v1", -5, "Algorithm", null, "openaps://AndroidAPS", "NULL", "NULL", "NULL"),
            ("extended", 5, "ExtendedBolus", "AAPS", Phone, "NULL", "NULL", "NULL"),
            ("far", 6, "Algorithm", "AAPS", Phone, "NULL", "NULL", "NULL"),
            ("stored", 1, "Algorithm", "AAPS", Phone, "9", "NULL", "NULL"),
            ("percent", 1, "Algorithm", "AAPS", Phone, "NULL", "-50", "NULL"),
            ("suspended", 1, "Suspended", "AAPS", Phone, "NULL", "NULL", "NULL"),
            ("scheduled", 1, "Scheduled", "AAPS", Phone, "NULL", "NULL", "NULL"),
            ("other-app", 1, "Algorithm", "Trio", "Trio", "NULL", "NULL", "NULL"),
            ("deleted", 1, "Algorithm", "AAPS", Phone, "NULL", "NULL", "now()"),
            ("second-phone", 180, "Algorithm", "AAPS", "openaps://second", "NULL", "NULL", "NULL"),
            ("two-phones", 180, "Algorithm", null, "openaps://AndroidAPS", "NULL", "NULL", "NULL"),
        ];
        foreach (var t in temps)
        {
            await conn.ExecuteAsync($"""
                INSERT INTO temp_basals (id, tenant_id, start_timestamp, end_timestamp, rate, scheduled_rate, percent, origin, app, device,
                                         legacy_id, deleted_at, sys_created_at, sys_updated_at)
                VALUES ('{Guid.CreateVersion7()}', '{tenant}', '{_start.AddMinutes(t.Minute):O}', '{_start.AddMinutes(t.Minute + 30):O}', 2,
                        {t.Scheduled}, {t.Percent}, '{t.Origin}', {(t.App is null ? "NULL" : $"'{t.App}'")}, '{t.Device}', '{t.Name}',
                        {t.Deleted}, '{_start:O}', '{_start:O}')
                """);
        }
    }

    private async Task<Dictionary<string, double?>> SeededRatesAsync(Guid tenant) =>
        (await QueryAsync(tenant, "SELECT legacy_id, scheduled_rate FROM temp_basals WHERE tenant_id = @tenant",
            r => (r.GetString(0), r.IsDBNull(1) ? (double?)null : r.GetDouble(1)))).ToDictionary(r => r.Item1, r => r.Item2);

    private Task<List<double?>> ScheduledRatesAsync(TenantContext tenant) =>
        QueryAsync(tenant.TenantId, "SELECT scheduled_rate FROM temp_basals WHERE tenant_id = @tenant AND deleted_at IS NULL",
            r => r.IsDBNull(0) ? (double?)null : r.GetDouble(0));

    private Task<List<(double? Rate, string? Profile, DateTime? Contact)>> ReportsAsync(Guid tenant) =>
        QueryAsync(tenant,
            "SELECT scheduled_basal_rate, active_profile_name, last_pump_contact_at FROM pump_snapshots WHERE tenant_id = @tenant ORDER BY timestamp",
            r => (r.IsDBNull(0) ? (double?)null : r.GetDouble(0), r.IsDBNull(1) ? null : r.GetString(1),
                r.IsDBNull(2) ? (DateTime?)null : r.GetDateTime(2)));

    private Task<List<DateTime>> WriteTimesAsync(Guid tenant) =>
        QueryAsync(tenant,
            "SELECT sys_updated_at FROM temp_basals WHERE tenant_id = @tenant UNION ALL SELECT sys_updated_at FROM pump_snapshots WHERE tenant_id = @tenant", r => r.GetDateTime(0));

    private async Task ForgetReportsAsync(Guid tenant)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(tenant);
        await conn.ExecuteAsync("UPDATE pump_snapshots SET scheduled_basal_rate = NULL, active_profile_name = NULL, last_pump_contact_at = NULL WHERE tenant_id = @tenant", ("tenant", tenant));
    }

    private async Task<List<T>> QueryAsync<T>(Guid tenant, string sql, Func<Npgsql.NpgsqlDataReader, T> read)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(tenant);
        return await conn.QueryAsync(sql, read, ("tenant", tenant));
    }
}
