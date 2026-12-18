using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Nocturne.Core.Contracts.Auth;
using Nocturne.API.Services.Relay;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// Tests generic OAuth2 handling in <see cref="OidcProviderService"/>: an OAuth2 provider resolves
/// its endpoints from its configured <see cref="OAuth2ProviderSettings"/> (no network fetch) and uses
/// its own scopes rather than having <c>openid</c> forced onto them. Exercised through config-managed
/// mode so no database is required. A standards-compliant OIDC provider guards the existing
/// <c>openid</c>-scope behaviour.
/// </summary>
public class OidcProviderServiceOAuth2Tests
{
    private static OidcProviderService BuildService(params OidcProviderConfig[] providers)
    {
        var options = Options.Create(new OidcOptions { Providers = [.. providers] });
        return new OidcProviderService(
            providers: Mock.Of<IOidcProviderRepository>(), // config-managed reads never touch the database
            new Mock<IHttpClientFactory>().Object,
            NullLogger<OidcProviderService>.Instance,
            new EphemeralDataProtectionProvider(),
            options,
            SyncedIds(providers), Mock.Of<IRelaySignIn>());
    }

    private static ConfiguredOidcProviderIds SyncedIds(IEnumerable<OidcProviderConfig> providers)
    {
        var ids = new ConfiguredOidcProviderIds();
        var served = providers.ToDictionary(p => OidcIssuer.Stored(p.IssuerUrl), _ => Guid.CreateVersion7());
        ids.Replace(served.Keys, served);
        return ids;
    }

    private static OidcProviderConfig OAuth2Config() => new()
    {
        Name = "Acme",
        ProviderType = OidcProviderType.OAuth2,
        IssuerUrl = "https://acme.example.com",
        ClientId = "acme-client",
        Scopes = ["read:user", "user:email"],
        OAuth2 = new OAuth2ProviderSettings
        {
            AuthorizationEndpoint = "https://acme.example.com/oauth/authorize",
            TokenEndpoint = "https://acme.example.com/oauth/token",
            UserInfoEndpoint = "https://api.acme.example.com/user",
        },
    };

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetEnabledProviders_OAuth2_KeepsConfiguredScopesAndSettings()
    {
        var service = BuildService(OAuth2Config());

        var provider = (await service.GetEnabledProvidersAsync()).Single();

        provider.ProviderType.Should().Be(OidcProviderType.OAuth2);
        provider.Scopes.Should().Equal("read:user", "user:email");
        provider.Scopes.Should().NotContain("openid", "openid must not be forced onto an OAuth2 provider");
        provider.OAuth2.Should().NotBeNull();
        provider.OAuth2!.UserInfoEndpoint.Should().Be("https://api.acme.example.com/user");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDiscoveryDocument_OAuth2_IsBuiltFromConfiguredEndpointsWithoutNetwork()
    {
        var service = BuildService(OAuth2Config());
        var provider = (await service.GetEnabledProvidersAsync()).Single();

        // No HttpClient is configured to return anything; a populated document proves no fetch occurs.
        var doc = await service.GetDiscoveryDocumentAsync(provider.Id);

        doc.Should().NotBeNull();
        doc!.AuthorizationEndpoint.Should().Be("https://acme.example.com/oauth/authorize");
        doc.TokenEndpoint.Should().Be("https://acme.example.com/oauth/token");
        doc.UserInfoEndpoint.Should().Be("https://api.acme.example.com/user");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetEnabledProviders_Oidc_StillForcesOpenIdScope()
    {
        var oidc = new OidcProviderConfig
        {
            Name = "Google",
            ProviderType = OidcProviderType.Oidc,
            IssuerUrl = "https://accounts.google.com",
            ClientId = "google-client",
            Scopes = ["email"],
        };
        var service = BuildService(oidc);

        var provider = (await service.GetEnabledProvidersAsync()).Single();

        provider.ProviderType.Should().Be(OidcProviderType.Oidc);
        provider.Scopes.Should().Contain("openid");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetEnabledProviders_Oidc_WithDefaultEmptyScopes_BackfillsOidcDefaults()
    {
        // OidcProviderConfig.Scopes defaults to empty so config binding does not pollute scopes;
        // an OIDC provider that configures none must still get the standard openid/profile/email.
        var oidc = new OidcProviderConfig
        {
            Name = "Keycloak",
            ProviderType = OidcProviderType.Oidc,
            IssuerUrl = "https://id.example.com",
            ClientId = "kc-client",
            Scopes = [],
        };
        var service = BuildService(oidc);

        var provider = (await service.GetEnabledProvidersAsync()).Single();

        provider.Scopes.Should().Equal("openid", "profile", "email");
    }

    private static OidcProviderConfig Oidc(string name, string issuer, int order, bool enabled = true) => new()
    {
        Name = name,
        IssuerUrl = issuer,
        ClientId = name,
        DisplayOrder = order,
        IsEnabled = enabled,
    };

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Configured_providers_are_listed_by_display_order_then_name_and_only_enabled_ones_are_enabled()
    {
        var service = BuildService(
            Oidc("b", "https://b.example", 1),
            Oidc("a", "https://a.example", 1),
            Oidc("off", "https://off.example", 0, enabled: false),
            Oidc("z", "https://z.example", 0));

        (await service.GetAllProvidersAsync()).Select(p => p.Name).Should().Equal("off", "z", "a", "b");
        (await service.GetEnabledProvidersAsync()).Select(p => p.Name).Should().Equal("z", "a", "b");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task A_disabled_configured_provider_is_found_by_its_id_and_an_unknown_id_is_not()
    {
        var service = BuildService(Oidc("off", "https://off.example", 0, enabled: false));
        var id = (await service.GetAllProvidersAsync()).Single().Id;

        (await service.GetProviderByIdAsync(id))!.Name.Should().Be("off");
        (await service.GetProviderByIdAsync(Guid.NewGuid())).Should().BeNull();
        (await service.GetDiscoveryDocumentAsync(Guid.NewGuid())).Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task The_discovery_document_of_a_disabled_configured_provider_is_still_served()
    {
        var config = OAuth2Config();
        config.IsEnabled = false;
        var service = BuildService(config);
        var id = (await service.GetAllProvidersAsync()).Single().Id;

        (await service.GetDiscoveryDocumentAsync(id)).Should().NotBeNull();
    }
}
