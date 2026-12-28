using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Helpers;
using Nocturne.API.Models.OAuth;
using Nocturne.Core.Models.Authorization;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Xunit;

namespace Nocturne.API.Tests.Authorization;

/// <summary>A refusal quotes the client's value as <see cref="LogText.Quote"/> does, whatever the client sent.</summary>
[Trait("Category", "Unit")]
[Trait("Category", "OAuth")]
public class OAuthControllerRefusalQuoteTests
{
    private static readonly string Hostile = new string('s', 30) + "\n" + new string('t', 470);

    private static OAuthController CreateController() => new(
        Mock.Of<IOAuthClientService>(),
        Mock.Of<IOAuthGrantService>(),
        Mock.Of<IOAuthTokenService>(),
        Mock.Of<IOAuthDeviceCodeService>(),
        Mock.Of<ISubjectService>(),
        Mock.Of<IJwtService>(),
        Mock.Of<IOAuthTokenRevocationCache>(),
        NullLogger<OAuthController>.Instance)
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
    };

    private static OAuthError Refusal(ActionResult result, OAuthErrorCode error)
    {
        var refusal = result.Should().BeOfType<BadRequestObjectResult>().Subject.Value.Should().BeOfType<OAuthError>().Subject;
        refusal.Error.Should().Be(error);
        refusal.ErrorDescription.Should().NotContain("\n");
        return refusal;
    }

    [Fact]
    public async Task An_unsupported_grant_type_is_quoted_to_one_short_line()
    {
        var result = await CreateController().Token(new OAuthTokenRequest { GrantType = Hostile });

        Refusal(result, OAuthErrorCode.UnsupportedGrantType).ErrorDescription
            .Should().Be($"Unsupported grant_type: {LogText.Quote(Hostile)}");
        LogText.Quote(Hostile).Should().HaveLength(LogText.MaxQuotedLength);
    }

    [Fact]
    public async Task An_invalid_scope_on_authorize_is_quoted_to_one_short_line()
    {
        var result = await CreateController().Authorize(
            "client", "https://example.com/cb", "code", Hostile, code_challenge: "challenge", code_challenge_method: "S256");

        Refusal(result, OAuthErrorCode.InvalidScope).ErrorDescription
            .Should().Be($"Invalid scope(s): {LogText.Quote(Hostile)}");
    }

    [Fact]
    public async Task An_invalid_scope_on_device_authorization_is_quoted_to_one_short_line()
    {
        var result = await CreateController().DeviceAuthorization("client", Hostile);

        Refusal(result.Result!, OAuthErrorCode.InvalidScope).ErrorDescription
            .Should().Be($"Invalid scope(s): {LogText.Quote(Hostile)}");
    }

    [Fact]
    public async Task Many_invalid_scopes_are_held_to_one_quote()
    {
        var scopes = string.Join(' ', Enumerable.Range(0, 500).Select(i => $"bad{i}"));

        var result = await CreateController().Authorize(
            "client", "https://example.com/cb", "code", scopes, code_challenge: "challenge", code_challenge_method: "S256");

        Refusal(result, OAuthErrorCode.InvalidScope).ErrorDescription
            .Should().HaveLength("Invalid scope(s): ".Length + LogText.MaxQuotedLength);
    }

    [Fact]
    public async Task Unknown_registration_scopes_are_quoted_to_one_short_line()
    {
        var result = await CreateController().Register(
            new ClientRegistrationRequest { SoftwareId = "com.example.app", Scope = Hostile }, new RedirectUriValidator(), CancellationToken.None);

        Refusal(result, OAuthErrorCode.InvalidClientMetadata).ErrorDescription
            .Should().Be($"Unknown scopes: {LogText.Quote(Hostile)}.");
    }

    [Fact]
    public async Task A_refused_redirect_uri_is_quoted_to_one_short_line()
    {
        var uri = "http://example.com/" + new string('p', 30) + "\n" + new string('q', 470);

        var result = await CreateController().Register(
            new ClientRegistrationRequest { SoftwareId = "com.example.app", RedirectUris = [uri] }, new RedirectUriValidator(), CancellationToken.None);

        Refusal(result, OAuthErrorCode.InvalidRedirectUri).ErrorDescription
            .Should().Be($"The following redirect_uris are not allowed: {LogText.Quote(uri)}.");
    }
}
