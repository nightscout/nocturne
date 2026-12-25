using System.Text.Json;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>RemoveAudioSettingsFromAlertRules</c> on a real PostgreSQL as the migrator over two tenants, then runs
/// it again.
/// </summary>
public class RemoveAudioSettingsFromAlertRulesFixture : IAsyncLifetime
{
    /// <summary>The migration under test, and no later one, which could change the rest of a row.</summary>
    private const string Migration = "20261225155920_RemoveAudioSettingsFromAlertRules";

    private const string Previous = "20261225080825_RetireScopeClassBackfillJobV3";

    private static readonly Guid TenantA = Guid.Parse("a1111111-1111-7111-8111-111111115432");
    private static readonly Guid TenantB = Guid.Parse("b2222222-2222-7222-8222-222222225432");

    private static readonly DateTime Written = new(2026, 10, 4, 0, 0, 0, DateTimeKind.Utc);

    internal static readonly Dictionary<string, Seed> Seeds = new[]
    {
        new Seed("Editor", """{"audio":{"enabled":true,"customSoundId":"custom-1"},"visual":{"flashEnabled":true},"snooze":{"maxCount":5}}"""),
        new Seed("InB", """{"audio":{"sound":"siren"},"snooze":{"smartSnooze":true}}""", InB: true),
        new Seed("NullAudio", """{"audio":null,"snooze":{}}"""),
        new Seed("NoAudio", """{"snooze":{"audio":1}}"""),
        new Seed("Empty", "{}"),
        new Seed("NotAnObject", "[\"audio\"]"),
    }.ToDictionary(seed => seed.Name);

    internal Dictionary<string, Row> Before { get; } = [];
    internal Dictionary<string, Row> AfterUp { get; } = [];
    internal Dictionary<string, Row> AfterSecondUp { get; } = [];

    private string _migrator = string.Empty;

    internal sealed record Seed(string Name, string Configuration, bool InB = false)
    {
        public Guid Id { get; } = Guid.CreateVersion7();

        public Guid Tenant => InB ? TenantB : TenantA;
    }

    /// <summary>A stored rule, its client configuration apart from every other column.</summary>
    internal sealed record Row(string Configuration, string Rest);

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(Previous, "remove_rule_audio");
        _migrator = database.MigratorConnectionString;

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
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    private async Task SeedAsync()
    {
        await using var conn = new NpgsqlConnection(_migrator);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(TenantA, "tenant-a-5432", "Tenant A");
        await conn.SeedTenantAsync(TenantB, "tenant-b-5432", "Tenant B");

        foreach (var seed in Seeds.Values)
        {
            await conn.PinTenantAsync(seed.Tenant);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO alert_rules
                  (id, tenant_id, name, condition_type, sort_order, severity, client_configuration, created_at, updated_at)
                VALUES (@id, @tenant, @name, 'threshold', 0, 'warning', @configuration::jsonb, @written, @written);
                """;
            cmd.Parameters.AddWithValue("id", seed.Id);
            cmd.Parameters.AddWithValue("tenant", seed.Tenant);
            cmd.Parameters.AddWithValue("name", seed.Name);
            cmd.Parameters.AddWithValue("configuration", seed.Configuration);
            cmd.Parameters.AddWithValue("written", Written);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private async Task ReadAsync(Dictionary<string, Row> rows)
    {
        await using var conn = new NpgsqlConnection(_migrator);
        await conn.OpenAsync();
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await conn.PinTenantAsync(tenant);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT name, client_configuration::text, (to_jsonb(r) - 'client_configuration')::text FROM alert_rules r;
                """;
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows[reader.GetString(0)] = new Row(reader.GetString(1), reader.GetString(2));
        }
    }
}

/// <inheritdoc cref="RemoveAudioSettingsFromAlertRulesFixture"/>
[Trait("Category", "Integration")]
public class RemoveAudioSettingsFromAlertRulesTests(RemoveAudioSettingsFromAlertRulesFixture fixture)
    : IClassFixture<RemoveAudioSettingsFromAlertRulesFixture>
{
    [Theory]
    [InlineData("Editor", """{"visual":{"flashEnabled":true},"snooze":{"maxCount":5}}""")]
    [InlineData("InB", """{"snooze":{"smartSnooze":true}}""")]
    [InlineData("NullAudio", """{"snooze":{}}""")]
    public void A_rule_loses_its_sound_settings_and_nothing_else(string name, string configuration)
    {
        JsonElement.DeepEquals(Parse(fixture.AfterUp[name].Configuration), Parse(configuration)).Should().BeTrue();
        fixture.AfterUp[name].Rest.Should().Be(fixture.Before[name].Rest);
    }

    [Theory]
    [InlineData("NoAudio")]
    [InlineData("Empty")]
    [InlineData("NotAnObject")]
    public void A_rule_without_sound_settings_is_untouched(string name)
    {
        fixture.AfterUp[name].Should().Be(fixture.Before[name]);
    }

    [Fact]
    public void Every_seeded_rule_is_read_back()
    {
        fixture.AfterUp.Keys.Should().BeEquivalentTo(RemoveAudioSettingsFromAlertRulesFixture.Seeds.Keys);
    }

    [Fact]
    public void Running_it_again_changes_nothing()
    {
        fixture.AfterSecondUp.Should().BeEquivalentTo(fixture.AfterUp);
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;
}
