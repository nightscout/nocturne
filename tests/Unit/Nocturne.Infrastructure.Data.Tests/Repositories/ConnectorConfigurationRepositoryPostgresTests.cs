using System.Data.Common;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="ConnectorConfigurationRepository"/> and <see cref="ConnectorResetJobRepository"/> on
/// PostgreSQL under the runtime role and Row Level Security: the jsonb-path statements that write
/// one cursor, one low-water mark or the enabled flag beside the others, and the tenant pin, which
/// reads the tenant it names and not the scope's.
/// </summary>
[Trait("Category", "Integration")]
public class ConnectorConfigurationRepositoryPostgresTests(ConnectorConfigurationRepositoryPostgresTests.Database database)
    : IClassFixture<ConnectorConfigurationRepositoryPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("connector_config_repo");

    private NocturneDbContext Context(Guid tenant) =>
        TestContexts.Context(database.AppConnectionString, tenant);

    private ConnectorConfigurationRepository Configurations(Guid scope) => new(new SuppliedContextFactory(() => Context(scope)), time: TimeProvider.System);

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"connector-{tenant:N}", "connector-config-repo-test");
        return tenant;
    }

    [Fact]
    public async Task TenantPinned_TheListReadsThePinnedTenantAndTheScopeSeesOnlyItsOwn()
    {
        var a = await SeedTenantAsync();
        var b = await SeedTenantAsync();
        await Configurations(a).SaveConfigurationAsync("dexcom", "{}", null, null, CancellationToken.None);
        await Configurations(b).SaveConfigurationAsync("glooko", "{}", null, null, CancellationToken.None);

        var fromA = Configurations(a);

        (await fromA.ListAsync(CancellationToken.None)).Select(c => c.ConnectorName).Should().Equal("dexcom");
        (await fromA.ListForTenantAsync(b, CancellationToken.None)).Should().ContainSingle()
            .Which.Should().Match<ConnectorConfigurationRecord>(c => c.ConnectorName == "glooko" && c.TenantId == b);
        (await fromA.FindAsync("glooko", CancellationToken.None)).Should().BeNull("RLS hides another tenant's row from the scope");
        (await Configurations(Guid.Empty).AnyAsync(CancellationToken.None)).Should().BeFalse("a scope that reads as no one sees no row");
    }

    [Fact]
    public async Task AConfigurationSavedWithItsSecretsReplacesBothAndKeepsTheEnabledFlag()
    {
        var configurations = Configurations(await SeedTenantAsync());
        var created = await configurations.SaveConfigurationWithSecretsAsync(
            "carelink", """{"username":"a"}""", null, """{"token":"a"}""", "first", CancellationToken.None);
        await configurations.SetActiveAsync("carelink", true, "first", CancellationToken.None);

        var replaced = await configurations.SaveConfigurationWithSecretsAsync(
            "carelink", """{"username":"b"}""", null, """{"token":"b"}""", "second", CancellationToken.None);
        var configurationOnly = await configurations.SaveConfigurationAsync(
            "carelink", """{"username":"c"}""", null, "third", CancellationToken.None);

        JsonNode.Parse(created.SecretsJson)!["token"]!.GetValue<string>().Should().Be("a");
        JsonNode.DeepEquals(JsonNode.Parse(replaced.ConfigurationJson), JsonNode.Parse("""{"username":"b","enabled":true}"""))
            .Should().BeTrue();
        JsonNode.Parse(replaced.SecretsJson)!["token"]!.GetValue<string>().Should().Be("b");
        JsonNode.Parse(configurationOnly.SecretsJson)!["token"]!.GetValue<string>().Should().Be("b");
    }

    [Fact]
    public async Task AnAccountNameLongerThanItsColumnIsCutInEveryWriteOfTheRow()
    {
        var tenant = await SeedTenantAsync();
        var configurations = Configurations(tenant);
        static string Name(char c) => new(c, 255);
        static string Cut(char c) => new(c, 200);

        (await configurations.SaveConfigurationAsync("glooko", "{}", null, Name('a'), CancellationToken.None))
            .ModifiedBy.Should().Be(Cut('a'), "this write creates the row");
        (await configurations.SaveConfigurationAsync("glooko", "{}", null, Name('b'), CancellationToken.None))
            .ModifiedBy.Should().Be(Cut('b'), "this write is raw SQL on the stored row");
        (await configurations.SetActiveAsync("glooko", false, Name('c'), CancellationToken.None))
            .ModifiedBy.Should().Be(Cut('c'));
        (await configurations.SaveSecretsAsync("glooko", "{}", Name('d'), CancellationToken.None))
            .ModifiedBy.Should().Be(Cut('d'));
    }

    [Fact]
    public async Task AnUnchangedSaveWritesOnlyTheRowThatWasRead()
    {
        var tenant = await SeedTenantAsync();
        var configurations = Configurations(tenant);
        Task<ConnectorConfigurationRecord?> Save(string json, DateTimeOffset? read) =>
            configurations.SaveConfigurationUnchangedAsync("glooko", json, null, "app", read, CancellationToken.None);

        (await Save("""{"a":1}""", null)).Should().NotBeNull("there is no row yet");
        (await Save("""{"a":2}""", null)).Should().BeNull("the row was made since");

        var read = (await configurations.FindAsync("glooko", CancellationToken.None))!.LastModified;
        await configurations.SaveSecretsAsync("glooko", """{"k":"v"}""", "owner", CancellationToken.None);
        (await Save("""{"a":3}""", read)).Should().BeNull("a secret was saved since");

        read = (await configurations.FindAsync("glooko", CancellationToken.None))!.LastModified;
        (await Save("""{"a":4}""", read))!.ConfigurationJson.Should().Contain("4");

        read = (await configurations.FindAsync("glooko", CancellationToken.None))!.LastModified;
        await configurations.DeleteAsync("glooko", CancellationToken.None);
        (await Save("""{"a":5}""", read)).Should().BeNull("the row was deleted since");
        (await configurations.ReplaceSecretsAsync("glooko", "{}", """{"k":"w"}""", "run", CancellationToken.None)).Should().BeFalse();
        (await configurations.FindAsync("glooko", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task TheVendorStateStatementsWriteOneKeyBesideTheOthersAndOnlyInTheScopesTenant()
    {
        var a = await SeedTenantAsync();
        var b = await SeedTenantAsync();
        await Configurations(a).SaveConfigurationAsync("glooko", "{}", null, null, CancellationToken.None);
        await Configurations(b).SaveConfigurationAsync("glooko", "{}", null, null, CancellationToken.None);
        var configurations = Configurations(a);

        (await configurations.SetVendorStateAsync("Glooko", "cgm", JsonNode.Parse("""{"LastGuid":"g1"}""")!, CancellationToken.None))
            .Should().BeTrue();
        await configurations.SetVendorStateAsync("glooko", "health", JsonValue.Create("h"), CancellationToken.None);
        await configurations.SetVendorStateAsync("glooko", "cgm", JsonNode.Parse("""{"LastGuid":"g2"}""")!, CancellationToken.None);

        (await configurations.GetVendorStateAsync("glooko", "cgm", CancellationToken.None))!["LastGuid"]!.GetValue<string>()
            .Should().Be("g2");
        (await configurations.GetVendorStateAsync("glooko", "health", CancellationToken.None))!.GetValue<string>().Should().Be("h");

        (await configurations.RemoveVendorStateAsync("glooko", "cgm", CancellationToken.None)).Should().BeTrue();

        JsonNode.Parse((await configurations.FindAsync("glooko", CancellationToken.None))!.VendorStateJson!)!
            .AsObject().Select(p => p.Key).Should().Equal("health");
        (await Configurations(b).FindAsync("glooko", CancellationToken.None))!.VendorStateJson.Should().BeNull();
        (await configurations.SetVendorStateAsync("libre", "cgm", JsonValue.Create(1), CancellationToken.None)).Should().BeFalse();
        (await configurations.RemoveVendorStateAsync("libre", "cgm", CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task AVendorStateWriteOverStoredStateThatIsNotAnObjectStartsAFreshObject()
    {
        var a = await SeedTenantAsync();
        await Configurations(a).SaveConfigurationAsync("glooko", "{}", null, null, CancellationToken.None);
        await using (var db = Context(a))
            await db.Database.ExecuteSqlAsync($"UPDATE connector_configurations SET sync_cursors = '[1]'::jsonb WHERE tenant_id = {a}");

        await Configurations(a).SetVendorStateAsync("glooko", "cgm", JsonValue.Create(7), CancellationToken.None);

        JsonNode.Parse((await Configurations(a).FindAsync("glooko", CancellationToken.None))!.VendorStateJson!)!
            .ToJsonString().Should().Be("""{"cgm":7}""");
    }

    [Fact]
    public async Task TheResumeStateStatementsKeepEachKeyLeaveNoMapWhenTheLastGoesAndStayInTheScopesTenant()
    {
        var a = await SeedTenantAsync();
        var b = await SeedTenantAsync();
        await Configurations(a).SaveConfigurationAsync("nightscout", "{}", null, null, CancellationToken.None);
        await Configurations(b).SaveConfigurationAsync("nightscout", "{}", null, null, CancellationToken.None);
        var configurations = Configurations(a);
        var glucose = new DateTime(2024, 6, 1, 12, 30, 15, 123, DateTimeKind.Utc);
        var treatments = new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc);

        (await SetMarkAsync(configurations, "nightscout", "Glucose", glucose))
            .Should().BeTrue();
        await SetMarkAsync(configurations, "nightscout", "Treatments", treatments);

        var read = await GetMarkAsync(configurations, "nightscout", "Glucose");
        read.Should().Be(glucose);
        read!.Value.Kind.Should().Be(DateTimeKind.Utc);

        await SetMarkAsync(configurations, "nightscout", "Glucose", null);
        (await GetMarkAsync(configurations, "nightscout", "Glucose")).Should().BeNull();
        (await GetMarkAsync(configurations, "nightscout", "Treatments")).Should().Be(treatments);

        await SetMarkAsync(configurations, "nightscout", "Treatments", null);
        (await configurations.FindAsync("nightscout", CancellationToken.None))!.ResumeStateJson.Should().BeNull();
        await SetMarkAsync(configurations, "Nightscout", "Glucose", glucose);
        (await Configurations(b).FindAsync("nightscout", CancellationToken.None))!.ResumeStateJson.Should().BeNull();
        (await SetMarkAsync(configurations, "dexcom", "Glucose", glucose))
            .Should().BeFalse();
    }

    [Fact]
    public async Task OneResumeStateStatementStoresAndRemovesSeveralKeysTogether()
    {
        var a = await SeedTenantAsync();
        await Configurations(a).SaveConfigurationAsync("nocturneremote", "{}", null, null, CancellationToken.None);
        var configurations = Configurations(a);
        var mark = new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var gapFrom = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var gapTo = new DateTime(2025, 2, 1, 0, 0, 0, DateTimeKind.Utc);

        await configurations.SetResumeStateAsync("nocturneremote",
            new Dictionary<string, DateTime?> { ["DeviceStatus"] = mark, ["DeviceStatus.GapFrom"] = gapFrom, ["DeviceStatus.GapTo"] = gapTo },
            CancellationToken.None);
        await configurations.SetResumeStateAsync("nocturneremote",
            new Dictionary<string, DateTime?> { ["DeviceStatus.GapFrom"] = null, ["DeviceStatus.GapTo"] = null },
            CancellationToken.None);

        (await configurations.GetResumeStateAsync("nocturneremote", CancellationToken.None))
            .Should().BeEquivalentTo(new Dictionary<string, DateTime> { ["DeviceStatus"] = mark });
    }

    [Fact]
    public async Task ClearingStateNullsTheSlotsNamedOnlyInTheScopesTenant()
    {
        var a = await SeedTenantAsync();
        var b = await SeedTenantAsync();
        foreach (var tenant in new[] { a, b })
        {
            await Configurations(tenant).SaveConfigurationAsync("glooko", "{}", null, null, CancellationToken.None);
            await Configurations(tenant).SetVendorStateAsync("glooko", "cgm", JsonValue.Create(1), CancellationToken.None);
            await SetMarkAsync(Configurations(tenant), "glooko", "full-walk", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        }

        (await Configurations(a).ClearStateAsync("glooko", ConnectorStateSlots.Resume, CancellationToken.None)).Should().BeTrue();

        var cleared = (await Configurations(a).FindAsync("glooko", CancellationToken.None))!;
        cleared.ResumeStateJson.Should().BeNull();
        cleared.VendorStateJson.Should().NotBeNull();
        (await Configurations(b).FindAsync("glooko", CancellationToken.None))!.ResumeStateJson.Should().NotBeNull();
        (await Configurations(a).ClearStateAsync("libre", ConnectorStateSlots.Resume, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task TheToggleWritesOnlyTheEnabledKeyStampsTheRowAndStaysInTheScopesTenant()
    {
        var a = await SeedTenantAsync();
        var b = await SeedTenantAsync();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 7, 1, 8, 0, 0, TimeSpan.Zero));
        var configurations = new ConnectorConfigurationRepository(new SuppliedContextFactory(() => Context(a)), time);
        await configurations.SaveConfigurationAsync(
            "glooko", """{"Enabled":true,"region":"eu","retries":3}""", null, "owner", CancellationToken.None);
        await configurations.SaveSecretsAsync("glooko", """{"password":"x"}""", "owner", CancellationToken.None);
        await Configurations(b).SaveConfigurationAsync("glooko", """{"enabled":true}""", null, "owner", CancellationToken.None);

        var toggled = await configurations.SetActiveAsync("Glooko", false, "rhys", CancellationToken.None);

        toggled.Should().Match<ConnectorConfigurationRecord>(c =>
            c.TenantId == a && c.ConnectorName == "glooko" && c.ModifiedBy == "rhys" && c.LastModified == time.GetUtcNow());
        var config = JsonNode.Parse(toggled.ConfigurationJson)!.AsObject();
        config.ToDictionary(p => p.Key, p => p.Value!.ToJsonString()).Should().BeEquivalentTo(
            new Dictionary<string, string> { ["enabled"] = "false", ["region"] = "\"eu\"", ["retries"] = "3" });
        JsonNode.Parse(toggled.SecretsJson)!["password"]!.GetValue<string>().Should().Be("x");
        JsonNode.Parse((await Configurations(b).FindAsync("glooko", CancellationToken.None))!.ConfigurationJson)!["enabled"]!
            .GetValue<bool>().Should().BeTrue();

        var unattributed = await configurations.SetActiveAsync("glooko", true, null, CancellationToken.None);

        unattributed.ModifiedBy.Should().BeNull();
        JsonNode.Parse(unattributed.ConfigurationJson)!["enabled"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task TheToggleCreatesTheRowWhenTheConnectorHasNone()
    {
        var a = await SeedTenantAsync();

        var created = await Configurations(a).SetActiveAsync("libre", true, "rhys", CancellationToken.None);

        created.Should().Match<ConnectorConfigurationRecord>(c =>
            c.TenantId == a && c.ConnectorName == "libre" && c.ModifiedBy == "rhys");
        JsonNode.Parse(created.ConfigurationJson)!.ToJsonString().Should().Be("""{"enabled":true}""");
        (await Configurations(a).FindAsync("libre", CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task AToggleBlockedByAConfigurationSaveKeepsTheSavedConfigurationAndSetsTheFlag()
    {
        var a = await SeedTenantAsync();
        await Configurations(a).SaveConfigurationAsync("glooko", """{"enabled":true,"region":"eu"}""", null, "owner", CancellationToken.None);

        await using var saver = new NpgsqlConnection(database.MigratorConnectionString);
        await saver.OpenAsync();
        await using var save = await saver.BeginTransactionAsync();
        await saver.PinTenantAsync(a, local: true);
        await using (var cmd = saver.CreateCommand())
        {
            cmd.Transaction = save;
            cmd.CommandText = """
                UPDATE connector_configurations SET configuration = '{"enabled":true,"region":"us"}'::jsonb
                WHERE tenant_id = @tenant::uuid AND connector_name = 'glooko'
                """;
            cmd.Parameters.Add(new NpgsqlParameter("@tenant", a.ToString()));
            await cmd.ExecuteNonQueryAsync();
        }

        var toggle = Task.Run(() => Configurations(a).SetActiveAsync("glooko", false, "rhys", CancellationToken.None));
        await PostgresLockWaits.UntilBlockedByAsync(database.MigratorConnectionString, saver.ProcessID, toggle);
        await save.CommitAsync();
        var toggled = await toggle;

        var config = JsonNode.Parse(toggled.ConfigurationJson)!.AsObject();
        config["region"]!.GetValue<string>().Should().Be("us");
        config["enabled"]!.GetValue<bool>().Should().BeFalse();
    }

    [Theory]
    [InlineData("""{"region":"us"}""")]
    [InlineData("""{"region":"us","enabled":true}""")]
    [InlineData("""{"region":"us","Enabled":true}""")]
    public async Task AConfigurationSaveAfterADisableKeepsTheConnectorDisabled(string saved)
    {
        var a = await SeedTenantAsync();
        var configurations = Configurations(a);
        await configurations.SaveConfigurationAsync("glooko", """{"enabled":true,"region":"eu"}""", null, "owner", CancellationToken.None);
        await configurations.SetActiveAsync("glooko", false, "rhys", CancellationToken.None);

        var record = await configurations.SaveConfigurationAsync("glooko", saved, null, "erik", CancellationToken.None);

        var config = JsonNode.Parse(record.ConfigurationJson)!.AsObject();
        config.ToDictionary(p => p.Key, p => p.Value!.ToJsonString()).Should().BeEquivalentTo(
            new Dictionary<string, string> { ["enabled"] = "false", ["region"] = "\"us\"" });
        record.ModifiedBy.Should().Be("erik");
        (await configurations.FindAsync("glooko", CancellationToken.None))!.ConfigurationJson.Should().Be(record.ConfigurationJson);
    }

    [Fact]
    public async Task AConfigurationSaveStoresTheEncryptedAddressesBesideTheConfigurationAndAnotherSaveReplacesThem()
    {
        var a = await SeedTenantAsync();
        var configurations = Configurations(a);
        await configurations.SaveConfigurationAsync(
            "nightscout", """{"url":"mine.example/…"}""", """{"url":"sealed-one"}""", "owner", CancellationToken.None);

        var record = await configurations.SaveConfigurationAsync(
            "nightscout", """{"url":"other.example/…"}""", """{"url":"sealed-two"}""", "owner", CancellationToken.None);

        JsonNode.Parse(record.EncryptedAddressesJson!)!["url"]!.GetValue<string>().Should().Be("sealed-two");
        var cleared = await configurations.SaveConfigurationAsync("nightscout", """{"maxCount":5}""", null, "owner", CancellationToken.None);
        cleared.EncryptedAddressesJson.Should().BeNull();
    }

    [Fact]
    public async Task SealingAddressesWritesOnlyTheRowAsItWasReadAndKeepsWhoModifiedIt()
    {
        var a = await SeedTenantAsync();
        var configurations = Configurations(a);
        var saved = await configurations.SaveConfigurationAsync(
            "nightscout", """{"enabled":true,"url":"https://mine.example/s3cr3t"}""", null, "owner", CancellationToken.None);

        (await configurations.SealAddressesAsync(
                "nightscout", """{"url":"https://other.example"}""", """{"url":"x"}""", """{"url":"y"}""", CancellationToken.None))
            .Should().BeFalse();
        (await configurations.SealAddressesAsync(
                "nightscout", saved.ConfigurationJson, """{"enabled":true,"url":"mine.example/…"}""", """{"url":"sealed"}""",
                CancellationToken.None))
            .Should().BeTrue();

        var row = await configurations.FindAsync("nightscout", CancellationToken.None);
        JsonNode.Parse(row!.ConfigurationJson)!["url"]!.GetValue<string>().Should().Be("mine.example/…");
        JsonNode.Parse(row.EncryptedAddressesJson!)!["url"]!.GetValue<string>().Should().Be("sealed");
        row.ModifiedBy.Should().Be("owner");
        row.LastModified.Should().Be(saved.LastModified);
    }

    [Fact]
    public async Task ReplacingSecretsWritesOnlyOverTheSecretsThatWereRead()
    {
        var a = await SeedTenantAsync();
        var b = await SeedTenantAsync();
        await Configurations(b).SaveSecretsAsync("carelink", """{"password":"old"}""", "owner", CancellationToken.None);
        var read = (await Configurations(a).SaveSecretsAsync("carelink", """{"password":"old"}""", "owner", CancellationToken.None)).SecretsJson;

        (await Configurations(a).ReplaceSecretsAsync(
            "CareLink", read, """{"refreshToken":"rotated","password":"old"}""", "sync", CancellationToken.None)).Should().BeTrue();
        var replaced = await Configurations(a).FindAsync("carelink", CancellationToken.None);
        JsonNode.Parse(replaced!.SecretsJson)!["refreshToken"]!.GetValue<string>().Should().Be("rotated");
        replaced.ModifiedBy.Should().Be("sync");

        await Configurations(a).SaveSecretsAsync("carelink", """{"password":"new"}""", "owner", CancellationToken.None);
        (await Configurations(a).ReplaceSecretsAsync(
            "carelink", replaced.SecretsJson, """{"refreshToken":"late","password":"old"}""", "sync", CancellationToken.None)).Should().BeFalse();
        var kept = await Configurations(a).FindAsync("carelink", CancellationToken.None);
        JsonNode.Parse(kept!.SecretsJson)!.ToJsonString().Should().Be("""{"password":"new"}""");
        kept.ModifiedBy.Should().Be("owner");

        await Configurations(a).DeleteAsync("carelink", CancellationToken.None);
        (await Configurations(a).ReplaceSecretsAsync("carelink", kept.SecretsJson, "{}", "sync", CancellationToken.None)).Should().BeFalse();
        (await Configurations(a).FindAsync("carelink", CancellationToken.None)).Should().BeNull();
        JsonNode.Parse((await Configurations(b).FindAsync("carelink", CancellationToken.None))!.SecretsJson)!.ToJsonString()
            .Should().Be("""{"password":"old"}""");
    }

    [Fact]
    public async Task AConfigurationSaveKeepsTheStoredFlagWhateverCaseItIsStoredIn()
    {
        var a = await SeedTenantAsync();
        await Configurations(a).SaveConfigurationAsync("glooko", """{"Enabled":false,"region":"eu"}""", null, "owner", CancellationToken.None);

        var record = await Configurations(a).SaveConfigurationAsync("glooko", """{"region":"us"}""", null, "erik", CancellationToken.None);

        JsonNode.Parse(record.ConfigurationJson)!.AsObject().ToDictionary(p => p.Key, p => p.Value!.ToJsonString())
            .Should().BeEquivalentTo(new Dictionary<string, string> { ["enabled"] = "false", ["region"] = "\"us\"" });
    }

    [Theory]
    [InlineData("enabled")]
    [InlineData("Enabled")]
    public async Task AConfigurationSaveOntoAStoredRowThatHasNoFlagTakesTheSavedFlag(string spelling)
    {
        var a = await SeedTenantAsync();
        await Configurations(a).SaveSecretsAsync("glooko", """{"password":"x"}""", "owner", CancellationToken.None);

        var record = await Configurations(a).SaveConfigurationAsync(
            "glooko", $$"""{"{{spelling}}":false,"region":"us"}""", null, "erik", CancellationToken.None);

        JsonNode.Parse(record.ConfigurationJson)!.AsObject().ToDictionary(p => p.Key, p => p.Value!.ToJsonString())
            .Should().BeEquivalentTo(new Dictionary<string, string> { ["enabled"] = "false", ["region"] = "\"us\"" });
        JsonNode.Parse(record.SecretsJson)!["password"]!.GetValue<string>().Should().Be("x");
    }

    [Fact]
    public async Task AConfigurationSaveOntoAStoredRowThatHasNoFlagLeavesItWithNoneWhenTheSavedHasNone()
    {
        var a = await SeedTenantAsync();
        await Configurations(a).SaveSecretsAsync("glooko", """{"password":"x"}""", "owner", CancellationToken.None);

        var record = await Configurations(a).SaveConfigurationAsync("glooko", """{"region":"us"}""", null, "erik", CancellationToken.None);

        JsonNode.Parse(record.ConfigurationJson)!.AsObject().Select(p => p.Key).Should().Equal("region");
    }

    [Fact]
    public async Task TheFirstConfigurationSaveStoresTheFlagItCarriesSpelledEnabled()
    {
        var a = await SeedTenantAsync();

        var record = await Configurations(a).SaveConfigurationAsync("glooko", """{"Enabled":false,"region":"us"}""", null, "erik", CancellationToken.None);

        JsonNode.Parse(record.ConfigurationJson)!.AsObject().ToDictionary(p => p.Key, p => p.Value!.ToJsonString())
            .Should().BeEquivalentTo(new Dictionary<string, string> { ["enabled"] = "false", ["region"] = "\"us\"" });
    }

    [Fact]
    public async Task AConfigurationSaveBlockedByAToggleKeepsTheToggledFlagAndSavesTheConfiguration()
    {
        var a = await SeedTenantAsync();
        await Configurations(a).SaveConfigurationAsync("glooko", """{"enabled":true,"region":"eu"}""", null, "owner", CancellationToken.None);

        await using var toggler = new NpgsqlConnection(database.MigratorConnectionString);
        await toggler.OpenAsync();
        await using var toggle = await toggler.BeginTransactionAsync();
        await toggler.PinTenantAsync(a, local: true);
        await using (var cmd = toggler.CreateCommand())
        {
            cmd.Transaction = toggle;
            cmd.CommandText = """
                UPDATE connector_configurations SET configuration = '{"enabled":false,"region":"eu"}'::jsonb
                WHERE tenant_id = @tenant::uuid AND connector_name = 'glooko'
                """;
            cmd.Parameters.Add(new NpgsqlParameter("@tenant", a.ToString()));
            await cmd.ExecuteNonQueryAsync();
        }

        var save = Task.Run(() => Configurations(a).SaveConfigurationAsync(
            "glooko", """{"enabled":true,"region":"us"}""", null, "erik", CancellationToken.None));
        await PostgresLockWaits.UntilBlockedByAsync(database.MigratorConnectionString, toggler.ProcessID, save);
        await toggle.CommitAsync();
        var saved = await save;

        var config = JsonNode.Parse(saved.ConfigurationJson)!.AsObject();
        config["region"]!.GetValue<string>().Should().Be("us");
        config["enabled"]!.GetValue<bool>().Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACallerWhoLeavesOnceTheWriteIsCommittedStillGetsTheRecord(bool toggles)
    {
        var tenant = await SeedTenantAsync();
        await Configurations(tenant).SaveConfigurationAsync("glooko", """{"enabled":true}""", null, null, CancellationToken.None);
        using var request = new CancellationTokenSource();
        var configurations = new ConnectorConfigurationRepository(
            new SuppliedContextFactory(() => TestContexts.Context(
                database.AppConnectionString, tenant, interceptors: [new CancelAfterWrite(request)])),
            TimeProvider.System);

        var written = toggles
            ? await configurations.SetActiveAsync("glooko", false, "owner", request.Token)
            : await configurations.SaveConfigurationAsync("glooko", """{"region":"eu"}""", null, "owner", request.Token);

        request.IsCancellationRequested.Should().BeTrue();
        written.ModifiedBy.Should().Be("owner");
    }

    private sealed class CancelAfterWrite(CancellationTokenSource request) : DbCommandInterceptor
    {
        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (BeforeStatement.UpdateOf("connector_configurations")(command))
                request.Cancel();
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task AResetJobIsStoredWithItsLedgerRequest_AndAdvancedOnAPlatformContext()
    {
        var tenant = await SeedTenantAsync();
        var jobs = new ConnectorResetJobRepository(new SuppliedContextFactory(() => Context(tenant)));
        var job = new ConnectorResetJobRecord(
            Guid.NewGuid(), tenant, "home", "Pending", DateTime.UtcNow.Date, null, null, null, 1, 0, "[]", "{}");

        await jobs.StartAsync(job, "a-reset-job", CancellationToken.None);

        await using (var db = Context(tenant))
        {
            (await db.JobLedger.SingleAsync(j => j.Job == "a-reset-job" && j.TenantId == tenant))
                .NextDueAt.Should().NotBeNull("the row and the request for its run commit together");
        }

        (await jobs.OldestLiveAsync(tenant, CancellationToken.None)).Should().Be(job);
        var done = job with { State = "Completed", CompletedConnectors = 1, ConnectorsJson = "[1]" };
        (await jobs.AdvanceAsync(done, CancellationToken.None)).Should().BeTrue();
        (await jobs.EndAsync(job.Id, ConnectorResetJobState.Cancelled, null, DateTime.UtcNow, CancellationToken.None))
            .Should().BeFalse("it has ended");

        (await jobs.FindAsync(job.Id, CancellationToken.None)).Should().Be(done with { Revision = 1 });
    }

    private static Task<bool> SetMarkAsync(ConnectorConfigurationRepository configurations, string connector, string key, DateTime? mark) =>
        configurations.SetResumeStateAsync(connector, new Dictionary<string, DateTime?> { [key] = mark }, CancellationToken.None);

    private static async Task<DateTime?> GetMarkAsync(ConnectorConfigurationRepository configurations, string connector, string key) =>
        (await configurations.GetResumeStateAsync(connector, CancellationToken.None)).TryGetValue(key, out var mark) ? mark : null;
}
