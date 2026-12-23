using Microsoft.AspNetCore.Http;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Extensions;

/// <summary>
/// What a change is judged on when the membership of its caller is read again under its locks: what both the start of
/// the request and that read give, and never more than the start of the request gave.
/// </summary>
[Trait("Category", "Unit")]
public class CallerUnderLocksTests
{
    private static readonly DateTime End = new(2026, 11, 22, 9, 0, 0, DateTimeKind.Utc);
    private static readonly string[] Manager = [Scope.MembersManage, Scope.GlucoseRead, Scope.TreatmentsReadWrite];

    private static TenantMemberAccess Access(string[] permissions, bool limited = false, DateTime? end = null) =>
        new(permissions.ToHashSet(), limited, end);

    private static TenantMembershipFacts Facts(TenantMemberAccess sum, TenantMemberAccess? direct) =>
        new(Guid.CreateVersion7(), sum, direct, null);

    private static TenantMembershipFacts Facts(TenantMemberAccess access) => Facts(access, access);

    private static HttpContext Request(
        TenantMemberAccess? access, AuthType authType = AuthType.SessionCookie, string[]? credentialScopes = null,
        bool credentialLimit = false) =>
        MemberRequests.Start(
            TestRequestServices.Build(clamped: false),
            new RequestMembership(
                Guid.CreateVersion7(), Guid.CreateVersion7(), access is null ? null : MembershipFacts.From(Facts(access))),
            authType, credentialScopes, credentialLimit);

    [Theory]
    [InlineData(AuthType.PlatformAccess)]
    [InlineData(AuthType.InstanceKey)]
    public void ACredentialHeldToNoMembershipIsNotReadAgain(AuthType authType) =>
        Request(access: null, authType).MemberCaller().Should().BeNull();

    [Fact]
    public void ACallerWhoHoldsTheSameKeepsWhatTheRequestResolved()
    {
        var request = Request(Access(Manager));
        var before = request.CallerGrantCeiling();

        request.MemberCaller()!.Covers(Facts(Access(Manager))).Should().BeTrue();

        request.CallerGrantCeiling().Should().BeSameAs(before);
    }

    [Fact]
    public void ACallerWhoWasGivenMoreIsStillJudgedOnWhatTheRequestResolved()
    {
        var request = Request(Access(Manager, limited: true, end: End));

        request.MemberCaller()!.Covers(Facts(Access([Scope.FullAccess]))).Should().BeTrue();

        var ceiling = request.CallerGrantCeiling()!;
        Scope.Satisfies(ceiling.Scopes, Scope.AuditManage).Should().BeFalse();
        ceiling.AccessEndsAt.Should().Be(End);
        ceiling.HistoryClamped.Should().BeTrue();
    }

    [Fact]
    public void ACallerWhoLostAPermissionIsJudgedOnWhatIsLeft()
    {
        var request = Request(Access(Manager));
        var lowered = Facts(Access([Scope.MembersManage, Scope.TreatmentsRead, Scope.AuditManage]));

        request.MemberCaller()!.Covers(lowered).Should().BeFalse();

        foreach (var scopes in new[] { request.GetGrantedScopes(), request.CallerGrantCeiling()!.Scopes })
        {
            Scope.Satisfies(scopes, Scope.MembersManage).Should().BeTrue();
            Scope.Satisfies(scopes, Scope.TreatmentsRead).Should().BeTrue();
            Scope.Satisfies(scopes, Scope.TreatmentsReadWrite).Should().BeFalse();
            Scope.Satisfies(scopes, Scope.GlucoseRead).Should().BeFalse();
            Scope.Satisfies(scopes, Scope.AuditManage).Should().BeFalse("the request never had it");
        }
        request.MemberCaller()!.Covers(lowered).Should().BeTrue("the change is judged on it now");
    }

    [Fact]
    public void ACallerWhoWasLimitedOrGivenAnEndGivesNoMoreThanThat()
    {
        var request = Request(Access(Manager));

        request.MemberCaller()!.Covers(Facts(Access(Manager, limited: true))).Should().BeFalse();
        request.CallerGrantCeiling()!.HistoryClamped.Should().BeTrue();

        request.MemberCaller()!.Covers(Facts(Access(Manager, limited: true, end: End))).Should().BeFalse();
        request.CallerGrantCeiling()!.AccessEndsAt.Should().Be(End);
    }

    [Fact]
    public void ACallerWhoseDirectAccessWentGivesNothing()
    {
        var request = Request(Access(Manager));

        request.MemberCaller()!.Covers(Facts(Access(Manager), direct: null)).Should().BeFalse();

        request.CallerGrantCeiling().Should().BeNull();
        request.MemberCaller()!.Covers(Facts(Access(Manager), direct: null)).Should().BeTrue();
    }

    [Theory]
    [InlineData(AuthType.OAuthAccessToken)]
    [InlineData(AuthType.ApiKey)]
    public void ACredentialKeepsItsOwnLimitsWhateverItsHolderHolds(AuthType authType)
    {
        var request = Request(
            Access(Manager), authType, credentialScopes: [Scope.GlucoseRead, Scope.TreatmentsRead], credentialLimit: true);

        request.MemberCaller()!.Covers(Facts(Access([Scope.FullAccess]))).Should().BeTrue();
        ShouldGiveOnlyWithin([Scope.GlucoseRead, Scope.TreatmentsRead]);

        request.MemberCaller()!.Covers(Facts(Access([Scope.MembersManage, Scope.TreatmentsReadWrite]))).Should().BeFalse();
        ShouldGiveOnlyWithin([Scope.TreatmentsRead]);

        void ShouldGiveOnlyWithin(string[] expected)
        {
            var ceiling = request.CallerGrantCeiling()!;
            ceiling.HistoryClamped.Should().BeTrue();
            new[] { Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TreatmentsReadWrite, Scope.MembersManage }
                .Where(scope => Scope.Satisfies(ceiling.Scopes, scope))
                .Should().Equal(expected);
        }
    }
}
