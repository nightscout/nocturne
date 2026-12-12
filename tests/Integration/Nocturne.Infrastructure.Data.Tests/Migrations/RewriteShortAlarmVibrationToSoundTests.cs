using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>RewriteShortAlarmVibrationToSound</c> on a real PostgreSQL as the migrator, over three tenants'
/// stored alarm configurations: profiles saved with <c>short</c>, with another pattern, and with none.
/// </summary>
public class RewriteShortAlarmVibrationToSoundFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261210105018_AddUISettingsSensorDetectionStepPending";
    private const string Migration = "20261211011723_RewriteShortAlarmVibrationToSound";

    internal static readonly Guid First = Guid.Parse("e1111111-1111-7111-8111-111111115553");
    internal static readonly Guid Second = Guid.Parse("e2222222-2222-7222-8222-222222225553");
    internal static readonly Guid Third = Guid.Parse("e3333333-3333-7333-8333-333333335553");

    private static readonly DateTime Written = new(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc);

    internal const string FirstConfiguration = """
        {"enabled": true, "globalVolume": 80, "profiles": [
            {"id": "a", "vibration": {"enabled": true, "pattern": "short", "customPattern": null}},
            {"id": "b", "vibration": {"enabled": false, "pattern": "sos", "customPattern": [100, 50]}},
            {"id": "c", "vibration": {"enabled": true, "pattern": "short"}},
            {"id": "d", "audio": {"soundId": "beep"}},
            {"id": "e", "vibration": {"enabled": true, "pattern": "Short"}}
        ]}
        """;

    internal const string SecondConfiguration = """
        {"enabled": true, "profiles": [{"id": "x", "vibration": {"enabled": true, "pattern": "short"}}]}
        """;

    internal const string ThirdConfiguration = """
        {"enabled": false, "profiles": [{"id": "y", "vibration": {"enabled": true, "pattern": "long"}}]}
        """;

    private string _migrator = string.Empty;

    internal Dictionary<Guid, StoredSettings> Before { get; private set; } = [];
    internal Dictionary<Guid, StoredSettings> AfterUp { get; private set; } = [];
    internal Dictionary<Guid, StoredSettings> AfterSecondRun { get; private set; } = [];

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "rewrite_short_vibration");
        _migrator = database.MigratorConnectionString;

        await SeedAsync(First, FirstConfiguration);
        await SeedAsync(Second, SecondConfiguration);
        await SeedAsync(Third, ThirdConfiguration);

        Before = await RowsAsync();

        await using (var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator)))
        {
            await context.GetService<IMigrator>().MigrateAsync(Migration);
        }

        AfterUp = await RowsAsync();

        await NpgsqlTestCommands.ExecuteAsync(_migrator, RewriteShortAlarmVibrationToSound.RewriteSql);
        AfterSecondRun = await RowsAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task SeedAsync(Guid tenant, string configuration)
    {
        await NpgsqlTestCommands.SeedTenantAsync(_migrator, tenant);
        await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $"""
            INSERT INTO ui_settings (id, tenant_id, alarm_configuration, sys_created_at, sys_updated_at)
            VALUES ('{Guid.CreateVersion7()}', '{tenant}', '{configuration.Replace("'", "''")}'::jsonb,
                '{Written:O}', '{Written:O}');
            """);
    }

    private async Task<Dictionary<Guid, StoredSettings>> RowsAsync()
    {
        var rows = new Dictionary<Guid, StoredSettings>();
        foreach (var tenant in new[] { First, Second, Third })
        {
            var row = await NpgsqlTestCommands.QueryAsTenantAsync(_migrator, tenant,
                $"SELECT alarm_configuration::text, sys_updated_at FROM ui_settings WHERE tenant_id = '{tenant}'",
                r => new StoredSettings(JsonNode.Parse(r.GetString(0))!, r.GetFieldValue<DateTime>(1)));
            rows[tenant] = row.Single();
        }

        return rows;
    }
}

internal sealed record StoredSettings(JsonNode Configuration, DateTime SysUpdatedAt)
{
    public JsonNode Profile(string id) =>
        Configuration["profiles"]!.AsArray().Single(p => (string?)p!["id"] == id)!;

    public string? PatternOf(string id) => (string?)Profile(id)["vibration"]?["pattern"];
}

[Trait("Category", "Integration")]
public class RewriteShortAlarmVibrationToSoundTests(RewriteShortAlarmVibrationToSoundFixture fixture)
    : IClassFixture<RewriteShortAlarmVibrationToSoundFixture>
{
    private static readonly Guid First = RewriteShortAlarmVibrationToSoundFixture.First;
    private static readonly Guid Second = RewriteShortAlarmVibrationToSoundFixture.Second;
    private static readonly Guid Third = RewriteShortAlarmVibrationToSoundFixture.Third;

    [Fact]
    public void Up_rewrites_short_to_sound_in_every_tenant()
    {
        fixture.Before[First].PatternOf("a").Should().Be("short");

        fixture.AfterUp[First].PatternOf("a").Should().Be("sound");
        fixture.AfterUp[First].PatternOf("c").Should().Be("sound");
        fixture.AfterUp[Second].PatternOf("x").Should().Be("sound");
    }

    [Fact]
    public void Up_leaves_the_rest_of_a_rewritten_profile_and_configuration_alone()
    {
        var before = fixture.Before[First].Configuration.DeepClone();
        foreach (var id in new[] { "a", "c" })
        {
            before["profiles"]!.AsArray().Single(p => (string?)p!["id"] == id)!["vibration"]!["pattern"] = "sound";
        }

        JsonNode.DeepEquals(fixture.AfterUp[First].Configuration, before).Should().BeTrue(
            "only the pattern of a profile saved with short changes, and the profiles keep their order");
        fixture.AfterUp[First].SysUpdatedAt.Should().BeAfter(fixture.Before[First].SysUpdatedAt);
    }

    [Fact]
    public void Up_leaves_another_pattern_and_a_profile_with_none_as_they_are()
    {
        fixture.AfterUp[First].PatternOf("b").Should().Be("sos");
        fixture.AfterUp[First].Profile("d")["vibration"].Should().BeNull();
        fixture.AfterUp[First].PatternOf("e").Should().Be("Short");
    }

    [Fact]
    public void Up_leaves_a_tenant_without_short_untouched()
    {
        JsonNode.DeepEquals(fixture.AfterUp[Third].Configuration, fixture.Before[Third].Configuration)
            .Should().BeTrue();
        fixture.AfterUp[Third].SysUpdatedAt.Should().Be(fixture.Before[Third].SysUpdatedAt);
    }

    [Fact]
    public void Running_it_again_changes_nothing()
    {
        foreach (var tenant in new[] { First, Second, Third })
        {
            JsonNode.DeepEquals(fixture.AfterSecondRun[tenant].Configuration, fixture.AfterUp[tenant].Configuration)
                .Should().BeTrue();
            fixture.AfterSecondRun[tenant].SysUpdatedAt.Should().Be(fixture.AfterUp[tenant].SysUpdatedAt);
        }
    }
}
