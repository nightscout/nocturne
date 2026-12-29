using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Controllers.V1;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Authorization;

[Trait("Category", "Unit")]
public class RequireSameOriginTests
{
    private const string BaseDomain = "nocturne.example.com";

    private static bool Refused(
        string? fetchSite, string? origin, string scheme = "https", string host = "erik." + BaseDomain)
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = scheme;
        http.Request.Host = new HostString(host);
        if (fetchSite is not null)
            http.Request.Headers["Sec-Fetch-Site"] = fetchSite;
        if (origin is not null)
            http.Request.Headers.Origin = origin;
        var context = new AuthorizationFilterContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), []);

        new RequireSameOriginAttribute().OnAuthorization(context);
        return context.Result is ForbidResult;
    }

    [Theory]
    [InlineData("same-site")]
    [InlineData("cross-site")]
    [InlineData("none")]
    public void A_browser_that_names_another_relation_is_refused(string fetchSite) =>
        Refused(fetchSite, origin: null).Should().BeTrue();

    [Fact]
    public void A_page_of_the_same_host_is_admitted() =>
        Refused("same-origin", $"https://erik.{BaseDomain}").Should().BeFalse();

    [Theory]
    [InlineData($"https://other.{BaseDomain}")]
    [InlineData($"https://{BaseDomain}")]
    [InlineData("https://elsewhere.example")]
    [InlineData($"https://erik.{BaseDomain}:8443")]
    [InlineData($"http://erik.{BaseDomain}")]
    [InlineData($"http://erik.{BaseDomain}:443")]
    [InlineData("null")]
    [InlineData("erik." + BaseDomain)]
    public void An_origin_that_is_not_the_hosts_own_is_refused(string origin)
    {
        Refused(fetchSite: null, origin).Should().BeTrue();
        Refused("same-origin", origin).Should().BeTrue();
    }

    [Theory]
    [InlineData($"https://erik.{BaseDomain}", "https", "erik." + BaseDomain)]
    [InlineData($"https://erik.{BaseDomain}", "https", $"Erik.{BaseDomain}:443")]
    [InlineData("http://192.168.1.10:1612", "http", "192.168.1.10:1612")]
    [InlineData("http://nocturne.lan", "http", "nocturne.lan:80")]
    [InlineData("https://[fd00::1]:8443", "https", "[fd00::1]:8443")]
    public void The_hosts_own_origin_is_admitted(string origin, string scheme, string host) =>
        Refused(fetchSite: null, origin, scheme, host).Should().BeFalse();

    [Fact]
    public void A_caller_that_is_no_browser_is_admitted() => Refused(null, null).Should().BeFalse();

    [Theory]
    [InlineData(AuthType.SessionCookie, true)]
    [InlineData(AuthType.RemoteSession, true)]
    [InlineData(AuthType.Guest, true)]
    [InlineData(AuthType.PlatformAccess, true)]
    [InlineData(AuthType.ApiKey, false)]
    [InlineData(AuthType.DirectGrant, false)]
    [InlineData(AuthType.OAuthAccessToken, false)]
    [InlineData(AuthType.LegacyJwt, false)]
    [InlineData(AuthType.InstanceKey, false)]
    public void An_alarm_is_acknowledged_from_another_site_only_with_a_credential_of_the_callers_own(
        AuthType authType, bool refused)
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("erik." + BaseDomain);
        http.Request.Headers["Sec-Fetch-Site"] = "cross-site";
        http.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, AuthType = authType };
        var context = new AuthorizationFilterContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), []);
        var filter = typeof(NotificationsController).GetMethod(nameof(NotificationsController.AckNotification))!
            .GetCustomAttribute<RequireSameOriginAttribute>()!;

        filter.OnAuthorization(context);
        (context.Result is ForbidResult).Should().Be(refused);

        context.Result = null;
        http.Request.Headers["Sec-Fetch-Site"] = "same-origin";
        filter.OnAuthorization(context);
        context.Result.Should().BeNull();

        http.Request.Headers["Sec-Fetch-Dest"] = "empty";
        filter.OnAuthorization(context);
        context.Result.Should().BeNull();

        http.Request.Headers["Sec-Fetch-Dest"] = "image";
        filter.OnAuthorization(context);
        (context.Result is ForbidResult).Should().Be(refused, "a picture on a page asks for nothing on the person's behalf");
    }

    [Theory]
    [InlineData(nameof(PendingIdentityLinkController.Add))]
    [InlineData(nameof(PendingIdentityLinkController.Decline))]
    public void An_answer_to_an_offered_identity_is_taken_from_its_own_host_only(string action) =>
        typeof(PendingIdentityLinkController).GetMethod(action)!
            .GetCustomAttribute<RequireSameOriginAttribute>().Should().NotBeNull();

    [Fact]
    public void Linking_an_identity_is_started_from_its_own_host_only() =>
        typeof(OidcController).GetMethod(nameof(OidcController.Link))!
            .GetCustomAttribute<RequireSameOriginAttribute>().Should().NotBeNull();
}
