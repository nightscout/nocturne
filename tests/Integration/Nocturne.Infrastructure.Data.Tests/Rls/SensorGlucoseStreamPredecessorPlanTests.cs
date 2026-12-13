using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// The previous-reading read a derived trend makes per evaluated reading ranges
/// <c>ix_sensor_glucose_tenant_timestamp</c> over the 15 minutes before the reading, since it has to
/// see the duplicate copies the partial list indexes leave out. The reads of the stream read their
/// duplicate groups in statements of their own, before or after the stream query. The index tests
/// capture the stream query, the last the read sends, and explain it as <c>nocturne_app</c>. Four other
/// tenants hold readings over the same minutes, so ranging the cross-tenant timestamp index would read
/// theirs too. The group reads are covered by <see cref="EachQueryReadsTheLinksOnceAsync"/>, which
/// explains every query a read sends.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class SensorGlucoseStreamPredecessorPlanTests(RlsCompletenessFixture fx)
{
    private const int Rows = 20_000;
    private const int OtherTenants = 4;

    [Fact]
    public async Task The_previous_reading_read_ranges_the_tenant_timestamp_index()
    {
        for (var i = 0; i < OtherTenants; i++)
            await SeedReadingsAsync(Guid.NewGuid());
        var tenant = Guid.NewGuid();
        await SeedReadingsAsync(tenant);
        await SeedLinksAsync(tenant);

        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);

        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql(conn)
            .AddInterceptors(capture)
            .Options) { TenantId = tenant };

        var repository = new SensorGlucoseRepository(
            new TestNocturneDbContextFactory(ctx),
            new Mock<IDuplicateLinker>().Object,
            new Mock<IAuditContext>().Object,
            NullLogger<SensorGlucoseRepository>.Instance);
        var at = DateTime.UtcNow.AddHours(-2);
        var reading = new SensorGlucose
        {
            Id = Guid.NewGuid(), Timestamp = at, Mgdl = 100, DataSource = "xdrip", Device = "g7",
        };
        (await repository.GetStreamPredecessorAsync(reading, at.AddMinutes(-15))).Should().NotBeNull();

        var plan = await QueryPlans.ExplainAsync(conn, capture.Command!);
        plan.Descendants("Node Type").Should().NotContain("Seq Scan", plan.ToString());
        plan.Descendants("Index Name").Should().Contain("ix_sensor_glucose_tenant_timestamp", plan.ToString());
    }

    /// <summary>
    /// The previous-reading read of a copy reads its own group apart from the stream, so no query it
    /// sends joins the tenant's links to themselves, which PostgreSQL plans as a nested loop over all of
    /// them when the tables have not been analysed.
    /// </summary>
    [Fact]
    public Task The_previous_reading_read_of_a_copy_reads_the_links_once_per_query() =>
        EachQueryReadsTheLinksOnceAsync(async (repository, copy) =>
            (await repository.GetStreamPredecessorAsync(copy, copy.Timestamp.AddMinutes(-15))).Should().NotBeNull());

    /// <summary>The recent readings read of a copy reads the groups of the copies it holds the same way.</summary>
    [Fact]
    public Task The_recent_readings_read_of_a_copy_reads_the_links_once_per_query() =>
        EachQueryReadsTheLinksOnceAsync(async (repository, copy) =>
            (await repository.GetStreamSeriesAsync(copy, copy.Timestamp.AddMinutes(-180)))
                .Should().Contain(row => row.DuplicateOf != null));

    /// <summary>Replay's page of hidden readings reads the groups of the copies it holds the same way.</summary>
    [Fact]
    public Task The_hidden_readings_read_reads_the_links_once_per_query() =>
        EachQueryReadsTheLinksOnceAsync(async (repository, copy) =>
            (await repository.GetHiddenAsync(copy.Timestamp.AddMinutes(-180), copy.Timestamp, 100, null, null))
                .Should().Contain(row => row.DuplicateOf != null));

    /// <summary>
    /// Runs <paramref name="read"/> with the tenant's newest non-primary copy and explains every query it
    /// sends as <c>nocturne_app</c>.
    /// </summary>
    private async Task EachQueryReadsTheLinksOnceAsync(Func<SensorGlucoseRepository, SensorGlucose, Task> read)
    {
        var tenant = Guid.NewGuid();
        await SeedReadingsAsync(tenant);
        await SeedLinksAsync(tenant);
        await MarkCopiesAsync(tenant);

        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        SensorGlucose copy;
        await using (var newest = conn.CreateCommand())
        {
            newest.CommandText = """
                SELECT id, timestamp, data_source FROM sensor_glucose
                WHERE is_duplicate ORDER BY timestamp DESC LIMIT 1
                """;
            await using var row = await newest.ExecuteReaderAsync();
            (await row.ReadAsync()).Should().BeTrue();
            copy = new SensorGlucose
            {
                Id = row.GetGuid(0),
                Timestamp = row.GetDateTime(1),
                Mgdl = 100,
                DataSource = row.GetString(2),
                Device = "g7",
            };
        }

        var capture = new QueryPlans.LastReaderCapture();
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql(conn)
            .AddInterceptors(capture)
            .Options;
        await using var ctx = new NocturneDbContext(options) { TenantId = tenant };

        var repository = new SensorGlucoseRepository(
            new TestNocturneDbContextFactory(ctx),
            new Mock<IDuplicateLinker>().Object,
            new Mock<IAuditContext>().Object,
            NullLogger<SensorGlucoseRepository>.Instance);
        await read(repository, copy);

        capture.Commands.Should().NotBeEmpty();
        foreach (var command in capture.Commands)
        {
            var plan = await QueryPlans.ExplainAsync(conn, command);
            plan.Descendants("Relation Name").Count(r => r == "linked_records")
                .Should().BeLessThanOrEqualTo(1, plan.ToString());
        }
    }

    /// <summary>
    /// The recent readings a windowed alert condition reads range the same index over the 180 minutes
    /// before the newest reading.
    /// </summary>
    [Fact]
    public async Task The_recent_readings_read_ranges_the_tenant_timestamp_index()
    {
        for (var i = 0; i < OtherTenants; i++)
            await SeedReadingsAsync(Guid.NewGuid());
        var tenant = Guid.NewGuid();
        await SeedReadingsAsync(tenant);
        await SeedLinksAsync(tenant);

        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);

        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql(conn)
            .AddInterceptors(capture)
            .Options) { TenantId = tenant };

        var repository = new SensorGlucoseRepository(
            new TestNocturneDbContextFactory(ctx),
            new Mock<IDuplicateLinker>().Object,
            new Mock<IAuditContext>().Object,
            NullLogger<SensorGlucoseRepository>.Instance);
        var at = DateTime.UtcNow.AddHours(-4);
        var newest = new SensorGlucose
        {
            Id = Guid.NewGuid(), Timestamp = at, Mgdl = 100, DataSource = "xdrip", Device = "g7",
        };
        (await repository.GetStreamSeriesAsync(newest, at.AddMinutes(-180))).Should().NotBeEmpty();

        var plan = await QueryPlans.ExplainAsync(conn, capture.Command!);
        plan.Descendants("Node Type").Should().NotContain("Seq Scan", plan.ToString());
        plan.Descendants("Index Name").Should().Contain("ix_sensor_glucose_tenant_timestamp", plan.ToString());
    }

    /// <summary>Flags the readings whose link is not their group's primary, as the linker does.</summary>
    private async Task MarkCopiesAsync(Guid tenant)
    {
        await using var conn = await fx.OpenMigratorConnectionAsync();
        await conn.PinTenantAsync(tenant);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE sensor_glucose SET is_duplicate = true
            WHERE tenant_id = @tid
              AND id IN (SELECT record_id FROM linked_records WHERE tenant_id = @tid AND NOT is_primary)
            """;
        cmd.Parameters.AddWithValue("tid", tenant);
        await cmd.ExecuteNonQueryAsync();
    }

    private Task SeedReadingsAsync(Guid tenant) =>
        PlanTestSupport.SeedAsync(
            fx, tenant, "sensor_glucose",
            "(id, tenant_id, timestamp, mgdl, data_source, device, sys_created_at, sys_updated_at)",
            "gen_random_uuid(), @tid, date_trunc('minute', now()) - make_interval(mins => g), 100 + g % 50, (ARRAY['dexcom-connector','xdrip'])[1 + g % 2], 'g7', now(), now()",
            Rows);

    /// <summary>One duplicate group per pair of the tenant's readings, as a busy two-uploader tenant has.</summary>
    private async Task SeedLinksAsync(Guid tenant)
    {
        await using var conn = await fx.OpenMigratorConnectionAsync();
        await conn.PinTenantAsync(tenant);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO linked_records (id, tenant_id, canonical_id, record_type, record_id, source_timestamp, data_source, is_primary, sys_created_at)
                SELECT gen_random_uuid(), @tid,
                       md5(@tid::text || (r.n / 2)::text)::uuid,
                       'sensorglucose', r.id, (extract(epoch FROM r.timestamp) * 1000)::bigint, r.data_source, r.n % 2 = 0, now()
                FROM (SELECT id, timestamp, data_source, row_number() OVER (ORDER BY timestamp) AS n
                      FROM sensor_glucose WHERE tenant_id = @tid) r
                """;
            cmd.Parameters.AddWithValue("tid", tenant);
            await cmd.ExecuteNonQueryAsync();
        }

        await using var analyze = conn.CreateCommand();
        analyze.CommandText = "ANALYZE linked_records";
        await analyze.ExecuteNonQueryAsync();
    }
}
