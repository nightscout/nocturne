using FluentAssertions;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.Core.Models.Tests.Authorization;

public class OidcIssuerTests
{
    [Theory]
    [InlineData("https://idp.example", "https://idp.example")]
    [InlineData("https://idp.example/", "https://idp.example")]
    [InlineData("https://idp.example//", "https://idp.example")]
    [InlineData("  https://idp.example/realms/a/ ", "https://idp.example/realms/a")]
    public void Stored_drops_whitespace_and_every_trailing_slash(string issuer, string expected)
    {
        OidcIssuer.Stored(issuer).Should().Be(expected);
    }

    [Theory]
    [InlineData("https://idp.example/")]
    [InlineData("https://idp.example")]
    [InlineData("idp.example")]
    public void Matches_accepts_the_configured_issuer_with_or_without_a_slash_or_scheme(string iss)
    {
        OidcIssuer.Matches(iss, null, "https://idp.example/", null).Should().BeTrue();
    }

    [Fact]
    public void Matches_fills_the_tenant_placeholder_from_the_token()
    {
        OidcIssuer.Matches(
            "https://login.example/t1/v2.0", "t1", "https://login.example/common", "https://login.example/{tenantid}/v2.0")
            .Should().BeTrue();
        OidcIssuer.Matches(
            "https://login.example/t2/v2.0", "t1", "https://login.example/common", "https://login.example/{tenantid}/v2.0")
            .Should().BeFalse();
    }
}
