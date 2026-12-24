using System.Collections;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// The request reads that serve a record through its duplicate group read the group's links in
/// statements of their own and match them as values, so no statement they send joins the tenant's links
/// to themselves. On tables the planner has no statistics for, as after a first import or a restore, it
/// plans that join as a nested loop over every link of the tenant for every link it holds. The tenant
/// holds a duplicate group per pair of its device events, from two sources, and no table it is read
/// from has been analysed.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class DuplicateGroupReadPlanTests(RlsCompletenessFixture fx)
{
    private const int Rows = 20_000;
    private const string Primaries = "glooko-connector";
    private const string Copies = "nightscout-connector";

    [Fact]
    public Task The_latest_change_of_any_kind_reads_the_links_once_per_query() =>
        EachQueryReadsTheLinksOnceAsync(async (repository, _, _) =>
            (await repository.GetLatestOfAnyTypeAsync([DeviceEventType.ReservoirChange], null)).Should().NotBeNull());

    [Fact]
    public Task The_latest_change_of_the_kinds_reads_the_links_once_per_query() =>
        EachQueryReadsTheLinksOnceAsync(async (repository, _, _) =>
            (await repository.GetLatestByEventTypesAsync([DeviceEventType.ReservoirChange], null, null)).Should().NotBeNull());

    [Fact]
    public Task The_latest_change_sends_only_the_ids_of_the_newest_group() =>
        EachQueryReadsTheLinksOnceAsync(async (repository, _, group) =>
        {
            (await repository.GetLatestOfAnyTypeAsync([DeviceEventType.ReservoirChange], null))!.Id.Should().Be(group.Primary);
            (await repository.GetLatestByEventTypesAsync([DeviceEventType.ReservoirChange], null, null))!.Id.Should().Be(group.Primary);
        }, mostValuesSent: 2);

    [Fact]
    public Task The_count_of_changes_reads_the_links_once_per_query() =>
        EachQueryReadsTheLinksOnceAsync(async (repository, _, _) =>
            (await repository.CountByEventTypesSinceAsync([DeviceEventType.ReservoirChange], DateTime.UtcNow.AddDays(-30)))
                .Should().BePositive());

    [Fact]
    public Task A_persons_delete_reads_the_links_once_per_query() =>
        EachQueryReadsTheLinksOnceAsync(async (_, ctx, group) =>
            (await DeviceEventRepository.PersonsDeletesOfAsync(ctx, ctx.DeviceEvents.Where(e => e.Id == group.Copy), default))
                .Should().ContainSingle().Which.Duplicates.Should().Be(DuplicateDelete.EveryCopy));

    [Fact]
    public Task The_copy_write_back_sends_to_reads_the_links_once_per_query() =>
        EachQueryReadsTheLinksOnceAsync(async (_, ctx, group) =>
            (await DuplicateGroupServing.CopyLegacyIdAsync(ctx, group.Primary, Copies, default)).Should().NotBeNull());

    /// <summary>
    /// Runs <paramref name="read"/> with the tenant's newest copy and its group's primary, and explains, as
    /// <c>nocturne_app</c>, every query it sends. With <paramref name="mostValuesSent"/>, no list a query
    /// sends holds more values.
    /// </summary>
    private async Task EachQueryReadsTheLinksOnceAsync(
        Func<DeviceEventRepository, NocturneDbContext, Group, Task> read, int? mostValuesSent = null)
    {
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);

        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        Group group;
        await using (var newest = conn.CreateCommand())
        {
            newest.CommandText = """
                SELECT c.record_id, p.record_id FROM linked_records c
                JOIN linked_records p ON p.canonical_id = c.canonical_id AND p.is_primary
                WHERE NOT c.is_primary
                ORDER BY c.source_timestamp DESC LIMIT 1
                """;
            await using var row = await newest.ExecuteReaderAsync();
            (await row.ReadAsync()).Should().BeTrue();
            group = new Group(row.GetGuid(0), row.GetGuid(1));
        }

        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, tenant, capture);
        var repository = new DeviceEventRepository(
            new TestNocturneDbContextFactory(ctx),
            new Mock<IDuplicateLinker>().Object,
            new Mock<IAuditContext>().Object,
            NullLogger<DeviceEventRepository>.Instance);
        await read(repository, ctx, group);

        capture.Commands.Should().NotBeEmpty();
        foreach (var command in capture.Commands)
        {
            var plan = await QueryPlans.ExplainAsync(conn, command);
            plan.Descendants("Relation Name").Count(r => r == "linked_records")
                .Should().BeLessThanOrEqualTo(1, $"{command.CommandText}; plan: {plan}");
            if (mostValuesSent is { } most)
            {
                command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Value is ICollection list ? list.Count : 0)
                    .Should().OnlyContain(count => count <= most, command.CommandText);
            }
        }
    }

    /// <summary>
    /// Reservoir changes a minute apart, alternately from each source, each pair a duplicate group whose
    /// primary is the one from <see cref="Primaries"/>, and the other flagged as its copy.
    /// </summary>
    private async Task SeedAsync(Guid tenant)
    {
        await PlanTestSupport.SeedAsync(
            fx, tenant, "device_events",
            "(id, tenant_id, timestamp, legacy_id, data_source, event_type, sys_created_at, sys_updated_at)",
            $"gen_random_uuid(), @tid, date_trunc('minute', now()) - make_interval(mins => g), 'l-' || g, (ARRAY['{Primaries}','{Copies}'])[1 + g % 2], 'ReservoirChange', now(), now()",
            Rows, analysed: false);
        await PlanTestSupport.ForgetStatisticsAsync(fx, "linked_records");

        await using var conn = await fx.OpenMigratorConnectionAsync();
        await conn.PinTenantAsync(tenant);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO linked_records (id, tenant_id, canonical_id, record_type, record_id, source_timestamp, data_source, is_primary, sys_created_at)
            SELECT gen_random_uuid(), @tid,
                   md5(@tid::text || 'de' || ((r.n - 1) / 2)::text)::uuid,
                   'deviceevent', r.id, (extract(epoch FROM r.timestamp) * 1000)::bigint, r.data_source,
                   r.data_source = '{Primaries}', now()
            FROM (SELECT id, timestamp, data_source, row_number() OVER (ORDER BY timestamp, data_source) AS n
                  FROM device_events WHERE tenant_id = @tid) r;
            UPDATE device_events SET is_duplicate = true WHERE tenant_id = @tid AND data_source = '{Copies}';
            """;
        cmd.Parameters.AddWithValue("tid", tenant);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>A copy and the primary of its duplicate group.</summary>
    private sealed record Group(Guid Copy, Guid Primary);
}
