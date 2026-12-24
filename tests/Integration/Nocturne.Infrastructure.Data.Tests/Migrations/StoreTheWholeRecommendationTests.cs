using System.Globalization;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>StoreTheWholeRecommendation</c> on a real PostgreSQL as the migrator, which row level security binds, over
/// two tenants; then puts the rows back and runs its SQL two rows to a page.
/// </summary>
public class StoreTheWholeRecommendationFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261224080000_StopMappingDiscrepancyTables";
    private const string Migration = "20261224204029_StoreTheWholeRecommendation";

    internal sealed record Recommendation(double? Whole, double? ForCarbs, double? ForCorrection);

    /// <summary>The recommendation of a row, and every other column of it, <c>sys_updated_at</c> included.</summary>
    internal sealed record Row(Recommendation Recommendation, string Rest);

    internal sealed record Case(
        string? Source, Recommendation Stored, Recommendation Expected, string? LegacyId = Uploaded, bool Deleted = false);

    /// <summary>
    /// The start of the id of an upload, with the digits of a version 7 uuid but the time of a MongoDB driver; the seed
    /// adds a number of its own, since a tenant holds one live row under a legacy id.
    /// </summary>
    internal const string Uploaded = "6a00000000007000800";

    internal static readonly IReadOnlyDictionary<string, Case> Cases = new Dictionary<string, Case>
    {
        ["upload with both parts"] = new(null, new(0.5, 3, null), new(3.5, 3, 0.5)),
        ["upload with its correction in its own column"] = new("nightscout-connector", new(0.5, 3, 0.5), new(3.5, 3, 0.5)),
        ["upload whose correction takes insulin off"] = new("nightscout-connector", new(-0.7, 3.2, null), new(2.5, 3.2, -0.7)),
        ["upload whose correction takes all of it off"] = new(null, new(-2, 1, null), new(0, 1, -2)),
        ["upload with a correction alone"] = new(null, new(2, null, null), new(null, null, 2)),
        ["upload with a carb part alone"] = new(null, new(null, 3, null), new(null, 3, null)),
        ["upload with zeros"] = new(null, new(0, 0, null), new(0, 0, 0)),
        ["upload with no recommendation"] = new(null, new(null, null, null), new(null, null, null)),
        ["upload with a sum that is not exact"] = new(null, new(0.2, 0.1, null), new(0.3, 0.1, 0.2)),
        ["upload with a tie below"] = new(null, new(0.125, 1, null), new(1.12, 1, 0.125)),
        ["upload with a tie above"] = new(null, new(0.375, 1, null), new(1.38, 1, 0.375)),
        ["deleted upload"] = new(null, new(0.5, 3, null), new(3.5, 3, 0.5), Deleted: true),
        ["mylife"] = new("mylife-connector", new(4, null, null), new(null, 4, null)),
        ["old tandem"] = new("tconnectsync-connector", new(6, 2.5, null), new(null, 2.5, null)),
        ["tandem with both parts"] = new("tconnectsync-connector", new(3.14, 2.5, 0.64), new(3.14, 2.5, 0.64)),
        ["copy with no correction"] = new("nocturne-remote-connector", new(5, 3, null), new(null, 3, null)),
        ["copy with both parts"] = new("nocturne-remote-connector", new(0.5, 3, 0.5), new(3.5, 3, 0.5)),
        ["client whole alone"] = new(null, new(5, null, null), new(5, null, null), LegacyId: null),
        ["client whole edited over v1"] = new(null, new(5, null, null), new(5, null, null), LegacyId: "01a2a9d3801f7adc8c3ebd37"),
        ["client whole pulled back under its uuid"] = new(null, new(5, null, null), new(5, null, null), LegacyId: "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f"),
        ["client whole with an empty legacy id"] = new(null, new(5, null, null), new(5, null, null), LegacyId: ""),
        ["upload under a version 4 uuid"] = new(null, new(0.5, 3, null), new(3.5, 3, 0.5), LegacyId: "0198c2a4-1f3b-4c2d-9e55-6a1b2c3d4e5f"),
        ["nightscout record under the row of another instance"] = new(
            "nightscout-connector", new(0.5, 3, null), new(3.5, 3, 0.5), LegacyId: "01a2a9d3801f7adc8c3ebd38"),
        ["import from a dump under the row of another instance"] = new(
            "mongodb-import", new(0.5, 3, null), new(3.5, 3, 0.5), LegacyId: "01a2a9d3801f7adc8c3ebd39"),
        ["import from a site under the row of another instance"] = new(
            "nightscout-api-import", new(0.5, 3, null), new(3.5, 3, 0.5), LegacyId: "01a2a9d3801f7adc8c3ebd40"),
        ["copy under the uuid of its remote row"] = new(
            "nocturne-remote-connector", new(5, 3, null), new(null, 3, null), LegacyId: "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e60"),
        ["client whole that is not the sum"] = new("some-client", new(5, 4, 2), new(5, 4, 2), LegacyId: null),
    };

    private static readonly Guid TenantA = Guid.Parse("a7066000-4444-7444-8444-444444444444");
    private static readonly Guid TenantB = Guid.Parse("b7066000-4444-7444-8444-444444444444");

    private string _migrator = string.Empty;

    internal Dictionary<(Guid Tenant, string Case), Row> Seeded { get; private set; } = [];
    internal Dictionary<(Guid Tenant, string Case), Row> AfterUp { get; private set; } = [];
    internal Dictionary<(Guid Tenant, string Case), Row> AfterPagedRun { get; private set; } = [];

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "whole_recommendation");
        _migrator = database.MigratorConnectionString;

        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await NpgsqlTestCommands.SeedTenantAsync(_migrator, tenant, $"calc-{tenant:N}", "calc");
            await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, string.Join('\n', Cases.Select((c, i) => $"""
                INSERT INTO bolus_calculations
                    (id, tenant_id, "timestamp", device, legacy_id, data_source, insulin_recommendation,
                     insulin_recommendation_for_carbs, insulin_recommendation_for_correction, insulin_programmed,
                     deleted_at, deleted_by_user)
                VALUES (gen_random_uuid(), '{tenant}', now(), '{c.Key}', {(c.Value.LegacyId is { } id ? $"'{(id == Uploaded ? $"{id}{i:d5}" : id)}'" : "NULL")},
                        {(c.Value.Source is { } source ? $"'{source}'" : "NULL")}, {Values(c.Value.Stored)}, 7,
                        {(c.Value.Deleted ? "now()" : "NULL")}, {c.Value.Deleted});
                """)));
        }

        Seeded = await ReadAsync();
        await using (var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator)))
            await context.GetService<IMigrator>().MigrateAsync(Migration);
        AfterUp = await ReadAsync();

        foreach (var tenant in new[] { TenantA, TenantB })
            await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, string.Join('\n', Cases.Select(c => $"""
                UPDATE bolus_calculations
                SET (insulin_recommendation, insulin_recommendation_for_carbs, insulin_recommendation_for_correction)
                    = ({Values(c.Value.Stored)})
                WHERE device = '{c.Key}';
                """)));
        await NpgsqlTestCommands.ExecuteAsync(_migrator, StoreTheWholeRecommendation.UpSql(pageSize: 2));
        AfterPagedRun = await ReadAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static string Values(Recommendation r) => string.Join(", ", new[] { r.Whole, r.ForCarbs, r.ForCorrection }
        .Select(v => v is { } units ? $"{units.ToString("R", CultureInfo.InvariantCulture)}::double precision" : "NULL::double precision"));

    private async Task<Dictionary<(Guid, string), Row>> ReadAsync()
    {
        var rows = new Dictionary<(Guid, string), Row>();
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await using var conn = await NpgsqlTestCommands.OpenAsync(_migrator);
            await conn.PinTenantAsync(tenant);
            foreach (var (name, row) in await conn.QueryAsync(
                """
                SELECT device, insulin_recommendation, insulin_recommendation_for_carbs, insulin_recommendation_for_correction,
                       (to_jsonb(c) - 'insulin_recommendation' - 'insulin_recommendation_for_carbs'
                                    - 'insulin_recommendation_for_correction')::text
                FROM bolus_calculations c
                """,
                r => (r.GetString(0), new Row(new(Units(r, 1), Units(r, 2), Units(r, 3)), r.GetString(4)))))
                rows[(tenant, name)] = row;
        }
        return rows;

        static double? Units(System.Data.Common.DbDataReader r, int column) => r.IsDBNull(column) ? null : r.GetDouble(column);
    }
}

