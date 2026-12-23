using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>ClearNightscoutSourceOnImportedStateSpans</c> on a real PostgreSQL as the migrator over two tenants
/// holding spans stored under <c>nightscout</c>, live and deleted, under a Nightscout ObjectId and under ids the
/// Nightscout connector never sends, and spans of other sources, then runs it again.
/// </summary>
public class ClearNightscoutSourceOnImportedStateSpansFixture : IAsyncLifetime
{
    internal const string Previous = "20261219000913_RekeyMirroredStateSpans";

    internal const string Nightscout = "nightscout";

    internal static readonly Guid TenantA = Guid.Parse("a1111111-1111-7111-8111-111111116048");
    internal static readonly Guid TenantB = Guid.Parse("b2222222-2222-7222-8222-222222226048");

    internal static readonly DateTime Written = new(2026, 10, 4, 0, 0, 0, DateTimeKind.Utc);
    internal static readonly DateTime Start = new(2026, 6, 10, 10, 0, 0, DateTimeKind.Utc);

    internal static readonly Dictionary<string, Seed> Seeds = new[]
    {
        new Seed("Imported", TenantA, Nightscout, "5f1a2b3c4d5e6f7a8b9c0d1e"),
        new Seed("ImportedTemporaryTarget", TenantA, Nightscout, "5f1a2b3c4d5e6f7a8b9c0d1f", Category: "TemporaryTarget"),
        new Seed("ImportedUpperCase", TenantA, Nightscout, "5F1A2B3C4D5E6F7A8B9C0D20"),
        new Seed("DeletedBySweep", TenantA, Nightscout, "5f1a2b3c4d5e6f7a8b9c0d21", Deleted: true),
        new Seed("DeletedByAPerson", TenantA, Nightscout, "5f1a2b3c4d5e6f7a8b9c0d22", Deleted: true, ByUser: true),
        new Seed("ImportedInB", TenantB, Nightscout, "5f1a2b3c4d5e6f7a8b9c0d1e"),
        new Seed("Synthetic", TenantA, Nightscout, "syn-5f1a2b3c4d5e6f7a8b9c0d23", Category: "TemporaryTarget"),
        new Seed("DeletedSynthetic", TenantA, Nightscout, "syn-5f1a2b3c4d5e6f7a8b9c0d24", Deleted: true, ByUser: true),
        new Seed("NoLegacyId", TenantA, Nightscout, null),
        new Seed("Uuid", TenantA, Nightscout, "0196a0b2-7c3d-7e4f-8a9b-0c1d2e3f6048"),
        new Seed("HexOneTooLong", TenantA, Nightscout, "5f1a2b3c4d5e6f7a8b9c0d25a"),
        new Seed("HexOneTooShort", TenantA, Nightscout, "5f1a2b3c4d5e6f7a8b9c0d2"),
        new Seed("ObjectIdWithASuffix", TenantA, Nightscout, "5f1a2b3c4d5e6f7a8b9c0d26_1"),
        new Seed("Connector", TenantA, "nightscout-connector", "5f1a2b3c4d5e6f7a8b9c0d27"),
        new Seed("DeletedConnector", TenantB, "nightscout-connector", "5f1a2b3c4d5e6f7a8b9c0d28", Deleted: true),
        new Seed("NamedUploader", TenantA, "xDrip", "5f1a2b3c4d5e6f7a8b9c0d29"),
        new Seed("Import", TenantB, "nightscout-api-import", "5f1a2b3c4d5e6f7a8b9c0d2a"),
        new Seed("CapitalisedLabel", TenantB, "Nightscout", "5f1a2b3c4d5e6f7a8b9c0d2b"),
    }.ToDictionary(seed => seed.Name);

    internal string Migrator { get; private set; } = string.Empty;
    internal Dictionary<string, Row> Before { get; } = [];
    internal Dictionary<string, Row> AfterUp { get; } = [];
    internal Dictionary<string, Row> AfterSecondUp { get; } = [];

    internal sealed record Seed(
        string Name, Guid Tenant, string Source, string? OriginalId, bool Deleted = false, bool ByUser = false,
        string Category = "Exercise")
    {
        public Guid Id { get; } = Guid.CreateVersion7();
    }

    internal sealed record Row(string? OriginalId, string? Source, DateTime? DeletedAt, DateTime SysUpdatedAt);

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(Previous, "clear_nightscout_span_source");
        Migrator = database.MigratorConnectionString;

