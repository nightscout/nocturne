using Microsoft.Extensions.Options;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>The platform setting "Offer sign-in through Nocturne Relay" as the database holds it.</summary>
[Trait("Category", "Unit")]
public sealed class RelaySignInSwitchTests : IDisposable
{
    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqlite();

    public void Dispose() => _db.Dispose();

    private RelaySignInSwitch Switch() => new(_db.ContextFactory.AsNocturneFactory());

    [Fact]
    public async Task ItIsOnUntilTurnedOffAndAnotherProcessReadsWhatWasSet()
    {
        (await Switch().IsOnAsync(CancellationToken.None)).Should().BeTrue();

        await Switch().SetAsync(false, CancellationToken.None);
        (await Switch().IsOnAsync(CancellationToken.None)).Should().BeFalse();

        await Switch().SetAsync(true, CancellationToken.None);
        (await Switch().IsOnAsync(CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task TheBotsAreNotHandedItAsAPlatform()
    {
        await Switch().SetAsync(false, CancellationToken.None);
        var encryption = new Mock<ISecretEncryptionService>();
        encryption.SetupGet(e => e.IsConfigured).Returns(true);
        encryption.Setup(e => e.DecryptSecrets(It.IsAny<Dictionary<string, string>>())).Returns([]);
        var settings = new PlatformSettingsService(
            _db.ContextFactory.AsNocturneFactory(), encryption.Object, Options.Create(new BaseDomainOptions()));

        (await settings.GetAllDecryptedAsync()).Should().BeEmpty();
        (await settings.GetAllAsync()).Select(s => s.Category).Should().NotContain(RelaySignInSwitch.Category);
    }
}
