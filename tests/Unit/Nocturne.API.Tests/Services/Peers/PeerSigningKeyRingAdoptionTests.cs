using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Peers;
using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Peers;

/// <summary>
/// A server whose key ring was stored unencrypted keeps its peer signing key, and so its identity
/// to every peer, when <see cref="KeyRingProtection"/> encrypts the ring.
/// </summary>
[Trait("Category", "Integration")]
public class PeerSigningKeyRingAdoptionTests(PeerSigningKeyRingAdoptionTests.Database database)
    : IClassFixture<PeerSigningKeyRingAdoptionTests.Database>, IAsyncLifetime
{
    private const string Secret = "the-data-protection-key-this-server-was-given";

    private readonly TestDatabase _database = database.Value;
    private readonly List<PeerTestServer> _servers = [];

    public sealed class Database : IAsyncLifetime
    {
        public TestDatabase Value { get; private set; } = null!;

        public async Task InitializeAsync() =>
            Value = await SharedPostgres.CreateMigratedDatabaseAsync("peer_key_ring");

        public Task DisposeAsync() => Task.CompletedTask;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var server in _servers)
            await server.DisposeAsync();
    }

    [Fact]
    public async Task The_signing_key_reads_the_same_after_the_ring_is_encrypted()
    {
        var before = await SigningKeyAsync(Server(secret: null));

        var restarted = Server(Secret);
        (await KeyRingProtection.RunAsync(restarted.Services)).Should().BeGreaterThan(0);
        var after = await SigningKeyAsync(restarted);

        after.KeyId.Should().Be(before.KeyId);
        after.Pkcs8PrivateKey.Should().Equal(before.Pkcs8PrivateKey);
        (await StoredKeyRingAsync()).Should().NotContain("masterKey");
    }

    private PeerTestServer Server(string? secret)
    {
        var server = new PeerTestServer(
            _database, "person.example", network: null, new FakeTimeProvider(),
            settings: new Dictionary<string, string?> { [ServiceNames.ConfigKeys.DataProtectionKey] = secret });
        _servers.Add(server);
        return server;
    }

    private static Task<PeerSigningKey> SigningKeyAsync(PeerTestServer server) =>
        server.Services.GetRequiredService<PeerSigningKeyStore>().GetSigningKeyAsync(default);

    private async Task<string> StoredKeyRingAsync()
    {
        await using var connection = new NpgsqlConnection(_database.SuperuserConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """SELECT string_agg("Xml", '') FROM "DataProtectionKeys" """;
        return (string)(await command.ExecuteScalarAsync())!;
    }
}
