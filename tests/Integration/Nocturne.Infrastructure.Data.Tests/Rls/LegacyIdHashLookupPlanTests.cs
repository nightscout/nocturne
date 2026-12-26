using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// The lookup of a pulled copy by the hash of its record's key reads the index of the stored hashes, for live and deleted
/// rows of any age, and no key of the tenant beside those it asks for. Explained as <c>nocturne_app</c>, for the values
/// it was sent with and as the generic plan auto-prepare settles on.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class LegacyIdHashLookupPlanTests(RlsCompletenessFixture fx)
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

    private async Task<JsonElement[]> LookUpAsync(
        string columns, string values, Func<string, string> hashOf,
        Func<ICarbIntakeRepository, IReadOnlyCollection<string>, Task<IEnumerable<WireLegacyId>>> lookup)
    {
        await PlanTestSupport.SeedAsync(fx, Guid.NewGuid(), "carb_intakes", columns, values, Rows);
        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(fx, tenant, "carb_intakes", columns, values, Rows);
        // Every tenth row is deleted.
        List<WireLegacyId> expected =
            [.. Enumerable.Range(1, 40).Select(i => $"syn-{tenant}-{i * 455}").Select(key => new WireLegacyId(hashOf(key), key))];

        await using var conn = await fx.OpenAppConnectionAsync();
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
