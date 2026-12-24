using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// A stored client secret the key ring cannot decrypt: what the provider service serves in its place,
/// and what the check at startup records.
/// </summary>
[Trait("Category", "Unit")]
public sealed class OidcClientSecretsTests : IDisposable
{
    private const string Secret = "client-secret";

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqlite();
    private readonly OidcProviderRepository _providers;
    private readonly IDataProtectionProvider _ring = new EphemeralDataProtectionProvider();
    private readonly IDataProtectionProvider _otherRing = new EphemeralDataProtectionProvider();

    public OidcClientSecretsTests() =>
        _providers = new OidcProviderRepository(_db.ContextFactory.AsNocturneFactory());

    public void Dispose() => _db.Dispose();

    private OidcProviderService Service(IDataProtectionProvider ring) => new(
        _providers, Mock.Of<IHttpClientFactory>(), NullLogger<OidcProviderService>.Instance, ring,
        Options.Create(new OidcOptions()), new ConfiguredOidcProviderIds(), Mock.Of<IRelaySignIn>());

    private async Task StartAsync(IDataProtectionProvider ring, bool configManaged = false)
    {
        var options = new OidcOptions();
        if (configManaged)
            options.Providers.Add(new OidcProviderConfig { Name = "Keycloak", IssuerUrl = "https://issuer.example", ClientId = "c" });
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(Options.Create(options))
            .AddSingleton<IOidcProviderRepository>(_providers)
            .AddSingleton(ring)
            .BuildServiceProvider();
        await OidcClientSecrets.CheckStoredAsync(services, CancellationToken.None);
    }

    private async Task<Guid> CreateAsync(string? secret = Secret) =>
        (await Service(_ring).CreateProviderAsync(new OidcProvider
        {
            Name = "Keycloak",
            IssuerUrl = "https://issuer.example",
            ClientId = "nocturne",
            ClientSecret = secret,
        })).Id;

    private async Task<OidcProviderRecord> RowAsync(Guid id) => (await _providers.GetAsync(id, CancellationToken.None))!;

    [Fact]
    public async Task ASecretAnotherRingProtectedIsServedAsMissingNeverAsCiphertext()
    {
        var id = await CreateAsync();

        (await Service(_ring).GetProviderByIdAsync(id)).Should().BeEquivalentTo(new { ClientSecret = Secret, ClientSecretUnreadable = false });
        (await Service(_otherRing).GetProviderByIdAsync(id)).Should().BeEquivalentTo(new { ClientSecret = (string?)null, ClientSecretUnreadable = true });
    }

    [Fact]
    public async Task AStartRecordsWhetherTheSecretCanBeRead()
    {
        var id = await CreateAsync();

        await StartAsync(_ring);
        (await RowAsync(id)).ClientSecretUnreadable.Should().BeFalse();

        await StartAsync(_otherRing);
        (await RowAsync(id)).ClientSecretUnreadable.Should().BeTrue();

        await StartAsync(_ring);
        (await RowAsync(id)).ClientSecretUnreadable.Should().BeFalse("the ring that reads it is back");
    }

    [Fact]
    public async Task EnteringTheSecretAgainMakesTheProviderWork()
    {
        var id = await CreateAsync();
        await StartAsync(_otherRing);
        var service = Service(_otherRing);
        var provider = (await service.GetProviderByIdAsync(id))!;

        await service.UpdateProviderAsync(provider);
        (await RowAsync(id)).ClientSecretUnreadable.Should().BeTrue("an edit without a secret keeps the one stored");

        provider.ClientSecret = "entered-again";
        await service.UpdateProviderAsync(provider);

        (await RowAsync(id)).ClientSecretUnreadable.Should().BeFalse();
        (await service.GetProviderByIdAsync(id)).Should().BeEquivalentTo(new { ClientSecret = "entered-again", ClientSecretUnreadable = false });
    }

