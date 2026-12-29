using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Nocturne.API.Authorization;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Authorization;

[Trait("Category", "Unit")]
public class OwnIdentityReadsTests
{
    [Theory]
    [InlineData(AuthType.SessionCookie, true)]
    [InlineData(AuthType.LegacyJwt, true)]
    [InlineData(AuthType.RemoteSession, true)]
    [InlineData(AuthType.PlatformAccess, true)]
    [InlineData(AuthType.OAuthAccessToken, false)]
    [InlineData(AuthType.DirectGrant, false)]
    [InlineData(AuthType.ApiKey, false)]
    [InlineData(AuthType.Guest, false)]
    [InlineData(AuthType.None, false)]
    public void ASessionReadsThemAndAnyOtherCredentialNeedsTheScope(AuthType type, bool withoutScope)
    {
        Reads(type).Should().Be(withoutScope);
        Reads(type, Scope.GlucoseReadWrite, Scope.HealthRead).Should().Be(withoutScope);
        Reads(type, Scope.IdentityRead).Should().BeTrue();
        Reads(type, Scope.FullAccess).Should().BeTrue();
    }

    private static bool Reads(AuthType type, params string[] scopes)
    {
        var context = new DefaultHttpContext();
        context.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, AuthType = type, Scopes = [.. scopes] };
        return OwnIdentityReads.Allowed(context);
    }
}
