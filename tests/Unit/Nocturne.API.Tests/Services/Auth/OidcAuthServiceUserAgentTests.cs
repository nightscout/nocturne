using FluentAssertions;
using Nocturne.API.Services.Auth;
using Xunit;

namespace Nocturne.API.Tests.Services.Auth;

[Trait("Category", "Unit")]
public class OidcAuthServiceUserAgentTests
{
    [Fact]
    public void AUserAgentOverFiftyCharactersIsCutToFiftyWithTheMarker()
    {
        var shown = OidcAuthService.ParseUserAgentShort(new string('a', 80));

        shown.Should().Be(new string('a', 50) + "...");
    }

    [Fact]
    public void AUserAgentOfFiftyCharactersIsKeptWhole()
    {
        var userAgent = new string('a', 50);

        OidcAuthService.ParseUserAgentShort(userAgent).Should().Be(userAgent);
    }

    [Fact]
    public void ACutNeverSplitsASurrogatePair()
    {
        var shown = OidcAuthService.ParseUserAgentShort(new string('a', 49) + "\U0001F600" + new string('b', 10));

        shown.Should().Be(new string('a', 49) + "...");
    }
}
