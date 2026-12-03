using System.Text.Json;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>MoveNocturneSettingsOutOfV3Settings</c> on a real PostgreSQL as the migrator over settings rows
/// stored in two tenants before it, then reads every table it touches as each tenant; runs its data step
/// a second time; then migrates back down over a v3 document stored under one of the old keys.
/// </summary>
public class MoveNocturneSettingsOutOfV3SettingsFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261202015613_AddPeerKeyBlocks";

    internal static readonly Guid TenantA = Guid.Parse("a1111111-1111-7111-8111-111111114941");
    internal static readonly Guid TenantB = Guid.Parse("b2222222-2222-7222-8222-222222224941");

    internal const string Pushover =
        """{"pushover":{"enabled":true,"userKey":"u-secret","apiToken":"a-secret"}}""";

    private string _migrator = string.Empty;

    internal Dictionary<Guid, List<string>> SettingsKeysAfter { get; } = [];
    internal Dictionary<Guid, Dictionary<string, string?>> UISettingsAfter { get; } = [];
    internal List<(int Window, int Percent, int Grams, bool Notify)> MatchingAfter { get; private set; } = [];
    internal List<(DateTime FirstDay, DateTime SeedEnd, DateTime WrittenThrough, string Zone, string Source, string? Archetype)>
        TimelineAfter { get; private set; } = [];
    internal List<string> SettingsKeysAfterSecondRun { get; private set; } = [];
    internal Dictionary<string, string?> UISettingsAfterSecondRun { get; private set; } = [];
    internal Dictionary<Guid, Dictionary<string, string>> SettingsAfterDown { get; } = [];

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "move_nocturne_settings");
        _migrator = database.MigratorConnectionString;

        foreach (var tenant in new[] { TenantA, TenantB })
            await NpgsqlTestCommands.SeedTenantAsync(_migrator, tenant, $"settings-move-{tenant:N}", "settings-move");

        await InsertAsync(TenantA, "ui:settings:devices", """{"autoConnect":false}""");
        await InsertAsync(TenantA, "ui:settings:algorithm", """{"prediction":{"minutes":45}}""");
        await InsertAsync(TenantA, "ui:settings:features", """{"display":{"focusHours":6}}""");
        await InsertAsync(TenantA, "ui:settings:services", """{"syncSettings":{"autoSync":false}}""");
        await InsertAsync(TenantA, "ui:settings:dataquality", """{"sleepSchedule":{"bedtimeHour":1}}""");
        await InsertAsync(TenantA, "ui:settings:notifications",
            """{"other":1,"alarmConfiguration":{"globalVolume":5,"channels":""" + Pushover + "}}");
        await InsertAsync(TenantA, "ui:settings:notifications:alarms",
            """{"globalVolume":80,"channels":""" + Pushover + "}");
        await InsertAsync(TenantA, "ui:settings:unknown", """{"a":1}""");
        await InsertAsync(TenantA, "connectors:myfitnesspal:matching-settings",
            """{"matchTimeWindowMinutes":17,"matchCarbTolerancePercent":5,"enableMatchNotifications":false}""");
        await InsertAsync(TenantA, "sample-data:timeline",
            """{"FirstDay":"2026-11-03T00:00:00","SeedEnd":"2026-12-03T05:06:07.1234567Z","WrittenThrough":"2026-12-03T06:00:00Z","ZoneId":"Australia/Sydney","DataSource":"sample","ArchetypeKey":null}""");
        await InsertAsync(TenantA, "aaps_clientcontrol_wizard_c1", """{"x":1}""");

        await InsertAsync(TenantB, "ui:settings:notifications",
            """{"alarmConfiguration":{"globalVolume":33,"channels":""" + Pushover + "}}");
        await InsertAsync(TenantB, "ui:settings:features", "not json");
        await InsertAsync(TenantB, "ui:settings:devices", """{"autoConnect":false}""", active: false);

        await MigrateAsync();

        foreach (var tenant in new[] { TenantA, TenantB })
        {
            SettingsKeysAfter[tenant] = await SettingsKeysAsync(tenant);
            UISettingsAfter[tenant] = await UISettingsAsync(tenant);
        }

        MatchingAfter = await NpgsqlTestCommands.QueryAsTenantAsync(
            _migrator, TenantA,
            """
            SELECT match_time_window_minutes, match_carb_tolerance_percent, match_carb_tolerance_grams,
                   enable_match_notifications
            FROM myfitnesspal_matching_settings
            """,
            r => (r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetBoolean(3)));
        TimelineAfter = await NpgsqlTestCommands.QueryAsTenantAsync(
            _migrator, TenantA,
            "SELECT first_day, seed_end, written_through, zone_id, data_source, archetype_key FROM sample_data_timelines",
            r => (r.GetDateTime(0), r.GetDateTime(1), r.GetDateTime(2), r.GetString(3), r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5)));

        await InsertAsync(TenantA, "ui:settings:features", """{"display":{"focusHours":1}}""");
        await NpgsqlTestCommands.ExecuteAsync(_migrator,
            MoveNocturneSettingsOutOfV3Settings.UpSql);
        SettingsKeysAfterSecondRun = await SettingsKeysAsync(TenantA);
        UISettingsAfterSecondRun = await UISettingsAsync(TenantA);

        await InsertAsync(TenantA, "ui:settings:notifications:alarms", """{"globalVolume":1,"by":"v3"}""");
        await MigrateAsync(PriorMigration);
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            SettingsAfterDown[tenant] = (await NpgsqlTestCommands.QueryAsTenantAsync(
                    _migrator, tenant, "SELECT key, value FROM settings", r => (Key: r.GetString(0), Value: r.GetString(1))))
                .ToDictionary(r => r.Key, r => r.Value);
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task MigrateAsync(string? target = null)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    private Task InsertAsync(Guid tenant, string key, string value, bool active = true) =>
        NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant,
            """
            INSERT INTO settings (tenant_id, id, key, value, mills, is_active)
            VALUES (@tenant, @id, @key, @value, 0, @active)
            """,
            ("tenant", tenant), ("id", Guid.CreateVersion7()), ("key", key), ("value", value), ("active", active));

    private Task<List<string>> SettingsKeysAsync(Guid tenant) => NpgsqlTestCommands.QueryAsTenantAsync(
        _migrator, tenant, "SELECT key FROM settings ORDER BY key", r => r.GetString(0));

    private async Task<Dictionary<string, string?>> UISettingsAsync(Guid tenant)
    {
        var rows = await NpgsqlTestCommands.QueryAsTenantAsync(
            _migrator, tenant,
            """
            SELECT devices::text, algorithm::text, features::text, notifications::text, services::text,
                   data_quality::text, alarm_configuration::text
            FROM ui_settings
            """,
            r => Enumerable.Range(0, r.FieldCount)
                .ToDictionary(r.GetName, i => r.IsDBNull(i) ? null : r.GetString(i)));
        return rows.SingleOrDefault() ?? [];
    }
}

