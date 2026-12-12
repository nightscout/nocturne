using FluentAssertions;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.Core.Models.Tests.Authorization;

/// <summary>A client is shown with the directory's identity only when verified.</summary>
[Trait("Category", "Unit")]
public class KnownOAuthClientsIdentityTests
{
    [Fact]
    public void A_verified_client_is_shown_with_its_entrys_identity()
    {
        var entry = KnownOAuthClients.MatchBySoftwareId("org.nightscout.trio")!;

        var shown = KnownOAuthClients.Present(true, entry.SoftwareId, "old", "older", "https://old.example", "/logos/old.svg");

        shown.Should().Be(new PresentedClientIdentity(
            entry.DisplayName, entry.DisplayName, entry.Homepage, entry.LogoUri));
    }

    [Fact]
    public void A_verified_entry_with_no_homepage_or_logo_shows_none()
    {
        var shown = KnownOAuthClients.Present(true, "app.rockit.aid", "old", "older", "https://old.example", "/logos/old.svg");

        (shown.DisplayName, shown.ClientUri, shown.LogoUri).Should().Be(("Rockit", null, null));
    }

    [Theory]
    [InlineData(false, "org.nightscout.trio")]
    [InlineData(true, "com.example.removed")]
    [InlineData(true, null)]
    [InlineData(true, "")]
    public void Any_other_client_keeps_what_it_stored(bool isKnown, string? softwareId)
    {
        var shown = KnownOAuthClients.Present(isKnown, softwareId, "own", "own name", "https://own.example", "/logos/own.svg");

        shown.Should().Be(new PresentedClientIdentity("own", "own name", "https://own.example", "/logos/own.svg"));
    }
}
