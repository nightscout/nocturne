using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// <see cref="LegacyStateSpanLookup"/> answers for the span tables together what each answers alone, in one
/// statement when no duplicate copy is among the spans found.
/// </summary>
[Trait("Category", "Integration")]
public sealed class LegacyStateSpanLookupPostgresTests(LegacyStateSpanLookupFixture fixture)
    : IClassFixture<LegacyStateSpanLookupFixture>
{
    private static readonly ILegacyTreatmentLookup Together = LegacyTreatmentTables.StateSpanLookup;

    public static TheoryData<string, int> Instants => new()
    {
        { "apart", 100 }, { "copies", 100 }, { "copies", 1 }, { "apart,copies", 100 }, { "apart,copies", 2 }, { "none", 100 },
    };

    [Theory]
    [MemberData(nameof(Instants))]
    public async Task A_read_at_instants_is_what_each_table_reads(string instants, int limit)
    {
        DateTime[] at = [.. instants.Split(',').Select(LegacyStateSpanLookupFixture.StartOf)];
        await using var read = await OpenAsync();

        var alone = await EachAloneAsync(table => table.AtAsync(read.Context, at, limit, default));
        read.Capture.Commands.Clear();
        var together = await Together.AtAsync(read.Context, at, limit, default);

        together.Select(Described).Should().Equal(alone.Select(Described));
        alone.Any().Should().Be(instants != "none");
        if (!instants.Contains("copies"))
            read.Capture.Commands.Should().ContainSingle();
    }

    [Theory]
    [InlineData("plain", true)]
    [InlineData("device", true)]
    [InlineData("deleted", true)]
    [InlineData("lead,copy", false)]
    [InlineData("copy", false)]
    [InlineData("unserved,shown", false)]
    [InlineData("plain,PLAIN,device,deleted,lead,copy,unserved,shown,across", false)]
    [InlineData("unknown", true)]
    public async Task A_read_by_treatment_id_is_what_each_table_reads(string shapes, bool inOneStatement)
    {
        string[] keys = [.. shapes.Split(',').SelectMany(shape => LegacyStateSpanLookupFixture.Categories.Select(c => $"{c}-{shape}"))];
        await using var read = await OpenAsync();

        var alone = await EachAloneAsync(table => table.LiveByTreatmentKeyAsync(read.Context, keys, default));
        read.Capture.Commands.Clear();
        var together = await Together.LiveByTreatmentKeyAsync(read.Context, keys, default);

        together.Select(r => r.Table).Should().Equal(alone.Select(r => r.Table));
        together.Select(Described).Should().BeEquivalentTo(alone.Select(Described));
        if (inOneStatement)
            read.Capture.Commands.Should().ContainSingle();
    }

    [Fact]
    public async Task The_seeded_shapes_are_shown_as_each_table_serves_them()
    {
        await using var read = await OpenAsync();

        var shown = await Together.AtAsync(
            read.Context, [LegacyStateSpanLookupFixture.StartOf("apart"), LegacyStateSpanLookupFixture.StartOf("copies")], 100, default);

        shown.Select(r => ((StateSpanEntity)r.Record).LegacyId).Should().BeEquivalentTo(
        [
            .. LegacyStateSpanLookupFixture.Categories.Select(c => $"{c}-plain"),
            .. LegacyStateSpanLookupFixture.WithCopies.SelectMany(c => new[] { $"{c}-lead", $"{c}-shown" }),
            "Override-across", "TemporaryTarget-across",
        ]);
    }

    /// <summary>What each id reaches: the span its group is shown as, or none when no table serves one.</summary>
    [Fact]
    public async Task An_id_reaches_the_span_shown_for_it()
    {
        var expected = new Dictionary<string, string?>();
        foreach (var category in LegacyStateSpanLookupFixture.Categories)
        {
            expected[$"{category}-plain"] = $"{category}-plain";
            expected[$"{category}-device"] = null;
            expected[$"{category}-deleted"] = null;
            expected[$"{category}-unknown"] = null;
        }

        foreach (var category in LegacyStateSpanLookupFixture.WithCopies)
        {
            expected[$"{category}-lead"] = expected[$"{category}-copy"] = $"{category}-lead";
            expected[$"{category}-unserved"] = expected[$"{category}-shown"] = $"{category}-shown";
        }

        // Each table decides a group for itself, so the temporary target is shown beside the override that leads it.
        expected["Override-across"] = "Override-across";
        expected["TemporaryTarget-across"] = "TemporaryTarget-across";

        foreach (var (key, shown) in expected.ToList())
        {
            if (fixture.IdOf(key) is { } id)
                expected[id.ToString()] = shown;
        }

        var service = Service();
        foreach (var (id, shown) in expected)
        {
            (await service.GetStateSpanTreatmentIdAsync(id)).Should().Be(shown, id);
            var treatment = await service.GetProjectedStateSpanTreatmentAsync(id);
            (treatment?.RecordId).Should().Be(shown is null ? null : fixture.IdOf(shown), id);
        }

        // An upload writes the span it names, also where reads show another of its group.
        var written = expected.Where(e => e.Value is not null).ToDictionary(e => e.Key, e => e.Value!);
        foreach (var copy in LegacyStateSpanLookupFixture.WithCopies.Select(category => $"{category}-copy"))
            written[copy] = written[fixture.IdOf(copy)!.Value.ToString()] = copy;
        (await service.GetStateSpanTreatmentIdsAsync([.. expected.Keys])).Should().BeEquivalentTo(written);

        string[] inSeveralStatements =
            [.. Enumerable.Range(0, V4ToLegacyProjectionService.SpanIdsPerStatement).Select(i => $"unknown-{i}"), .. expected.Keys];
        (await service.GetProjectedStateSpanTreatmentsAsync(inSeveralStatements)).ToDictionary(t => t.Key, t => t.Value.RecordId)
            .Should().BeEquivalentTo(
                expected.Where(e => e.Value is not null).ToDictionary(e => e.Key, e => fixture.IdOf(e.Value!)));
        foreach (var (key, shown) in expected.Where(e => !Guid.TryParse(e.Key, out _)))
        {
            // A group's unserved member is not a treatment id a span is written under.
            (await service.HoldsStateSpanTreatmentIdAsync(key)).Should().Be(shown is not null && !key.EndsWith("-unserved"), key);
            (await service.GetStateSpanTombstonesAsync(key)).Select(t => t.Id)
                .Should().Equal(key.EndsWith("-deleted") ? [fixture.IdOf(key)!.Value] : [], key);
        }
    }

    [Fact]
    public async Task An_id_no_span_holds_is_looked_up_in_one_statement()
    {
        var capture = new QueryPlans.LastReaderCapture();
        var service = Service(capture);

        (await service.GetStateSpanTreatmentIdAsync("unknown")).Should().BeNull();
        (await service.GetProjectedStateSpanTreatmentAsync("unknown")).Should().BeNull();
        (await service.GetStateSpanTreatmentIdsAsync(["unknown"])).Should().BeEmpty();
        (await service.HoldsStateSpanTreatmentIdAsync("unknown")).Should().BeFalse();
        (await service.GetStateSpanTombstonesAsync("unknown")).Should().BeEmpty();

        capture.Commands.Count(c => c.CommandText.Contains("FROM state_spans")).Should().Be(5);
    }

    private static (string, Guid, DateTime, bool) Described(FetchedRecord row) =>
        (row.Table.RecordType, row.Id, row.Modified, row.Deleted);

    private static async Task<List<FetchedRecord>> EachAloneAsync(
        Func<LegacyStateSpanTable, Task<IReadOnlyList<FetchedRecord>>> read)
    {
        var rows = new List<FetchedRecord>();
        foreach (var table in LegacyTreatmentTables.StateSpanTables)
            rows.AddRange(await read(table));
        return rows;
    }

    private V4ToLegacyProjectionService Service(params QueryPlans.LastReaderCapture[] capture) => new(
        TestLegacyRepositories.Of(),
        Mock.Of<ITreatmentFoodService>(),
        new SuppliedContextFactory(() => TestContexts.Context(fixture.AppConnectionString, fixture.Tenant, [.. capture])),
        NullLogger<V4ToLegacyProjectionService>.Instance);

    private sealed record Read(NpgsqlConnection Connection, NocturneDbContext Context, QueryPlans.LastReaderCapture Capture)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }

    private async Task<Read> OpenAsync()
    {
        var conn = new NpgsqlConnection(fixture.AppConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(fixture.Tenant);
        var capture = new QueryPlans.LastReaderCapture();
        return new Read(conn, TestContexts.ContextOver(conn, fixture.Tenant, capture), capture);
    }
}

