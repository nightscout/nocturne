using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Controllers.V4.TenantAdmin;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Relay;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// No flow goes to a provider whose stored client secret cannot be read, and the sign-in page does not
/// offer it.
/// </summary>
[Trait("Category", "Unit")]
public class OidcAuthServiceUnreadableSecretTests
{
    private readonly Mock<IOidcProviderService> _providers = new();
    private readonly Mock<IHttpClientFactory> _http = new();
    private readonly OidcProvider _unreadable = Provider("Unreadable");
    private readonly OidcProvider _readable = Provider("Readable");
    private readonly OidcAuthService _service;

    public OidcAuthServiceUnreadableSecretTests()
    {
        _unreadable.ClientSecretUnreadable = true;
        foreach (var provider in new[] { _unreadable, _readable })
            _providers.Setup(p => p.GetProviderByIdAsync(provider.Id)).ReturnsAsync(provider);
        _providers.Setup(p => p.GetEnabledProvidersAsync()).ReturnsAsync([_unreadable, _readable]);
        _providers.Setup(p => p.GetDiscoveryDocumentAsync(It.IsAny<Guid>(), It.IsAny<bool>())).ReturnsAsync(new OidcDiscoveryDocument
        {
            Issuer = "https://issuer.example",
            AuthorizationEndpoint = "https://issuer.example/authorize",
            TokenEndpoint = "https://issuer.example/token",
        });

        _service = new OidcAuthService(
            _providers.Object,
            Mock.Of<ISubjectService>(),
            Mock.Of<ISessionService>(),
            Mock.Of<IJwtService>(),
            Mock.Of<IRefreshTokenService>(),
            _http.Object,
            Mock.Of<ITenantMemberService>(),
            Mock.Of<IMemberInviteService>(),
            Mock.Of<ITenantCreationInviteService>(),
            Mock.Of<ITenantRepository>(),
            new SignInCompletion(Mock.Of<ITotpService>(), Mock.Of<ITenantMemberService>(),
                Mock.Of<ISessionService>(), Mock.Of<ISubjectService>(), Mock.Of<IAuthAuditService>()),
            new NoProviderGrants(),
            Mock.Of<IRelaySignIn>(),
            PendingIdentityLinks.OfferingNothing(),
            new EphemeralDataProtectionProvider(),
            Options.Create(new OidcOptions()),
            Options.Create(new BaseDomainOptions { BaseDomain = "nocturne.example" }),
            NullLogger<OidcAuthService>.Instance);
    }

    private static OidcProvider Provider(string name) => new()
    {
        Id = Guid.CreateVersion7(),
        Name = name,
        IssuerUrl = "https://issuer.example",
        ClientId = "nocturne",
        IsEnabled = true,
    };

    [Theory]
    [InlineData("login")]
    [InlineData("link")]
    [InlineData("recovery")]
    [InlineData("setup")]
    public async Task NoFlowStarts(string flow)
    {
        var start = () => flow switch
        {
            "login" => _service.GenerateAuthorizationUrlAsync(_unreadable.Id),
            "link" => _service.GenerateLinkAuthorizationUrlAsync(_unreadable.Id, Guid.NewGuid()),
            "recovery" => _service.GenerateRecoveryLinkAuthorizationUrlAsync(_unreadable.Id, Guid.NewGuid()),
            _ => _service.GenerateSetupAuthorizationUrlAsync(_unreadable.Id, Guid.NewGuid()),
        };

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*client secret*");
    }

    [Fact]
    public async Task ASignInThatNamesNoProviderTakesTheFirstOneThatWorks()
    {
        (await _service.GenerateAuthorizationUrlAsync(null)).ProviderId.Should().Be(_readable.Id);
    }

    [Fact]
    public async Task ACallbackOfASignInAlreadyStartedSendsNoCode()
    {
        var request = await _service.GenerateAuthorizationUrlAsync(_readable.Id);
        _readable.ClientSecretUnreadable = true;

        var result = await _service.HandleCallbackAsync("code", request.State, request.State);

        result.Error.Should().Be(AuthErrorCode.ProviderError);
        _http.Verify(f => f.CreateClient(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task TheSignInPageOffersOnlyTheProviderThatWorks()
    {
        var controller = new OidcController(
            _service, _providers.Object, Mock.Of<ISubjectService>(), Mock.Of<IAuthAuditService>(), Mock.Of<ITenantMemberService>(),
            null!, Options.Create(new OidcOptions()), Options.Create(new BaseDomainOptions()), NullLogger<OidcController>.Instance);

        var answer = (await controller.GetProviders()).Result.Should().BeOfType<OkObjectResult>().Subject;

        answer.Value.Should().BeOfType<List<OidcProviderInfo>>().Which.Select(p => p.Id).Should().Equal(_readable.Id);
    }

    [Fact]
    public void TheSettingsPageIsToldWhichSecretToEnterAgain()
    {
        OidcProviderResponse.FromDomain(_unreadable).Should().BeEquivalentTo(new { HasSecret = true, ClientSecretUnreadable = true });
        OidcProviderResponse.FromDomain(_readable).Should().BeEquivalentTo(new { HasSecret = false, ClientSecretUnreadable = false });
    }
}
