using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Analytics;

/// <summary>
/// The basal, the loop and the insulin and carbs on board of <c>GET /api/v4/summary</c> for a token without
/// therapy or device access, a history-clamped member, a guest link and a public share, on PostgreSQL. The schedule of the
/// profile is 1 U/h. A clock face shows the same basal.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class SummaryReaderIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : LoopAnalysisIntegrationTestBase(fixture, output)
{
    private const string Summary = "/api/v4/summary";

    [Fact]
    public async Task A_treatments_token_reads_the_pumps_basal_and_neither_the_schedule_nor_the_loop()
    {
        var now = DateTime.UtcNow;
        await SeedProfileAsync("UTC");
        await SeedAsync(Temp(now.AddMinutes(-10), now.AddMinutes(20), 2.5), Cycle(now.AddMinutes(-2)));
        using var reader = await CreateTokenClientAsync(Scope.GlucoseRead, Scope.TreatmentsRead);

        var body = await GetOkAsync(reader, Summary);

        using var _ = new AssertionScope();
        var basal = body.GetProperty("basal");
        basal.GetProperty("rate").GetDouble().Should().Be(2.5);
        Absent(basal, "scheduledRate").Should().BeTrue();
        Absent(basal, "profileName").Should().BeTrue();
        Absent(body, "loop").Should().BeTrue();
    }

    [Fact]
    public async Task A_treatments_token_with_no_pump_records_has_no_basal_rather_than_the_schedules()
    {
        await SeedProfileAsync("UTC");
        await SeedAsync(Cycle(DateTime.UtcNow.AddMinutes(-2)));
        using var reader = await CreateTokenClientAsync(Scope.GlucoseRead, Scope.TreatmentsRead);

        Absent(await GetOkAsync(reader, Summary), "basal").Should().BeTrue();
    }

    [Fact]
    public async Task A_devices_token_reads_the_loop_and_nothing_of_the_other_categories()
    {
        var now = DateTime.UtcNow;
        await SeedProfileAsync("UTC");
        await SeedGlucoseAsync(now.AddMinutes(-1));
        await SeedAsync(Temp(now.AddMinutes(-10), now.AddMinutes(20), 2.5), Enacting(now.AddMinutes(-2)));
        using var reader = await CreateTokenClientAsync(Scope.DevicesRead);

        var body = await GetOkAsync(reader, $"{Summary}?hours=1&includePredictions=true");

        using var _ = new AssertionScope();
        ShouldHoldOnlyTheLoop(body);
        body.GetProperty("loop").GetProperty("enacted").GetProperty("rate").GetDouble().Should().Be(2.5);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_the_devices_a_token_and_a_guest_read_the_reported_figures_and_not_the_uploaders_name(bool guest)
    {
        await SeedProfileAsync("UTC");
        await SeedAsync(Enacting(DateTime.UtcNow.AddMinutes(-2)));
        using var reader = guest
            ? await CreateGuestClientAsync(true, Scope.TreatmentsRead)
            : await CreateTokenClientAsync(Scope.TreatmentsRead);

        var owner = await GetOkAsync(AuthenticatedClient, Summary);
        var body = await GetOkAsync(reader, Summary);

        using var _ = new AssertionScope();
        foreach (var figure in new[] { "iob", "cob" })
        {
            var detail = body.GetProperty($"{figure}Detail");
            var owners = owner.GetProperty($"{figure}Detail");
            owners.GetProperty("device").GetString().Should().Be(UploaderDevice);
            body.GetProperty(figure).GetDouble().Should().Be(owner.GetProperty(figure).GetDouble());
            detail.GetProperty("source").GetString().Should().Be("Algorithm");
            detail.GetProperty("algorithm").GetString().Should().Be(owners.GetProperty("algorithm").GetString());
            Absent(detail, "device").Should().BeTrue();
        }

        Absent(body, "current").Should().BeTrue();
        Absent(body, "loop").Should().BeTrue();
        body.GetRawText().Should().NotContain(UploaderDevice);
    }

    [Fact]
    public async Task A_guest_of_every_category_reads_each_of_them_and_no_trackers()
    {
        var now = DateTime.UtcNow;
        await SeedProfileAsync("UTC");
        await SeedGlucoseAsync(now.AddMinutes(-1));
        await SeedAsync(Temp(now.AddMinutes(-10), now.AddMinutes(20), 2.5), Enacting(now.AddMinutes(-2)));
        using var guest = await CreateGuestClientAsync(
            true, Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead, Scope.TherapyRead, Scope.AlertsRead);

        var body = await GetOkAsync(guest, Summary);

        using var _ = new AssertionScope();
        body.GetProperty("current").GetProperty("sgv").GetDouble().Should().Be(120);
        body.GetProperty("iob").GetDouble().Should().Be(1.25);
        body.GetProperty("iobDetail").GetProperty("device").GetString().Should().Be(UploaderDevice);
        body.GetProperty("basal").GetProperty("rate").GetDouble().Should().Be(2.5);
        body.GetProperty("basal").GetProperty("scheduledRate").GetDouble().Should().Be(1.0);
        body.GetProperty("loop").GetProperty("enacted").GetProperty("bolusVolume").GetDouble().Should().Be(0.3);
        body.GetProperty("trackers").GetArrayLength().Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_guest_reads_past_the_last_24_hours_only_without_the_limit(bool fullHistory)
    {
        var now = DateTime.UtcNow;
        await SeedProfileAsync("UTC");
        await SeedGlucoseAsync(now.AddMinutes(-1), now.AddMinutes(-6), now.AddHours(-30));
        await SeedAsync(Temp(now.AddHours(-25), now.AddHours(1), 2.5), Cycle(now.AddMinutes(-2)));
        using var guest = await CreateGuestClientAsync(
            fullHistory, Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead);

        var body = await GetOkAsync(guest, $"{Summary}?hours=48");

        using var _ = new AssertionScope();
        body.GetProperty("current").GetProperty("sgv").GetDouble().Should().Be(120);
        body.GetProperty("history").GetArrayLength().Should().Be(fullHistory ? 2 : 1);
        body.GetProperty("iob").GetDouble().Should().Be(1.25);
        Absent(body, "basal").Should().Be(!fullHistory);
    }

    [Fact]
    public async Task A_share_of_every_category_reads_the_owners_values_and_no_names_trackers_alarm_or_predictions()
    {
        var now = DateTime.UtcNow;
        await SeedProfileAsync("UTC");
        await SeedGlucoseAsync(now.AddMinutes(-1), now.AddMinutes(-6));
        await SeedAsync(Temp(now.AddMinutes(-10), now.AddMinutes(20), 2.5), Enacting(now.AddMinutes(-2)));
        using var share = await CreateShareClientAsync(
            true, Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead, Scope.AlertsRead);

        var owner = await GetOkAsync(AuthenticatedClient, $"{Summary}?hours=1&includePredictions=true");
        var body = await GetOkAsync(share, $"{Summary}?hours=1&includePredictions=true");

        using var _ = new AssertionScope();
        body.GetProperty("current").GetProperty("sgv").GetDouble().Should().Be(120);
        body.GetProperty("history").GetArrayLength().Should().Be(1);
        Absent(body, "thresholds").Should().BeFalse();
        foreach (var figure in new[] { "iob", "cob" })
        {
            body.GetProperty($"{figure}Known").GetBoolean().Should().BeTrue();
            body.GetProperty(figure).GetDouble().Should().Be(owner.GetProperty(figure).GetDouble());
            Absent(body.GetProperty($"{figure}Detail"), "device").Should().BeTrue();
        }

        var basal = body.GetProperty("basal");
        basal.GetProperty("rate").GetDouble().Should().Be(owner.GetProperty("basal").GetProperty("rate").GetDouble());
        Absent(basal, "scheduledRate").Should().BeTrue();
        Absent(basal, "profileName").Should().BeTrue();

        var loop = body.GetProperty("loop");
        loop.GetProperty("cycleMills").GetInt64().Should().Be(owner.GetProperty("loop").GetProperty("cycleMills").GetInt64());
        loop.GetProperty("eventualBg").GetDouble().Should().Be(110);
        loop.GetProperty("iob").GetDouble().Should().Be(1.25);
        loop.GetProperty("enacted").GetProperty("bolusVolume").GetDouble().Should().Be(0.3);
        Absent(loop, "dataSource").Should().BeTrue();

        body.GetProperty("trackers").GetArrayLength().Should().Be(0);
        Absent(body, "alarm").Should().BeTrue();
        Absent(owner, "predictions").Should().BeFalse();
        Absent(body, "predictions").Should().BeTrue();
        body.GetRawText().Should().NotContain(UploaderDevice).And.NotContain("\"Default\"");
    }

    [Theory]
    [InlineData(Scope.GlucoseRead)]
    [InlineData(Scope.TreatmentsRead)]
    [InlineData(Scope.DevicesRead)]
    public async Task A_share_without_a_category_reads_nothing_of_it(string missing)
    {
        var now = DateTime.UtcNow;
        await SeedProfileAsync("UTC");
        await SeedGlucoseAsync(now.AddMinutes(-1));
        await SeedAsync(Temp(now.AddMinutes(-10), now.AddMinutes(20), 2.5), Enacting(now.AddMinutes(-2)));
        string[] categories = [Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead];
        using var share = await CreateShareClientAsync(true, [.. categories.Where(c => c != missing)]);

        var body = await GetOkAsync(share, Summary);

        var glucose = missing != Scope.GlucoseRead;
        var treatments = missing != Scope.TreatmentsRead;
        var devices = missing != Scope.DevicesRead;
        using var _ = new AssertionScope();
        Absent(body, "current").Should().Be(!glucose);
        Absent(body, "thresholds").Should().Be(!glucose);
        Absent(body, "basal").Should().Be(!treatments);
        body.GetProperty("iobKnown").GetBoolean().Should().Be(treatments && devices);
        body.GetProperty("cobKnown").GetBoolean().Should().Be(treatments && devices);
        Absent(body, "iobDetail").Should().Be(!(treatments && devices));
        Absent(body, "loop").Should().Be(!devices);
        if (devices)
        {
            var loop = body.GetProperty("loop");
            Absent(loop, "eventualBg").Should().Be(!glucose);
            Absent(loop, "iob").Should().Be(!treatments);
            Absent(loop, "cob").Should().Be(!treatments);
            Absent(loop.GetProperty("enacted"), "bolusVolume").Should().Be(!treatments);
        }
    }

    [Fact]
    public async Task A_share_of_devices_alone_reads_the_loop_and_nothing_of_the_other_categories()
    {
        var now = DateTime.UtcNow;
        await SeedProfileAsync("UTC");
        await SeedGlucoseAsync(now.AddMinutes(-1));
        await SeedAsync(Temp(now.AddMinutes(-10), now.AddMinutes(20), 2.5), Enacting(now.AddMinutes(-2)));
        using var share = await CreateShareClientAsync(true, Scope.DevicesRead);

        var body = await GetOkAsync(share, $"{Summary}?hours=1&includePredictions=true");

        using var _ = new AssertionScope();
        ShouldHoldOnlyTheLoop(body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_share_reads_past_the_last_24_hours_only_with_full_history(bool fullHistory)
    {
        var now = DateTime.UtcNow;
        await SeedProfileAsync("UTC");
        await SeedGlucoseAsync(now.AddMinutes(-1), now.AddMinutes(-6), now.AddHours(-30));
        await SeedAsync(Temp(now.AddHours(-25), now.AddHours(1), 2.5), Cycle(now.AddMinutes(-2)));
        using var share = await CreateShareClientAsync(
            fullHistory, Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead);

        var body = await GetOkAsync(share, $"{Summary}?hours=48");

        using var _ = new AssertionScope();
        body.GetProperty("current").GetProperty("sgv").GetDouble().Should().Be(120);
        body.GetProperty("history").GetArrayLength().Should().Be(fullHistory ? 2 : 1);
        body.GetProperty("iob").GetDouble().Should().Be(1.25);
        Absent(body, "basal").Should().Be(!fullHistory);
    }

    /// <summary>
    /// With no offset the second app's readings are copies of the first's; with one they are a stream of their own.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public async Task Two_apps_that_upload_one_sensor_neither_shorten_the_history_nor_repeat_a_reading(double offset)
    {
        var newest = DateTime.UtcNow.AddMinutes(-1);
        newest = newest.AddTicks(-(newest.Ticks % TimeSpan.TicksPerSecond));
        var times = Enumerable.Range(0, 170).Select(i => newest.AddMinutes(-i)).ToList();
        using (var scope = TenantScope())
        {
            var readings = scope.ServiceProvider.GetRequiredService<ISensorGlucoseRepository>();
            foreach (var (source, mgdl) in new[] { ("a-first-app", 120.0), ("b-second-app", 120.0 + offset) })
            {
                await readings.BulkCreateAsync(
                    [.. times.Select(at => new SensorGlucose { Timestamp = at, Mgdl = mgdl, DataSource = source, Device = "sensor" })],
                    WriteOrigin.Backfill);
            }
        }

        var body = await GetOkAsync(AuthenticatedClient, $"{Summary}?hours=3");

        using var _ = new AssertionScope();
        body.GetProperty("current").GetProperty("mills").GetInt64().Should().Be(MillsOf(newest));
        body.GetProperty("history").EnumerateArray().Select(r => r.GetProperty("mills").GetInt64())
            .Should().Equal(times.Skip(1).Reverse().Select(MillsOf));
    }

    [Fact]
    public async Task Under_a_suspension_a_share_reads_the_owners_rate_of_a_temp_basal_record()
    {
        var now = DateTime.UtcNow;
        await SeedProfileAsync("UTC");
        await SeedAsync(Temp(now.AddMinutes(-30), now.AddMinutes(20), 2.5), Suspension(now.AddMinutes(-10)));

        var (owner, share) = await BasalsAsync();

        using var _ = new AssertionScope();
        owner!.Value.GetProperty("rate").GetDouble().Should().Be(2.5);
        share!.Value.GetProperty("rate").GetDouble().Should().Be(2.5);
    }

    [Fact]
    public async Task Under_a_suspension_a_share_reads_no_rate_of_the_temp_the_loop_enacted()
    {
        var now = DateTime.UtcNow;
        await SeedProfileAsync("UTC");
        await SeedAsync(Enacting(now.AddMinutes(-15)), Suspension(now.AddMinutes(-10)));

        var (owner, share) = await BasalsAsync();

        using var _ = new AssertionScope();
        owner!.Value.GetProperty("rate").GetDouble().Should().Be(0);
        share.Should().BeNull();
    }

    [Fact]
    public async Task Where_two_sources_overlap_a_share_reads_the_owners_rate()
    {
        var now = DateTime.UtcNow;
        await SeedProfileAsync("UTC");
        var mirror = Temp(now.AddMinutes(-35), now.AddMinutes(20), 0.4);
        mirror.Device = "mirror";
        await SeedAsync(
            Temp(now.AddMinutes(-60), now.AddMinutes(-30), 1.5), Temp(now.AddMinutes(-30), now.AddMinutes(20), 2.5), mirror,
            Suspension(now.AddMinutes(-10)));

        var (owner, share) = await BasalsAsync();

        share!.Value.GetProperty("rate").GetDouble().Should().Be(owner!.Value.GetProperty("rate").GetDouble());
    }

    [Fact]
    public async Task Without_a_device_total_a_shares_iob_and_cob_are_unknown_not_zero()
    {
        var now = DateTime.UtcNow;
        await SeedProfileAsync("UTC");
        await SeedAsync(Temp(now.AddMinutes(-30), now.AddMinutes(20), 2.5));
        using var share = await CreateShareClientAsync(true, Scope.TreatmentsRead, Scope.DevicesRead);

        var body = await GetOkAsync(share, Summary);

        using var _ = new AssertionScope();
        body.GetProperty("iobKnown").GetBoolean().Should().BeFalse();
        body.GetProperty("cobKnown").GetBoolean().Should().BeFalse();
        Absent(body, "iobDetail").Should().BeTrue();
        Absent(body, "cobDetail").Should().BeTrue();
        Absent(body, "iobMissingSettings").Should().BeTrue();
        Absent(body, "cobMissingSettings").Should().BeTrue();
        body.GetProperty("basal").GetProperty("rate").GetDouble().Should().Be(2.5);
    }

    [Fact]
    public async Task A_share_reads_that_the_loop_failed_and_not_the_reason_it_gave()
    {
        const string reason = "a reason in free text";
        var failed = Cycle(DateTime.UtcNow.AddMinutes(-2));
        failed.AidAlgorithm = "Loop";
        failed.LoopJson = JsonSerializer.Serialize(new { failureReason = reason });
        await SeedAsync(failed);
        using var share = await CreateShareClientAsync(true, Scope.DevicesRead);

        var owner = await GetOkAsync(AuthenticatedClient, Summary);
        var body = await GetOkAsync(share, Summary);

        using var _ = new AssertionScope();
        owner.GetProperty("loop").GetProperty("failureReason").GetString().Should().Be(reason);
        Absent(body.GetProperty("loop"), "failure").Should().BeFalse();
        body.GetRawText().Should().NotContain(reason);
    }

    [Fact]
    public async Task A_share_of_alerts_alone_is_refused()
    {
        using var share = await CreateShareClientAsync(true, Scope.AlertsRead);

        (await share.GetAsync(Summary)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Without_a_credential_the_tenant_host_and_the_apex_refuse()
    {
        using var tenant = Fixture.CreateHttpClient("nocturne-api");
        using var apex = Fixture.CreateApexClient();

        (await tenant.GetAsync(Summary)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await apex.GetAsync(Summary)).StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_share_host_refuses_an_unknown_token_and_a_revoked_one()
    {
        using var share = await CreateShareClientAsync();
        (await share.GetAsync(Summary)).StatusCode.Should().Be(HttpStatusCode.OK);

        var host = share.DefaultRequestHeaders.Host!;
        using var unknown = Fixture.CreateApexClient();
        unknown.DefaultRequestHeaders.Host = new string('0', host.IndexOf('.')) + host[host.IndexOf('.')..];
        (await unknown.GetAsync(Summary)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var owner = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
        (await owner.DeleteAsync("/api/v4/share")).EnsureSuccessStatusCode();
        (await share.GetAsync(Summary)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_clamped_member_reads_the_basal_the_loop_and_the_device_totals_in_its_window()
    {
        var now = DateTime.UtcNow;
        await SeedProfileAsync("UTC");
        await SeedAsync(Temp(now.AddMinutes(-10), now.AddMinutes(20), 2.5), Cycle(now.AddMinutes(-2)));
        using var clamped = await CreateHistoryClampedClientAsync();

        var body = await GetOkAsync(clamped, Summary);

        using var _ = new AssertionScope();
        var basal = body.GetProperty("basal");
        basal.GetProperty("rate").GetDouble().Should().Be(2.5);
        basal.GetProperty("scheduledRate").GetDouble().Should().Be(1.0);
        body.GetProperty("loop").GetProperty("iob").GetDouble().Should().Be(1.25);
        body.GetProperty("iob").GetDouble().Should().Be(1.25);
        Absent(body, "iobDetail").Should().BeFalse();
        Absent(body, "cobDetail").Should().BeFalse();
    }

    [Fact]
    public async Task A_clamped_member_is_not_served_a_temp_basal_that_began_before_its_window()
    {
        var now = DateTime.UtcNow;
        await SeedProfileAsync("UTC");
        await SeedAsync(Temp(now.AddHours(-25), now.AddHours(1), 2.5), Cycle(now.AddMinutes(-2)));
        using var clamped = await CreateHistoryClampedClientAsync();

        var basal = (await GetOkAsync(clamped, Summary)).GetProperty("basal");

        basal.GetProperty("rate").GetDouble().Should().Be(1.0);
        Absent(basal, "startMills").Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_clock_shows_a_suspension_of_twenty_hours_and_not_the_schedule(bool clampedOwner)
    {
        await SeedProfileAsync("UTC");
        await SeedAsync(Suspension(DateTime.UtcNow.AddHours(-20)));

        (await ClockAsync(clampedOwner)).GetProperty("basal").GetProperty("rate").GetDouble().Should().Be(0);
        BasalOf(await GetOkAsync(AuthenticatedClient, Summary))!.Value.GetProperty("rate").GetDouble().Should().Be(0);
    }

    [Theory]
    [InlineData(false, 2.5)]
    [InlineData(true, 1.0)]
    public async Task A_clock_reads_no_more_history_than_its_owner(bool clampedOwner, double rate)
    {
        var now = DateTime.UtcNow;
        await SeedProfileAsync("UTC");
        await SeedAsync(Temp(now.AddHours(-25), now.AddHours(1), 2.5));

        (await ClockAsync(clampedOwner)).GetProperty("basal").GetProperty("rate").GetDouble().Should().Be(rate);
    }

    [Fact]
    public async Task A_temp_basal_that_ended_with_no_schedule_after_it_is_unknown_on_a_clock()
    {
        var now = DateTime.UtcNow;
        await SeedAsync(Temp(now.AddHours(-2), now.AddHours(-1), 2.5));

        Absent(await ClockAsync(clampedOwner: false), "basal").Should().BeTrue();
        BasalOf(await GetOkAsync(AuthenticatedClient, Summary)).Should().BeNull();
    }

    /// <summary>What anyone with the link reads of a new clock face that shows the basal.</summary>
    private async Task<JsonElement> ClockAsync(bool clampedOwner)
    {
        await using var conn = await OpenPostgresAsync();
        var (ownerId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            conn, Fixture.TenantId, "Clock Owner", [Scope.GlucoseRead, Scope.TreatmentsRead, Scope.SharingManage]);
        await conn.ExecuteAsync(
            "UPDATE tenant_members SET limit_to_24_hours = @clamped WHERE subject_id = @subject",
            ("clamped", clampedOwner), ("subject", ownerId));
        using var owner = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, ownerId));
        var created = await owner.PostAsJsonAsync("/api/v4/clockfaces", new
        {
            name = "Kitchen",
            config = new { rows = new[] { new { elements = new[] { new { type = "basal" } } } } },
        });
        var body = await created.Content.ReadAsStringAsync();
        created.StatusCode.Should().Be(HttpStatusCode.Created, body);
        var id = JsonSerializer.Deserialize<JsonElement>(body).GetProperty("id").GetGuid();

        using var viewer = Fixture.CreateHttpClient(new HttpClientHandler());
        return await GetOkAsync(viewer, $"/api/v4/clockfaces/{id}/data");
    }

    [Fact]
    public async Task A_firing_alert_reaches_a_reader_of_alerts_and_neither_a_share_nor_another_token()
    {
        await SeedFiringAsync(DateTime.UtcNow.AddMinutes(-5));
        using var reader = await CreateTokenClientAsync(Scope.AlertsRead);
        using var without = await CreateTokenClientAsync(Scope.GlucoseRead);
        using var share = await CreateShareClientAsync(true, Scope.GlucoseRead, Scope.AlertsRead);

        var served = await GetOkAsync(reader, Summary);

        using var _ = new AssertionScope();
        served.GetProperty("alarmKnown").GetBoolean().Should().BeTrue();
        served.GetProperty("alarm").GetProperty("message").GetString().Should().Be(FiringRule);
        served.GetProperty("alarm").GetProperty("level").GetInt32().Should().Be(1);
        served.GetProperty("alarm").GetProperty("isSilenced").GetBoolean().Should().BeFalse();
        foreach (var body in new[] { await GetOkAsync(without, Summary), await GetOkAsync(share, Summary) })
        {
            Absent(body, "alarm").Should().BeTrue();
            body.GetProperty("alarmKnown").GetBoolean().Should().BeFalse();
        }
    }

    [Fact]
    public async Task An_alert_open_for_longer_than_24_hours_reaches_a_clamped_guest()
    {
        await SeedFiringAsync(DateTime.UtcNow.AddHours(-30));
        using var guest = await CreateGuestClientAsync(false, Scope.GlucoseRead, Scope.AlertsRead);

        (await GetOkAsync(guest, Summary)).GetProperty("alarm").GetProperty("message").GetString().Should().Be(FiringRule);
    }

    [Fact]
    public async Task A_members_mute_silences_the_alarm_for_that_member_alone()
    {
        var excursionId = await SeedFiringAsync(DateTime.UtcNow.AddMinutes(-5));
        await SeedAsync(new AlertExcursionMuteEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = Fixture.OwnerSubjectId,
            AlertExcursionId = excursionId,
        });
        using var owner = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
        using var other = await CreateTokenClientAsync(Scope.AlertsRead);

        var muted = await GetOkAsync(owner, Summary);
        var sounding = await GetOkAsync(other, Summary);

        using var _ = new AssertionScope();
        muted.GetProperty("alarm").GetProperty("isSilenced").GetBoolean().Should().BeTrue();
        sounding.GetProperty("alarm").GetProperty("isSilenced").GetBoolean().Should().BeFalse();
    }

    private const string FiringRule = "Evening high";

    private async Task<Guid> SeedFiringAsync(DateTime startedAt)
    {
        var rule = await AuthTestHelpers.SeedAlertRuleAsync(Fixture, Fixture.TenantId, FiringRule);
        var (excursionId, _) = await AuthTestHelpers.SeedAlertExcursionAsync(Fixture, Fixture.TenantId, rule);
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        await conn.ExecuteAsync(
            "UPDATE alert_excursions SET started_at = @at WHERE id = @id", ("at", startedAt), ("id", excursionId));
        return excursionId;
    }

    private const string UploaderDevice = "an-uploaders-phone";

    /// <summary>The basal the owner and a share of treatments and devices are served, each null when unknown.</summary>
    private async Task<(JsonElement? Owner, JsonElement? Share)> BasalsAsync()
    {
        using var share = await CreateShareClientAsync(true, Scope.TreatmentsRead, Scope.DevicesRead);
        return (BasalOf(await GetOkAsync(AuthenticatedClient, Summary)), BasalOf(await GetOkAsync(share, Summary)));
    }

    private static JsonElement? BasalOf(JsonElement body) => Absent(body, "basal") ? null : body.GetProperty("basal");

    private static void ShouldHoldOnlyTheLoop(JsonElement body)
    {
        var loop = body.GetProperty("loop");
        loop.GetProperty("cycleMills").GetInt64().Should().BePositive();
        foreach (var other in new[] { "iob", "cob", "eventualBg" })
            Absent(loop, other).Should().BeTrue(other);
        Absent(loop.GetProperty("enacted"), "bolusVolume").Should().BeTrue("the automatic bolus is a treatment");
        foreach (var other in new[]
                 {
                     "current", "thresholds", "iobDetail", "cobDetail", "iobMissingSettings", "cobMissingSettings", "basal", "basalInjection",
                     "alarm", "predictions",
                 })
        {
            Absent(body, other).Should().BeTrue(other);
        }

        body.GetProperty("history").GetArrayLength().Should().Be(0);
        body.GetProperty("trackers").GetArrayLength().Should().Be(0);
        body.GetProperty("iobKnown").GetBoolean().Should().BeFalse();
        body.GetProperty("cobKnown").GetBoolean().Should().BeFalse();
    }

    private static long MillsOf(DateTime at) => new DateTimeOffset(at).ToUnixTimeMilliseconds();

    private async Task SeedGlucoseAsync(params DateTime[] times) =>
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/entries", times.Select(at => new
        {
            type = "sgv",
            sgv = 120,
            direction = "Flat",
            date = new DateTimeOffset(at).ToUnixTimeMilliseconds(),
        }))).EnsureSuccessStatusCode();

    /// <summary>A cycle that enacted 2.5 U/h for 30 minutes and an automatic bolus, with a prediction.</summary>
    private static ApsSnapshotEntity Enacting(DateTime at)
    {
        var cycle = Cycle(at);
        cycle.Device = UploaderDevice;
        cycle.Enacted = true;
        cycle.EnactedRate = 2.5;
        cycle.EnactedDuration = 30;
        cycle.EnactedBolusVolume = 0.3;
        cycle.EventualBg = 110;
        cycle.PredictedIobJson = "[120,118,115]";
        return cycle;
    }

    private static StateSpanEntity Suspension(DateTime start) => new()
    {
        Id = Guid.NewGuid(),
        Category = nameof(StateSpanCategory.PumpMode),
        State = nameof(PumpModeState.Suspended),
        StartTimestamp = start,
        Source = "test",
    };

    private static TempBasalEntity Temp(DateTime start, DateTime end, double rate) => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = start,
        EndTimestamp = end,
        Rate = rate,
        Origin = "Algorithm",
        Device = "pump",
        DataSource = "test",
    };

    private static ApsSnapshotEntity Cycle(DateTime at) => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = at,
        AidAlgorithm = "Trio",
        Iob = 1.25,
        Cob = 20,
        DataSource = "test",
    };

    private async Task SeedAsync(params object[] rows)
    {
        using var scope = TenantScope();
        await using var context = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
        context.AddRange(rows);
        await context.SaveChangesAsync();
    }
}
