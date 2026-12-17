using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Tests.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Authorization;

[Trait("Category", "Unit")]
public class RequireSameOriginTests
{
    private const string BaseDomain = "nocturne.example.com";

    private static bool Refused(string? fetchSite, string? origin)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = TestRequestServices.Build(clamped: false, baseDomain: BaseDomain),
        };
        http.Request.Host = new HostString("erik." + BaseDomain);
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
    public void A_browser_with_no_fetch_metadata_is_judged_by_its_origin(string origin)
    {
        Refused(fetchSite: null, origin).Should().BeTrue();
        Refused(fetchSite: null, $"https://erik.{BaseDomain}").Should().BeFalse();
    }

    [Fact]
    public void A_caller_that_is_no_browser_is_admitted() => Refused(null, null).Should().BeFalse();

    [Theory]
    [InlineData(nameof(PendingIdentityLinkController.Add))]
    [InlineData(nameof(PendingIdentityLinkController.Decline))]
    public void An_answer_to_an_offered_identity_is_taken_from_its_own_host_only(string action) =>
        typeof(PendingIdentityLinkController).GetMethod(action)!
            .GetCustomAttribute<RequireSameOriginAttribute>().Should().NotBeNull();
}
