using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Integration.Treatments;

/// <summary>
/// The Notes served with another record are matched to the record tables' legacy ids in one semi-join,
/// as <c>nocturne_app</c>, for the query's values and as the generic plan, and with a <c>work_mem</c>
/// too small to hash the tenant's keys: never a subplan, which PostgreSQL runs again for every Note
/// once it cannot hash it. The tenant has a year of temp basals, as many as four other tenants.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ServedNotesPlanTests(ServedNotesPlanFixture fixture) : IClassFixture<ServedNotesPlanFixture>
{
    [Fact]
    public async Task TheCountOfNotesServedWithAnotherRecordIsOneSemiJoin()
    {
        var (count, command) = await CaptureAsync(ctx =>
            LegacyTreatmentTables.NotesServedWithAnotherRecord(ctx).AsNoTracking().ExcludeDuplicates()
                .InWindow(fixture.From, fixture.To).LongCountAsync());

        count.Should().Be(ServedNotesPlanFixture.ServedNotes + ServedNotesPlanFixture.Spans);
        await AssertNoSubPlanAsync(command);
    }

    [Fact]
    public async Task TheNotesASourceDeleteServesWithItsSpansAreOneSemiJoin()
    {
        var forms = LegacyIdCase.StoredAll(fixture.SpanKeys);
        var (count, command) = await CaptureAsync(ctx => LegacyTreatmentTables.NotesServedWithSpans(
            ctx,
            ServedNotesPlanFixture.Source,
            LegacyTreatmentTables.ServedStateSpansFromSource(ctx, ServedNotesPlanFixture.Source).Where(s => forms.Contains(s.LegacyId!)))
            .LongCountAsync());

        count.Should().Be(fixture.SpanKeys.Length);
        await AssertNoSubPlanAsync(command);
    }

    [Fact]
    public async Task ASourceDeleteProbesTheNotesOfItsSpansAndDoesNotReadTheTenantsNotes()
    {
        var stored = LegacyIdCase.StoredAll(fixture.SpanKeys);
        var (count, command) = await CaptureAsync(ctx => LegacyTreatmentTables.NotesDeletedWithSpans(
            ctx, ServedNotesPlanFixture.Source, ctx.StateSpans.IncludingDeleted().Where(s => stored.Contains(s.LegacyId!)))
            .LongCountAsync());

        count.Should().Be(fixture.SpanKeys.Length);
        await using var conn = new NpgsqlConnection(fixture.AppConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(fixture.Tenant);
        foreach (var plan in new[] { await QueryPlans.ExplainAsync(conn, command), await QueryPlans.ExplainGenericAsync(conn, Typed(command)) })
            plan.Descendants("Index Name").Should().Contain(
                name => name!.StartsWith("ix_notes_tenant_legacy_id"), $"plan: {plan}");
    }

    private async Task<(long Count, NpgsqlCommand Command)> CaptureAsync(Func<NocturneDbContext, Task<long>> count)
    {
        await using var conn = new NpgsqlConnection(fixture.AppConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(fixture.Tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, fixture.Tenant, capture);

        return (await count(ctx), capture.Command!);
    }

    private async Task AssertNoSubPlanAsync(NpgsqlCommand command)
    {
        await using var conn = new NpgsqlConnection(fixture.AppConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(fixture.Tenant);

        foreach (var workMem in new[] { "4MB", "64kB" })
        {
            await using (var set = new NpgsqlCommand($"SET work_mem = '{workMem}'", conn))
                await set.ExecuteNonQueryAsync();

            foreach (var plan in new[] { await QueryPlans.ExplainAsync(conn, command), await QueryPlans.ExplainGenericAsync(conn, Typed(command)) })
                plan.Descendants("Parent Relationship").Should().NotContain("SubPlan", $"work_mem {workMem}; {command.CommandText}; plan: {plan}");
        }
    }

    /// <summary><paramref name="command"/> with each parameter's PostgreSQL type named, as a generic plan needs.</summary>
    private static NpgsqlCommand Typed(NpgsqlCommand command)
    {
        var copy = new NpgsqlCommand(command.CommandText);
        foreach (NpgsqlParameter p in command.Parameters)
        {
            var typed = p.Clone();
            typed.DataTypeName ??= p.Value switch
            {
                Guid => "uuid",
                DateTime => "timestamp with time zone",
                string => "text",
                string[] => "text[]",
                _ => throw new InvalidOperationException($"No type for {p.ParameterName}."),
            };
            copy.Parameters.Add(typed);
        }

        return copy;
    }
}

/// <summary>
/// A tenant of a year of five-minute temp basals keyed by a uuid, beside four other tenants of as many. A day's
/// Notes in the window: some keyed by a temp basal's id, two by a temp basal's id that is not a uuid in another
/// case, which stays apart, and the rest by ids no record holds. A source's span treatments, each with its Note,
/// and <see cref="OlderNotes"/> Notes of that source before the window.
/// </summary>
public sealed class ServedNotesPlanFixture() : MigratedDatabase("served_notes_plan")
{
    public const string Source = "plan-uploader";
    public const int ServedNotes = 40;
    private const int TempBasals = 105_000;
    public const int Spans = 20;
    private const int OlderNotes = 50_000;

    public Guid Tenant { get; } = Guid.NewGuid();

    public DateTime From { get; } = DateTime.UtcNow.AddDays(-1);

    public DateTime To { get; } = DateTime.UtcNow;

    public string[] SpanKeys { get; private set; } = [];

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await using var conn = new NpgsqlConnection(SuperuserConnectionString);
        await conn.OpenAsync();

        foreach (var tenant in Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).Append(Tenant))
        {
            await conn.SeedTenantAsync(tenant, $"plan-{tenant:N}", "plan-test");
            await ExecuteAsync(conn, tenant, $"""
                INSERT INTO temp_basals (id, tenant_id, start_timestamp, origin, rate, legacy_id)
                SELECT gen_random_uuid(), @tid, now() - make_interval(mins => g * 5), 'Algorithm', 1, gen_random_uuid()::text
                FROM generate_series(1, {TempBasals}) g;
                """);
        }

        await ExecuteAsync(conn, Tenant, $"""
            INSERT INTO notes (id, tenant_id, timestamp, text, is_announcement, legacy_id)
            SELECT gen_random_uuid(), @tid, t.start_timestamp, 'with a temp basal', false, t.legacy_id
            FROM temp_basals t WHERE t.tenant_id = @tid AND t.start_timestamp > now() - interval '1 day'
            ORDER BY t.start_timestamp LIMIT {ServedNotes};
            INSERT INTO notes (id, tenant_id, timestamp, text, is_announcement, legacy_id)
            SELECT gen_random_uuid(), @tid, now() - make_interval(mins => g * 7), 'on its own', false, gen_random_uuid()::text
            FROM generate_series(1, 100) g;
            INSERT INTO temp_basals (id, tenant_id, start_timestamp, origin, rate, legacy_id)
            VALUES (gen_random_uuid(), @tid, now() - interval '1 hour', 'Algorithm', 1, 'TB-Case-Only'),
                   (gen_random_uuid(), @tid, now() - interval '2 hours', 'Algorithm', 1, 'tb-case-two');
            INSERT INTO notes (id, tenant_id, timestamp, text, is_announcement, legacy_id)
            VALUES (gen_random_uuid(), @tid, now() - interval '1 hour', 'apart', false, 'tb-case-only'),
                   (gen_random_uuid(), @tid, now() - interval '2 hours', 'apart', false, 'TB-CASE-TWO');
            INSERT INTO state_spans (id, tenant_id, category, state, start_timestamp, source, original_id, metadata)
            SELECT gen_random_uuid(), @tid, 'Override', 'Active', now() - make_interval(mins => g * 30), '{Source}',
                   gen_random_uuid()::text, '{StateSpanMetadataExtensions.TreatmentsCollectionJson}'::jsonb
            FROM generate_series(1, {Spans}) g;
            INSERT INTO notes (id, tenant_id, timestamp, text, is_announcement, legacy_id, data_source)
            SELECT gen_random_uuid(), @tid, s.start_timestamp, 'with a span', false, s.original_id, '{Source}'
            FROM state_spans s WHERE s.tenant_id = @tid AND s.source = '{Source}';
            INSERT INTO notes (id, tenant_id, timestamp, text, is_announcement, legacy_id, data_source)
            SELECT gen_random_uuid(), @tid, now() - interval '2 days' - make_interval(mins => g * 10), 'older', false,
                   gen_random_uuid()::text, '{Source}'
            FROM generate_series(1, {OlderNotes}) g;
            """);

        await using (var keys = new NpgsqlCommand("SELECT original_id FROM state_spans WHERE tenant_id = @tid", conn))
        {
            keys.Parameters.AddWithValue("tid", Tenant);
            var read = new List<string>();
            await using var reader = await keys.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                read.Add(reader.GetString(0));
            SpanKeys = [.. read];
        }

        await using var analyze = new NpgsqlCommand("ANALYZE temp_basals; ANALYZE notes; ANALYZE state_spans", conn);
        await analyze.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(NpgsqlConnection conn, Guid tenant, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("tid", tenant);
        await cmd.ExecuteNonQueryAsync();
    }
}
