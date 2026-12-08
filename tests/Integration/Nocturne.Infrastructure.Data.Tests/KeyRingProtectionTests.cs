using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// The Data Protection key ring in <c>DataProtectionKeys</c> under <see cref="KeyRingSecret"/>, as
/// Data Protection itself writes and reads it, and the startup pass that brings a ring stored
/// before the secret was set under it.
/// </summary>
[Trait("Category", "Integration")]
public class KeyRingProtectionTests(KeyRingProtectionTests.Database database)
    : IClassFixture<KeyRingProtectionTests.Database>, IAsyncLifetime
{
    private const string Secret = "the-data-protection-key-this-server-was-set-up-with";

    public sealed class Database() : MigratedDatabase("key_ring");

    private readonly List<ServiceProvider> _providers = [];

    public async Task InitializeAsync()
    {
        await using var connection = new NpgsqlConnection(database.SuperuserConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """TRUNCATE "DataProtectionKeys" """;
        await command.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (var provider in _providers)
            await provider.DisposeAsync();
    }

    [Fact]
    public async Task The_key_ring_table_is_not_row_level_secured()
    {
        await using var connection = new NpgsqlConnection(database.MigratorConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """SELECT relrowsecurity FROM pg_class WHERE relname = 'DataProtectionKeys'""";

        (await command.ExecuteScalarAsync()).Should().Be(false,
            "the pass reads and rewrites every key without setting app.current_tenant_id");
    }

    [Fact]
    public async Task A_key_is_stored_encrypted_and_decrypts_after_a_restart()
    {
        var payload = Totp(Secret).Protect([1, 2, 3]);

        var stored = await StoredKeysAsync();
        stored.Should().ContainSingle().Which.Xml.Should()
            .Contain("encryptedSecret").And.NotContain("masterKey");

        Totp(Secret).Unprotect(payload).Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task A_ring_stored_unencrypted_is_encrypted_in_place_and_still_reads_what_it_protected()
    {
        var payload = Totp(secret: null).Protect([4, 5, 6]);
        var before = await StoredKeysAsync();
        before.Should().ContainSingle().Which.Xml.Should().Contain("masterKey");

        (await ProtectAsync(Secret)).Should().Be(1);

        var after = await StoredKeysAsync();
        after.Select(key => (key.Id, key.KeyId)).Should().Equal(before.Select(key => (key.Id, key.KeyId)));
        after.Single().Xml.Should().Contain("encryptedSecret").And.NotContain("masterKey");
        Totp(Secret).Unprotect(payload).Should().Equal(4, 5, 6);

        (await ProtectAsync(Secret)).Should().Be(0);
        (await StoredKeysAsync()).Should().Equal(after);
    }

    [Fact]
    public async Task Without_the_secret_an_unencrypted_ring_is_left_as_it_is()
    {
        var payload = Totp(secret: null).Protect([7]);
        var before = await StoredKeysAsync();

        (await ProtectAsync(secret: null)).Should().Be(0);

        (await StoredKeysAsync()).Should().Equal(before);
        Totp(secret: null).Unprotect(payload).Should().Equal(7);
    }

    [Theory]
    [InlineData(null, "is not set")]
    [InlineData("a-different-data-protection-key-than-the-one-it-was-set-up-with", "that is set")]
    public async Task An_encrypted_ring_the_secret_cannot_read_stops_startup_and_writes_no_key(
        string? secret, string reason)
    {
        Totp(Secret).Protect([8]);
        var before = await StoredKeysAsync();

        var start = () => ProtectAsync(secret);

        (await start.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"*key ring cannot be read*{ServiceNames.ConfigKeys.DataProtectionKey}*")
            .WithMessage($"*{reason}*");
        (await StoredKeysAsync()).Should().Equal(before);
    }

    [Theory]
    [InlineData("(<sealed[^>]*>)[^<]*</sealed>", "$1not base64</sealed>")]
    [InlineData("(<sealed[^>]*>)[^<]*</sealed>", "$1AAAA</sealed>")]
    [InlineData("(<encryptedSecret[^>]*>).*?(</encryptedSecret>)", "$1$2")]
    [InlineData("(<encryptedSecret[^>]*>)(.*?)(</encryptedSecret>)", "$1$2$2$3")]
    public async Task A_damaged_encrypted_key_stops_startup_as_a_wrong_secret_does(string pattern, string replacement)
    {
        Totp(Secret).Protect([9]);
        await using (var db = await Provider(secret: null)
            .GetRequiredService<IDbContextFactory<NocturneDbContext>>()
            .CreateDbContextAsync())
        {
            var row = await db.DataProtectionKeys.SingleAsync();
            row.Xml = Regex.Replace(row.Xml!, pattern, replacement, RegexOptions.Singleline);
            await db.SaveChangesAsync();
        }

        var start = () => ProtectAsync(Secret);

        (await start.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*that is set*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Secret)]
    public async Task A_stored_key_that_is_not_xml_stops_startup_as_damaged_whether_or_not_the_secret_is_set(string? secret)
    {
        Totp(Secret).Protect([9]);
        await using (var db = await Provider(secret: null)
            .GetRequiredService<IDbContextFactory<NocturneDbContext>>()
            .CreateDbContextAsync())
        {
            var row = await db.DataProtectionKeys.SingleAsync();
            row.Xml = "not xml " + row.Xml;
            await db.SaveChangesAsync();
        }

        var start = () => ProtectAsync(secret);

        (await start.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*text is damaged*The cause is not*");
    }

    private sealed record StoredKey(int Id, string? KeyId, string Xml);

    private ServiceProvider Provider(string? secret)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ServiceNames.ConfigKeys.DataProtectionKey] = secret,
            })
            .Build();

        var provider = TestContexts.BuildProvider(database.AppConnectionString, configure: services =>
        {
            services.AddSingleton<IConfiguration>(configuration);
            services.AddDataProtection().SetApplicationName("Nocturne").PersistKeysToNocturneDb();
        });
        _providers.Add(provider);
        return provider;
    }

    private IDataProtector Totp(string? secret) =>
        TotpSecretProtection.RequireProtector(Provider(secret));

    private Task<int> ProtectAsync(string? secret)
    {
        var provider = Provider(secret);
        return KeyRingProtection.ProtectAsync(
            provider.GetRequiredService<IDbContextFactory<NocturneDbContext>>(),
            provider.GetRequiredService<KeyRingSecret>(),
            NullLogger.Instance);
    }

    private async Task<List<StoredKey>> StoredKeysAsync()
    {
        await using var db = await Provider(secret: null)
            .GetRequiredService<IDbContextFactory<NocturneDbContext>>()
            .CreateDbContextAsync();
        return (await db.DataProtectionKeys.AsNoTracking().OrderBy(key => key.Id).ToListAsync())
            .Select(key => new StoredKey(
                key.Id,
                System.Xml.Linq.XElement.Parse(key.Xml!).Attribute("id")?.Value,
                key.Xml!))
            .ToList();
    }
}
