using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// A v3 settings delete on PostgreSQL under the runtime role and Row Level Security, through
/// <see cref="SettingsRepository"/> and <see cref="TombstoneStore"/> as the v3 DELETE runs them: the
/// row is kept as deleted, a repeat delete moves its history stamp, and a permanent delete erases it
/// and its audit payloads without a re-creation block, so AAPS can write the identifier again.
/// </summary>
[Trait("Category", "Integration")]
public class SettingsTombstonePostgresTests(SettingsTombstonePostgresTests.Database database)
    : IClassFixture<SettingsTombstonePostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("settings_tombstones");

    private const string PairingKey = "aaps_clientcontrol_key_c1";

    private static readonly IAuditContext User = new TestAuditActor { SubjectName = "tester" };

    private static readonly IServiceProvider NoCommitMargin = new ServiceCollection()
        .AddSingleton(new HistoryCommitMargin(TimeSpan.Zero))
        .BuildServiceProvider();

    private NocturneDbContext Context(Guid tenant)
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>();
        options.UseTenantInterceptor(database.AppConnectionString, [new MutationAuditInterceptor()])
            .UseApplicationServiceProvider(NoCommitMargin);
        return new NocturneDbContext(options.Options) { TenantId = tenant }.AttributedTo(User);
    }

    private SettingsRepository Settings(Guid tenant) => new(new SuppliedContextFactory(() => Context(tenant)));

    private TombstoneStore Store(Guid tenant) => new(new SuppliedContextFactory(() => Context(tenant)));

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant);
        return tenant;
    }

    private static Settings Secret(string secret) => new()
    {
        App = "AAPS",
        Value = secret,
        SrvModified = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
    };

    private Task<bool> DeleteAsync(Guid tenant, bool permanent)
    {
        var settings = Settings(tenant);
        return Store(tenant).DeleteAsync(
            V3Collection.Settings,
            permanent,
            ct => settings.DeleteSettingsAsync(PairingKey, ct),
            ct => settings.GetSettingsTombstonesAsync(PairingKey, ct),
            CancellationToken.None);
    }

    [Fact]
    public async Task ADelete_KeepsTheRowAsTheUsersDelete()
    {
        var tenant = await SeedTenantAsync();
        await Settings(tenant).PutSettingsAsync(PairingKey, Secret("s1"));

        (await DeleteAsync(tenant, permanent: false)).Should().BeTrue();

        await using var db = Context(tenant);
        var row = await db.Settings.IncludingDeleted()
            .Select(s => new { s.DeletedAt, s.Value, ByUser = EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty) })
            .SingleAsync();
        row.DeletedAt.Should().NotBeNull();
        row.ByUser.Should().BeTrue();
        row.Value.Should().Be("\"s1\"");
        (await Settings(tenant).GetSettingsByIdAsync(PairingKey)).Should().BeNull();
        (await Settings(tenant).GetSettingsTombstonesAsync(PairingKey)).Should().ContainSingle();
    }

    [Fact]
    public async Task ARepeatDelete_MovesTheStampSoTheHistorySendsItAgain()
    {
        var tenant = await SeedTenantAsync();
        await Settings(tenant).PutSettingsAsync(PairingKey, Secret("s1"));
        await DeleteAsync(tenant, permanent: false);
        var first = await Settings(tenant).GetSettingsModifiedSinceAsync(0, 100);
        var cursor = first.CursorMills!.Value;
        first.Records.Should().ContainSingle().Which.IsValid.Should().BeFalse();

        (await DeleteAsync(tenant, permanent: false)).Should().BeTrue();

        var again = await Settings(tenant).GetSettingsModifiedSinceAsync(cursor, 100);
        var deleted = again.Records.Should().ContainSingle().Subject;
        deleted.IsValid.Should().BeFalse();
        deleted.Value!.ToString().Should().Be("s1", "the history sends the deleted document whole");
        deleted.SrvModified.Should().Be(again.CursorMills).And.BeGreaterThan(cursor);
    }

    [Fact]
    public async Task APutOfADeletedSetting_IsRefusedAndLeavesIt()
    {
        var tenant = await SeedTenantAsync();
        await Settings(tenant).PutSettingsAsync(PairingKey, Secret("s1"));
        await DeleteAsync(tenant, permanent: false);

        (await Settings(tenant).PutSettingsAsync(PairingKey, Secret("s2"))).Should().Be(SettingsPutOutcome.Deleted);

        await using var db = Context(tenant);
        (await db.Settings.IncludingDeleted().SingleAsync()).Value.Should().Be("\"s1\"");
    }

    [Fact]
    public async Task APermanentDelete_ErasesTheSettingAndItsAuditPayloads_AndLeavesNoBlock()
    {
        var tenant = await SeedTenantAsync();
        await Settings(tenant).PutSettingsAsync(PairingKey, Secret("s1"));
        (await Settings(tenant).PutSettingsAsync(PairingKey, Secret("s2"))).Should().Be(SettingsPutOutcome.Replaced);
        Guid id;
        await using (var seeded = Context(tenant))
            id = (await seeded.Settings.SingleAsync()).Id;

        (await DeleteAsync(tenant, permanent: true)).Should().BeTrue();

        await using var db = Context(tenant);
        (await db.Settings.IncludingDeleted().AnyAsync()).Should().BeFalse();
        var audit = await db.MutationAuditLog.Where(a => a.EntityId == id)
            .Select(a => new { a.Action, a.ChangesJson }).ToListAsync();
        audit.Select(a => a.Action).Should().BeEquivalentTo(["create", "update", "delete", TombstoneStore.PermanentDeleteAction]);
        audit.Should().OnlyContain(a => a.ChangesJson == null);
        (await db.RecreationBlocks.AnyAsync()).Should().BeFalse();
        (await DeleteAsync(tenant, permanent: false)).Should().BeFalse("an erased setting is no longer stored");
    }

    [Fact]
    public async Task AapsPairing_PutsTheSameIdentifierAgainAfterAPermanentDelete()
    {
        var tenant = await SeedTenantAsync();
        (await Settings(tenant).PutSettingsAsync(PairingKey, Secret("s1"))).Should().Be(SettingsPutOutcome.Inserted);
        await DeleteAsync(tenant, permanent: true);

        (await Settings(tenant).PutSettingsAsync(PairingKey, Secret("s2"))).Should().Be(SettingsPutOutcome.Inserted);

        (await Settings(tenant).GetSettingsByIdAsync(PairingKey))!.Value!.ToString().Should().Be("s2");
    }
}
