using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The <c>legacy-id-case-backfill-v2</c> job lower-cases each tenant's uuid-shaped legacy ids stored in another
/// case, window by window, retiring a live row whose id a live row already holds in another case first, and
/// leaves every other id as it is.
/// </summary>
[Collection(ApiIntegrationShards.One)]
[Trait("Category", "Integration")]
public class LegacyIdCaseBackfillJobIntegrationTests : ApiIntegrationTestBase
{
    private const string ObjectId = "507F1F77BCF86CD799439011";

    public LegacyIdCaseBackfillJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    [Fact]
    public async Task It_lower_cases_each_tenants_uuid_legacy_ids_in_windows_and_leaves_every_other_id()
    {
        var (main, other) = (await TenantAsync(), await TenantAsync());
        var mainIds = await SeedMixedAsync(main);
        var otherIds = await SeedMixedAsync(other);
        var stampsBefore = await UpdateStampsAsync(main);

        await WalkAsync(main, rowsPerStep: 2);

        (await LegacyIdsAsync(main, "sensor_glucose", "legacy_id")).Should().BeEquivalentTo(Lowered(mainIds));
        (await LegacyIdsAsync(main, "state_spans", "original_id")).Should().BeEquivalentTo(
            Lowered([mainIds[0]]).Append(PumpSuspensionSpanKeys.OfDeviceEvent(mainIds[0])),
            "a key built from a uuid legacy id is lowered with it");
        (await LegacyIdsAsync(other, "sensor_glucose", "legacy_id")).Should().BeEquivalentTo(
            otherIds, "a run changes its own tenant's rows only");
        (await UpdateStampsAsync(main)).Should().Equal(stampsBefore, "what a row serves does not change, so history is not sent it again");

        await WalkAsync(other, rowsPerStep: 2);
        (await LegacyIdsAsync(other, "sensor_glucose", "legacy_id")).Should().BeEquivalentTo(Lowered(otherIds));
    }

