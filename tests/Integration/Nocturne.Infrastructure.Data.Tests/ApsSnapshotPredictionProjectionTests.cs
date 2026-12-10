using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// <see cref="ApsSnapshotRepository.GetPredictionsAsync"/> against PostgreSQL, read as
/// <c>nocturne_app</c>: the thinning is the <c>DISTINCT ON</c> the query sends, and the blob columns
/// it must not read are visible only in that statement.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class ApsSnapshotPredictionProjectionTests(RlsCompletenessFixture fx)
{
    private static readonly DateTime Start = new(2024, 6, 10, 0, 0, 0, DateTimeKind.Utc);
    private const string Blob = """{"reason":"a large decision blob"}""";

    private sealed record Row(
        DateTime At,
        string Device = "openaps://phone",
        bool Enacted = false,
        string? Iob = "[120,118]",
        string? Default = null,
        bool Deleted = false,
        DateTime? PredictedStart = null,
        bool NoPredictedStart = false,
        bool? ClosedLoop = null);

    [Fact]
    public async Task Thins_to_one_per_device_per_five_minutes_preferring_the_enacted()
    {
        var tenant = await SeedAsync(
            new Row(Start.AddMinutes(1), Iob: "[1]"),
            new Row(Start.AddMinutes(2), Enacted: true, Iob: "[2]"),
            new Row(Start.AddMinutes(4), Iob: "[3]"),
            new Row(Start.AddMinutes(1), Device: "openaps://other", Iob: "[4]"),
            new Row(Start.AddMinutes(6), Iob: "[5]"),
            new Row(Start.AddMinutes(7), Iob: "[6]"));

        var (points, _) = await ReadAsync(tenant);

        points.Select(p => (p.Device, p.IobJson)).Should().BeEquivalentTo(
            [("openaps://phone", "[2]"), ("openaps://other", "[4]"), ("openaps://phone", "[6]")],
            "the enacted snapshot wins its bucket over newer ones; with none enacted the newest wins");
        points.Select(p => p.PredictedStart).Should().BeInAscendingOrder();
        points.Should().OnlyContain(p => p.PredictedStart.Kind == DateTimeKind.Utc);
    }

    [Fact]
    public async Task Windows_and_buckets_on_the_prediction_start()
    {
        var tenant = await SeedAsync(
            new Row(Start.AddMinutes(6), Iob: "[1]", PredictedStart: Start.AddMinutes(4)),
            new Row(Start.AddMinutes(7), Iob: "[2]", PredictedStart: Start.AddMinutes(7)),
            new Row(Start.AddMinutes(8), Iob: "[3]", PredictedStart: Start.AddMinutes(3)),
            new Row(Start.AddMinutes(1), Iob: "[4]", PredictedStart: Start.AddMinutes(-1)),
            new Row(Start.AddHours(1).AddMinutes(2), Iob: "[5]", PredictedStart: Start.AddMinutes(58)));

        var (points, _) = await ReadAsync(tenant);

        points.Select(p => p.IobJson).Should().Equal(
            ["[3]", "[2]", "[5]"],
            "[3] shares [1]'s bucket by start though not by timestamp, [4] started before the window, and [5] within it though stored after");
    }

    [Fact]
    public async Task Drops_the_default_copy_beside_orefs_curves()
    {
        var tenant = await SeedAsync(new Row(Start.AddMinutes(1), Iob: "[120]", Default: "[120]"));

        var (points, _) = await ReadAsync(tenant);

        points.Should().ContainSingle().Which.DefaultJson.Should().BeNull();
    }

    [Fact]
    public async Task Leaves_out_snapshots_without_curves_deleted_or_outside_the_window()
    {
        var tenant = await SeedAsync(
            new Row(Start.AddMinutes(1), Iob: null),
            new Row(Start.AddMinutes(6), Deleted: true),
            new Row(Start.AddMinutes(11), NoPredictedStart: true),
            new Row(Start.AddHours(-1)),
            new Row(Start.AddDays(1)),
            new Row(Start.AddMinutes(16), Iob: null, Default: "[130,125]"));

        var (points, _) = await ReadAsync(tenant);

        var only = points.Should().ContainSingle().Subject;
        only.DefaultJson.Should().Be("[130, 125]", "PostgreSQL normalises the jsonb it returns");
        only.AidAlgorithm.Should().Be(AidAlgorithm.AndroidAps);
    }

    [Fact]
    public async Task Reads_only_the_tenants_own_rows()
    {
        var mine = await SeedAsync(new Row(Start.AddMinutes(1), Iob: "[1]"));
        await SeedAsync(new Row(Start.AddMinutes(1), Iob: "[2]"));

        var (points, _) = await ReadAsync(mine);

        points.Select(p => p.IobJson).Should().Equal("[1]");
    }

    [Fact]
    public async Task Does_not_read_the_json_blobs()
    {
        var tenant = await SeedAsync(new Row(Start.AddMinutes(1)));

        var (points, statements) = await ReadAsync(tenant);

        points.Should().ContainSingle();
        var query = statements.Should().ContainSingle(s => s.Contains("aps_snapshots")).Subject;
        query.Should().NotContain("suggested_json").And.NotContain("enacted_json").And.NotContain("loop_json")
            .And.NotContain("additional_properties").And.NotContain("*");
    }

    [Fact]
    public async Task Iob_cob_points_carry_each_snapshots_closed_loop_state()
    {
        var tenant = await SeedAsync(
            new Row(Start.AddMinutes(1), ClosedLoop: false),
            new Row(Start.AddMinutes(2), ClosedLoop: true),
            new Row(Start.AddMinutes(3), ClosedLoop: null));

        var points = await ReadAsync(tenant, (repository, from, to) => repository.GetIobCobPointsAsync(from, to));

        points.Select(p => p.ClosedLoop).Should().Equal(false, true, null);
    }

    private sealed record CobRow(
        DateTime At,
        string System,
        double? Cob = null,
        string? Suggested = null,
        string? Enacted = null,
        string? Loop = null,
        string? LegacyId = null,
        bool Deleted = false,
        double? Iob = null,
        double? BolusIob = null,
        double? BasalIob = null,
        string? Extras = null,
        Guid? CorrelationId = null);

    [Fact]
    public async Task Iob_cob_points_carry_the_facts_the_device_cob_rule_reads_without_the_blobs()
    {
        var curve = string.Join(",", Enumerable.Range(0, 200));
        var bulkyPredictions = "{\"COB\":30,\"timestamp\":\"2024-06-10T00:01:00Z\",\"predBGs\":{\"COB\":[" + curve + "]}}";
        var tenant = await SeedCobRowsAsync(
            new CobRow(Start.AddMinutes(1), "AndroidAps", Cob: 5, Suggested: bulkyPredictions,
                Enacted: """{"COB":31,"timestamp":"2024-06-10T00:02:00Z"}""", LegacyId: "abc"),
            new CobRow(Start.AddMinutes(2), "Loop", Cob: 12, Loop: """{"cob":{"cob":12,"timestamp":"2024-06-10T00:01:30Z"}}"""),
            new CobRow(Start.AddMinutes(3), "OpenAps", Cob: 9, Suggested: """{"COB":"text","timestamp":"2024-06-10T00:03:00Z"}"""),
            new CobRow(Start.AddMinutes(4), "Trio", Cob: 7),
            new CobRow(Start.AddMinutes(5), "Trio", Cob: 8, Deleted: true));
        var recorder = new StatementRecorder();

        var points = await ReadAsync(tenant, (repository, from, to) => repository.GetIobCobPointsAsync(from, to), recorder);

        points.Select(p => p.CobFacts).Should().Equal(
            new ApsCobFacts(AidAlgorithm.AndroidAps, true, null, 31, "2024-06-10T00:02:00Z", 30, "2024-06-10T00:01:00Z"),
            new ApsCobFacts(AidAlgorithm.Loop, false, "2024-06-10T00:01:30Z"),
            new ApsCobFacts(AidAlgorithm.OpenAps, false, null, null, null, null, "2024-06-10T00:03:00Z"),
            new ApsCobFacts(AidAlgorithm.Trio));
        points.Select(p => p.Cob).Should().Equal(5, 12, 9, 7);
        var query = recorder.All.Should().ContainSingle(s => s.Contains("aps_snapshots")).Subject;
        query.Should().NotContain("predicted_").And.NotContain("*").And.NotMatchRegex("additional_properties(?!->)");
        System.Diagnostics.Debug.WriteLine(query);
    }

    [Fact]
    public async Task Iob_cob_points_carry_the_facts_the_device_iob_rule_reads()
    {
        var status = Guid.NewGuid();
        var tenant = await SeedCobRowsAsync(
            new CobRow(Start.AddMinutes(1), "AndroidAps", Iob: 1.5, BolusIob: 0.4, BasalIob: 0.2, CorrelationId: status,
                Extras: """{"uploaded:openaps":{"iob":{"time":"2024-06-10T00:00:30Z","timestamp":"2024-06-10T00:00:20Z","activity":0.0123}}}"""),
            new CobRow(Start.AddMinutes(2), "Loop", Iob: 2.5, BasalIob: 0.3,
                Loop: """{"iob":{"iob":2.5,"timestamp":"2024-06-10T00:01:40Z"}}""",
                Extras: """{"uploaded:openaps":{"iob":{"time":"2024-06-10T00:00:10Z","activity":0.5}}}"""),
            new CobRow(Start.AddMinutes(3), "OpenAps", Iob: 0.9));

        var points = await ReadAsync(tenant, (repository, from, to) => repository.GetIobCobPointsAsync(from, to));

        points.Select(p => (p.Iob, p.IobMills, p.BolusIob, p.BasalIob, p.IobActivity, p.Device, p.CorrelationId)).Should().Equal(
            (1.5, Start.AddSeconds(30).ToMills(), 0.4, 0.2, 0.0123, "openaps://phone", status),
            (2.5, Start.AddSeconds(100).ToMills(), null, 0.3, null, "openaps://phone", null),
            (0.9, null, null, null, null, "openaps://phone", null));
    }

    [Fact]
    public async Task Iob_cob_points_choose_the_same_device_cob_as_the_stored_snapshots_do()
    {
        var tenant = await SeedCobRowsAsync(
            new CobRow(Start.AddMinutes(1), "Loop", Cob: 11, Loop: """{"cob":{"cob":11,"timestamp":"2024-06-10T00:00:10Z"}}"""),
            new CobRow(Start.AddMinutes(5), "AndroidAps", Cob: 5, Enacted: """{"COB":22,"timestamp":"2024-06-10T00:04:00Z"}"""),
            new CobRow(Start.AddMinutes(6), "OpenAps", Cob: 33, LegacyId: "abc"),
            new CobRow(Start.AddMinutes(7), "OpenAps", Cob: 44));

        var points = await ReadAsync(tenant, (repository, from, to) => repository.GetIobCobPointsAsync(from, to));

        points.Select(p => ApsStoredColumns.DeviceCob(p.Cob, p.Timestamp.ToMills(), p.CobFacts)).Should().Equal(
            (11.0, Start.AddSeconds(10).ToMills()),
            (22.0, Start.AddMinutes(4).ToMills()),
            null,
            (44.0, Start.AddMinutes(7).ToMills()));
    }

    [Fact]
    public async Task Iob_cob_points_choose_the_same_device_cob_as_the_points_of_the_snapshots_read_back()
    {
        var tenant = await SeedCobRowsAsync(
            new CobRow(Start.AddMinutes(1), "AndroidAps", Cob: 5,
                Enacted: """{"COB":22,"timestamp":"2024-06-10T00:00:50Z","duration":30}"""),
            new CobRow(Start.AddMinutes(2), "AndroidAps", Cob: 30,
                Suggested: """{"COB":25,"timestamp":"2024-06-10T00:01:58Z","duration":30.5}"""),
            new CobRow(Start.AddMinutes(3), "OpenAps", Cob: 9,
                Suggested: """{"COB":"text","timestamp":"2024-06-10T00:02:58Z"}"""),
            new CobRow(Start.AddMinutes(4), "Trio", Cob: 8,
                Suggested: """{"COB":20,"timestamp":1718000000000}"""),
            new CobRow(Start.AddMinutes(5), "Trio", Cob: 8,
                Suggested: """{"COB":20.50,"timestamp":null}""", Enacted: """{"COB":true}"""),
            new CobRow(Start.AddMinutes(6), "Loop", Cob: 12,
                Loop: """{"cob":{"cob":12,"timestamp":"2024-06-10T00:05:30Z"},"iob":{"iob":"x"}}"""),
            new CobRow(Start.AddMinutes(7), "Loop", Cob: 13, Loop: """{"cob":{"cob":13,"timestamp":1718000000000}}"""),
            new CobRow(Start.AddMinutes(8), "OpenAps", Cob: 40, Suggested: """{"timestamp":"2024-06-10T00:07:00Z"}""", LegacyId: "abc"),
            new CobRow(Start.AddMinutes(9), "OpenAps", Cob: 41, Suggested: """{"timestamp":"2024-06-10T00:08:00Z"}"""),
            new CobRow(Start.AddMinutes(10), "OpenAps", Cob: 42),
            new CobRow(Start.AddMinutes(11), "OpenAps", Cob: 43, Suggested: "[1,2]", Enacted: "\"text\""),
            new CobRow(Start.AddMinutes(12), "OpenAps", Cob: 44, Suggested: """{"COB":1e400,"timestamp":"2024-06-10T00:11:00Z"}"""),
            new CobRow(Start.AddMinutes(13), "OpenAps", Cob: 45, Suggested: """{"COB":1e-400,"timestamp":"2024-06-10T00:12:00Z"}"""),
            new CobRow(Start.AddMinutes(14), "OpenAps", Iob: 1.5, BolusIob: 0.4, BasalIob: 0.2, CorrelationId: Guid.NewGuid(),
                Extras: """{"uploaded:openaps":{"iob":{"time":"2024-06-10T00:13:30Z","timestamp":"2024-06-10T00:13:20Z","activity":0.0123}}}"""),
            new CobRow(Start.AddMinutes(15), "OpenAps", Iob: 1.5,
                Extras: """{"uploaded:openaps":{"iob":{"time":"","timestamp":"2024-06-10T00:14:20\u005A","activity":1e-400}}}"""),
            new CobRow(Start.AddMinutes(16), "AndroidAps", Iob: 1.5,
                Extras: """{"uploaded:openaps":{"iob":{"time":5,"timestamp":null,"activity":"0.5"}}}"""),
            new CobRow(Start.AddMinutes(17), "Trio", Iob: 1.5, Extras: """{"uploaded:openaps":{"iob":"x"}}"""),
            new CobRow(Start.AddMinutes(18), "Trio", Iob: 1.5, Extras: """{"uploaded:openaps":[1]}"""),
            new CobRow(Start.AddMinutes(19), "OpenAps", Iob: 1.5,
                Extras: """{"uploaded:openaps":{"iob":{"time":"2024-06-10T00:18:00Z","activity":1e400}}}"""),
            new CobRow(Start.AddMinutes(20), "Loop", Iob: 2.5,
                Loop: """{"iob":{"iob":"x","timestamp":"2024-06-10T00:19:40Z"}}""",
                Extras: """{"uploaded:openaps":{"iob":{"time":"2024-06-10T00:19:10Z","activity":0.5}}}"""),
            new CobRow(Start.AddMinutes(21), "Loop", Iob: 2.5, Loop: """{"iob":{"timestamp":1718000000000}}"""),
            new CobRow(Start.AddMinutes(22), "Loop", Iob: 2.5, Loop: """{"iob":[1]}"""));

        var (series, snapshots) = await ReadAsync(tenant, async (repository, from, to) =>
            (await repository.GetIobCobPointsAsync(from, to),
                await repository.GetAsync(from, to, null, null, 100, 0, false)));

        series.Should().HaveCount(22);
        snapshots.Should().HaveCount(22);
        var snapshotPoints = snapshots.OrderBy(x => x.Timestamp).Select(ApsStoredColumns.IobCobPoint).ToList();
        series.Select(p => ApsStoredColumns.DeviceCob(p.Cob, p.Timestamp.ToMills(), p.CobFacts)).Should().Equal(
            snapshotPoints.Select(p => ApsStoredColumns.DeviceCob(p.Cob, p.Timestamp.ToMills(), p.CobFacts)));
        series.Select(p => (p.Iob, p.IobMills, p.BolusIob, p.BasalIob, p.IobActivity, p.Device, p.CorrelationId)).Should().Equal(
            snapshotPoints.Select(p => (p.Iob, p.IobMills, p.BolusIob, p.BasalIob, p.IobActivity, p.Device, p.CorrelationId)));
        series.Select(p => p.IobMills).Should().Contain(
            [Start.AddMinutes(13).AddSeconds(30).ToMills(), Start.AddMinutes(14).AddSeconds(20).ToMills(),
                Start.AddMinutes(18).ToMills(), Start.AddMinutes(19).AddSeconds(40).ToMills()]);
    }

    [Fact]
    public async Task Iob_cob_points_include_the_rows_stamped_exactly_at_both_bounds()
    {
        var tenant = await SeedCobRowsAsync(
            new CobRow(Start.AddSeconds(-1), "Trio", Cob: 1),
            new CobRow(Start, "Trio", Cob: 2),
            new CobRow(Start.AddHours(1), "Trio", Cob: 3),
            new CobRow(Start.AddHours(1).AddSeconds(1), "Trio", Cob: 4));

        var points = await ReadAsync(tenant, (repository, from, to) => repository.GetIobCobPointsAsync(from, to));

        points.Select(p => p.Cob).Should().Equal(2, 3);
    }

    private async Task<Guid> SeedAsync(params Row[] rows)
    {
        var tenant = Guid.NewGuid();
        await using var conn = await fx.OpenMigratorConnectionAsync();
        await conn.SeedTenantAsync(tenant, $"pred-{tenant:N}", "prediction-projection-test");
        await conn.PinTenantAsync(tenant);

        foreach (var row in rows)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO aps_snapshots (id, tenant_id, timestamp, device, aps_system, enacted,
                    predicted_start_timestamp, predicted_default_json, predicted_iob_json,
                    suggested_json, enacted_json, loop_json, closed_loop, deleted_at, sys_created_at, sys_updated_at)
                VALUES (gen_random_uuid(), @tid, @at, @device, 'AndroidAps', @enacted,
                    @predictedStart, @default::jsonb, @iob::jsonb,
                    @blob::jsonb, @blob::jsonb, @blob::jsonb, @closedLoop, @deleted, now(), now())
                """;
            cmd.Parameters.AddWithValue("tid", tenant);
            cmd.Parameters.AddWithValue("at", row.At);
            cmd.Parameters.AddWithValue("device", row.Device);
            cmd.Parameters.AddWithValue("enacted", row.Enacted);
            cmd.Parameters.AddWithValue("predictedStart", row.NoPredictedStart ? DBNull.Value : row.PredictedStart ?? row.At);
            cmd.Parameters.AddWithValue("default", (object?)row.Default ?? DBNull.Value);
            cmd.Parameters.AddWithValue("iob", (object?)row.Iob ?? DBNull.Value);
            cmd.Parameters.AddWithValue("blob", Blob);
            cmd.Parameters.AddWithValue("closedLoop", (object?)row.ClosedLoop ?? DBNull.Value);
            cmd.Parameters.AddWithValue("deleted", row.Deleted ? DateTime.UtcNow : DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        return tenant;
    }

    private async Task<Guid> SeedCobRowsAsync(params CobRow[] rows)
    {
        var tenant = Guid.NewGuid();
        await using var conn = await fx.OpenMigratorConnectionAsync();
        await conn.SeedTenantAsync(tenant, $"cob-{tenant:N}", "iob-cob-projection-test");
        await conn.PinTenantAsync(tenant);

        foreach (var row in rows)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO aps_snapshots (id, tenant_id, timestamp, device, aps_system, enacted, cob,
                    iob, bolus_iob, basal_iob, additional_properties, correlation_id,
                    suggested_json, enacted_json, loop_json, legacy_id, deleted_at, sys_created_at, sys_updated_at)
                VALUES (gen_random_uuid(), @tid, @at, 'openaps://phone', @system, false, @cob,
                    @iob, @bolusIob, @basalIob, @extras::jsonb, @correlationId,
                    @suggested::jsonb, @enacted::jsonb, @loop::jsonb, @legacy, @deleted, now(), now())
                """;
            cmd.Parameters.AddWithValue("tid", tenant);
            cmd.Parameters.AddWithValue("at", row.At);
            cmd.Parameters.AddWithValue("system", row.System);
            cmd.Parameters.AddWithValue("cob", (object?)row.Cob ?? DBNull.Value);
            cmd.Parameters.AddWithValue("suggested", (object?)row.Suggested ?? DBNull.Value);
            cmd.Parameters.AddWithValue("enacted", (object?)row.Enacted ?? DBNull.Value);
            cmd.Parameters.AddWithValue("loop", (object?)row.Loop ?? DBNull.Value);
            cmd.Parameters.AddWithValue("legacy", (object?)row.LegacyId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("iob", (object?)row.Iob ?? DBNull.Value);
            cmd.Parameters.AddWithValue("bolusIob", (object?)row.BolusIob ?? DBNull.Value);
            cmd.Parameters.AddWithValue("basalIob", (object?)row.BasalIob ?? DBNull.Value);
            cmd.Parameters.AddWithValue("extras", (object?)row.Extras ?? DBNull.Value);
            cmd.Parameters.AddWithValue("correlationId", (object?)row.CorrelationId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("deleted", row.Deleted ? DateTime.UtcNow : DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        return tenant;
    }

    private async Task<(IReadOnlyList<ApsPredictionPoint> Points, IReadOnlyList<string> Statements)> ReadAsync(Guid tenant)
    {
        var recorder = new StatementRecorder();
        var points = await ReadAsync(tenant, (repository, from, to) => repository.GetPredictionsAsync(from, to), recorder);
        return (points, recorder.All);
    }

    private async Task<T> ReadAsync<T>(
        Guid tenant, Func<ApsSnapshotRepository, DateTime, DateTime, Task<T>> read, StatementRecorder? recorder = null)
    {
        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);

        await using var ctx = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql(conn)
            .AddInterceptors(recorder ?? new StatementRecorder())
            .Options) { TenantId = tenant };
        var repository = new ApsSnapshotRepository(
            new TestNocturneDbContextFactory(ctx), new SystemAuditContext(), NullLogger<ApsSnapshotRepository>.Instance);

        return await read(repository, Start, Start.AddHours(1));
    }
}
