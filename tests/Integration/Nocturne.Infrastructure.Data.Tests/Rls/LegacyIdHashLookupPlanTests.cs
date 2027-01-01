using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// The lookup of a pulled copy by the hash of its record's key reads the index of the stored hashes, for live and deleted
/// rows of any age, and no key of the tenant beside those it asks for. Explained as <c>nocturne_app</c>, for the values
/// it was sent with and as the generic plan auto-prepare settles on.
/// </summary>
[Trait("Category", "Integration")]
public class LegacyIdHashLookupPlanTests() : MigratedDatabase("legacy_id_hash_plan")
{
    private const int Rows = 20_000;
    private static readonly DateTime Never = new(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private const string Key = "'syn-' || @tid || '-' || g";

    private static string Values(string hashed) =>
        $"""
        gen_random_uuid(), @tid, now() - make_interval(mins => g), 10, {Key},
        encode(substring(sha256(convert_to({hashed}, 'UTF8')) FROM 1 FOR 12), 'hex'), CASE WHEN g % 10 = 0 THEN now() END, g % 20 = 0, now(), now()
        """;

    private static string Columns(string hash) =>
        $"(id, tenant_id, timestamp, carbs, legacy_id, {hash}, deleted_at, deleted_by_user, sys_created_at, sys_updated_at)";

    [Fact]
    public async Task AKeyIsFoundOffTheIndexOfItsHash()
    {
        var plans = await LookUpAsync(
            Columns("legacy_id_hash"), Values(Key), key => MongoObjectId.Coerce(key)!,
            (repository, ids) => repository.ResolveHashedLegacyIdsAsync(ids, Never, Never));

        foreach (var plan in plans)
            plan.Descendants("Index Name").Distinct().Should().Equal(["ix_carb_intakes_tenant_legacy_id_hash"], plan.ToString());
    }

    /// <summary>The hash column holds the hash of the key a meal's split-off carbs go under, so any distinct value serves the plan.</summary>
    [Fact]
    public async Task AMealIsFoundOffTheIndexOfTheHashOfItsCarbs()
    {
        var plans = await LookUpAsync(
            Columns("split_carbs_hash"), Values(Key), key => MongoObjectId.Coerce(key)!,
            (repository, ids) => repository.ResolvePreBolusCarbsLegacyIdsAsync(ids, Never, Never));

        foreach (var plan in plans)
            plan.Descendants("Index Name").Distinct().Should().Equal(["ix_carb_intakes_tenant_split_carbs_hash"], plan.ToString());
    }

    /// <summary>
    /// A client names a record by the hash it was served. Each id is looked up in every treatment table before it is said
    /// to name none, so the lookup that finds nothing is as frequent as the one that does. Without statistics
    /// of the column, as it is between its migration and the next <c>ANALYZE</c>, too.
    /// </summary>
    [Theory]
    [InlineData(true, """{"page":-1}""", true)]
    [InlineData(false, """{"page":-1}""", true)]
    [InlineData(true, """{"at":"2026-12-28T10:00:00+00:00","page":-1}""", true)]
    public async Task ATempBasalIsFoundOffTheIndexOfItsHash_OnceTheTenantIsHashed(bool columnAnalysed, string? cursor, bool due)
    {
        var tenant = await SeedTempBasalsAsync();
        if (!columnAnalysed)
            await ForgetHashStatisticsAsync();
        await RecordBackfillAsync(tenant, cursor, due);

        await using var conn = await OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, tenant, capture);
        var repository = TempBasals(ctx);

        (await repository.GetByLegacyIdHashAsync(MongoObjectId.Coerce($"syn-{tenant}-455")!))!.LegacyId.Should().Be($"syn-{tenant}-455");
        var hit = capture.Command!;
        (await repository.GetByLegacyIdHashAsync(MongoObjectId.Coerce("names no record")!)).Should().BeNull();
        var miss = capture.Command!;
        (await repository.GetTombstonesAsync(MongoObjectId.Coerce($"syn-{tenant}-460")!)).Should().ContainSingle("the row is deleted");
        var tombstone = capture.Command!;

        foreach (var command in new[] { hit, miss, tombstone })
        {
            foreach (var plan in new[] { await QueryPlans.ExplainAsync(conn, command), await QueryPlans.ExplainGenericAsync(conn, command) })
            {
                // Without statistics the planner may also narrow the deleted rows by their own index.
                var allowed = command == tombstone ? new[] { HashIndex, "ix_temp_basals_tenant_deleted_at" } : [HashIndex];
                plan.Descendants("Index Name").Should().Contain(HashIndex, plan.ToString()).And.BeSubsetOf(allowed, plan.ToString());
                plan.Descendants("Node Type").Should().NotContain("Seq Scan", plan.ToString());
            }
        }
    }

    /// <summary>A row an older version wrote has no hash until the backfill reaches it, and an edit by its id must not store it twice.</summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("""{"page":3}""", true)]
    public async Task ATempBasalWithNoHashYetIsFound_UntilTheBackfillHasWalkedTheTenant(string? cursor, bool enrolled)
    {
        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(this, tenant, "temp_basals", TempBasalColumns, TempBasalValues("NULL"), rows: 20);
        if (enrolled)
            await RecordBackfillAsync(tenant, cursor, due: true);

        await using var conn = await OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        await using var ctx = TestContexts.ContextOver(conn, tenant, new QueryPlans.LastReaderCapture());
        var repository = TempBasals(ctx);

        (await repository.GetByLegacyIdHashAsync(MongoObjectId.Coerce($"syn-{tenant}-5")!))!.LegacyId.Should().Be($"syn-{tenant}-5");
        (await repository.GetTombstonesAsync(MongoObjectId.Coerce($"syn-{tenant}-10")!)).Should().ContainSingle("the row is deleted");
    }

