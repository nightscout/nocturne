using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Nocturne.Core.Models.Configuration;
using Xunit;

namespace Nocturne.API.Tests.Services.Auth;

[Trait("Category", "Unit")]
public sealed class OidcProviderConfigBindingTests
{
    [Fact]
    public void A_configuration_that_still_names_default_roles_binds_without_them()
    {
        var bound = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Oidc:Providers:0:Name"] = "Keycloak",
                ["Oidc:Providers:0:IssuerUrl"] = "https://issuer.example",
                ["Oidc:Providers:0:ClientId"] = "nocturne",
                ["Oidc:Providers:0:DefaultRoles:0"] = "admin",
            })
            .Build().GetSection("Oidc").Get<OidcOptions>();

        bound!.Providers.Should().ContainSingle().Which.ClientId.Should().Be("nocturne");
    }
}
