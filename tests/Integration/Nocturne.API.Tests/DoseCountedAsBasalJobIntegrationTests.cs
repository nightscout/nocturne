using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The <c>dose-counted-as-basal</c> job against Postgres. Each upload is stored by the server of today and then gets the
/// rate and the times a server from before the fix gave it, so an upload that is left as stored says what is right.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class DoseCountedAsBasalJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const double Insulin = 2;
    private const double Minutes = 30;

    private static readonly DateTime At = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>When the wrong row was stored, by the server's clock.</summary>
    private static readonly DateTime Stored = At.AddMinutes(1);

    [Fact]
    public async Task The_rate_goes_and_everything_else_stays()
    {
        var tenant = await TenantAsync();
        await WrongAsync(tenant, "a");
        var before = await RowAsync(tenant, "a");
        before.Rate.Should().Be(4);

        (await RunAsync(tenant)).Should().Be(JobOutcome.Done);

        var after = await RowAsync(tenant, "a");
        after.Should().Be(before with { Rate = null, Updated = after.Updated });
        after.Updated.Should().BeAfter(before.Updated, "a history client gets the row once more");
        (await InsulinAsync(tenant)).Should().Be(Insulin);
    }

    [Theory]
    [InlineData(-50d, 1d)]
    [InlineData(-100d, 1d)]
    [InlineData(-50d, null)]
    [InlineData(null, 1d)]
    public async Task A_row_becomes_what_its_upload_stores_now(double? percent, double? schedule)
    {
        var tenant = await TenantAsync();
        if (schedule is { } value)
            await ScheduleAsync(tenant, value);
        await UploadAsync(tenant, "right", percent);
        await WrongAsync(tenant, "wrong", percent);

        await RunAsync(tenant);

        var (right, wrong) = (await RowAsync(tenant, "right"), await RowAsync(tenant, "wrong"));
        (wrong.Rate, wrong.Scheduled, wrong.FromSchedule, wrong.Percent).Should()
            .Be((right.Rate, right.Scheduled, right.FromSchedule, right.Percent));
        if (percent is { } change && schedule is { } scheduled)
            wrong.Rate.Should().Be(scheduled * (100 + change) / 100);
        else
            wrong.Rate.Should().BeNull();
    }

    [Theory]
    [InlineData(20, 0.35)]
    [InlineData(45, 2.05)]
    [InlineData(12.5, 1.1)]
    public async Task A_quotient_that_is_no_round_number_is_known_to_the_last_bit(double minutes, double insulin)
    {
        var tenant = await TenantAsync();
        await WrongAsync(tenant, "a", minutes: minutes, insulin: insulin);

        await RunAsync(tenant);

        (await RowAsync(tenant, "a")).Rate.Should().BeNull();
    }

    [Fact]
    public async Task The_history_of_the_row_names_the_job_and_no_person()
    {
        var tenant = await TenantAsync();
        await WrongAsync(tenant, "a");

        await RunAsync(tenant);

        var entry = (await QueryAsync(
            tenant,
            """
            SELECT action, auth_type, actor_subject_id IS NULL AND actor_name IS NULL, endpoint, changes::text
            FROM mutation_audit_log WHERE tenant_id = @tenant AND entity_type = 'TempBasal'
              AND entity_id = (SELECT id FROM temp_basals WHERE tenant_id = @tenant)
            """,
            r => (r.GetString(0), r.GetString(1), r.GetBoolean(2), r.GetString(3), r.GetString(4)))).Should().ContainSingle().Subject;
        entry.Should().Be(("update", "system", true, "job:dose-counted-as-basal", """{"Rate": {"new": null, "old": 4}}"""));
    }

    /// <summary>Each misses one condition by one step.</summary>
    [Theory]
    [InlineData("UPDATE temp_basals SET rate = 4.000000000000001", "the rate is not the quotient")]
    [InlineData("UPDATE temp_basals SET end_timestamp = end_timestamp + interval '1 millisecond'", "the length is not the one that was sent")]
    [InlineData("UPDATE temp_basals SET additional_properties = additional_properties - 'duration'", "the length can come from a sent rate")]
    [InlineData("UPDATE boluses SET insulin = 2.0000000000000004", "the dose is another")]
    [InlineData("UPDATE boluses SET deleted_at = now()", "the dose is deleted")]
    [InlineData("UPDATE boluses SET legacy_id = 'b'", "the dose is of another upload")]
    [InlineData("UPDATE boluses SET data_source = 'another'", "the dose is of another source")]
    [InlineData("UPDATE temp_basals SET deleted_at = now()", "the temp basal is deleted")]
    [InlineData("UPDATE temp_basals SET rate_from_schedule = true", "the rate is the schedule's")]
    [InlineData("UPDATE temp_basals SET extended_bolus_rate = 4", "it is the extended part of a bolus")]
    [InlineData("UPDATE temp_basals SET origin = 'ExtendedBolus'", "it is the extended part of a bolus")]
    [InlineData("UPDATE temp_basals SET origin = 'Suspended'", "it is a suspend")]
    [InlineData(Snapshot + "; UPDATE temp_basals SET aps_snapshot_id = (SELECT id FROM aps_snapshots WHERE tenant_id = @tenant)", "a loop proposed the rate")]
    [InlineData("""UPDATE temp_basals SET additional_properties = additional_properties || '{"uploadedRest": {"dose": "4/1800000", "fields": {"rawRate": 4}}}'""", "the pump's raw rate was sent")]
    [InlineData("UPDATE temp_basals SET sys_created_at = date_trunc('second', now()) + interval '1 hour', sys_updated_at = date_trunc('second', now()) + interval '1 hour'", "the server of today wrote it")]
    [InlineData("UPDATE temp_basals SET origin = 'Algorithm', origin_evidence = 'Snapshot'", "a loop proposed the rate, and its snapshot is gone")]
    [InlineData("UPDATE temp_basals SET origin = 'Algorithm', origin_evidence = 'OtherDevice'", "a loop of another device proposed the rate")]
    [InlineData("UPDATE temp_basals SET edited_fields = 'EndTimestamp'", "a person changed a field")]
    [InlineData("UPDATE temp_basals SET sys_updated_at = sys_updated_at + interval '1 microsecond'", "it was written again and no log says by whom")]
    [InlineData(LogBefore + "; " + Edit + """ '{"Device": {"old": null, "new": "x"}}', 'OAuthAccessToken'""" + OfTheRow, "an app changed it")]
    [InlineData(LogBefore + "; " + Edit + """ '{"EndTimestamp": {}, "PatientDeviceId": {}}', 'SessionCookie'""" + OfTheRow, "a person changed it")]
    [InlineData(LogBefore + "; " + Edit + " NULL, 'SessionCookie'" + OfTheRow, "the log does not say what a person changed")]
    [InlineData(LogBefore + "; " + Restore + OfTheRow, "a person deleted it and took it back")]
    public async Task A_row_that_misses_one_condition_stays(string miss, string because)
    {
        var tenant = await TenantAsync();
        await WrongAsync(tenant, "a");
        await ExecuteAsync(tenant, Scoped(miss));
        var before = await RowsAsync(tenant);

        (await RunAsync(tenant)).Should().Be(JobOutcome.Done);

        (await RowsAsync(tenant)).Should().Equal(before, because);
        (await SystemEntriesAsync(tenant)).Should().Be(0);
    }

    [Fact]
    public async Task A_percent_row_whose_scheduled_rate_does_not_belong_to_the_quotient_stays()
    {
        var tenant = await TenantAsync();
        await WrongAsync(tenant, "a", percent: -50);
        await ExecuteAsync(tenant, "UPDATE temp_basals SET scheduled_rate = 1 WHERE tenant_id = @tenant");

        await RunAsync(tenant);

        (await RowAsync(tenant, "a")).Rate.Should().Be(4);
    }

    [Theory]
    [InlineData("UPDATE temp_basals SET sys_created_at = now() - interval '1 minute', sys_updated_at = now() - interval '1 minute'")]
    [InlineData(LogBefore + "; UPDATE temp_basals SET sys_updated_at = sys_updated_at + interval '1 minute'")]
    [InlineData(LogBefore + "; " + Edit + """ '{"PatientDeviceId": {}, "DeviceId": {}}', 'SessionCookie'""" + OfTheRow)]
    [InlineData(LogBefore + "; " + Create + OfTheRow)]
    [InlineData(LogBefore + "; " + Edit + """ '{"Origin": {}}', 'system'""" + OfTheRow)]
    public async Task A_row_that_no_one_changed_is_corrected(string harmless)
    {
        var tenant = await TenantAsync();
        await WrongAsync(tenant, "a");
        await ExecuteAsync(tenant, Scoped(harmless));

        await RunAsync(tenant);

        (await RowAsync(tenant, "a")).Rate.Should().BeNull();
    }

    [Fact]
    public async Task A_row_written_again_before_what_the_retention_keeps_stays()
    {
        var tenant = await TenantAsync(retentionDays: 1);
        await WrongAsync(tenant, "a");
        await ExecuteAsync(tenant, Scoped(LogBefore + "; UPDATE temp_basals SET sys_updated_at = sys_updated_at + interval '1 minute'"));

        await RunAsync(tenant);

        (await RowAsync(tenant, "a")).Rate.Should().Be(4);
    }

    [Theory]
    [InlineData("Manual", "Snapshot", "Algorithm/Uploader")]
    [InlineData("Manual", "OtherDevice", "Algorithm/Uploader")]
    [InlineData("Algorithm", "Uncorroborated", "Algorithm/Uploader")]
    [InlineData("Manual", "Reported", "Manual/Reported")]
    [InlineData("Algorithm", "Uncorroborated", "Algorithm/Uncorroborated", false)]
    public async Task An_origin_that_was_judged_by_the_wrong_rate_is_judged_again(
        string origin, string evidence, string expected, bool hasSchedule = true)
    {
        var tenant = await TenantAsync();
        if (hasSchedule)
            await ScheduleAsync(tenant, 1);
        await WrongAsync(tenant, "a", percent: -50, enteredBy: "Trio");
        await ExecuteAsync(tenant, $"UPDATE temp_basals SET origin = '{origin}', origin_evidence = '{evidence}' WHERE tenant_id = @tenant");

        await RunAsync(tenant);

        var row = await RowAsync(tenant, "a");
        (row.Rate, row.Origin).Should().Be((hasSchedule ? 0.5 : null, expected));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_row_follows_the_schedule_that_was_saved_during_the_run(bool hadSchedule)
    {
        var tenant = await TenantAsync();
        if (hadSchedule)
            await ScheduleAsync(tenant, 1);
        await WrongAsync(tenant, "a", percent: -50);
        await WrongAsync(tenant, "b", percent: -50, at: At.AddHours(1));
        var run = RunAsync(tenant, pageSize: 1, pause: TimeSpan.FromSeconds(2));
        await Eventually.UntilAsync("the first page", async () => (await RowsAsync(tenant)).Any(row => row.Rate != 4));

        if (hadSchedule)
            await ExecuteAsync(tenant, "UPDATE basal_schedules SET entries_json = replace(entries_json::text, ': 1', ': 3')::jsonb WHERE tenant_id = @tenant");
        else
            await ScheduleAsync(tenant, 3);
        await run;

        (await RowAsync(tenant, "b")).Rate.Should().Be(1.5, "a save moves only the rows that have a rate of the schedule by then");
    }

    [Fact]
    public async Task Another_tenant_keeps_its_rows_and_lends_no_dose()
    {
        var (tenant, other) = (await TenantAsync(), await TenantAsync());
        await WrongAsync(tenant, "a");
        await WrongAsync(tenant, "alone");
        await WrongAsync(other, "a");
        await WrongAsync(other, "alone");
        await ExecuteAsync(tenant, "DELETE FROM boluses WHERE tenant_id = @tenant AND legacy_id = 'alone'");
        var before = await RowsAsync(other);

        await RunAsync(tenant);

        (await RowAsync(tenant, "a")).Rate.Should().BeNull();
        (await RowAsync(tenant, "alone")).Rate.Should().Be(4);
        (await RowsAsync(other)).Should().Equal(before);
        (await SystemEntriesAsync(other)).Should().Be(0);
    }

    [Fact]
    public async Task A_run_that_is_stopped_keeps_its_pages_and_the_next_one_does_the_rest_once()
    {
        var tenant = await TenantAsync();
        foreach (var id in new[] { "a", "b", "c", "d", "e" })
            await WrongAsync(tenant, id);
        var cache = new Mock<ITenantCache>();
        using var shutdown = new CancellationTokenSource();
        var run = RunAsync(tenant, pageSize: 2, pause: TimeSpan.FromHours(1), services: new OverridingServices.Builder().With(cache.Object), ct: shutdown.Token);
        await Eventually.UntilAsync("the first page", async () => (await RowsAsync(tenant)).Any(row => row.Rate is null));

        await shutdown.CancelAsync();

        await FluentActions.Awaiting(() => run).Should().ThrowAsync<OperationCanceledException>();
        (await RowsAsync(tenant)).Count(row => row.Rate is null).Should().Be(2);
        cache.Verify(c => c.RemoveFamilyAsync(TenantCacheFamily.Statistics, It.IsAny<CancellationToken>()), Times.Once);

        (await RunAsync(tenant, pageSize: 2)).Should().Be(JobOutcome.Done);
        var done = await RowsAsync(tenant);
        done.Should().OnlyContain(row => row.Rate == null);
        (await SystemEntriesAsync(tenant)).Should().Be(5, "no row was corrected twice");

        (await RunAsync(tenant)).Should().Be(JobOutcome.Done);
        (await RowsAsync(tenant)).Should().Equal(done, "a second run finds nothing");
        (await SystemEntriesAsync(tenant)).Should().Be(5);
    }

    [Fact]
    public async Task A_run_goes_on_after_the_last_row_the_one_before_it_read()
    {
        var tenant = await TenantAsync();
        foreach (var id in new[] { "a", "b", "c" })
            await WrongAsync(tenant, id);

        var first = await RunAsync(tenant, pageSize: 2, pagesPerRun: 1);
        var cursor = first.Should().BeOfType<JobOutcome.Resumed>().Subject.Cursor;
        await ExecuteAsync(tenant, "UPDATE temp_basals SET rate = 4, sys_updated_at = sys_created_at WHERE tenant_id = @tenant");

        (await RunAsync(tenant, pageSize: 2, pagesPerRun: 1, cursor: cursor)).Should().Be(JobOutcome.Done);

        (await RowsAsync(tenant)).Count(row => row.Rate is null).Should().Be(1);
    }

    [Fact]
    public async Task A_row_written_after_the_first_run_began_stays_also_for_a_later_run()
    {
        var tenant = await TenantAsync();
        await WrongAsync(tenant, "a");
        var first = await RunAsync(tenant, pageSize: 1, pagesPerRun: 1);
        var cursor = first.Should().BeOfType<JobOutcome.Resumed>().Subject.Cursor;
        await WrongAsync(tenant, "b", at: At.AddHours(1));
        await ExecuteAsync(tenant, "UPDATE temp_basals SET sys_created_at = now(), sys_updated_at = now() WHERE tenant_id = @tenant AND legacy_id = 'b'");

        (await RunAsync(tenant, cursor: cursor, startedAt: DateTimeOffset.UtcNow.AddHours(1))).Should().Be(JobOutcome.Done);

        (await RowAsync(tenant, "b")).Rate.Should().Be(4);
    }

    [Fact]
    public async Task The_last_run_clears_the_caches_though_it_corrected_nothing()
    {
        var cache = new Mock<ITenantCache>();

        await RunAsync(await TenantAsync(), services: new OverridingServices.Builder().With(cache.Object));

        foreach (var family in new[] { TenantCacheFamily.Statistics, TenantCacheFamily.Wrapped })
            cache.Verify(c => c.RemoveFamilyAsync(family, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>The edit holds the row while the job, which read it as unchanged, waits for the lock.</summary>
    [Theory]
    [InlineData("UPDATE temp_basals SET rate = 1.5, sys_updated_at = now() WHERE tenant_id = @tenant", 1.5)]
    [InlineData("UPDATE temp_basals SET device = 'x' WHERE tenant_id = @tenant; " + Edit + """ '{"Device": {}}', 'SessionCookie' FROM temp_basals WHERE tenant_id = @tenant""", 4d)]
    [InlineData("UPDATE temp_basals SET percent = 20, scheduled_rate = 4 * 100 / 120.0 WHERE tenant_id = @tenant", 4d)]
    [InlineData("UPDATE temp_basals SET deleted_at = now() WHERE tenant_id = @tenant", 4d)]
    [InlineData("UPDATE temp_basals SET percent = -20, scheduled_rate = 4 * 100 / 80.0 WHERE tenant_id = @tenant", 4d, -50d)]
    [InlineData("UPDATE temp_basals SET start_timestamp = start_timestamp + interval '1 hour', end_timestamp = end_timestamp + interval '1 hour' WHERE tenant_id = @tenant", 4d, -50d)]
    public async Task An_edit_at_the_same_time_wins(string edit, double rate, double? percent = null)
    {
        var tenant = await TenantAsync();
        await WrongAsync(tenant, "a", percent);
        await using var person = await OpenPostgresAsync();
        await using var transaction = await person.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand(edit, person, transaction))
        {
            command.Parameters.AddWithValue("tenant", tenant.TenantId);
            await command.ExecuteNonQueryAsync();
        }

        var run = RunAsync(tenant);
        await using (var watcher = await OpenPostgresAsync())
            await Eventually.UntilAsync("the job to wait for the row", async () => (await watcher.QueryAsync(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%temp_basals%FOR UPDATE%'",
                r => r.GetInt64(0))).Single() > 0);
        await transaction.CommitAsync();
        await run;

        (await QueryAsync(tenant, "SELECT rate FROM temp_basals WHERE tenant_id = @tenant", r => r.GetDouble(0))).Should().Equal(rate);
        (await SystemEntriesAsync(tenant)).Should().Be(0);
    }

    [Fact]
    public async Task No_record_is_announced_so_none_is_sent_to_Nightscout_and_the_log_has_counts_only()
    {
        var tenant = await TenantAsync();
        await WrongAsync(tenant, "a");
        await WrongAsync(tenant, "b");
        await WrongAsync(tenant, "edited");
        await ExecuteAsync(tenant, "UPDATE temp_basals SET edited_fields = 'Rate' WHERE tenant_id = @tenant AND legacy_id = 'edited'");
        await ExecuteAsync(tenant, "UPDATE temp_basals SET write_back_sent_fingerprint = 'sent', written_live = true WHERE tenant_id = @tenant");
        var changes = new RecordingRecordChanges();
        var log = new ListLogger<DoseCountedAsBasalJob>();

        await RunAsync(tenant, services: new OverridingServices.Builder().With<IRecordChangePublisher>(changes), log: log);

        changes.Changes.Should().ContainSingle().Which.Should().Match<RecordTypeChange>(
            change => change.RecordType == typeof(TempBasal) && !change.HasRecords && change.Origin == WriteOrigin.Backfill);
        (await QueryAsync(tenant, "SELECT DISTINCT write_back_sent_fingerprint FROM temp_basals WHERE tenant_id = @tenant", r => r.GetString(0)))
            .Should().Equal(["sent"], "a pull still knows the document that was sent");
        log.Messages.Should().ContainSingle().Which.Should().Be(
            $"Took the rate worked out from a dose from 2 temp basal(s) of tenant {tenant.TenantId} and left 1 that someone changed, or may have");
    }

    /// <summary>An entry of another record, older than the rows, so the log is known to go back that far.</summary>
    private const string LogBefore =
        "INSERT INTO mutation_audit_log (id, tenant_id, entity_type, entity_id, action, created_at) SELECT gen_random_uuid(), tenant_id, 'Note', gen_random_uuid(), 'create', sys_created_at - interval '1 day' FROM temp_basals WHERE tenant_id = @tenant";

    private const string Snapshot =
        "INSERT INTO aps_snapshots (id, tenant_id, timestamp, aps_system, enacted) SELECT gen_random_uuid(), tenant_id, start_timestamp, 'Trio', false FROM temp_basals WHERE tenant_id = @tenant";

    private const string Entry =
        "INSERT INTO mutation_audit_log (id, tenant_id, entity_type, entity_id, created_at, action, changes, auth_type) SELECT gen_random_uuid(), tenant_id, 'TempBasal', id, now(), ";

    private const string Edit = Entry + "'update',";
    private const string Restore = Entry + "'restore', '{}', 'SessionCookie'";
    private const string Create = Entry + "'create', NULL, 'SessionCookie'";
    private const string OfTheRow = " FROM temp_basals WHERE tenant_id = @tenant";

    private static string Scoped(string sql) => string.Join(
        ";", sql.Split("; ").Select(statement => statement.StartsWith("UPDATE") ? statement + " WHERE tenant_id = @tenant" : statement));

    /// <param name="retentionDays">How long the audit log is kept; by default from before every row, whatever the day of the test.</param>
    private async Task<TenantContext> TenantAsync(int retentionDays = 36_500)
    {
        var slug = "rate-" + Guid.NewGuid().ToString("N")[..8];
        var tenant = new TenantContext(await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Rate"), slug, "Rate", true, false);
        await ExecuteAsync(tenant, $"""
            INSERT INTO tenant_audit_config (id, tenant_id, read_audit_enabled, mutation_audit_retention_days, sys_created_at, sys_updated_at)
            VALUES (gen_random_uuid(), @tenant, false, {retentionDays}, now(), now())
            """);
        return tenant;
    }

    private async Task UploadAsync(
        TenantContext tenant, string id, double? percent = null, double minutes = Minutes, double insulin = Insulin, string enteredBy = "an app", DateTime? at = null)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, "test");
        await scope.ServiceProvider.GetRequiredService<ITreatmentService>().CreateTreatmentsAsync(
            [
                new Treatment
                {
                    Id = id, EventType = "Temp Basal", Mills = new DateTimeOffset(at ?? At).ToUnixTimeMilliseconds(), EnteredBy = enteredBy,
                    DurationOnWire = minutes, Percent = percent, Insulin = insulin, Carbs = 24,
                },
            ],
            WriteOrigin.Live, default);
    }

    /// <summary>An upload as a server from before the fix stored it.</summary>
    private async Task WrongAsync(
        TenantContext tenant, string id, double? percent = null, double minutes = Minutes, double insulin = Insulin, string enteredBy = "an app", DateTime? at = null)
    {
        await UploadAsync(tenant, id, percent, minutes, insulin, enteredBy, at);
        var rate = insulin / (minutes / 60.0);
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync(
            """
            UPDATE temp_basals SET rate = @rate, scheduled_rate = @scheduled, rate_from_schedule = false,
                                   sys_created_at = @stored, sys_updated_at = @stored
            WHERE tenant_id = @tenant AND legacy_id = @id
            """,
            ("rate", rate), ("scheduled", percent is > -100 and var p ? rate * 100 / (100 + p) : DBNull.Value),
            ("stored", Stored), ("tenant", tenant.TenantId), ("id", id));
    }

    private async Task ScheduleAsync(TenantContext tenant, double rate)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, "test");
        await scope.ServiceProvider.GetRequiredService<IBasalScheduleRepository>().CreateAsync(
            new BasalSchedule { Timestamp = At.AddDays(-5), ProfileName = "Default", Entries = [new ScheduleEntry { Time = "00:00", Value = rate }] },
            WriteOrigin.Live, default);
    }

    private async Task<JobOutcome> RunAsync(
        TenantContext tenant, int pageSize = 500, int pagesPerRun = 20, TimeSpan pause = default, JobCursor? cursor = null,
        OverridingServices.Builder? services = null, ListLogger<DoseCountedAsBasalJob>? log = null, DateTimeOffset? startedAt = null,
        CancellationToken ct = default)
    {
        var job = new DoseCountedAsBasalJob(log ?? new ListLogger<DoseCountedAsBasalJob>(), pageSize, pagesPerRun, pause);
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(job.Name));
        return await job.RunAsync(
            new JobRun(tenant, cursor, 0, services?.On(scope.ServiceProvider) ?? scope.ServiceProvider, startedAt ?? DateTimeOffset.UtcNow), ct);
    }

    private sealed record Row(
        string Id, double? Rate, double? Scheduled, double? Percent, bool FromSchedule, DateTime Start, DateTime? End, string Origin,
        string? Kept, bool Deleted, DateTime Created, DateTime Updated);

    private async Task<Row> RowAsync(TenantContext tenant, string id) => (await RowsAsync(tenant)).Single(row => row.Id == id);

    private Task<List<Row>> RowsAsync(TenantContext tenant) => QueryAsync(
        tenant,
        """
        SELECT legacy_id, rate, scheduled_rate, percent, rate_from_schedule, start_timestamp, end_timestamp,
               concat_ws('/', origin, origin_evidence), additional_properties::text, deleted_at IS NOT NULL, sys_created_at, sys_updated_at
        FROM temp_basals WHERE tenant_id = @tenant ORDER BY start_timestamp, id
        """,
        r => new Row(
            r.GetString(0), Number(r, 1), Number(r, 2), Number(r, 3), r.GetBoolean(4), r.GetDateTime(5),
            r.IsDBNull(6) ? null : r.GetDateTime(6), r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8), r.GetBoolean(9),
            r.GetDateTime(10), r.GetDateTime(11)));

    private static double? Number(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);

    private async Task<double> InsulinAsync(TenantContext tenant) =>
        (await QueryAsync(tenant, "SELECT insulin FROM boluses WHERE tenant_id = @tenant", r => r.GetDouble(0))).Single();

    private async Task<long> SystemEntriesAsync(TenantContext tenant) => (await QueryAsync(
        tenant,
        "SELECT count(*) FROM mutation_audit_log WHERE tenant_id = @tenant AND entity_type = 'TempBasal' AND endpoint = 'job:dose-counted-as-basal'",
        r => r.GetInt64(0))).Single();

    private async Task ExecuteAsync(TenantContext tenant, string sql)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync(sql, ("tenant", tenant.TenantId));
    }

    private async Task<List<T>> QueryAsync<T>(TenantContext tenant, string sql, Func<NpgsqlDataReader, T> read)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(sql, read, ("tenant", tenant.TenantId));
    }
}