[Trait("Category", "Integration")]
public class MoveNocturneSettingsOutOfV3SettingsTests(MoveNocturneSettingsOutOfV3SettingsFixture fixture)
    : IClassFixture<MoveNocturneSettingsOutOfV3SettingsFixture>
{
    private static readonly Guid A = MoveNocturneSettingsOutOfV3SettingsFixture.TenantA;
    private static readonly Guid B = MoveNocturneSettingsOutOfV3SettingsFixture.TenantB;

    [Fact]
    public void Settings_keeps_only_the_v3_documents()
    {
        fixture.SettingsKeysAfter[A].Should().Equal("aaps_clientcontrol_wizard_c1");
        fixture.SettingsKeysAfter[B].Should().BeEmpty("an inactive or unreadable row of Nocturne's is dropped too");
    }

    [Fact]
    public void Each_ui_section_moves_to_its_column()
    {
        var row = fixture.UISettingsAfter[A];

        Read(row["devices"]).GetProperty("autoConnect").GetBoolean().Should().BeFalse();
        Read(row["algorithm"]).GetProperty("prediction").GetProperty("minutes").GetInt32().Should().Be(45);
        Read(row["features"]).GetProperty("display").GetProperty("focusHours").GetInt32().Should().Be(6);
        Read(row["services"]).GetProperty("syncSettings").GetProperty("autoSync").GetBoolean().Should().BeFalse();
        Read(row["data_quality"]).GetProperty("sleepSchedule").GetProperty("bedtimeHour").GetInt32().Should().Be(1);
        Read(row["alarm_configuration"]).GetProperty("globalVolume").GetInt32().Should().Be(80);
    }

    [Fact]
    public void The_notifications_column_keeps_no_alarm_configuration()
    {
        var notifications = Read(fixture.UISettingsAfter[A]["notifications"]);

        notifications.GetProperty("other").GetInt32().Should().Be(1);
        notifications.TryGetProperty("alarmConfiguration", out _).Should().BeFalse();
    }

    [Fact]
    public void A_copy_left_only_in_the_notifications_row_becomes_the_alarm_configuration()
    {
        var row = fixture.UISettingsAfter[B];

        Read(row["alarm_configuration"]).GetProperty("globalVolume").GetInt32().Should().Be(33);
        Read(row["notifications"]).TryGetProperty("alarmConfiguration", out _).Should().BeFalse();
        row["features"].Should().BeNull("a value that is not JSON is not moved");
        row["devices"].Should().BeNull("an inactive row is not moved");
    }

    [Theory]
    [MemberData(nameof(Tenants))]
    public void No_moved_row_keeps_the_pushover_channels(Guid tenant)
    {
        foreach (var (column, value) in fixture.UISettingsAfter[tenant])
        {
            (value ?? string.Empty).Should().NotContain("secret", column)
                .And.NotContain("channels", column)
                .And.NotContain("pushover", column);
        }
    }

    [Fact]
    public void The_matching_settings_move_with_defaults_for_what_the_row_left_out()
    {
        fixture.MatchingAfter.Should().Equal((17, 5, 10, false));
    }

    [Fact]
    public void The_timeline_moves_to_its_columns()
    {
        var timeline = fixture.TimelineAfter.Should().ContainSingle().Subject;

        timeline.FirstDay.Should().Be(new DateTime(2026, 11, 3));
        timeline.SeedEnd.Should().Be(new DateTime(2026, 12, 3, 5, 6, 7, DateTimeKind.Utc).AddTicks(1234570));
        timeline.WrittenThrough.Should().Be(new DateTime(2026, 12, 3, 6, 0, 0, DateTimeKind.Utc));
        timeline.Zone.Should().Be("Australia/Sydney");
        timeline.Source.Should().Be("sample");
        timeline.Archetype.Should().BeNull();
    }

    [Fact]
    public void A_second_run_moves_a_row_written_since_and_clears_it()
    {
        fixture.SettingsKeysAfterSecondRun.Should().Equal("aaps_clientcontrol_wizard_c1");
        Read(fixture.UISettingsAfterSecondRun["features"]).GetProperty("display").GetProperty("focusHours")
            .GetInt32().Should().Be(1);
    }

    [Fact]
    public void Down_puts_each_tenants_settings_back_under_their_keys()
    {
        fixture.SettingsAfterDown[A].Keys.Should().BeEquivalentTo(
        [
            "aaps_clientcontrol_wizard_c1",
            "ui:settings:devices", "ui:settings:algorithm", "ui:settings:features", "ui:settings:services",
            "ui:settings:dataquality", "ui:settings:notifications", "ui:settings:notifications:alarms",
            "connectors:myfitnesspal:matching-settings", "sample-data:timeline",
        ]);
        fixture.SettingsAfterDown[B].Keys.Should().BeEquivalentTo(
            ["ui:settings:notifications", "ui:settings:notifications:alarms"]);

        Read(fixture.SettingsAfterDown[B]["ui:settings:notifications:alarms"])
            .GetProperty("globalVolume").GetInt32().Should().Be(33);
        Read(fixture.SettingsAfterDown[A]["connectors:myfitnesspal:matching-settings"])
            .GetProperty("matchTimeWindowMinutes").GetInt32().Should().Be(17);
        Read(fixture.SettingsAfterDown[A]["sample-data:timeline"])
            .GetProperty("ZoneId").GetString().Should().Be("Australia/Sydney");
    }

    [Fact]
    public void Down_puts_the_tenants_own_setting_back_over_a_v3_document_under_its_key()
    {
        var alarms = Read(fixture.SettingsAfterDown[A]["ui:settings:notifications:alarms"]);

        alarms.GetProperty("globalVolume").GetInt32().Should().Be(80);
        alarms.TryGetProperty("by", out _).Should().BeFalse();
    }

    public static TheoryData<Guid> Tenants() => new() { A, B };

    private static JsonElement Read(string? json) => JsonDocument.Parse(json!).RootElement;
}
