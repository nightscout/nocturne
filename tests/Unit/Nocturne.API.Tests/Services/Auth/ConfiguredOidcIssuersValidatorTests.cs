using FluentAssertions;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Models.Configuration;
using Xunit;

namespace Nocturne.API.Tests.Services.Auth;

[Trait("Category", "Unit")]
public class ConfiguredOidcIssuersValidatorTests
{
    private static OidcOptions Providers(params (string Name, string Issuer)[] providers) => new()
    {
        Providers = [.. providers.Select(p => new OidcProviderConfig { Name = p.Name, IssuerUrl = p.Issuer })],
    };

    [Fact]
    public void Each_entry_whose_issuer_an_earlier_entry_has_once_stored_is_named_beside_that_entry_and_the_issuer()
    {
        var result = new ConfiguredOidcIssuersValidator().Validate(null, Providers(
            ("Keycloak", "https://kc.example"),
            ("Google", "https://accounts.google.com"),
            ("Keycloak again", "https://kc.example/"),
            ("Google again", " https://accounts.google.com "),
            ("Keycloak third", "https://kc.example")));

        result.Failed.Should().BeTrue();
        result.Failures.Should().Equal(
            "Oidc:Providers:0 (Keycloak) and Oidc:Providers:2 (Keycloak again) have the same issuer https://kc.example. "
            + "Issuers that are different only by a trailing slash or by spaces are the same issuer.",
            "Oidc:Providers:1 (Google) and Oidc:Providers:3 (Google again) have the same issuer https://accounts.google.com. "
            + "Issuers that are different only by a trailing slash or by spaces are the same issuer.",
            "Oidc:Providers:0 (Keycloak) and Oidc:Providers:4 (Keycloak third) have the same issuer https://kc.example. "
            + "Issuers that are different only by a trailing slash or by spaces are the same issuer.");
    }

    [Fact]
    public void Entries_with_different_issuers_pass()
    {
        var result = new ConfiguredOidcIssuersValidator().Validate(null, Providers(
            ("Keycloak", "https://kc.example"), ("Other", "https://kc.example/realm")));

        result.Succeeded.Should().BeTrue();
    }
}
