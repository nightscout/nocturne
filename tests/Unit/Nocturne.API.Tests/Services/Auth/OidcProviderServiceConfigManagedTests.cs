using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Xunit;
using Nocturne.API.Services.Relay;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// The service never writes a row while the providers come from configuration, whoever calls it.
/// </summary>
[Trait("Category", "Unit")]
public class OidcProviderServiceConfigManagedTests
{
    private readonly Mock<IOidcProviderRepository> _providers = new(MockBehavior.Strict);

    private OidcProviderService Service(bool configManaged)
    {
        var options = new OidcOptions();
        if (configManaged)
            options.Providers.Add(new OidcProviderConfig { Name = "Google", IssuerUrl = "https://accounts.google.com", ClientId = "c" });

        return new OidcProviderService(
            _providers.Object,
            Mock.Of<IHttpClientFactory>(),
            NullLogger<OidcProviderService>.Instance,
            new EphemeralDataProtectionProvider(),
            Options.Create(options),
            new ConfiguredOidcProviderIds(), Mock.Of<IRelaySignIn>());
    }

    private static OidcProvider Provider() =>
        new() { Id = Guid.CreateVersion7(), Name = "Google", IssuerUrl = "https://accounts.google.com", ClientId = "c" };

    public static TheoryData<string> Writes() => new() { "create", "update", "delete", "enable", "disable" };

    private static Task Write(OidcProviderService service, string write) => write switch
    {
        "create" => service.CreateProviderAsync(Provider()),
        "update" => service.UpdateProviderAsync(Provider(), removeClientSecret: false),
        "delete" => service.DeleteProviderAsync(Guid.CreateVersion7()),
        "enable" => service.EnableProviderAsync(Guid.CreateVersion7()),
        _ => service.DisableProviderAsync(Guid.CreateVersion7()),
    };

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task A_write_while_config_managed_throws_and_touches_no_row(string write)
    {
        var act = () => Write(Service(configManaged: true), write);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*config-managed*");
        _providers.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task A_write_when_not_config_managed_reaches_the_repository()
    {
        _providers.Setup(p => p.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync((OidcProviderRecord?)null);
        _providers.Setup(p => p.SetEnabledAsync(It.IsAny<Guid>(), true, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        (await Service(configManaged: false).EnableProviderAsync(Guid.CreateVersion7())).Should().BeTrue();
    }
}
