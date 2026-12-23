using System.Text.Json;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>MoveGlucoseProcessingSettingsOutOfV3Settings</c> on a real PostgreSQL as the migrator over the forms the
/// two settings were stored in, one tenant for each; runs its data step a second time; then migrates back down over a
/// v3 document stored under one of the old keys.
/// </summary>
public class MoveGlucoseProcessingSettingsOutOfV3SettingsFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261223175951_RecordImportStarterReadAsMember";

    internal const string Preference = "preferredGlucoseProcessing";
    internal const string Rules = "glucoseProcessingSourceDefaults";
    internal const string List = """[{"match":"xDrip","field":"app","processing":"Smoothed"}]""";
    private const string Document = "aaps_clientcontrol_wizard_c1";

    /// <summary>What each tenant stored, as the text of the two settings' <c>value</c>.</summary>
    internal static readonly IReadOnlyDictionary<string, (string? Preference, string? Rules)> Stored =
        new Dictionary<string, (string?, string?)>
        {
            ["strings"] = ("\"Unsmoothed\"", JsonSerializer.Serialize(List)),
            ["list"] = (null, List),
            ["bare"] = ("smoothed", null),
            ["number"] = ("1", null),
            ["number-text"] = ("\"0\"", null),
            ["padded"] = ("\" unsmoothed \"", null),
            ["unreadable"] = ("\"5\"", "\"not a list\""),
            ["not-json"] = ("{", "[{"),
            ["object"] = ("{}", "{\"match\":\"xDrip\"}"),
            ["nulls"] = ("null", "null"),
            ["surrogate"] = ("\"\\ud800\"", "\"\\ud800\""),
        };

    private readonly Dictionary<string, Guid> _tenants =
        Stored.Keys.Append("deleted").Append("none").ToDictionary(name => name, _ => Guid.CreateVersion7());

    private string _migrator = string.Empty;

    internal Dictionary<string, (string? Preference, string? Rules)> Moved { get; } = [];
    internal Dictionary<string, Dictionary<string, string>> SettingsAfter { get; } = [];
    internal (string? Preference, string? Rules) StringsAfterSecondRun { get; private set; }
    internal Dictionary<string, Dictionary<string, string>> SettingsAfterDown { get; } = [];

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "move_processing_settings");
        _migrator = database.MigratorConnectionString;

        foreach (var (name, tenant) in _tenants)
        {
            await NpgsqlTestCommands.SeedTenantAsync(_migrator, tenant, $"processing-{name}", "processing");
            await InsertAsync(name, Document, """{"x":1}""");
        }

        foreach (var (name, (preference, rules)) in Stored)
        {
            if (preference is not null)
                await InsertAsync(name, Preference, preference);
            if (rules is not null)
                await InsertAsync(name, Rules, rules);
        }
        await InsertAsync("deleted", Preference, "\"Smoothed\"", deleted: true);

        await MigrateAsync();
        foreach (var name in _tenants.Keys)
        {
            Moved[name] = await MovedAsync(name);
            SettingsAfter[name] = await SettingsAsync(name);
        }

        await InsertAsync("strings", Preference, "\"Smoothed\"");
        await NpgsqlTestCommands.ExecuteAsync(_migrator, MoveGlucoseProcessingSettingsOutOfV3Settings.UpSql);
        StringsAfterSecondRun = await MovedAsync("strings");

        await InsertAsync("strings", Preference, "\"from v3\"");
        await MigrateAsync(PriorMigration);
        foreach (var name in _tenants.Keys)
            SettingsAfterDown[name] = await SettingsAsync(name);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task MigrateAsync(string? target = null)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    private Task InsertAsync(string name, string key, string value, bool deleted = false) =>
        NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, _tenants[name],
            """
            INSERT INTO settings (tenant_id, id, key, value, mills, is_active, deleted_at)
            VALUES (@tenant, @id, @key, @value, 0, true, CASE WHEN @deleted THEN now() END)
            """,
            ("tenant", _tenants[name]), ("id", Guid.CreateVersion7()), ("key", key), ("value", value), ("deleted", deleted));

    private async Task<Dictionary<string, string>> SettingsAsync(string name) =>
        (await NpgsqlTestCommands.QueryAsTenantAsync(
            _migrator, _tenants[name], "SELECT key, value FROM settings", r => (Key: r.GetString(0), Value: r.GetString(1))))
        .ToDictionary(r => r.Key, r => r.Value);

    private async Task<(string? Preference, string? Rules)> MovedAsync(string name) =>
        (await NpgsqlTestCommands.QueryAsTenantAsync(
            _migrator, _tenants[name],
            "SELECT preferred_processing, source_defaults::text FROM glucose_processing_settings",
            r => (r.IsDBNull(0) ? null : r.GetString(0), (string?)r.GetString(1))))
        .SingleOrDefault();
}

