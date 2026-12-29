using FluentAssertions;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.Core.Models.Tests.Authorization;

/// <summary>A client is shown with the directory's identity only when verified.</summary>
[Trait("Category", "Unit")]
public class KnownOAuthClientsIdentityTests
{
    [Theory]
    [InlineData("org.nightscout.trio")]
    [InlineData("com.eveningoutpost.dexdrip")]
    [InlineData("org.loopkit.loop")]
    [InlineData("info.nightscout.androidaps")]
    [InlineData("app.rockit.aid")]
    [InlineData("com.nocturne.tray")]
    public void An_app_with_an_address_any_app_can_take_is_claimed(string softwareId)
    {
        KnownOAuthClients.IdentityOf(true, softwareId, approvedByDeviceCode: false).Should().Be(OAuthClientIdentity.Claimed);
        KnownOAuthClients.IdentityOf(true, softwareId, approvedByDeviceCode: true).Should().Be(OAuthClientIdentity.Unverified);
        KnownOAuthClients.IdentityOf(false, softwareId, approvedByDeviceCode: false).Should().Be(OAuthClientIdentity.SelfRegistered);
    }

    [Theory]
    [InlineData(true, "https://app.example/callback")]
    [InlineData(true, "https://app.example/callback", "https://two.example/callback")]
    [InlineData(false, "https://app.example/callback", "app.example://callback")]
    [InlineData(false, "http://127.0.0.1/callback")]
    [InlineData(false)]
    public void An_entry_with_web_addresses_alone_is_a_web_app(bool isWebApp, params string[] redirectUris)
    {
        new KnownClientEntry { RedirectUris = [.. redirectUris] }.IsWebApp.Should().Be(isWebApp);
    }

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
        var shown = KnownOAuthClients.Present(isKnown, softwareId, "own", "own name", "https://own.example", "https://own.example/logo.svg");

        shown.Should().Be(new PresentedClientIdentity("own", "own name", "https://own.example", "https://own.example/logo.svg"));
    }

    [Theory]
    [InlineData("https://own.example/a?b=c", true)]
    [InlineData("http://192.168.1.10:8123", true)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("data:image/svg+xml,x", false)]
    [InlineData("https://known.example@own.example", false)]
    [InlineData("/logos/trio.jpg", false)]
    [InlineData("//own.example/logo.svg", false)]
    [InlineData("", false)]
    public void An_unverified_client_shows_only_web_addresses(string address, bool shown)
    {
        var identity = KnownOAuthClients.Present(false, null, "own", "own name", address, address);

        (identity.ClientUri, identity.LogoUri).Should().Be(shown ? (address, address) : (null, null));
    }
}