    [Fact]
    public async Task A_run_that_stops_resumes_at_the_window_it_reached_and_a_second_pass_changes_nothing()
    {
        var tenant = await TenantAsync();
        var ids = await SeedMixedAsync(tenant);

        var first = await RunOnceAsync(tenant, null, rowsPerStep: 2, stepsPerRun: 1);
        var cursor = first.Should().BeOfType<JobOutcome.Resumed>().Subject.Cursor;
        (await LegacyIdsAsync(tenant, "sensor_glucose", "legacy_id")).Should().NotBeEquivalentTo(
            Lowered(ids), "one window of two rows does not reach every row");

        var runs = 1;
        for (var outcome = await RunOnceAsync(tenant, cursor, 2, 1); !HasWalked(outcome); runs++)
            outcome = await RunOnceAsync(tenant, CursorOf(outcome), 2, 1);

        runs.Should().BeGreaterThan(1);
        (await LegacyIdsAsync(tenant, "sensor_glucose", "legacy_id")).Should().BeEquivalentTo(Lowered(ids));

        var after = await RowsAsync(tenant);
        await WalkAsync(tenant, rowsPerStep: 2);
        (await RowsAsync(tenant)).Should().Equal(after, "a second pass finds nothing to change");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Of_live_rows_holding_one_uuid_in_different_cases_only_the_one_written_last_stays_live(bool upperLast)
    {
        var tenant = await TenantAsync();
        var uuid = Uuid();
        var (last, other) = upperLast ? (uuid.ToUpperInvariant(), uuid) : (uuid, uuid.ToUpperInvariant());
        var mixed = uuid[..9].ToUpperInvariant() + uuid[9..];
        await InsertGlucoseAsync(tenant, mixed, deleted: false, arrivedHoursAgo: 3);
        await InsertGlucoseAsync(tenant, other, deleted: false, arrivedHoursAgo: 2);
        var kept = await InsertGlucoseAsync(tenant, last, deleted: false, arrivedHoursAgo: 1);
        await InsertGlucoseAsync(tenant, uuid.ToUpperInvariant().Replace("-", ""), deleted: true, arrivedHoursAgo: 4);

        await WalkAsync(tenant, rowsPerStep: 2);

        var rows = await GlucoseAsync(tenant);
        rows.Select(r => r.LegacyId).Should().BeEquivalentTo([uuid, uuid, uuid, uuid.Replace("-", "")]);
        rows.Where(r => r.Live).Select(r => r.Id).Should().Equal([kept], "as if each upload had been written onto one row");

        await using var conn = await OpenPostgresAsync();
        (await conn.QueryAsync(
                """
                SELECT deleted_by_user, sys_updated_at > now() - interval '10 minutes' FROM sensor_glucose
                WHERE tenant_id = @tenant AND deleted_at IS NOT NULL AND sys_created_at > now() - interval '210 minutes'
                """,
                r => (ByUser: r.GetBoolean(0), Stamped: r.GetBoolean(1)), ("tenant", tenant.TenantId)))
            .Should().Equal([(false, true), (false, true)], "a retired copy is the system's delete, re-creatable and sent to history");
    }

    [Fact]
    public async Task It_lower_cases_the_recreation_blocks_kept_under_a_uuid_legacy_id_and_keeps_the_first_deleted_of_a_block_held_twice()
    {
        var tenant = await TenantAsync();
        var (twice, once) = (Uuid(), Uuid());
        var originalId = Uuid().ToUpperInvariant();
        await ExecuteAsync(
            """
            INSERT INTO recreation_blocks (tenant_id, record_table, key_kind, key, data_source, device, deleted_at) VALUES
                (@tenant, 'sensor_glucose', 'legacy_id', @twice, 'later-source', 'later-device', now() - interval '1 hour'),
                (@tenant, 'sensor_glucose', 'legacy_id', @twiceUpper, 'first-source', 'first-device', now() - interval '2 hours'),
                (@tenant, 'boluses', 'legacy_id', @onceUpper, null, null, now()),
                (@tenant, 'foods', 'original_id', @originalId, null, null, now()),
                (@tenant, 'sensor_glucose', 'legacy_id', @objectId, null, null, now())
            """,
            ("tenant", tenant.TenantId), ("twiceUpper", twice.ToUpperInvariant()), ("twice", twice),
            ("onceUpper", once.ToUpperInvariant()), ("originalId", originalId), ("objectId", ObjectId));

        await WalkAsync(tenant, rowsPerStep: 1);

        await using var conn = await OpenPostgresAsync();
        (await conn.QueryAsync(
                "SELECT record_table || ':' || key_kind || ':' || key || ':' || coalesce(data_source, '') || ':' || coalesce(device, '') FROM recreation_blocks WHERE tenant_id = @tenant",
                r => r.GetString(0), ("tenant", tenant.TenantId)))
            .Should().BeEquivalentTo(
                $"sensor_glucose:legacy_id:{twice}:first-source:first-device", $"boluses:legacy_id:{once}::",
                $"foods:original_id:{originalId}::", $"sensor_glucose:legacy_id:{ObjectId}::");
    }

    private static readonly string[] ProfileTables =
        ["basal_schedules", "carb_ratio_schedules", "sensitivity_schedules", "target_range_schedules", "therapy_settings"];

    [Fact]
    public async Task The_profile_job_lower_cases_the_document_id_of_every_profile_table_and_block_and_runs_after_the_records_job_finished()
    {
        var tenant = await TenantAsync();
        var uuid = Uuid().ToUpperInvariant();
        var objectId = ObjectId + ":Default";
        foreach (var table in ProfileTables)
        {
            await InsertProfileRowAsync(tenant, table, uuid + ":Weekday-ABC", deleted: false, writtenHoursAgo: 2);
            await InsertProfileRowAsync(tenant, table, uuid + ":Night", deleted: true, writtenHoursAgo: 3);
            await InsertProfileRowAsync(tenant, table, objectId, deleted: false, writtenHoursAgo: 4);
            await InsertProfileRowAsync(tenant, table, "Upload-ABC:Default", deleted: false, writtenHoursAgo: 4);
        }

        await ExecuteAsync(
            """
            INSERT INTO recreation_blocks (tenant_id, record_table, key_kind, key, data_source, device, deleted_at) VALUES
                (@tenant, 'therapy_settings', 'legacy_id', @upperKey, 'later-source', 'later-device', now() - interval '1 hour'),
                (@tenant, 'therapy_settings', 'legacy_id', @lowerKey, 'first-source', 'first-device', now() - interval '2 hours'),
                (@tenant, 'basal_schedules', 'legacy_id', @upperKey, null, null, now()),
                (@tenant, 'therapy_settings', 'legacy_id', @objectKey, null, null, now()),
                (@tenant, 'boluses', 'legacy_id', @upper, null, null, now())
            """,
            ("tenant", tenant.TenantId), ("upperKey", uuid + ":Weekday-ABC"), ("lowerKey", uuid.ToLowerInvariant() + ":Weekday-ABC"),
            ("objectKey", objectId), ("upper", uuid));

        await WalkAsync(tenant, rowsPerStep: 1);
        foreach (var table in ProfileTables)
        {
            (await LegacyIdsAsync(tenant, table, "legacy_id")).Should().BeEquivalentTo(
                [uuid + ":Weekday-ABC", uuid + ":Night", objectId, "Upload-ABC:Default"],
                $"the records job leaves {table}, which the profile job owns");
        }

        (await BlockKeysAsync(tenant)).Should().Contain(
            [$"therapy_settings:{uuid}:Weekday-ABC", $"boluses:{uuid.ToLowerInvariant()}"], "the records job lowers the blocks of the other tables only");

        await WalkAsync(tenant, rowsPerStep: 1, profile: true);

        foreach (var table in ProfileTables)
        {
            (await LegacyIdsAsync(tenant, table, "legacy_id")).Should().BeEquivalentTo(
                [uuid.ToLowerInvariant() + ":Weekday-ABC", uuid.ToLowerInvariant() + ":Night", objectId, "Upload-ABC:Default"],
                $"{table} keeps the case of a store name and of an id that is no uuid");
        }

        (await BlockKeysAsync(tenant, withSource: true)).Should().BeEquivalentTo(
            $"therapy_settings:{uuid.ToLowerInvariant()}:Weekday-ABC:first-source", $"basal_schedules:{uuid.ToLowerInvariant()}:Weekday-ABC:",
            $"therapy_settings:{objectId}:", $"boluses:{uuid.ToLowerInvariant()}:");

        var after = await ProfileRowsAsync(tenant);
        await WalkAsync(tenant, rowsPerStep: 1, profile: true);
        (await ProfileRowsAsync(tenant)).Should().Equal(after, "a second pass finds nothing to change");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Of_live_documents_holding_one_uuid_in_two_cases_the_one_written_newest_stays_whole(bool upperNewer)
    {
        var tenant = await TenantAsync();
        var uuid = Uuid();
        var (newer, older) = upperNewer ? (uuid.ToUpperInvariant(), uuid) : (uuid, uuid.ToUpperInvariant());
        var winnerRows = new List<Guid>();
        foreach (var table in new[] { "therapy_settings", "basal_schedules", "target_range_schedules" })
        {
            winnerRows.Add(await InsertProfileRowAsync(tenant, table, newer + ":Default", deleted: false, writtenHoursAgo: 1));
            await InsertProfileRowAsync(tenant, table, older + ":Default", deleted: false, writtenHoursAgo: 5);
            await InsertProfileRowAsync(tenant, table, older + ":Night", deleted: false, writtenHoursAgo: 6);
        }

        await InsertProfileRowAsync(tenant, "carb_ratio_schedules", older + ":Night", deleted: false, writtenHoursAgo: 7);
        await InsertProfileRowAsync(tenant, "sensitivity_schedules", older + ":Default", deleted: true, writtenHoursAgo: 8);

        await WalkAsync(tenant, rowsPerStep: 1, profile: true);

        var live = new List<(string Table, Guid Id, string LegacyId)>();
        foreach (var table in ProfileTables)
        {
            foreach (var row in await ProfileRowStatesAsync(tenant, table))
            {
                row.LegacyId.Should().StartWith(uuid + ":", "every row of the document is lower-cased, live or not");
                if (row.Live)
                    live.Add((table, row.Id, row.LegacyId));
                else
                    row.ByUser.Should().BeFalse("a document that lost is deleted by the system, which a re-creation may replace");
            }
        }

        live.Select(r => r.Id).Should().BeEquivalentTo(
            winnerRows, "the newest document stays with the stores it holds, and no row of the other, Night included, is merged into it");
        live.Select(r => r.LegacyId).Should().OnlyContain(id => id == uuid + ":Default");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Of_documents_where_the_one_that_arrived_first_was_written_last_the_one_written_last_stays_whole(bool upperWinner)
    {
        var tenant = await TenantAsync();
        var uuid = Uuid();
        var (winner, loser) = upperWinner ? (uuid.ToUpperInvariant(), uuid) : (uuid, uuid.ToUpperInvariant());
        var winnerRows = new List<Guid>();
        var loserRows = new List<Guid>();
        foreach (var table in new[] { "therapy_settings", "basal_schedules" })
        {
            winnerRows.Add(await InsertProfileRowAsync(tenant, table, winner + ":Default", deleted: false, writtenHoursAgo: 1, arrivedHoursAgo: 20));
            winnerRows.Add(await InsertProfileRowAsync(tenant, table, winner + ":Weekday-ABC", deleted: false, writtenHoursAgo: 2, arrivedHoursAgo: 20));
            loserRows.Add(await InsertProfileRowAsync(tenant, table, loser + ":Default", deleted: false, writtenHoursAgo: 6, arrivedHoursAgo: 3));
            loserRows.Add(await InsertProfileRowAsync(tenant, table, loser + ":Weekday-ABC", deleted: false, writtenHoursAgo: 7, arrivedHoursAgo: 3));
        }

        await WalkAsync(tenant, rowsPerStep: 1, profile: true);

        var live = new List<ProfileRowState>();
        var retired = new List<ProfileRowState>();
        foreach (var table in new[] { "therapy_settings", "basal_schedules" })
        {
            foreach (var row in await ProfileRowStatesAsync(tenant, table))
                (row.Live ? live : retired).Add(row);
        }

        live.Select(r => r.Id).Should().BeEquivalentTo(winnerRows, "the document written last stays, as it arrived first");
        live.Select(r => r.LegacyId).Should().BeEquivalentTo(
            new[] { uuid + ":Default", uuid + ":Weekday-ABC", uuid + ":Default", uuid + ":Weekday-ABC" }, "both stores of the winner stay live");
        retired.Select(r => r.Id).Should().BeEquivalentTo(loserRows, "every row of the other document, whatever its store, is retired");
        retired.Should().OnlyContain(r => !r.ByUser, "the system retires the loser");
    }

    [Fact]
    public async Task A_records_cursor_saved_against_the_whole_table_list_resumes_at_the_table_it_names()
    {
        var tenant = await TenantAsync();
        var ids = await SeedMixedAsync(tenant);
        var (glucose, spans) = (await TableIndexAsync(tenant, "sensor_glucose"), await TableIndexAsync(tenant, "state_spans"));
        glucose.Should().BeGreaterThan(await TableIndexAsync(tenant, "sensitivity_schedules"), "a profile table sorts before the table the cursor names");
        spans.Should().BeGreaterThan(glucose);
        await InsertGlucoseAsync(tenant, Uuid().ToUpperInvariant(), deleted: false, arrivedHoursAgo: 1);

        var outcome = await RunOnceAsync(tenant, CursorAt(spans), rowsPerStep: 2, stepsPerRun: 1000);

        HasWalked(outcome).Should().BeTrue();
        (await LegacyIdsAsync(tenant, "state_spans", "original_id")).Should().Contain(Lowered(ids).First(), "the table of the cursor is lower-cased");
        (await LegacyIdsAsync(tenant, "sensor_glucose", "legacy_id")).Should().Contain(
            id => id != id.ToLowerInvariant(), "a table before the one the cursor names is not walked again");
    }

    [Fact]
    public async Task A_records_cursor_saved_inside_a_profile_table_steps_over_it_to_the_next_table_of_the_job()
    {
        var tenant = await TenantAsync();
        var ids = await SeedMixedAsync(tenant);
        var uuid = Uuid().ToUpperInvariant();
        await InsertProfileRowAsync(tenant, "target_range_schedules", uuid + ":Default", deleted: false, writtenHoursAgo: 1);

        var records = await RunOnceAsync(tenant, CursorAt(await TableIndexAsync(tenant, "basal_schedules")), rowsPerStep: 2, stepsPerRun: 1000);

        HasWalked(records).Should().BeTrue();
        (await LegacyIdsAsync(tenant, "sensor_glucose", "legacy_id")).Should().BeEquivalentTo(Lowered(ids));
        (await ProfileRowStatesAsync(tenant, "target_range_schedules")).Single().LegacyId.Should().Be(uuid + ":Default", "the records job leaves profile tables to the profile job");

        var profile = await RunOnceAsync(tenant, CursorAt(await TableIndexAsync(tenant, "target_range_schedules")), 2, 1000, profile: true);

        HasWalked(profile).Should().BeTrue();
        (await ProfileRowStatesAsync(tenant, "target_range_schedules")).Single().LegacyId.Should().Be(uuid.ToLowerInvariant() + ":Default");
    }

    [Fact]
    public async Task A_records_cursor_saved_inside_a_profile_table_with_a_keyset_starts_the_next_records_table_at_its_first_row()
    {
        var tenant = await TenantAsync();
        var cursorTable = await TableIndexAsync(tenant, "sensitivity_schedules");
        (await FirstRecordsTableFromAsync(tenant, cursorTable)).Should().Be(
            await TableIndexAsync(tenant, "sensor_glucose"), "the early row must sit in the table a carried keyset would reach");
        var upper = Uuid().ToUpperInvariant();
        await InsertGlucoseAsync(tenant, upper, deleted: false, arrivedHoursAgo: 10);
        await InsertProfileRowAsync(tenant, "sensitivity_schedules", Uuid() + ":Default", deleted: false, writtenHoursAgo: 2);
        var saved = await InsertProfileRowAsync(tenant, "sensitivity_schedules", Uuid() + ":Night", deleted: false, writtenHoursAgo: 1);
        await using var conn = await OpenPostgresAsync();
        var writtenAt = (await conn.QueryAsync(
            "SELECT sys_updated_at FROM sensitivity_schedules WHERE id = @id", r => r.GetDateTime(0), ("id", saved))).Single();
        var cursor = new JobCursor(
            At: new DateTimeOffset(DateTime.SpecifyKind(writtenAt, DateTimeKind.Utc), TimeSpan.Zero), Id: saved, Page: cursorTable);

        HasWalked(await RunOnceAsync(tenant, cursor, rowsPerStep: 2, stepsPerRun: 1000)).Should().BeTrue();

        (await LegacyIdsAsync(tenant, "sensor_glucose", "legacy_id")).Should().Equal(
            [upper.ToLowerInvariant()], "the keyset belongs to the profile table, so a row written before it is still walked");
    }

    /// <summary>
    /// A version from before the rule asks for the id as sent, so after a rollback it misses the lower-cased row of a record
    /// that is uploaded again and stores it a second time.
    /// </summary>
    [Fact]
    public async Task A_record_an_older_version_stored_again_after_the_walks_is_held_once_when_this_one_runs_again()
    {
        var tenant = await TenantAsync();
        var (again, added, unread) = (Uuid(), Uuid(), Uuid());
        await InsertGlucoseAsync(tenant, again, deleted: false, arrivedHoursAgo: 400);
        await InsertGlucoseAsync(tenant, unread.ToUpperInvariant(), deleted: false, arrivedHoursAgo: 300);
        var kept = await InsertGlucoseAsync(tenant, again.ToUpperInvariant(), deleted: false, arrivedHoursAgo: 100);
        var alone = await InsertGlucoseAsync(tenant, added.ToUpperInvariant(), deleted: false, arrivedHoursAgo: 90);

        var outcome = await RunOnceAsync(tenant, LastRun(hoursAgo: 200), rowsPerStep: 1, stepsPerRun: 1);

        var rows = await GlucoseAsync(tenant);
        rows.Where(r => r.Live && r.LegacyId == again).Select(r => r.Id).Should().Equal([kept], "a reading or dose held twice counts twice");
        rows.Single(r => r.Id == alone).Should().Be(new GlucoseRow(alone, added, true));
        rows.Should().NotContain(r => r.LegacyId == again.ToUpperInvariant());
        rows.Should().Contain(r => r.LegacyId == unread.ToUpperInvariant(), "what was written long before the last run is not read again");
        CursorOf(outcome).Should().Match<JobCursor>(c => c.Page == -1 && c.At > DateTimeOffset.UtcNow.AddMinutes(-5));
    }

    /// <summary>The first profile table is not the first of the one list the cursor indexes.</summary>
    [Fact]
    public async Task A_profile_an_older_version_stored_again_after_the_walks_is_held_once_when_the_profile_job_runs_again()
    {
        var tenant = await TenantAsync();
        var (again, unread) = (Uuid(), Uuid().ToUpperInvariant() + ":Default");
        var newer = new List<Guid>();
        foreach (var table in ProfileTables)
        {
            await InsertProfileRowAsync(tenant, table, again + ":Default", deleted: false, writtenHoursAgo: 400);
            await InsertProfileRowAsync(tenant, table, unread, deleted: false, writtenHoursAgo: 300);
            newer.Add(await InsertProfileRowAsync(tenant, table, again.ToUpperInvariant() + ":Default", deleted: false, writtenHoursAgo: 100));
        }

        await RunOnceAsync(tenant, LastRun(hoursAgo: 200), rowsPerStep: 1, stepsPerRun: 1, profile: true);

        foreach (var (table, id) in ProfileTables.Zip(newer))
        {
            var rows = await ProfileRowStatesAsync(tenant, table);
            rows.Where(r => r.Live && r.LegacyId == again + ":Default").Select(r => r.Id).Should().Equal(id);
            rows.Should().NotContain(r => r.LegacyId == again.ToUpperInvariant() + ":Default");
            rows.Should().Contain(r => r.LegacyId == unread, $"{table} is read from a day before the last run only");
        }
    }

    [Fact]
    public async Task Documents_of_two_sources_both_stay_and_keep_their_ids()
    {
        var tenant = await TenantAsync();
        var uuid = Uuid();
        foreach (var table in ProfileTables)
        {
            await InsertProfileRowAsync(tenant, table, uuid + ":Default", deleted: false, writtenHoursAgo: 5);
            var other = await InsertProfileRowAsync(tenant, table, uuid.ToUpperInvariant() + ":Default", deleted: false, writtenHoursAgo: 1);
            await ExecuteAsync($"UPDATE {table} SET data_source = 'another' WHERE id = @id", ("id", other));
        }

        await WalkAsync(tenant, rowsPerStep: 1, profile: true);

        foreach (var table in ProfileTables)
        {
            (await ProfileRowStatesAsync(tenant, table)).Where(r => r.Live).Select(r => r.LegacyId).Should().BeEquivalentTo(
                [uuid + ":Default", uuid.ToUpperInvariant() + ":Default"]);
        }
    }

    private static JobCursor CursorAt(int table) =>
        new(At: new DateTimeOffset(TableWalkPosition.Start.At, TimeSpan.Zero), Id: TableWalkPosition.Start.After, Page: table);

    /// <summary>The index a v0.4.1 cursor saved for <paramref name="table"/>: its place in the list of every table the backfill walks.</summary>
    private async Task<int> TableIndexAsync(TenantContext tenant, string table)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(LegacyIdCaseBackfillJob.JobName));
        await using var db = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
        return LegacyIdCaseBackfill.Tables(db).FindIndex(t => t.Name == table);
    }

    /// <summary>The first table from <paramref name="from"/> on that the records job walks.</summary>
    private async Task<int> FirstRecordsTableFromAsync(TenantContext tenant, int from)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(LegacyIdCaseBackfillJob.JobName));
        await using var db = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
        return LegacyIdCaseBackfill.FirstTableOf(LegacyIdCaseBackfill.Tables(db), from, LegacyIdCaseScope.Records);
    }

    private async Task<List<string>> BlockKeysAsync(TenantContext tenant, bool withSource = false)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            "SELECT record_table || ':' || key" + (withSource ? " || ':' || coalesce(data_source, '')" : string.Empty)
            + " FROM recreation_blocks WHERE tenant_id = @tenant",
            r => r.GetString(0), ("tenant", tenant.TenantId));
    }

    private async Task<Guid> InsertProfileRowAsync(
        TenantContext tenant, string table, string legacyId, bool deleted, int writtenHoursAgo, int? arrivedHoursAgo = null)
    {
        var id = Guid.CreateVersion7();
        var extra = table == "therapy_settings" ? ", dia, delay, is_default, is_externally_managed" : ", entries_json";
        var extraValues = table == "therapy_settings" ? ", 3, 0, false, false" : ", '[]'";
        await ExecuteAsync(
            $"""
            INSERT INTO {table} (id, tenant_id, timestamp, profile_name, legacy_id, deleted_at, deleted_by_user,
                                 sys_created_at, sys_updated_at{extra})
            VALUES (@id, @tenant, now(), 'p', @legacyId, CASE WHEN @deleted THEN now() END, false,
                    now() - make_interval(hours => @arrived), now() - make_interval(hours => @written){extraValues})
            """,
            ("id", id), ("tenant", tenant.TenantId), ("legacyId", legacyId), ("deleted", deleted), ("written", writtenHoursAgo), ("arrived", arrivedHoursAgo ?? writtenHoursAgo));
        return id;
    }

    private sealed record ProfileRowState(Guid Id, string LegacyId, bool Live, bool ByUser);

    private async Task<List<ProfileRowState>> ProfileRowStatesAsync(TenantContext tenant, string table)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            $"SELECT id, legacy_id, deleted_at IS NULL, deleted_by_user FROM {table} WHERE tenant_id = @tenant ORDER BY id",
            r => new ProfileRowState(r.GetGuid(0), r.GetString(1), r.GetBoolean(2), r.GetBoolean(3)), ("tenant", tenant.TenantId));
    }

    private async Task<List<string>> ProfileRowsAsync(TenantContext tenant)
    {
        var rows = new List<string>();
        foreach (var table in ProfileTables)
        {
            await using var conn = await OpenPostgresAsync();
            rows.AddRange(await conn.QueryAsync(
                $"SELECT '{table}:' || id || ':' || legacy_id || ':' || coalesce(deleted_at::text, '') || ':' || sys_updated_at FROM {table} WHERE tenant_id = @tenant ORDER BY id",
                r => r.GetString(0), ("tenant", tenant.TenantId)));
        }

        return rows;
    }

    /// <summary>A lower-case uuid with letters in its first and last groups, so one with either group alone in upper case differs from both cases.</summary>
    private static string Uuid() => "abcdef" + Guid.NewGuid().ToString()[6..30] + "abcdef";

    private static IEnumerable<string> Lowered(IEnumerable<string> ids) => ids.Select(id => LegacyIdCase.Stored(id)!);

    private async Task<TenantContext> TenantAsync()
    {
        var slug = "lid-" + Guid.NewGuid().ToString("N")[..8];
        var id = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Legacy id case");
        return new TenantContext(id, slug, "Legacy id case", true, false);
    }

    /// <summary>
    /// Glucose rows under ids of every shape, live and deleted, and state spans under an upper-case uuid and
    /// under the suspension key built from it.
    /// </summary>
    private async Task<List<string>> SeedMixedAsync(TenantContext tenant)
    {
        List<string> ids =
        [
            Uuid().ToUpperInvariant(),
            Uuid().ToUpperInvariant().Replace("-", ""),
            Uuid()[..9].ToUpperInvariant() + Uuid()[9..],
            Uuid(),
            ObjectId,
            "Uploader-ABC-" + Uuid()[..4],
            Uuid().ToUpperInvariant(),
        ];
        for (var i = 0; i < ids.Count; i++)
            await InsertGlucoseAsync(tenant, ids[i], deleted: i == 1, arrivedHoursAgo: i + 1);

        await ExecuteAsync(
            """
            INSERT INTO state_spans (id, tenant_id, category, state, start_timestamp, source, original_id, created_at, updated_at)
            VALUES (gen_random_uuid(), @tenant, 'Override', 's', now(), 'case-test', @id, now(), now())
            """,
            ("tenant", tenant.TenantId), ("id", ids[0]));
        await ExecuteAsync(
            """
            INSERT INTO state_spans (id, tenant_id, category, state, start_timestamp, source, original_id, created_at, updated_at)
            VALUES (gen_random_uuid(), @tenant, 'PumpMode', 'Suspended', now(), 'case-test', @id, now(), now())
            """,
            ("tenant", tenant.TenantId), ("id", PumpSuspensionSpanKeys.DeviceEventPrefix + ids[0]));
        return ids;
    }

    private async Task<Guid> InsertGlucoseAsync(TenantContext tenant, string legacyId, bool deleted, int arrivedHoursAgo)
    {
        var id = Guid.CreateVersion7();
        await ExecuteAsync(
            """
            INSERT INTO sensor_glucose (id, tenant_id, timestamp, mgdl, legacy_id, deleted_at, deleted_by_user, sys_created_at, sys_updated_at)
            VALUES (@id, @tenant, now(), 100, @legacyId, CASE WHEN @deleted THEN now() END, false,
                    now() - make_interval(hours => @arrived), now() - make_interval(hours => @arrived))
            """,
            ("id", id), ("tenant", tenant.TenantId), ("legacyId", legacyId), ("deleted", deleted), ("arrived", arrivedHoursAgo));
        return id;
    }

    private static JobCursor? CursorOf(JobOutcome outcome) => outcome.Should().BeOfType<JobOutcome.Resumed>().Subject.Cursor;

    private static bool HasWalked(JobOutcome outcome) => CursorOf(outcome) is { Page: < 0 };

    /// <summary>The cursor of a job whose walks are done and that last ran <paramref name="hoursAgo"/>.</summary>
    private static JobCursor LastRun(int hoursAgo) => new(At: DateTimeOffset.UtcNow.AddHours(-hoursAgo), Page: -1);

    private async Task<int> WalkAsync(TenantContext tenant, int rowsPerStep, bool profile = false)
    {
        var runs = 1;
        var outcome = await RunOnceAsync(tenant, null, rowsPerStep, stepsPerRun: 1000, profile);
        for (; !HasWalked(outcome); runs++)
            outcome = await RunOnceAsync(tenant, CursorOf(outcome), rowsPerStep, 1000, profile);
        return runs;
    }

    private async Task<JobOutcome> RunOnceAsync(
        TenantContext tenant, JobCursor? cursor, int rowsPerStep, int stepsPerRun, bool profile = false)
    {
        IScheduledJob job = profile
            ? new LegacyIdCaseProfileBackfillJob(NullLogger<LegacyIdCaseProfileBackfillJob>.Instance, stepsPerRun)
            : new LegacyIdCaseBackfillJob(NullLogger<LegacyIdCaseBackfillJob>.Instance, stepsPerRun);
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(job.Name));
        var backfill = new LegacyIdCaseBackfill(scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>(), rowsPerStep);
        var provider = new WithBackfill(scope.ServiceProvider, backfill);
        return await job.RunAsync(new JobRun(tenant, cursor, 0, provider, DateTimeOffset.UtcNow), default);
    }

    private sealed class WithBackfill(IServiceProvider inner, ILegacyIdCaseBackfill backfill) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(ILegacyIdCaseBackfill) ? backfill : inner.GetService(serviceType);
    }

    private async Task<List<string>> LegacyIdsAsync(TenantContext tenant, string table, string column)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            $"SELECT {column} FROM {table} WHERE tenant_id = @tenant", r => r.GetString(0), ("tenant", tenant.TenantId));
    }

    private async Task<List<DateTime>> UpdateStampsAsync(TenantContext tenant)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            "SELECT sys_updated_at FROM sensor_glucose WHERE tenant_id = @tenant ORDER BY id", r => r.GetDateTime(0),
            ("tenant", tenant.TenantId));
    }

    private sealed record GlucoseRow(Guid Id, string LegacyId, bool Live);

    private async Task<List<GlucoseRow>> GlucoseAsync(TenantContext tenant)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            "SELECT id, legacy_id, deleted_at IS NULL FROM sensor_glucose WHERE tenant_id = @tenant ORDER BY id",
            r => new GlucoseRow(r.GetGuid(0), r.GetString(1), r.GetBoolean(2)), ("tenant", tenant.TenantId));
    }

    private async Task<List<string>> RowsAsync(TenantContext tenant)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            "SELECT id || ':' || legacy_id || ':' || coalesce(deleted_at::text, '') || ':' || sys_updated_at FROM sensor_glucose WHERE tenant_id = @tenant ORDER BY id",
            r => r.GetString(0), ("tenant", tenant.TenantId));
    }

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync(sql, parameters);
    }
}