[Trait("Category", "Integration")]
public class MoveGlucoseProcessingSettingsOutOfV3SettingsTests(MoveGlucoseProcessingSettingsOutOfV3SettingsFixture fixture)
    : IClassFixture<MoveGlucoseProcessingSettingsOutOfV3SettingsFixture>
{
    private const string Preference = MoveGlucoseProcessingSettingsOutOfV3SettingsFixture.Preference;
    private const string Rules = MoveGlucoseProcessingSettingsOutOfV3SettingsFixture.Rules;

    [Fact]
    public void Settings_keeps_only_the_v3_documents()
    {
        fixture.SettingsAfter.Values.Should().OnlyContain(rows => rows.Count == 1 && rows.ContainsKey("aaps_clientcontrol_wizard_c1"));
    }

    [Theory]
    [InlineData("strings", "Unsmoothed", true)]
    [InlineData("list", null, true)]
    [InlineData("bare", "Smoothed", false)]
    [InlineData("number", "Unsmoothed", false)]
    [InlineData("number-text", "Smoothed", false)]
    [InlineData("padded", "Unsmoothed", false)]
    public void Each_form_a_setting_was_stored_in_is_moved(string tenant, string? preference, bool rules)
    {
        var moved = fixture.Moved[tenant];

        moved.Preference.Should().Be(preference);
        JsonShouldBe(moved.Rules!, rules ? MoveGlucoseProcessingSettingsOutOfV3SettingsFixture.List : "[]");
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("not-json")]
    [InlineData("object")]
    [InlineData("nulls")]
    [InlineData("surrogate")]
    [InlineData("deleted")]
    [InlineData("none")]
    public void A_value_that_was_read_as_unset_moves_nothing(string tenant)
    {
        fixture.Moved[tenant].Should().Be((null, null));
    }

    [Fact]
    public void A_second_run_moves_a_setting_written_since_and_leaves_the_other()
    {
        fixture.StringsAfterSecondRun.Preference.Should().Be("Smoothed");
        JsonShouldBe(fixture.StringsAfterSecondRun.Rules!, MoveGlucoseProcessingSettingsOutOfV3SettingsFixture.List);
    }

    [Fact]
    public void Down_puts_the_settings_back_over_a_v3_document_under_their_key()
    {
        var strings = fixture.SettingsAfterDown["strings"];

        strings.Should().HaveCount(3);
        strings[Preference].Should().Be("\"Smoothed\"");
        JsonShouldBe(strings[Rules], MoveGlucoseProcessingSettingsOutOfV3SettingsFixture.List);
        fixture.SettingsAfterDown["bare"].Keys.Should().BeEquivalentTo(["aaps_clientcontrol_wizard_c1", Preference]);
        fixture.SettingsAfterDown["none"].Should().ContainSingle();
    }

    private static void JsonShouldBe(string json, string expected) =>
        JsonElement.DeepEquals(JsonDocument.Parse(json).RootElement, JsonDocument.Parse(expected).RootElement)
            .Should().BeTrue($"{json} should be {expected}");
}
