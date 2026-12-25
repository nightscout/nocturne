using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Controllers.V4.TenantAdmin;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Controllers.Admin;

/// <summary>
/// The trust in a provider's addresses was decided for its issuer, so an update that moves the
/// provider to another one without a setting takes that issuer's default.
/// </summary>
[Trait("Category", "Unit")]
public class OidcProviderAdminEmailTrustTests
{
    private const string Google = "https://accounts.google.com";
    private const string Custom = "https://idp.custom.example";

    private static async Task<bool> TrustAfterUpdateAsync(string issuer, bool trusted, string newIssuer, bool? setting)
    {
        var provider = new OidcProvider
        {
            Id = Guid.NewGuid(),
            Name = "IdP",
            IssuerUrl = issuer,
            ClientId = "c",
            IsEnabled = true,
            TrustEmailForAccountMatching = trusted,
        };
        var providers = new Mock<IOidcProviderService>();
        providers.Setup(p => p.GetProviderByIdAsync(provider.Id)).ReturnsAsync(provider);
        OidcProvider? saved = null;
        providers.Setup(p => p.UpdateProviderAsync(It.IsAny<OidcProvider>(), false))
            .ReturnsAsync((OidcProvider p, bool _) => saved = p);
        var controller = new OidcProviderAdminController(
            providers.Object, Mock.Of<ISubjectRepository>(), Mock.Of<IHttpClientFactory>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Nocturne.API.Controllers.V4.TenantAdmin.OidcProviderAdminController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        await controller.Update(
            provider.Id,
            new UpdateOidcProviderRequest("IdP", newIssuer, "c", TrustEmailForAccountMatching: setting));

        return saved!.TrustEmailForAccountMatching;
    }

    [Theory]
    [InlineData(Google, true, Custom, false)]
    [InlineData(Custom, true, "https://other.example", false)]
    [InlineData(Custom, false, Google, true)]
    public async Task A_new_issuer_takes_its_own_default(string from, bool trusted, string to, bool expected) =>
        (await TrustAfterUpdateAsync(from, trusted, to, setting: null)).Should().Be(expected);

    [Theory]
    [InlineData(Google, false, Google)]
    [InlineData(Custom, true, Custom)]
    [InlineData(Custom, true, Custom + "/")]
    public async Task The_same_issuer_keeps_the_stored_setting(string from, bool trusted, string to) =>
        (await TrustAfterUpdateAsync(from, trusted, to, setting: null)).Should().Be(trusted);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_setting_is_taken_whatever_the_issuer(bool setting) =>
        (await TrustAfterUpdateAsync(Google, !setting, Custom, setting)).Should().Be(setting);
}
