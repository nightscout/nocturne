using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Authorization;

[Trait("Category", "Unit")]
public class PushTargetReadGuardTests
{
    private static readonly Guid Holder = Guid.NewGuid();
    private static readonly Guid Tenant = Guid.NewGuid();

    private static HttpContext Caller(AuthType type, string scope, string holds, string? clientId = null)
    {
        var context = new DefaultHttpContext();
        context.SetTenantContext(new TenantContext(Tenant, "default", "Default", IsActive: true, IsDemo: false));
        context.SetAuthContext(new AuthContext
        {
            IsAuthenticated = true, AuthType = type, SubjectId = Holder, TenantId = Tenant, ClientId = clientId,
        });
        context.SetGrantedScopes(Scope.Normalize([scope]));
        new RequestMembership(Holder, Tenant, new MembershipFacts(
            Guid.NewGuid(), new TenantMemberAccess(new HashSet<string> { holds }, false, null), null, null)).StoreOn(context);
        return context;
    }

    [Theory]
    [InlineData(AuthType.SessionCookie, Scope.TherapyReadWrite, Scope.TherapyReadWrite, null, true)]
    [InlineData(AuthType.OAuthAccessToken, Scope.TherapyReadWrite, Scope.FullAccess, "trio", true)]
    [InlineData(AuthType.DirectGrant, Scope.TherapyRead, Scope.FullAccess, null, true)]
    [InlineData(AuthType.ApiKey, Scope.TherapyRead, Scope.FullAccess, null, true)]
    [InlineData(AuthType.OAuthAccessToken, Scope.TherapyRead, Scope.TherapyReadWrite, null, true)]
    [InlineData(AuthType.DirectGrant, Scope.GlucoseRead, Scope.FullAccess, null, false)]
    [InlineData(AuthType.DirectGrant, Scope.TherapyRead, Scope.TherapyRead, null, false)]
    [InlineData(AuthType.OAuthAccessToken, Scope.TherapyRead, Scope.FullAccess, "reader-app", false)]
    [InlineData(AuthType.SessionCookie, Scope.TherapyRead, Scope.TherapyRead, null, false)]
    [InlineData(AuthType.Guest, Scope.TherapyRead, Scope.FullAccess, null, false)]
    public void ThePhone_IsReadByWhoWritesProfilesAndByTheTokensOfWhoDoes(
        AuthType type, string scope, string holds, string? clientId, bool reads) =>
        PushTargetReadGuard.MayRead(Caller(type, scope, holds, clientId)).Should().Be(reads);

    [Fact]
    public void ATokenWithoutAMembership_ReadsWhatItsOwnScopesDo()
    {
        var context = new DefaultHttpContext();
        context.SetTenantContext(new TenantContext(Tenant, "default", "Default", IsActive: true, IsDemo: false));
        context.SetAuthContext(new AuthContext
        {
            IsAuthenticated = true, AuthType = AuthType.DirectGrant, SubjectId = Holder, TenantId = Tenant,
        });
        context.SetGrantedScopes(Scope.Normalize([Scope.TherapyRead]));

        PushTargetReadGuard.MayRead(context).Should().BeFalse();
    }

    [Fact]
    public void ARedactedRow_KeepsEverythingButThePhone()
    {
        var settings = new TherapySettings
        {
            ProfileName = "Default",
            LoopSettings = new LoopProfileSettings { DeviceToken = "phone", BundleIdentifier = "phone", MaximumBolus = 7 },
            AdditionalProperties = new()
            {
                [ProfileUploaderFields.DeviceTokenKey] = "phone",
                [ProfileUploaderFields.BundleIdentifierKey] = "phone",
                [ProfileUploaderFields.TeamIdKey] = "phone",
                [ProfileUploaderFields.ExtensionDataKey] = new Dictionary<string, string> { ["watchDeviceToken"] = "phone" },
                [ProfileUploaderFields.RemoteCommandsKey] = new[] { "bolus" },
            },
        };

        var shown = PushTargetReadGuard.Redact(settings, Caller(AuthType.Guest, Scope.TherapyRead, Scope.FullAccess));

        JsonSerializer.Serialize(shown).Should().NotContain("phone").And.Contain("bolus");
        shown.LoopSettings!.MaximumBolus.Should().Be(7);
        settings.LoopSettings!.DeviceToken.Should().Be("phone");
        settings.AdditionalProperties.Should().HaveCount(5);
    }
}