[Trait("Category", "Integration")]
public class StoreTheWholeRecommendationTests(StoreTheWholeRecommendationFixture fixture)
    : IClassFixture<StoreTheWholeRecommendationFixture>
{
    public static TheoryData<string> CaseNames => [.. StoreTheWholeRecommendationFixture.Cases.Keys];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Up_gives_each_row_of_every_tenant_its_whole_and_its_parts(string name)
    {
        var expected = StoreTheWholeRecommendationFixture.Cases[name].Expected;

        fixture.AfterUp.Where(row => row.Key.Case == name).Select(row => row.Value.Recommendation)
            .Should().Equal(expected, expected);
    }

    public static TheoryData<string> ConvertedCaseNames =>
        [.. StoreTheWholeRecommendationFixture.Cases.Where(c => c.Value.LegacyId == StoreTheWholeRecommendationFixture.Uploaded).Select(c => c.Key)];

    /// <summary>A sync or an edit of a converted row computes the same whole, so it changes nothing.</summary>
    [Theory]
    [MemberData(nameof(ConvertedCaseNames))]
    public void Up_computes_the_whole_as_a_new_record_does(string name)
    {
        var expected = StoreTheWholeRecommendationFixture.Cases[name].Expected;

        BolusCalculation.WholeRecommendation(expected.ForCarbs, expected.ForCorrection).Should().Be(expected.Whole);
    }

    [Fact]
    public void Up_leaves_every_other_column()
    {
        fixture.AfterUp.ToDictionary(row => row.Key, row => row.Value.Rest)
            .Should().Equal(fixture.Seeded.ToDictionary(row => row.Key, row => row.Value.Rest));
    }

    [Fact]
    public void Small_pages_reach_every_row()
    {
        fixture.AfterPagedRun.Should().Equal(fixture.AfterUp);
    }
}