/// <summary>
/// A tenant holding, for each category served as a treatment, a plain span (<c>plain</c>), a device's (<c>device</c>)
/// and a deleted one, all starting <c>apart</c>. Those <see cref="WithCopies"/> also hold, starting with the
/// <c>copies</c>, a group shown through its primary (<c>lead</c>, <c>copy</c>) and one led by a device's span and
/// shown through its copy (<c>unserved</c>, <c>shown</c>). An override leads one group with a temporary target.
/// </summary>
public sealed class LegacyStateSpanLookupFixture() : MigratedDatabase("legacy_span_lookup")
{
    private const string AcrossGroup = "across";

    private readonly Dictionary<string, Guid> _ids = [];

    public static IReadOnlyList<string> Categories { get; } =
        [.. LegacyTreatmentTables.StateSpanTables.Select(table => table.Category.ToString())];

    /// <summary>Every category but the last, whose own spans then need no deciding when the others' do.</summary>
    public static IReadOnlyList<string> WithCopies { get; } = [.. Categories.SkipLast(1)];

    public Guid Tenant { get; } = Guid.NewGuid();

    public Guid? IdOf(string key) => _ids.TryGetValue(key, out var id) ? id : null;

    public static DateTime StartOf(string instant) =>
        new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc).AddHours(instant switch { "apart" => 0, "copies" => 1, _ => 2 });

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await using var conn = new NpgsqlConnection(MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(Tenant);
        await conn.PinTenantAsync(Tenant);
        foreach (var category in Categories)
        {
            await AddAsync(conn, category, "plain", "apart");
            await AddAsync(conn, category, "device", "apart", served: false);
            await AddAsync(conn, category, "deleted", "apart", deleted: true);
        }

        foreach (var category in WithCopies)
        {
            await AddAsync(conn, category, "lead", "copies", group: $"{category}-led");
            await AddAsync(conn, category, "copy", "copies", copy: true, group: $"{category}-led");
            await AddAsync(conn, category, "unserved", "copies", served: false, group: $"{category}-shown");
            await AddAsync(conn, category, "shown", "copies", copy: true, group: $"{category}-shown");
        }

        await AddAsync(conn, nameof(StateSpanCategory.Override), AcrossGroup, "copies", group: AcrossGroup);
        await AddAsync(conn, nameof(StateSpanCategory.TemporaryTarget), AcrossGroup, "copies", copy: true, group: AcrossGroup);
    }

    private async Task AddAsync(
        NpgsqlConnection conn, string category, string shape, string instant,
        bool served = true, bool copy = false, bool deleted = false, string group = "")
    {
        var id = _ids[$"{category}-{shape}"] = Guid.CreateVersion7();
        await using var cmd = new NpgsqlCommand(
            $$"""
            INSERT INTO state_spans (id, tenant_id, category, state, start_timestamp, source, original_id, metadata, is_duplicate,
                                     created_at, updated_at, sys_created_at, sys_updated_at, deleted_at)
            VALUES (@id, @tid, @category, 'Active', @start, 'loop', @key,
                    CASE WHEN @served
                        THEN '{{StateSpanMetadataExtensions.TreatmentsCollectionJson}}'::jsonb || '{"{{StateSpanMetadataExtensions.UtcOffsetKey}}":0}'::jsonb
                        ELSE '{}'::jsonb END,
                    @copy, @start, @start, clock_timestamp(), clock_timestamp(), CASE WHEN @deleted THEN now() END);
            INSERT INTO linked_records (id, tenant_id, canonical_id, record_type, record_id, source_timestamp, data_source, is_primary, sys_created_at)
            SELECT gen_random_uuid(), @tid, md5(@tid::text || @group)::uuid, 'statespan', @id, 0, 'loop', NOT @copy, now()
            WHERE @group <> '';
            """,
            conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("tid", Tenant);
        cmd.Parameters.AddWithValue("category", category);
        cmd.Parameters.AddWithValue("start", StartOf(instant));
        cmd.Parameters.AddWithValue("key", $"{category}-{shape}");
        cmd.Parameters.AddWithValue("served", served);
        cmd.Parameters.AddWithValue("copy", copy);
        cmd.Parameters.AddWithValue("deleted", deleted);
        cmd.Parameters.AddWithValue("group", group);
        await cmd.ExecuteNonQueryAsync();
    }
}