    [Fact]
    public async Task RemovingAnUnreadableSecretMakesTheProviderWork()
    {
        var id = await CreateAsync();
        await StartAsync(_otherRing);
        var service = Service(_otherRing);

        await service.UpdateProviderAsync((await service.GetProviderByIdAsync(id))!, removeClientSecret: true);

        (await RowAsync(id)).Should().BeEquivalentTo(new { ClientSecretEncrypted = (byte[]?)null, ClientSecretUnreadable = false });
        (await service.GetProviderByIdAsync(id)).Should().BeEquivalentTo(new { ClientSecret = (string?)null, ClientSecretUnreadable = false });
    }

    [Fact]
    public async Task AProviderWithoutASecretIsNotUnreadable()
    {
        var id = await CreateAsync(secret: null);

        await StartAsync(_otherRing);

        (await RowAsync(id)).ClientSecretUnreadable.Should().BeFalse();
        (await Service(_otherRing).GetProviderByIdAsync(id))!.ClientSecretUnreadable.Should().BeFalse();
    }

    [Fact]
    public async Task ASecretAnEarlyReleaseStoredAsPlainTextIsProtectedAndKeepsWorking()
    {
        var id = await _providers.CreateAsync(new NewOidcProvider(
            "Keycloak", "oidc", "https://issuer.example", "nocturne", ClientSecretEncrypted: Encoding.UTF8.GetBytes(Secret)), CancellationToken.None);

        await StartAsync(_ring);

        var row = await RowAsync(id);
        row.ClientSecretUnreadable.Should().BeFalse();
        Encoding.UTF8.GetString(row.ClientSecretEncrypted!).Should().NotContain(Secret);
        (await Service(_ring).GetProviderByIdAsync(id))!.ClientSecret.Should().Be(Secret);
    }

    [Fact]
    public async Task CiphertextAnEarlierReleaseStoredAsTheSecretIsUnreadable()
    {
        var lost = (await RowAsync(await CreateAsync())).ClientSecretEncrypted!;
        var id = (await Service(_otherRing).CreateProviderAsync(new OidcProvider
        {
            Name = "Edited", IssuerUrl = "https://edited.example", ClientId = "nocturne", ClientSecret = Encoding.UTF8.GetString(lost),
        })).Id;

        await StartAsync(_otherRing);

        (await RowAsync(id)).ClientSecretUnreadable.Should().BeTrue();
        (await Service(_otherRing).GetProviderByIdAsync(id)).Should().BeEquivalentTo(new { ClientSecret = (string?)null, ClientSecretUnreadable = true });
    }

    [Fact]
    public async Task AStoredSecretLocksNobodyOutWhileTheProvidersComeFromConfiguration()
    {
        var id = await CreateAsync();
        await StartAsync(_otherRing);

        await StartAsync(_otherRing, configManaged: true);

        (await RowAsync(id)).ClientSecretUnreadable.Should().BeFalse();
    }

    [Fact]
    public async Task AKeyRingThatDoesNotLoadFailsTheStartAndMarksNothing()
    {
        var id = await CreateAsync();
        var protector = new Mock<IDataProtector>();
        protector.Setup(p => p.Protect(It.IsAny<byte[]>())).Throws<CryptographicException>();
        protector.Setup(p => p.Unprotect(It.IsAny<byte[]>())).Throws<CryptographicException>();
        var broken = Mock.Of<IDataProtectionProvider>(p => p.CreateProtector(It.IsAny<string>()) == protector.Object);

        await FluentActions.Awaiting(() => StartAsync(broken)).Should().ThrowAsync<CryptographicException>();

        (await RowAsync(id)).ClientSecretUnreadable.Should().BeFalse();
    }

    [Fact]
    public async Task ATestOfTheProviderSaysTheSecretMustBeEnteredAgain()
    {
        var id = await CreateAsync();

        var result = await Service(_otherRing).TestProviderAsync(id);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("client secret");
    }
}
