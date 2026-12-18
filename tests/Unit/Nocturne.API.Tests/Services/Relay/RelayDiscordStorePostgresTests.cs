using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Relay;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// The stored Discord side of the relay registration and the link proofs: the hello is kept beside
/// the registration and goes with it when another instance connects, and a proof lives until it
/// expires or is dropped.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RelayDiscordStorePostgresTests(RelayDiscordStorePostgresTests.Database database)
    : IClassFixture<RelayDiscordStorePostgresTests.Database>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _time = new(Now);
    private ServiceProvider _provider = null!;

    public sealed class Database : IAsyncLifetime
    {
        public TestDatabase Value { get; private set; } = null!;

        public async Task InitializeAsync() => Value = await SharedPostgres.CreateMigratedDatabaseAsync("relay_discord");

        public Task DisposeAsync() => Task.CompletedTask;
    }

    private IRelayDiscordStore Store => _provider.GetRequiredService<IRelayDiscordStore>();

    private IRelayRegistrationStore Registrations => _provider.GetRequiredService<IRelayRegistrationStore>();

    public async Task InitializeAsync()
    {
        await using (var connection = new NpgsqlConnection(database.Value.SuperuserConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("TRUNCATE relay_registration; TRUNCATE relay_link_proofs; DELETE FROM chat_identity_directory;", connection);
            await command.ExecuteNonQueryAsync();
        }

        _provider = TestContexts.BuildProvider(database.Value.AppConnectionString, configure: services =>
        {
            services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            services.AddSingleton<TimeProvider>(_time);
            services.AddSingleton<IRelayRegistrationStore, RelayRegistrationStore>();
            services.AddSingleton<IRelayDiscordStore, RelayDiscordStore>();
        });
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task WithoutARegistrationThereIsNoDiscord()
    {
        await Store.SaveHelloAsync(new RelayDiscordHello("1100000000000000001", "K7Q2.M9XD", []), CancellationToken.None);

        (await Store.ReadAsync(CancellationToken.None)).Should().Be(RelayDiscordRecord.None);
    }

    [Fact]
    public async Task TheHelloIsKeptAndAHelloWithoutDiscordWithdrawsItKeepingTheApplication()
    {
        await ConnectAsync("device-1", "inst-1");

        await Store.SaveHelloAsync(new RelayDiscordHello("1100000000000000001", "K7Q2.M9XD", ["1"]), CancellationToken.None);
        (await Store.ReadAsync(CancellationToken.None)).Should().Be(new RelayDiscordRecord("1100000000000000001", "K7Q2.M9XD"));

        await Store.SaveHelloAsync(null, CancellationToken.None);
        var withdrawn = await Store.ReadAsync(CancellationToken.None);
        withdrawn.Should().Be(new RelayDiscordRecord("1100000000000000001", null));
        withdrawn.Withdrawn.Should().BeTrue();
        withdrawn.Offered.Should().BeFalse();
        (await Registrations.ReadSummaryAsync(CancellationToken.None)).DiscordWithdrawn.Should().BeTrue();

        await Store.SaveHelloAsync(new RelayDiscordHello("1100000000000000001", "K7Q2.M9XD", []), CancellationToken.None);
        (await Store.ReadAsync(CancellationToken.None)).Offered.Should().BeTrue();
        (await Registrations.ReadSummaryAsync(CancellationToken.None)).DiscordWithdrawn.Should().BeFalse();
    }

    [Fact]
    public async Task AHelloWithoutDiscordWithdrawsNothingTheRelayNeverOffered()
    {
        await ConnectAsync("device-1", "inst-1");

        await Store.SaveHelloAsync(null, CancellationToken.None);

        (await Store.ReadAsync(CancellationToken.None)).Should().Be(RelayDiscordRecord.None);
        (await Registrations.ReadSummaryAsync(CancellationToken.None)).DiscordWithdrawn.Should().BeFalse();
    }

    [Fact]
    public async Task AReconnectOfTheSameInstanceKeepsTheHelloAndAnotherInstanceClearsIt()
    {
        await ConnectAsync("device-1", "inst-1");
        await Store.SaveHelloAsync(new RelayDiscordHello("1100000000000000001", "K7Q2.M9XD", []), CancellationToken.None);

        await ConnectAsync("device-2", "inst-1");
        (await Store.ReadAsync(CancellationToken.None)).ConnectCode.Should().Be("K7Q2.M9XD");

        await ConnectAsync("device-3", "inst-2");
        (await Store.ReadAsync(CancellationToken.None)).Should().Be(RelayDiscordRecord.None);
    }

    [Fact]
    public async Task AProofReplacesTheOneHeldForItsUserAndLivesUntilItExpires()
    {
        await Store.SaveProofAsync(new RelayLinkProof("1", "first", Now.AddMinutes(14)), CancellationToken.None);
        await Store.SaveProofAsync(new RelayLinkProof("1", "second", Now.AddMinutes(14)), CancellationToken.None);
        await Store.SaveProofAsync(new RelayLinkProof("2", "other", Now.AddMinutes(5)), CancellationToken.None);

        (await Store.ReadProofsAsync(Now, CancellationToken.None)).Select(p => (p.UserId, p.Proof))
            .Should().BeEquivalentTo([("1", "second"), ("2", "other")]);

        (await Store.ReadProofsAsync(Now.AddMinutes(5), CancellationToken.None)).Select(p => p.UserId).Should().Equal("1");

        await Store.DeleteProofAsync("1", CancellationToken.None);
        (await Store.ReadProofsAsync(Now, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task ProofsForOnePersonSavedAtOnceAllLand()
    {
        var saves = Enumerable.Range(0, 8)
            .Select(i => Store.SaveProofAsync(new RelayLinkProof("123456789012345678", $"proof-{i}", Now.AddMinutes(10)), CancellationToken.None));

        await Task.WhenAll(saves);

        (await Store.ReadProofsAsync(Now, CancellationToken.None)).Should().ContainSingle()
            .Which.Proof.Should().StartWith("proof-");
    }

    [Fact]
    public async Task NoDiscordUserIsLinkedOnAnEmptyInstance() =>
        (await Store.LinkedUsersAsync(CancellationToken.None)).Should().BeEmpty();

    [Fact]
    public async Task TheLinkedDiscordAccountsAreReadForTheInstanceAndForOneMemberOfATenant()
    {
        var home = Guid.NewGuid();
        var away = Guid.NewGuid();
        var dana = Guid.CreateVersion7();
        var eli = Guid.CreateVersion7();
        await NpgsqlTestCommands.SeedTenantAsync(database.Value.SuperuserConnectionString, home, $"home-{home:N}");
        await NpgsqlTestCommands.SeedTenantAsync(database.Value.SuperuserConnectionString, away, $"away-{away:N}");
        await using (var db = TestContexts.Context(database.Value.AppConnectionString))
        {
            db.Subjects.AddRange(new SubjectEntity { Id = dana, Name = "dana" }, new SubjectEntity { Id = eli, Name = "eli" });
            db.ChatIdentityDirectory.AddRange(
                Link("discord", "111", home, dana, "home"),
                Link("discord", "222", away, dana, "away"),
                Link("discord", "333", home, eli, "home"),
                Link("discord", "111", away, eli, "away"),
                Link("telegram", "444", home, dana, "home"));
            await db.SaveChangesAsync();
        }

        (await Store.LinkedUsersAsync(CancellationToken.None)).Should().BeEquivalentTo(["111", "222", "333"]);
        (await Store.LinkedUsersOfAsync(home, dana, CancellationToken.None)).Should().BeEquivalentTo(["111"]);
        (await Store.LinkedUsersOfAsync(away, dana, CancellationToken.None)).Should().BeEquivalentTo(["222"]);
        (await Store.LinkedUsersOfAsync(away, eli, CancellationToken.None)).Should().BeEquivalentTo(["111"]);
    }

    private static ChatIdentityDirectoryEntry Link(string platform, string user, Guid tenant, Guid member, string label) => new()
    {
        Id = Guid.CreateVersion7(),
        Platform = platform,
        PlatformUserId = user,
        TenantId = tenant,
        NocturneUserId = member,
        Label = label,
        DisplayName = label,
    };

    private async Task ConnectAsync(string deviceCode, string instanceId)
    {
        await Registrations.BeginConnectAsync(new RelayPendingConnectState(
            RelayKey.Generate(), deviceCode, "WDJB-MJHT", "https://relay.test/device", null, Now.AddMinutes(15), 5, Now, null), CancellationToken.None);
        await Registrations.CompleteConnectAsync(deviceCode, instanceId, "token-1", Now, CancellationToken.None);
    }
}