    [Fact]
    public async Task ATempBasalLookedUpBeforeTheTenantIsHashed_DoesNotWalkTheRowsOfEveryTenant()
    {
        var tenant = await SeedTempBasalsAsync();

        await using var conn = await OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, tenant, capture);
        (await TempBasals(ctx).GetByLegacyIdHashAsync(MongoObjectId.Coerce("names no record")!)).Should().BeNull();

        foreach (var plan in new[] { await QueryPlans.ExplainAsync(conn, capture.Command!), await QueryPlans.ExplainGenericAsync(conn, capture.Command!) })
        {
            plan.Descendants("Node Type").Should().NotContain("Seq Scan", plan.ToString());
            plan.Descendants("Index Name").Should().NotBeEmpty().And.NotContain("PK_temp_basals", plan.ToString());
        }
    }

    /// <summary>The job reads what changed since its last run for as long as the server runs, so that must not read the rest of the table.</summary>
    [Fact]
    public async Task TheRowsChangedSinceATime_AreReadOffTheHistoryIndexAlone()
    {
        var values = TempBasalValues("NULL").Replace("now(), now()", "now(), now() - make_interval(hours => g)", StringComparison.Ordinal);
        await PlanTestSupport.SeedAsync(this, Guid.NewGuid(), "temp_basals", TempBasalColumns, values, Rows);
        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(this, tenant, "temp_basals", TempBasalColumns, values, Rows);

        await using var conn = await OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, tenant, capture);
        var table = WireHashBackfill.Tables(ctx).FindIndex(t => t.Name == "temp_basals");
        var step = await new WireHashBackfill(new TestNocturneDbContextFactory(ctx))
            .RunAsync(new WireHashBackfillPosition(table, DateTime.UtcNow.AddHours(-48), Guid.Empty));
        step.Hashed.Should().Be(47);

        foreach (var plan in new[] { await QueryPlans.ExplainAsync(conn, capture.Command!), await QueryPlans.ExplainGenericAsync(conn, capture.Command!) })
            plan.Descendants("Index Name").Distinct().Should().Equal(["ix_temp_basals_tenant_history"], plan.ToString());
    }

    private const string HashIndex = "ix_temp_basals_tenant_legacy_id_hash";

    private const string TempBasalColumns =
        "(id, tenant_id, start_timestamp, rate, origin, legacy_id, legacy_id_hash, deleted_at, deleted_by_user, sys_created_at, sys_updated_at)";

    private static string TempBasalValues(string hash) =>
        $"""
        gen_random_uuid(), @tid, now() - make_interval(mins => g), 1, 'Algorithm', {Key}, {hash},
        CASE WHEN g % 10 = 0 THEN now() END, g % 20 = 0, now(), now()
        """;

    private async Task<Guid> SeedTempBasalsAsync()
    {
        var values = TempBasalValues($"encode(substring(sha256(convert_to({Key}, 'UTF8')) FROM 1 FOR 12), 'hex')");
        await PlanTestSupport.SeedAsync(this, Guid.NewGuid(), "temp_basals", TempBasalColumns, values, Rows);
        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(this, tenant, "temp_basals", TempBasalColumns, values, Rows);
        return tenant;
    }

    private async Task ForgetHashStatisticsAsync()
    {
        await using var conn = new NpgsqlConnection(SuperuserConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM pg_statistic s USING pg_attribute a
            WHERE s.starelid = 'temp_basals'::regclass AND a.attrelid = s.starelid AND a.attnum = s.staattnum
              AND a.attname = 'legacy_id_hash'
            """;
        (await cmd.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private async Task RecordBackfillAsync(Guid tenant, string? cursor, bool due)
    {
        await using var conn = await OpenMigratorConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO job_ledger (id, job, tenant_id, next_due_at, attempts, cursor)
            VALUES (gen_random_uuid(), 'wire-hash-backfill-v3', @tid, CASE WHEN @due THEN now() END, 0, @cursor::jsonb)
            """;
        cmd.Parameters.AddWithValue("tid", tenant);
        cmd.Parameters.AddWithValue("due", due);
        cmd.Parameters.AddWithValue("cursor", (object?)cursor ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    private static TempBasalRepository TempBasals(NocturneDbContext ctx) => new(
        new TestNocturneDbContextFactory(ctx), new Mock<IDuplicateLinker>().Object, new TestAuditActor(),
        NullLogger<TempBasalRepository>.Instance);

    private async Task<JsonElement[]> LookUpAsync(
        string columns, string values, Func<string, string> hashOf,
        Func<ICarbIntakeRepository, IReadOnlyCollection<string>, Task<IEnumerable<WireLegacyId>>> lookup)
    {
        await PlanTestSupport.SeedAsync(this, Guid.NewGuid(), "carb_intakes", columns, values, Rows);
        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(this, tenant, "carb_intakes", columns, values, Rows);
        // Every tenth row is deleted.
        List<WireLegacyId> expected =
            [.. Enumerable.Range(1, 40).Select(i => $"syn-{tenant}-{i * 455}").Select(key => new WireLegacyId(hashOf(key), key))];

        await using var conn = await OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, tenant, capture);
        var repository = new CarbIntakeRepository(
            new TestNocturneDbContextFactory(ctx), new Mock<IDuplicateLinker>().Object, new TestAuditActor(),
            NullLogger<CarbIntakeRepository>.Instance);

        (await lookup(repository, [.. expected.Select(e => e.WireId)])).Should().BeEquivalentTo(
            expected, "live and deleted rows are found whatever time they have");

        return
        [
            await QueryPlans.ExplainAsync(conn, capture.Command!),
            await QueryPlans.ExplainGenericAsync(conn, capture.Command!),
        ];
    }
}
