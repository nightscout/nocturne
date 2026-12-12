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
/// The <c>legacy-id-case-backfill</c> job lower-cases each tenant's uuid-shaped legacy ids stored in another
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

        await RunToDoneAsync(main, rowsPerStep: 2);

        (await LegacyIdsAsync(main, "sensor_glucose", "legacy_id")).Should().BeEquivalentTo(Lowered(mainIds));
        (await LegacyIdsAsync(main, "state_spans", "original_id")).Should().BeEquivalentTo(
            Lowered([mainIds[0]]).Append(PumpSuspensionSpanKeys.OfTreatment(mainIds[0])),
            "a key built from a uuid legacy id is lowered with it");
        (await LegacyIdsAsync(other, "sensor_glucose", "legacy_id")).Should().BeEquivalentTo(
            otherIds, "a run changes its own tenant's rows only");
        (await UpdateStampsAsync(main)).Should().Equal(stampsBefore, "what a row serves does not change, so history is not sent it again");

        await RunToDoneAsync(other, rowsPerStep: 2);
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
        for (var outcome = await RunOnceAsync(tenant, cursor, 2, 1); outcome is JobOutcome.Resumed resumed; runs++)
            outcome = await RunOnceAsync(tenant, resumed.Cursor, 2, 1);

        runs.Should().BeGreaterThan(1);
        (await LegacyIdsAsync(tenant, "sensor_glucose", "legacy_id")).Should().BeEquivalentTo(Lowered(ids));

        var after = await RowsAsync(tenant);
        await RunToDoneAsync(tenant, rowsPerStep: 2);
        (await RowsAsync(tenant)).Should().Equal(after, "a second pass finds nothing to change");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Of_live_rows_holding_one_uuid_in_different_cases_only_the_first_to_arrive_stays_live(bool upperFirst)
    {
        var tenant = await TenantAsync();
        var uuid = Uuid();
        var (first, second) = upperFirst ? (uuid.ToUpperInvariant(), uuid) : (uuid, uuid.ToUpperInvariant());
        var mixed = uuid[..9].ToUpperInvariant() + uuid[9..];
        var kept = await InsertGlucoseAsync(tenant, first, deleted: false, arrivedHoursAgo: 3);
        await InsertGlucoseAsync(tenant, second, deleted: false, arrivedHoursAgo: 2);
        await InsertGlucoseAsync(tenant, mixed, deleted: false, arrivedHoursAgo: 1);
        await InsertGlucoseAsync(tenant, uuid.ToUpperInvariant().Replace("-", ""), deleted: true, arrivedHoursAgo: 4);

        await RunToDoneAsync(tenant, rowsPerStep: 2);

        var rows = await GlucoseAsync(tenant);
        rows.Select(r => r.LegacyId).Should().BeEquivalentTo([uuid, uuid, uuid, uuid.Replace("-", "")]);
        rows.Where(r => r.Live).Select(r => r.Id).Should().Equal(
            [kept], "the unique index allows one live row per id, and the copy that arrived first is the record");

        await using var conn = await OpenPostgresAsync();
        (await conn.QueryAsync(
                """
                SELECT deleted_by_user, sys_updated_at > now() - interval '10 minutes' FROM sensor_glucose
                WHERE tenant_id = @tenant AND deleted_at IS NOT NULL AND sys_created_at > now() - interval '150 minutes'
                """,
                r => (ByUser: r.GetBoolean(0), Stamped: r.GetBoolean(1)), ("tenant", tenant.TenantId)))
            .Should().Equal([(false, true), (false, true)], "a retired copy is the system's delete, re-creatable and sent to history");
    }

    [Fact]
    public async Task It_lower_cases_the_recreation_blocks_kept_under_a_uuid_legacy_id_and_keeps_the_first_deleted_of_a_block_held_twice()
    {
        var tenant = await TenantAsync();
        var (twice, once) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
        var originalId = Guid.NewGuid().ToString().ToUpperInvariant();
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

        await RunToDoneAsync(tenant, rowsPerStep: 1);

        await using var conn = await OpenPostgresAsync();
        (await conn.QueryAsync(
                "SELECT record_table || ':' || key_kind || ':' || key || ':' || coalesce(data_source, '') || ':' || coalesce(device, '') FROM recreation_blocks WHERE tenant_id = @tenant",
                r => r.GetString(0), ("tenant", tenant.TenantId)))
            .Should().BeEquivalentTo(
                $"sensor_glucose:legacy_id:{twice}:first-source:first-device", $"boluses:legacy_id:{once}::",
                $"foods:original_id:{originalId}::", $"sensor_glucose:legacy_id:{ObjectId}::");
    }

    /// <summary>A lower-case uuid that holds letters in its first group, so its upper case differs from it there.</summary>
    private static string Uuid() => "abcdef" + Guid.NewGuid().ToString()[6..];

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
            ("tenant", tenant.TenantId), ("id", PumpSuspensionSpanKeys.TreatmentPrefix + ids[0]));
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

    private async Task<int> RunToDoneAsync(TenantContext tenant, int rowsPerStep)
    {
        var runs = 1;
        var outcome = await RunOnceAsync(tenant, null, rowsPerStep, stepsPerRun: 1000);
        for (; outcome is JobOutcome.Resumed resumed; runs++)
            outcome = await RunOnceAsync(tenant, resumed.Cursor, rowsPerStep, 1000);
        outcome.Should().Be(JobOutcome.Done);
        return runs;
    }

    private async Task<JobOutcome> RunOnceAsync(TenantContext tenant, JobCursor? cursor, int rowsPerStep, int stepsPerRun)
    {
        await using var scope = TenantJobScope.Open(
            Fixture.Services, tenant, JobScheduler.AuditEndpointOf(LegacyIdCaseBackfillJob.JobName));
        var backfill = new LegacyIdCaseBackfill(scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>(), rowsPerStep);
        var provider = new WithBackfill(scope.ServiceProvider, backfill);
        var job = new LegacyIdCaseBackfillJob(NullLogger<LegacyIdCaseBackfillJob>.Instance, stepsPerRun);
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
