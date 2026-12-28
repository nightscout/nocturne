using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Nocturne.API.Authorization;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Authorization;

[Trait("Category", "Unit")]
public class RequireSessionAttributeTests
{
    [Fact]
    public void Every_session_passes_and_no_other_credential_does()
    {
        AuthType[] sessions = [AuthType.SessionCookie, AuthType.LegacyJwt, AuthType.RemoteSession];

        foreach (var authType in Enum.GetValues<AuthType>())
            (Run(new AuthContext { IsAuthenticated = true, AuthType = authType }) is null)
                .Should().Be(sessions.Contains(authType), $"{authType}");
    }

    [Fact]
    public void A_session_opened_from_a_sign_in_link_passes() =>
        Run(new AuthContext { IsAuthenticated = true, AuthType = AuthType.SessionCookie, IsHandedOff = true })
            .Should().BeNull();

    private static IActionResult? Run(AuthContext auth)
    {
        var http = new DefaultHttpContext();
        http.Items["AuthContext"] = auth;
        var context = new AuthorizationFilterContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), []);
        new RequireSessionAttribute().OnAuthorization(context);
        return context.Result;
    }
}
