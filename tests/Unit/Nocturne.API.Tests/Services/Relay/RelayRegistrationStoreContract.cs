using System.Buffers.Text;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Relay;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// The rules every <see cref="IRelayRegistrationStore"/> keeps: a completed connect swaps in the
/// pending key, a write for a key swapped since changes nothing, and one holder at a time has the
/// socket lease. The stored one and <see cref="InMemoryRelayRegistrationStore"/> both run it.
/// </summary>
public abstract class RelayRegistrationStoreContract
{
    protected static readonly DateTimeOffset Now = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);

    protected abstract IRelayRegistrationStore Store { get; }

    private static RelayPendingConnectState Pending(string deviceCode, RelayKey? key = null) => new(
        key ?? RelayKey.Generate(), deviceCode, "WDJB-MJHT", "https://relay.test/device",
        "https://relay.test/device?user_code=WDJB-MJHT", Now.AddMinutes(15), 5, Now.AddSeconds(5), null);

    private static RelayEntitlement Entitlement(string instanceId, RelayKey key, string token = "token-2") => new(
        token, instanceId, key.Thumbprint, RelayEntitlementState.Active, null, null, [], Now, Now.AddHours(6));

    /// <summary>A token whose <c>iat</c> the store can read; its signature is not checked there.</summary>
    private static RelayEntitlement IssuedAt(string instanceId, RelayKey key, DateTimeOffset issuedAt)
    {
        static string Part(string json) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json));
        var token = $$"""{{Part($$"""{"alg":"ES256","typ":"{{RelayProtocol.EntitlementType}}","kid":"k"}""")}}.{{Part($$"""{"sub":"{{instanceId}}","iat":{{issuedAt.ToUnixTimeSeconds()}}}""")}}.AA""";
        return new RelayEntitlement(
            token, instanceId, key.Thumbprint, RelayEntitlementState.Active, null, null, [], issuedAt, issuedAt.AddHours(6));
    }

    private async Task<RelayKey> ConnectedAsync(string instanceId = "inst-1")
    {
        var key = RelayKey.Generate();
        await Store.BeginConnectAsync(Pending("device-1", key), CancellationToken.None);
        (await Store.CompleteConnectAsync("device-1", instanceId, "token-1", Now, CancellationToken.None)).Should().BeTrue();
        return key;
    }

    [Fact]
    public async Task NothingIsStoredAtFirst()
    {
        (await Store.ReadAsync(CancellationToken.None)).Should().Be(RelayRegistration.None);
        (await Store.TryHoldSocketAsync(Guid.NewGuid(), Now, Now.AddMinutes(1), CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task AConnectWaitsWithItsOwnKeyAndCompletesOnlyForItsCode()
    {
        var key = RelayKey.Generate();
        await Store.BeginConnectAsync(Pending("device-1", key), CancellationToken.None);

        var waiting = await Store.ReadAsync(CancellationToken.None);
        waiting.IsConnected.Should().BeFalse();
        waiting.Pending!.Key.Thumbprint.Should().Be(key.Thumbprint);
        waiting.Pending.ReplacesInstanceId.Should().BeNull();

        (await Store.CompleteConnectAsync("device-other", "inst-1", "token-1", Now, CancellationToken.None)).Should().BeFalse();
        (await Store.ReadAsync(CancellationToken.None)).Pending.Should().NotBeNull();

        (await Store.CompleteConnectAsync("device-1", "inst-1", "token-1", Now, CancellationToken.None)).Should().BeTrue();
        var connected = await Store.ReadAsync(CancellationToken.None);
        connected.IsConnected.Should().BeTrue();
        connected.InstanceId.Should().Be("inst-1");
        connected.Key!.Thumbprint.Should().Be(key.Thumbprint);
        connected.Key.Pkcs8PrivateKey.Should().Equal(key.Pkcs8PrivateKey);
        connected.ConnectedAt.Should().Be(Now);
        connected.EntitlementToken.Should().Be("token-1");
        connected.EntitlementFetchedAt.Should().Be(Now);
        connected.Pending.Should().BeNull();
    }

    [Fact]
    public async Task AReconnectKeepsTheOldKeyUntilItIsApproved()
    {
        var old = await ConnectedAsync();
        var next = RelayKey.Generate();

        await Store.BeginConnectAsync(Pending("device-2", next), CancellationToken.None);
        var waiting = await Store.ReadAsync(CancellationToken.None);
        waiting.Key!.Thumbprint.Should().Be(old.Thumbprint);
        waiting.Pending!.ReplacesInstanceId.Should().Be("inst-1");

        await Store.CompleteConnectAsync("device-2", "inst-1", "token-3", Now.AddMinutes(1), CancellationToken.None);
        (await Store.ReadAsync(CancellationToken.None)).Key!.Thumbprint.Should().Be(next.Thumbprint);
    }

    [Fact]
    public async Task AnEndedConnectRecordsWhyAndKeepsTheKeyInUse()
    {
        var key = await ConnectedAsync();
        await Store.BeginConnectAsync(Pending("device-2"), CancellationToken.None);

        await Store.EndConnectAsync("device-other", RelayProblem.AccessDenied, CancellationToken.None);
        (await Store.ReadAsync(CancellationToken.None)).Pending.Should().NotBeNull();

        await Store.EndConnectAsync("device-2", RelayProblem.AccessDenied, CancellationToken.None);
        var registration = await Store.ReadAsync(CancellationToken.None);
        registration.Pending.Should().BeNull();
        registration.Problem.Should().Be(RelayProblem.AccessDenied);
        registration.Key!.Thumbprint.Should().Be(key.Thumbprint);
    }

    [Fact]
    public async Task APollIsRescheduledOnlyForItsCode()
    {
        await Store.BeginConnectAsync(Pending("device-1"), CancellationToken.None);

        await Store.ReschedulePollAsync("device-other", 30, Now.AddMinutes(9), CancellationToken.None);
        await Store.ReschedulePollAsync("device-1", 10, Now.AddSeconds(10), CancellationToken.None);

        var pending = (await Store.ReadAsync(CancellationToken.None)).Pending!;
        pending.IntervalSeconds.Should().Be(10);
        pending.NextPollAt.Should().Be(Now.AddSeconds(10));
    }

    [Fact]
    public async Task ATokenIsStoredOnlyForTheKeyAndInstanceInUse()
    {
        var key = await ConnectedAsync();

        await Store.SaveEntitlementAsync(RelayKey.Generate().Thumbprint, Entitlement("inst-1", key), Now.AddHours(1), CancellationToken.None);
        await Store.SaveEntitlementAsync(key.Thumbprint, Entitlement("inst-other", key), Now.AddHours(1), CancellationToken.None);
        (await Store.ReadAsync(CancellationToken.None)).EntitlementToken.Should().Be("token-1");

        await Store.SaveEntitlementAsync(key.Thumbprint, Entitlement("inst-1", key), Now.AddHours(1), CancellationToken.None);
        var registration = await Store.ReadAsync(CancellationToken.None);
        registration.EntitlementToken.Should().Be("token-2");
        registration.EntitlementFetchedAt.Should().Be(Now.AddHours(1));
    }

    [Fact]
    public async Task ATokenIssuedBeforeTheStoredOneIsNotStored()
    {
        var key = await ConnectedAsync();
        var later = IssuedAt("inst-1", key, Now.AddHours(2));
        var earlier = IssuedAt("inst-1", key, Now.AddHours(1));

        (await Store.SaveEntitlementAsync(key.Thumbprint, later, Now.AddHours(2), CancellationToken.None)).Should().BeTrue();
        (await Store.SaveEntitlementAsync(key.Thumbprint, earlier, Now.AddHours(3), CancellationToken.None)).Should().BeFalse();

        var registration = await Store.ReadAsync(CancellationToken.None);
        registration.EntitlementToken.Should().Be(later.Token);
        registration.EntitlementFetchedAt.Should().Be(Now.AddHours(2));
    }

    [Fact]
    public async Task AConnectApprovedWithATokenNotYetCheckedLeavesItToBeFetched()
    {
        var key = RelayKey.Generate();
        await Store.BeginConnectAsync(Pending("device-1", key), CancellationToken.None);

        (await Store.CompleteConnectAsync("device-1", "inst-1", null, Now, CancellationToken.None)).Should().BeTrue();

        var registration = await Store.ReadAsync(CancellationToken.None);
        registration.IsConnected.Should().BeTrue();
        registration.Key!.Thumbprint.Should().Be(key.Thumbprint);
        registration.EntitlementToken.Should().BeNull();
        registration.EntitlementFetchedAt.Should().BeNull();
    }

    [Fact]
    public async Task TheSummaryNamesTheInstanceKeyAndToken()
    {
        (await Store.ReadSummaryAsync(CancellationToken.None)).IsConnected.Should().BeFalse();
        var key = await ConnectedAsync();

        var summary = await Store.ReadSummaryAsync(CancellationToken.None);

        summary.IsConnected.Should().BeTrue();
        summary.InstanceId.Should().Be("inst-1");
        summary.KeyThumbprint.Should().Be(key.Thumbprint);
        summary.EntitlementToken.Should().Be("token-1");
        summary.EntitlementFetchedAt.Should().Be(Now);
    }

    [Fact]
    public async Task OnlyTheKeyInUseIsMarkedRefusedAndAFreshConnectKeepsTheMark()
    {
        var key = await ConnectedAsync();

        await Store.MarkKeyRefusedAsync(RelayKey.Generate().Thumbprint, CancellationToken.None);
        (await Store.ReadAsync(CancellationToken.None)).Problem.Should().BeNull();

        await Store.MarkKeyRefusedAsync(key.Thumbprint, CancellationToken.None);
        (await Store.ReadAsync(CancellationToken.None)).Problem.Should().Be(RelayProblem.KeyRefused);

        await Store.BeginConnectAsync(Pending("device-2"), CancellationToken.None);
        (await Store.ReadAsync(CancellationToken.None)).Problem.Should().Be(RelayProblem.KeyRefused);

        await Store.CompleteConnectAsync("device-2", "inst-2", "token-9", Now, CancellationToken.None);
        (await Store.ReadAsync(CancellationToken.None)).Problem.Should().BeNull();
    }

    [Fact]
    public async Task OneHolderAtATimeHasTheSocketUntilItsLeaseRunsOut()
    {
        await ConnectedAsync();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        (await Store.TryHoldSocketAsync(first, Now, Now.AddMinutes(1), CancellationToken.None)).Should().BeTrue();
        (await Store.TryHoldSocketAsync(second, Now.AddSeconds(30), Now.AddSeconds(90), CancellationToken.None)).Should().BeFalse();
        (await Store.TryHoldSocketAsync(first, Now.AddSeconds(30), Now.AddSeconds(90), CancellationToken.None)).Should().BeTrue();
        (await Store.TryHoldSocketAsync(second, Now.AddSeconds(91), Now.AddSeconds(151), CancellationToken.None)).Should().BeTrue();

        await Store.ReleaseSocketAsync(first, CancellationToken.None);
        (await Store.TryHoldSocketAsync(first, Now.AddSeconds(92), Now.AddSeconds(152), CancellationToken.None)).Should().BeFalse();

        await Store.ReleaseSocketAsync(second, CancellationToken.None);
        (await Store.TryHoldSocketAsync(first, Now.AddSeconds(93), Now.AddSeconds(153), CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task DeletingForgetsEverything()
    {
        await ConnectedAsync();
        await Store.TryHoldSocketAsync(Guid.NewGuid(), Now, Now.AddMinutes(1), CancellationToken.None);

        await Store.DeleteAsync(CancellationToken.None);

        (await Store.ReadAsync(CancellationToken.None)).Should().Be(RelayRegistration.None);
        (await Store.TryHoldSocketAsync(Guid.NewGuid(), Now, Now.AddMinutes(1), CancellationToken.None)).Should().BeFalse();
    }
}

[Trait("Category", "Unit")]
public sealed class InMemoryRelayRegistrationStoreTests : RelayRegistrationStoreContract
{
    protected override IRelayRegistrationStore Store { get; } = new InMemoryRelayRegistrationStore();
}

/// <summary>The stored registration keeps the contract, and keeps its private keys protected at rest.</summary>
[Trait("Category", "Integration")]
public sealed class RelayRegistrationStorePostgresTests(RelayRegistrationStorePostgresTests.Database database)
    : RelayRegistrationStoreContract, IClassFixture<RelayRegistrationStorePostgresTests.Database>, IAsyncLifetime
{
    private ServiceProvider _provider = null!;

    public sealed class Database : IAsyncLifetime
    {
        public TestDatabase Value { get; private set; } = null!;

        public async Task InitializeAsync() => Value = await SharedPostgres.CreateMigratedDatabaseAsync("relay_registration");

        public Task DisposeAsync() => Task.CompletedTask;
    }

    protected override IRelayRegistrationStore Store => _provider.GetRequiredService<IRelayRegistrationStore>();

    public async Task InitializeAsync()
    {
        await ExecuteAsync("TRUNCATE relay_registration;");
        _provider = TestContexts.BuildProvider(database.Value.AppConnectionString, configure: services =>
        {
            services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            services.AddSingleton<IRelayRegistrationStore, RelayRegistrationStore>();
        });
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task ThePrivateKeysAreProtectedAtRest()
    {
        var key = RelayKey.Generate();
        var next = RelayKey.Generate();
        await Store.BeginConnectAsync(new RelayPendingConnectState(
            key, "device-1", "WDJB-MJHT", "https://relay.test/device", null, Now.AddMinutes(15), 5, Now, null), CancellationToken.None);
        await Store.CompleteConnectAsync("device-1", "inst-1", "token-1", Now, CancellationToken.None);
        await Store.BeginConnectAsync(new RelayPendingConnectState(
            next, "device-2", "WDJB-MJHT", "https://relay.test/device", null, Now.AddMinutes(15), 5, Now, null), CancellationToken.None);

        await using var connection = new NpgsqlConnection(database.Value.SuperuserConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT protected_private_key, pending_protected_private_key FROM relay_registration", connection);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        var stored = (byte[])reader[0];
        var pending = (byte[])reader[1];

        Convert.ToHexString(stored).Should().NotContain(Convert.ToHexString(key.Pkcs8PrivateKey));
        Convert.ToHexString(pending).Should().NotContain(Convert.ToHexString(next.Pkcs8PrivateKey));
        (await Store.ReadAsync(CancellationToken.None)).Key!.Pkcs8PrivateKey.Should().Equal(key.Pkcs8PrivateKey);
    }

    [Fact]
    public async Task AKeyTheKeyRingCannotReadIsReportedAndCanBeForgotten()
    {
        var key = RelayKey.Generate();
        await Store.BeginConnectAsync(new RelayPendingConnectState(
            key, "device-1", "WDJB-MJHT", "https://relay.test/device", null, Now.AddMinutes(15), 5, Now, null), CancellationToken.None);
        await Store.CompleteConnectAsync("device-1", "inst-1", "token-1", Now, CancellationToken.None);
        await Store.BeginConnectAsync(new RelayPendingConnectState(
            RelayKey.Generate(), "device-2", "WDJB-MJHT", "https://relay.test/device", null, Now.AddMinutes(15), 5, Now, null), CancellationToken.None);

        await using var otherRing = TestContexts.BuildProvider(database.Value.AppConnectionString, configure: services =>
        {
            services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            services.AddSingleton<IRelayRegistrationStore, RelayRegistrationStore>();
        });
        var store = otherRing.GetRequiredService<IRelayRegistrationStore>();

        var registration = await store.ReadAsync(CancellationToken.None);
        registration.Key.Should().BeNull();
        registration.Problem.Should().Be(RelayProblem.KeyUnreadable);
        registration.InstanceId.Should().Be("inst-1");
        registration.Pending.Should().BeNull("its key cannot be read either, so the connect cannot finish");
        (await store.ReadSummaryAsync(CancellationToken.None)).KeyThumbprint.Should().Be(key.Thumbprint);

        await store.DeleteAsync(CancellationToken.None);
        (await store.ReadAsync(CancellationToken.None)).Should().Be(RelayRegistration.None);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(database.Value.SuperuserConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
