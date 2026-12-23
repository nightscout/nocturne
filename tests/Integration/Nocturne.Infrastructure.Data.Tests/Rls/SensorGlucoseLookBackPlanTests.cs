using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// What an alert context reads behind a newest reading with no value: the newest reading with one, and
/// the first without one after it. Each walks <c>ix_sensor_glucose_tenant_visible_timestamp_id</c> from
/// one end of its range and stops at the reading it returns, so it reads one row and passes over only the
/// readings with no value, however many readings the 24 hours hold. The outage is a long one: over a few
/// readings PostgreSQL may sort them instead, which costs as little.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class SensorGlucoseLookBackPlanTests(RlsCompletenessFixture fx)
{
    private const int Rows = 20_000;
    private const int Valueless = 600;
    private const string Index = "ix_sensor_glucose_tenant_visible_timestamp_id";

    /// <summary>
    /// A reading a minute, the newest <see cref="Valueless"/> with no usable value: zero, or a value the
    /// sensor marked invalid.
    /// </summary>
    private Task SeedAsync(Guid tenant) =>
        PlanTestSupport.SeedAsync(
            fx, tenant, "sensor_glucose",
            "(id, tenant_id, timestamp, mgdl, quality, data_source, device, sys_created_at, sys_updated_at)",
            $"gen_random_uuid(), @tid, date_trunc('minute', now()) - make_interval(mins => g), "
            + $"CASE WHEN g <= {Valueless} AND g % 2 = 0 THEN 0 ELSE 100 END, "
            + $"CASE WHEN g <= {Valueless} AND g % 2 = 1 THEN '{SensorGlucoseQualityRules.InvalidStored}' END, 'xdrip', 'g7', now(), now()",
            Rows);

    [Fact]
    public async Task The_look_back_reads_one_row_from_each_end_of_the_outage()
    {
        await SeedAsync(Guid.NewGuid());
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);
        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, tenant, capture);
        var repository = new SensorGlucoseRepository(
            new TestNocturneDbContextFactory(ctx),
            new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(),
            NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System);
        var newest = (await repository.GetAsync(
            null, null, null, null, limit: 1, streams: GlucoseStreams.CanonicalExcludingEphemeral)).Single();
        var since = newest.Timestamp.AddHours(-24);

        var usable = await repository.GetLatestUsableAsync(
            since, newest.Timestamp, source: null, GlucoseStreams.CanonicalExcludingEphemeral);
        var usableRead = capture.Command!;
        usable!.Timestamp.Should().Be(newest.Timestamp.AddMinutes(-Valueless));

        var first = (await repository.GetAsync(
            usable.Timestamp, newest.Timestamp, null, null, limit: 1, descending: false,
            afterTimestamp: usable.Timestamp, afterId: usable.Id, streams: GlucoseStreams.CanonicalExcludingEphemeral)).Single();
        var firstRead = capture.Command!;
        first.Timestamp.Should().Be(usable.Timestamp.AddMinutes(1));

        // The newest reading is the first of the valueless ones the first read passes over.
        await ShouldReadOneRowAsync(conn, usableRead, passedOver: Valueless);
        await ShouldReadOneRowAsync(conn, firstRead, passedOver: 1);
    }

    private static async Task ShouldReadOneRowAsync(
        Npgsql.NpgsqlConnection conn, Npgsql.NpgsqlCommand read, int passedOver)
    {
        var plan = await QueryPlans.ExplainAnalyzeAsync(conn, read);
        plan.Descendants("Node Type").Should().NotContain(["Seq Scan", "Sort", "Bitmap Heap Scan"], plan.ToString());
        var scan = Nodes(plan).Where(n => n.TryGetProperty("Index Name", out _)).Should().ContainSingle(plan.ToString()).Subject;
        scan.GetProperty("Index Name").GetString().Should().Be(Index);
        scan.GetProperty("Actual Rows").GetDouble().Should().Be(1, plan.ToString());
        (scan.TryGetProperty("Rows Removed by Filter", out var removed) ? removed.GetInt32() : 0)
            .Should().BeLessThanOrEqualTo(passedOver, plan.ToString());
    }

    private static IEnumerable<JsonElement> Nodes(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => (element.TryGetProperty("Node Type", out _) ? [element] : Array.Empty<JsonElement>())
            .Concat(element.EnumerateObject().SelectMany(p => Nodes(p.Value))),
        JsonValueKind.Array => element.EnumerateArray().SelectMany(Nodes),
        _ => [],
    };
}
