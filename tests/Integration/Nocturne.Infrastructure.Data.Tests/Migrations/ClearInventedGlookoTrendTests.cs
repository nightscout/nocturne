using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>ClearInventedGlookoTrend</c> on a real PostgreSQL as the migrator over two tenants holding readings of the
/// Glooko V3 graph, and readings that differ from those in one way each, then runs it again.
/// </summary>
public class ClearInventedGlookoTrendFixture : IAsyncLifetime
{
    /// <summary>The migration under test, and no later one, which could change the rest of a row.</summary>
    private const string Migration = "20261223222205_ClearInventedGlookoTrend";

    internal const string Previous = "20261223200158_RetireScopeClassBackfillJobV2";

    internal static readonly Guid TenantA = Guid.Parse("a1111111-1111-7111-8111-111111117016");
    internal static readonly Guid TenantB = Guid.Parse("b2222222-2222-7222-8222-222222227016");

    private static readonly DateTime Written = new(2026, 10, 4, 0, 0, 0, DateTimeKind.Utc);

    internal static readonly Dictionary<string, Seed> Seeds = new[]
    {
        new Seed("V3", "glooko_v3_1779230416"),
        new Seed("SecondV3", "glooko_v3_1779230716"),
        new Seed("V3InB", "glooko_v3_1779230416", InB: true),

        new Seed("V2", "glooko_cgm_g1"),
        new Seed("Ssv2", "glooko_egv_g1"),
        new Seed("LikeV3", "glookoXv3X1779230416"),
        new Seed("OtherSource", "glooko_v3_1", Source: "nocturne-remote-connector"),
        new Seed("OtherDirection", "glooko_v3_2", Direction: "SingleUp"),
        new Seed("Deleted", "glooko_v3_3", Deleted: true),
        new Seed("NoLegacyId", null),
    }.ToDictionary(seed => seed.Name);

    internal string Migrator { get; private set; } = string.Empty;
    internal Dictionary<string, Row> Before { get; } = [];
    internal Dictionary<string, Row> AfterUp { get; } = [];
    internal Dictionary<string, Row> AfterSecondUp { get; } = [];

    internal sealed record Seed(
        string Name, string? LegacyId, string Source = "glooko-connector", string Direction = "Flat",
        bool Deleted = false, bool InB = false)
    {
        public Guid Id { get; } = Guid.CreateVersion7();

        public Guid Tenant => InB ? TenantB : TenantA;
    }

    /// <summary>A stored row, its direction apart from every other column.</summary>
    internal sealed record Row(string? Direction, string Rest);

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(Previous, "clear_glooko_trend");
        Migrator = database.MigratorConnectionString;

        await SeedAsync();
        await ReadAsync(Before);
        await MigrateToAsync(Migration);
        await ReadAsync(AfterUp);
        await MigrateToAsync(Previous);
        await MigrateToAsync(Migration);
        await ReadAsync(AfterSecondUp);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task MigrateToAsync(string target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(Migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    private async Task SeedAsync()
    {
        await using var conn = new NpgsqlConnection(Migrator);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(TenantA, "tenant-a-7016", "Tenant A");
        await conn.SeedTenantAsync(TenantB, "tenant-b-7016", "Tenant B");

        foreach (var seed in Seeds.Values)
        {
            await conn.PinTenantAsync(seed.Tenant);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO sensor_glucose
                  (id, tenant_id, timestamp, mgdl, direction, data_source, legacy_id, deleted_at, deleted_by_user,
                   sys_created_at, sys_updated_at)
                VALUES (@id, @tenant, @written, 120, @direction, @source, @legacyId, @deletedAt, false, @written, @written);
                """;
            cmd.Parameters.AddWithValue("id", seed.Id);
            cmd.Parameters.AddWithValue("tenant", seed.Tenant);
            cmd.Parameters.AddWithValue("direction", seed.Direction);
            cmd.Parameters.AddWithValue("source", seed.Source);
            cmd.Parameters.AddWithValue("legacyId", (object?)seed.LegacyId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("deletedAt", seed.Deleted ? Written : (object)DBNull.Value);
            cmd.Parameters.AddWithValue("written", Written);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private async Task ReadAsync(Dictionary<string, Row> rows)
    {
        await using var conn = new NpgsqlConnection(Migrator);
        await conn.OpenAsync();
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await conn.PinTenantAsync(tenant);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, direction, (to_jsonb(g) - 'direction')::text FROM sensor_glucose g;";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows[Seeds.Values.Single(seed => seed.Id == reader.GetGuid(0)).Name] =
                    new Row(reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2));
        }
    }
}

/// <inheritdoc cref="ClearInventedGlookoTrendFixture"/>
[Trait("Category", "Integration")]
public class ClearInventedGlookoTrendTests(ClearInventedGlookoTrendFixture fixture)
    : IClassFixture<ClearInventedGlookoTrendFixture>
{
    [Theory]
    [InlineData("V3")]
    [InlineData("SecondV3")]
    [InlineData("V3InB")]
    public void A_reading_of_the_v3_graph_is_left_with_no_direction_and_nothing_else_changes(string name)
    {
        fixture.Before[name].Direction.Should().Be("Flat");
        fixture.AfterUp[name].Should().Be(fixture.Before[name] with { Direction = null });
    }

    [Theory]
    [InlineData("V2")]
    [InlineData("Ssv2")]
    [InlineData("LikeV3")]
    [InlineData("OtherSource")]
    [InlineData("OtherDirection")]
    [InlineData("Deleted")]
    [InlineData("NoLegacyId")]
    public void Any_other_reading_is_untouched(string name)
    {
        fixture.AfterUp[name].Should().Be(fixture.Before[name]);
    }

    [Fact]
    public void Every_seeded_reading_is_read_back()
    {
        fixture.AfterUp.Keys.Should().BeEquivalentTo(ClearInventedGlookoTrendFixture.Seeds.Keys);
    }

    [Fact]
    public void Running_it_again_changes_nothing()
    {
        fixture.AfterSecondUp.Should().BeEquivalentTo(fixture.AfterUp);
    }
}