        await SeedAsync();
        await ReadAsync(Before);
        await MigrateToAsync(null);
        await ReadAsync(AfterUp);
        await MigrateToAsync(Previous);
        await MigrateToAsync(null);
        await ReadAsync(AfterSecondUp);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task MigrateToAsync(string? target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(Migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    private async Task SeedAsync()
    {
        await using var conn = new NpgsqlConnection(Migrator);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(TenantA, "tenant-a-6048", "Tenant A");
        await conn.SeedTenantAsync(TenantB, "tenant-b-6048", "Tenant B");

        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await conn.PinTenantAsync(tenant);
            foreach (var seed in Seeds.Values.Where(seed => seed.Tenant == tenant))
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO state_spans
                      (id, tenant_id, category, state, source, original_id, start_timestamp, end_timestamp,
                       deleted_at, deleted_by_user, is_duplicate, created_at, updated_at, sys_updated_at)
                    VALUES (@id, @tenant, @category, 'Exercise', @source, @originalId, @start, @end,
                            @deletedAt, @byUser, false, @written, @written, @written);
                    """;
                cmd.Parameters.AddWithValue("id", seed.Id);
                cmd.Parameters.AddWithValue("tenant", tenant);
                cmd.Parameters.AddWithValue("category", seed.Category);
                cmd.Parameters.AddWithValue("source", seed.Source);
                cmd.Parameters.AddWithValue("originalId", (object?)seed.OriginalId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("start", Start);
                cmd.Parameters.AddWithValue("end", Start.AddHours(1));
                cmd.Parameters.AddWithValue("deletedAt", seed.Deleted ? Written : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("byUser", seed.ByUser);
                cmd.Parameters.AddWithValue("written", Written);
                await cmd.ExecuteNonQueryAsync();
            }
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
            cmd.CommandText = "SELECT id, original_id, source, deleted_at, sys_updated_at FROM state_spans;";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows[Seeds.Values.Single(seed => seed.Id == reader.GetGuid(0)).Name] = new Row(
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetDateTime(3),
                    reader.GetDateTime(4));
        }
    }
}

/// <inheritdoc cref="ClearNightscoutSourceOnImportedStateSpansFixture"/>
[Trait("Category", "Integration")]
public class ClearNightscoutSourceOnImportedStateSpansTests(ClearNightscoutSourceOnImportedStateSpansFixture fixture)
    : IClassFixture<ClearNightscoutSourceOnImportedStateSpansFixture>
{
    [Theory]
    [InlineData("Imported")]
    [InlineData("ImportedTemporaryTarget")]
    [InlineData("ImportedUpperCase")]
    [InlineData("DeletedBySweep")]
    [InlineData("DeletedByAPerson")]
    [InlineData("ImportedInB")]
    public void A_nightscout_span_under_an_object_id_is_left_with_no_source_and_nothing_else_changes(string name)
    {
        fixture.AfterUp[name].Should().Be(fixture.Before[name] with { Source = null });
        fixture.Before[name].Source.Should().Be(ClearNightscoutSourceOnImportedStateSpansFixture.Nightscout);
    }

    [Theory]
    [InlineData("Synthetic")]
    [InlineData("DeletedSynthetic")]
    [InlineData("NoLegacyId")]
    [InlineData("Uuid")]
    [InlineData("HexOneTooLong")]
    [InlineData("HexOneTooShort")]
    [InlineData("ObjectIdWithASuffix")]
    [InlineData("Connector")]
    [InlineData("DeletedConnector")]
    [InlineData("NamedUploader")]
    [InlineData("Import")]
    [InlineData("CapitalisedLabel")]
    public void A_span_the_connector_does_not_name_or_that_another_source_holds_is_untouched(string name)
    {
        fixture.AfterUp[name].Should().Be(fixture.Before[name]);
    }

    [Fact]
    public void Every_seeded_span_is_read_back()
    {
        fixture.AfterUp.Keys.Should().BeEquivalentTo(ClearNightscoutSourceOnImportedStateSpansFixture.Seeds.Keys);
    }

    [Fact]
    public void Running_it_again_changes_nothing()
    {
        fixture.AfterSecondUp.Should().BeEquivalentTo(fixture.AfterUp);
    }
}
