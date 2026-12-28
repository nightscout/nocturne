using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Controllers.V4.Identity;

/// <summary>
/// Invite management authorizes on the <c>members.invite</c> permission and scopes every call to
/// the request's tenant. These endpoints previously lived on the platform-admin
/// <c>TenantController</c>, whose class-level <c>[Authorize(Roles = "platform_admin")]</c> rejected
/// ordinary tenant members before the endpoint's own check ran — so no tenant could mint an invite
/// while the UI kept offering the button.
/// </summary>
public sealed class MemberInviteControllerAuthorizationTests : IDisposable
{
    private readonly NocturneDbContext _dbContext;
    private readonly Mock<IMemberInviteService> _inviteService = new();
    private readonly Mock<ITenantService> _tenantService = new();
    private readonly Mock<ITenantMemberService> _tenantMemberService = new();
    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly Guid _callerSubjectId = Guid.CreateVersion7();

    /// <summary>Effective permissions of the seeded Caretaker role, which excludes members.invite.</summary>
    private static readonly string[] CaretakerScopes =
        [.. RoleSeeds.Permissions[RoleSeeds.Caretaker]];

    public MemberInviteControllerAuthorizationTests()
    {
        _dbContext = TestDbContextFactory.CreateInMemoryContext();
        _dbContext.TenantId = _tenantId;
    }

    /// <summary>The gate a signed-in caller holding <paramref name="grantedScopes"/> meets on <paramref name="action"/>.</summary>
    private IActionResult? Gate(string action, params string[] grantedScopes) =>
        ActionGate.Evaluate(
            typeof(MemberInviteController),
            action,
            new HashSet<string>(grantedScopes),
            new AuthContext
            {
                IsAuthenticated = true,
                AuthType = AuthType.SessionCookie,
                SubjectId = _callerSubjectId,
                TenantId = _tenantId,
            });

    /// <summary>
    /// Builds the controller for a caller holding <paramref name="grantedScopes"/>, as
    /// <c>MemberScopeMiddleware</c> leaves the request.
    /// </summary>
    private MemberInviteController BuildController(params string[] grantedScopes)
    {
        var tenantAccessor = SettableTenantAccessor.Resolved(_tenantId);

        var httpContext = new DefaultHttpContext { RequestServices = TestRequestServices.Build(clamped: false) };
        httpContext.Items["GrantedScopes"] = (IReadOnlySet<string>)new HashSet<string>(grantedScopes);
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            SubjectId = _callerSubjectId,
            TenantId = _tenantId,
        };

        return new MemberInviteController(
            _inviteService.Object,
            _tenantService.Object,
            Mock.Of<ITenantRoleService>(r => r.GetRolePermissionsAsync(
                It.IsAny<Guid>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>())
                == Task.FromResult(new List<string>())),
            _tenantMemberService.Object,
            tenantAccessor,
            new TenantMembershipRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off))
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    private static CreateMemberInviteRequest ClinicianInvite(Guid roleId) => new()
    {
        RoleIds = [roleId],
        Label = "Dr. Smith",
        MaxUses = null,
    };

    /// <summary>
    /// The reported failure: a tenant owner who is not the instance's platform admin creates a
    /// multi-use clinician link. Superuser stands in for the Owner role, whose seeded permission
    /// set is <c>*</c>.
    /// </summary>
    [Fact]
    public async Task CreateInvite_asTenantOwner_createsTheInvite()
    {
        var roleId = Guid.CreateVersion7();
        var expected = new MemberInviteResult(
            Guid.CreateVersion7(), "tok", "https://example.test/join?token=tok", DateTime.UtcNow.AddDays(7), "Chris");
        _inviteService
            .Setup(s => s.CreateInviteAsync(
                _tenantId, _callerSubjectId, It.IsAny<IEnumerable<string>>(), It.IsAny<List<Guid>>(),
                It.IsAny<DateTime?>(), It.IsAny<string>(),
                It.IsAny<CallerStanding?>(),
                It.IsAny<List<string>?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<bool>()))
            .ReturnsAsync(new MemberInviteOutcome(expected, null));

        var controller = BuildController(Scope.FullAccess);

        var result = await controller.CreateInvite(ClinicianInvite(roleId), TimeProvider.System);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status201Created);
    }

    /// <summary>
    /// members.invite is what the members page gates its invite card on, so an Administrator
    /// holding it — but not the Owner role — has to be able to use the button it is shown.
    /// </summary>
    [Fact]
    public async Task CreateInvite_withMembersInviteButNotOwner_createsTheInvite()
    {
        var expected = new MemberInviteResult(
            Guid.CreateVersion7(), "tok", "https://example.test/join?token=tok", DateTime.UtcNow.AddDays(7), "Chris");
        _inviteService
            .Setup(s => s.CreateInviteAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<IEnumerable<string>>(), It.IsAny<List<Guid>>(),
                It.IsAny<DateTime?>(), It.IsAny<string>(),
                It.IsAny<CallerStanding?>(),
                It.IsAny<List<string>?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<bool>()))
            .ReturnsAsync(new MemberInviteOutcome(expected, null));

        var controller = BuildController(Scope.MembersInvite);

        var result = await controller.CreateInvite(ClinicianInvite(Guid.CreateVersion7()), TimeProvider.System);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status201Created);
    }

    /// <summary>
    /// Removal is destructive and newly reachable by a tenant rather than only a platform admin,
    /// so the permission gate is pinned in both directions.
    /// </summary>
    [Fact]
    public void RemoveMember_withoutMembersManage_isForbidden()
    {
        Gate(nameof(MemberInviteController.RemoveMember), Scope.MembersInvite)
            .ShouldBeScopeRefusal(Scope.MembersManage);
    }

    [Fact]
    public async Task RemoveMember_withMembersManage_removesFromTheRequestTenant()
    {
        var subjectId = Guid.CreateVersion7();
        _tenantService
            .Setup(s => s.RemoveMemberAsync(_tenantId, subjectId, It.IsAny<Func<TenantMemberRecord, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MemberRemovalResult(true));

        var controller = BuildController(Scope.MembersManage);

        var result = await controller.RemoveMember(subjectId, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        _tenantService.Verify(
            s => s.RemoveMemberAsync(_tenantId, subjectId, It.IsAny<Func<TenantMemberRecord, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "the tenant comes from the request, not from the caller");
    }

    [Theory]
    [InlineData(Scope.FullAccess)]
    [InlineData(Scope.MembersManage)]
    public async Task RemoveMember_ofTheCallersOwnSubject_isRefusedAndRemovesNothing(string scope)
    {
        var controller = BuildController(scope);

        var result = await controller.RemoveMember(_callerSubjectId, CancellationToken.None);

        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        problem.Value.Should().BeOfType<ProblemDetails>()
            .Which.Detail.Should().Contain("your own membership");
        _tenantService.Verify(
            s => s.RemoveMemberAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Func<TenantMemberRecord, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// The cloud billing service removes members with a service credential that carries no
    /// subject, so a missing subject is not the caller's own membership.
    /// </summary>
    [Fact]
    public async Task RemoveMember_withoutACallerSubject_stillRemoves()
    {
        var subjectId = Guid.CreateVersion7();
        _tenantService
            .Setup(s => s.RemoveMemberAsync(_tenantId, subjectId, It.IsAny<Func<TenantMemberRecord, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MemberRemovalResult(true));
        var controller = BuildController(Scope.MembersManage);
        controller.HttpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            SubjectId = null,
            TenantId = _tenantId,
        };

        var result = await controller.RemoveMember(subjectId, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        _tenantService.Verify(
            s => s.RemoveMemberAsync(_tenantId, subjectId, It.IsAny<Func<TenantMemberRecord, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// A tenant that removes its last owner locks itself out of a live site, so the refusal has to
    /// reach the member list rather than arrive as a bare status phrase.
    /// </summary>
    [Fact]
    public async Task RemoveMember_whenRefused_surfacesTheReason()
    {
        _tenantService
            .Setup(s => s.RemoveMemberAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Func<TenantMemberRecord, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MemberRemovalResult(false, "Cannot remove the only owner, or the last owner who can sign in"));

        var controller = BuildController(Scope.MembersManage);

        var result = await controller.RemoveMember(Guid.CreateVersion7(), CancellationToken.None);

        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var details = problem.Value.Should().BeOfType<ProblemDetails>().Subject;
        details.Detail.Should().Be("Cannot remove the only owner, or the last owner who can sign in");
    }

    /// <summary>
    /// The regression itself was a class-level <c>[Authorize(Roles = "platform_admin")]</c>, which
    /// the MVC filter pipeline applies before any action body runs — so invoking the action
    /// directly, as every other test here does, cannot see it. Assert on the attributes instead.
    /// </summary>
    [Fact]
    public void InviteEndpoints_carryNoRoleRestriction()
    {
        var controller = typeof(MemberInviteController);
        var members = new MemberInfo[]
        {
            controller,
            controller.GetMethod(nameof(MemberInviteController.CreateInvite))!,
            controller.GetMethod(nameof(MemberInviteController.ListInvites))!,
            controller.GetMethod(nameof(MemberInviteController.RevokeInvite))!,
        };

        var roleRestricted = members
            .SelectMany(m => m.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                .Where(a => !string.IsNullOrWhiteSpace(a.Roles))
                .Select(a => $"{m.Name} -> Roles = \"{a.Roles}\""))
            .ToList();

        roleRestricted.Should().BeEmpty(
            "invite management is gated on the members.invite permission; a role restriction "
            + "rejects ordinary tenant members before the permission check runs");
    }

    /// <summary>
    /// The platform-admin controller must not regain an invite route: a second copy behind
    /// <c>[Authorize(Roles = "platform_admin")]</c> is how the endpoints became unreachable.
    /// </summary>
    [Fact]
    public void TenantController_exposesNoInviteRoutes()
    {
        var inviteRoutes = typeof(Nocturne.API.Controllers.V4.PlatformAdmin.TenantController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>()
                .Where(a => a.Template?.Contains("invites", StringComparison.OrdinalIgnoreCase) == true)
                .Select(a => $"{m.Name} -> {a.Template}"))
            .ToList();

        inviteRoutes.Should().BeEmpty();
    }

    /// <summary>
    /// An instance-key caller clears the permission gate but carries no subject, and
    /// <c>MemberInviteEntity.CreatedBySubjectId</c> is a non-nullable FK. Answer 401 rather than
    /// dereferencing a null subject id.
    /// </summary>
    [Fact]
    public async Task CreateInvite_withoutASubject_isUnauthorized()
    {
        var controller = BuildController(Scope.FullAccess);
        controller.HttpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            SubjectId = null,
            TenantId = _tenantId,
        };

        var result = await controller.CreateInvite(ClinicianInvite(Guid.CreateVersion7()), TimeProvider.System);

        result.Should().BeOfType<UnauthorizedResult>();
        _inviteService.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(AuthType.PlatformAccess)]
    [InlineData(AuthType.InstanceKey)]
    [InlineData(AuthType.ApiKey)]
    public void CreateInvite_withACredentialThatIsNotASignIn_isForbidden(AuthType authType)
    {
        ActionGate.Evaluate(
            typeof(MemberInviteController),
            nameof(MemberInviteController.CreateInvite),
            new HashSet<string> { Scope.FullAccess },
            new AuthContext { IsAuthenticated = true, AuthType = authType, SubjectId = _callerSubjectId, TenantId = _tenantId })
            .Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task CreateInvite_byAMakerNoLongerInForce_isForbiddenWithItsCode()
    {
        RefusesTheInvite(MemberInviteCreationRefusal.MakerNotInForce);

        var result = await BuildController(Scope.MembersInvite)
            .CreateInvite(ClinicianInvite(Guid.CreateVersion7()), TimeProvider.System);

        result.ShouldBeProblem(
            StatusCodes.Status403Forbidden, "member_invite_maker_not_in_force",
            "Only a member with current access to this site can make an invite.");
    }

    [Fact]
    public async Task CreateInvite_byAMakerLeftWithATeamsAccess_isRefusedAsAccessFromATeam()
    {
        RefusesTheInvite(MemberInviteCreationRefusal.MakerAccessFromTeam);

        GrantCeilingAssertions.ShouldRefuseAsAccessFromTeam(await BuildController(Scope.MembersInvite)
            .CreateInvite(ClinicianInvite(Guid.CreateVersion7()), TimeProvider.System));
    }

    private void RefusesTheInvite(MemberInviteCreationRefusal refusal) =>
        _inviteService
            .Setup(s => s.CreateInviteAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<IEnumerable<string>>(), It.IsAny<List<Guid>>(),
                It.IsAny<DateTime?>(), It.IsAny<string>(),
                It.IsAny<CallerStanding?>(),
                It.IsAny<List<string>?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<bool>()))
            .ReturnsAsync(new MemberInviteOutcome(null, refusal));

    /// <summary>
    /// The caller's own scopes bound what the invite may confer. Passing the wrong set — or an
    /// empty one — would let the grant ceiling in the service pass everything.
    /// </summary>
    [Fact]
    public async Task CreateInvite_passesTheCallersScopesAsTheGrantCeiling()
    {
        _inviteService
            .Setup(s => s.CreateInviteAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<IEnumerable<string>>(), It.IsAny<List<Guid>>(),
                It.IsAny<DateTime?>(), It.IsAny<string>(),
                It.IsAny<CallerStanding?>(),
                It.IsAny<List<string>?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<bool>()))
            .ReturnsAsync(new MemberInviteOutcome(new MemberInviteResult(Guid.CreateVersion7(), "tok", "/join?token=tok", DateTime.UtcNow, "Chris"), null));

        var controller = BuildController(Scope.MembersInvite, Scope.GlucoseRead);

        await controller.CreateInvite(ClinicianInvite(Guid.CreateVersion7()), TimeProvider.System);

        _inviteService.Verify(s => s.CreateInviteAsync(
            It.IsAny<Guid>(), It.IsAny<Guid>(),
            It.Is<IEnumerable<string>>(scopes => scopes.OrderBy(x => x).SequenceEqual(
                new[] { Scope.GlucoseRead, Scope.MembersInvite }.OrderBy(x => x))),
            It.IsAny<List<Guid>>(), It.IsAny<DateTime?>(), It.IsAny<string>(), It.IsAny<CallerStanding?>(), It.IsAny<List<string>?>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<bool>()),
            Times.Once);
    }

    /// <summary>
    /// The join page is served per tenant, so the invite must be built on the host it was minted
    /// on. The configured base URL is the instance apex, which in Nocturne Cloud serves the
    /// marketing site — an invite built on it 404s for the invitee.
    /// </summary>
    [Fact]
    public async Task CreateInvite_buildsTheInviteOnTheRequestHost()
    {
        _inviteService
            .Setup(s => s.CreateInviteAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<IEnumerable<string>>(), It.IsAny<List<Guid>>(),
                It.IsAny<DateTime?>(), It.IsAny<string>(),
                It.IsAny<CallerStanding?>(),
                It.IsAny<List<string>?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int?>(),
                It.IsAny<bool>()))
            .ReturnsAsync(new MemberInviteOutcome(new MemberInviteResult(Guid.CreateVersion7(), "tok", "/join?token=tok", DateTime.UtcNow, "Chris"), null));

        var controller = BuildController(Scope.MembersInvite);
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("chris-natoli-aps.nocturne.run");

        await controller.CreateInvite(ClinicianInvite(Guid.CreateVersion7()), TimeProvider.System);

        _inviteService.Verify(s => s.CreateInviteAsync(
            It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<IEnumerable<string>>(), It.IsAny<List<Guid>>(),
            It.IsAny<DateTime?>(), "https://chris-natoli-aps.nocturne.run",
            It.IsAny<CallerStanding?>(),
            It.IsAny<List<string>?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int?>(),
            It.IsAny<bool>()),
            Times.Once);
    }

    [Fact]
    public async Task CreateInvite_buildsTheInviteOnTheConfiguredSiteOrigin()
    {
        _inviteService
            .Setup(s => s.CreateInviteAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<IEnumerable<string>>(), It.IsAny<List<Guid>>(),
                It.IsAny<DateTime?>(), It.IsAny<string>(),
                It.IsAny<CallerStanding?>(),
                It.IsAny<List<string>?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int?>(),
                It.IsAny<bool>()))
            .ReturnsAsync(new MemberInviteOutcome(new MemberInviteResult(Guid.CreateVersion7(), "tok", "/join?token=tok", DateTime.UtcNow, "Chris"), null));

        var controller = BuildController(Scope.MembersInvite);
        controller.HttpContext.RequestServices =
            TestRequestServices.Build(clamped: false, baseDomain: "nocturne.run:8443");
        controller.HttpContext.Request.Scheme = "http";
        controller.HttpContext.Request.Host = new HostString("chris.nocturne.run");
        controller.HttpContext.SetTenantContext(new TenantContext(_tenantId, "chris", "Chris", true, false));

        await controller.CreateInvite(ClinicianInvite(Guid.CreateVersion7()), TimeProvider.System);

        _inviteService.Verify(s => s.CreateInviteAsync(
            It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<IEnumerable<string>>(), It.IsAny<List<Guid>>(),
            It.IsAny<DateTime?>(), "https://chris.nocturne.run:8443",
            It.IsAny<CallerStanding?>(),
            It.IsAny<List<string>?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int?>(),
            It.IsAny<bool>()),
            Times.Once);
    }

    /// <summary>
    /// A member clamped to 24 hours cannot hand out unclamped access: the clamp is enforced in RLS
    /// and lifting it on an existing membership already needs members.manage.
    /// </summary>
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task CreateInvite_clampsTheInviteWhenTheCallerIsClamped(
        bool callerClamped, bool requested, bool expected)
    {
        _inviteService
            .Setup(s => s.CreateInviteAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<IEnumerable<string>>(), It.IsAny<List<Guid>>(),
                It.IsAny<DateTime?>(), It.IsAny<string>(),
                It.IsAny<CallerStanding?>(),
                It.IsAny<List<string>?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<bool>()))
            .ReturnsAsync(new MemberInviteOutcome(new MemberInviteResult(Guid.CreateVersion7(), "tok", "/join?token=tok", DateTime.UtcNow, "Chris"), null));

        var controller = BuildController(Scope.MembersInvite);
        controller.HttpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            SubjectId = _callerSubjectId,
            TenantId = _tenantId,
        };
        controller.HttpContext.RequestServices = TestRequestServices.Build(callerClamped);

        var invite = ClinicianInvite(Guid.CreateVersion7());
        invite.LimitTo24Hours = requested;

        await controller.CreateInvite(invite, TimeProvider.System);

        _inviteService.Verify(s => s.CreateInviteAsync(
            It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<IEnumerable<string>>(), It.IsAny<List<Guid>>(),
            It.IsAny<DateTime?>(), It.IsAny<string>(),
            It.IsAny<CallerStanding?>(),
            It.IsAny<List<string>?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int?>(), expected),
            Times.Once);
    }

    /// <summary>
    /// members.manage governs editing existing memberships; it does not imply the right to mint a
    /// new invite. Keeping the two atoms distinct is what makes the members page's own gate honest.
    /// </summary>
    [Fact]
    public void CreateInvite_withMembersManageAlone_isForbidden()
    {
        Gate(nameof(MemberInviteController.CreateInvite), Scope.MembersManage)
            .ShouldBeScopeRefusal(Scope.MembersInvite);
    }

    [Fact]
    public void CreateInvite_withoutMembersInvite_isForbidden()
    {
        Gate(nameof(MemberInviteController.CreateInvite), CaretakerScopes)
            .ShouldBeScopeRefusal(Scope.MembersInvite);
    }

    /// <summary>
    /// The tenant comes from the request's tenant context, not from the caller — there is no
    /// route id to point at someone else's tenant.
    /// </summary>
    [Fact]
    public async Task CreateInvite_scopesTheInviteToTheRequestTenant()
    {
        _inviteService
            .Setup(s => s.CreateInviteAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<IEnumerable<string>>(), It.IsAny<List<Guid>>(),
                It.IsAny<DateTime?>(), It.IsAny<string>(),
                It.IsAny<CallerStanding?>(),
                It.IsAny<List<string>?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<bool>()))
            .ReturnsAsync(new MemberInviteOutcome(new MemberInviteResult(Guid.CreateVersion7(), "tok", "/join?token=tok", DateTime.UtcNow, "Chris"), null));

        var controller = BuildController(Scope.MembersInvite);

        await controller.CreateInvite(ClinicianInvite(Guid.CreateVersion7()), TimeProvider.System);

        _inviteService.Verify(s => s.CreateInviteAsync(
            _tenantId, _callerSubjectId, It.IsAny<IEnumerable<string>>(), It.IsAny<List<Guid>>(),
            It.IsAny<DateTime?>(), It.IsAny<string>(),
            It.IsAny<CallerStanding?>(),
            It.IsAny<List<string>?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<bool>()),
            Times.Once);
    }

    /// <summary>
    /// The service reports a refused grant, and an out-of-range expiry, as an
    /// <see cref="InputRefusedException"/>, which the refusal filter answers with its own text.
    /// </summary>
    [Fact]
    public async Task CreateInvite_leavesTheServiceRefusalToTheRefusalFilter()
    {
        _inviteService
            .Setup(s => s.CreateInviteAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<IEnumerable<string>>(), It.IsAny<List<Guid>>(),
                It.IsAny<DateTime?>(), It.IsAny<string>(),
                It.IsAny<CallerStanding?>(),
                It.IsAny<List<string>?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<bool>()))
            .ThrowsAsync(new InputRefusedException("One or more role IDs do not belong to this tenant."));

        var controller = BuildController(Scope.MembersInvite);

        var create = () => controller.CreateInvite(ClinicianInvite(Guid.CreateVersion7()), TimeProvider.System);

        await create.Should().ThrowAsync<InputRefusedException>()
            .WithMessage("One or more role IDs do not belong to this tenant.");
    }

    [Fact]
    public async Task ListInvites_withMembersInvite_returnsTheTenantsInvites()
    {
        _inviteService.Setup(s => s.GetInvitesForTenantAsync(_tenantId)).ReturnsAsync([]);

        var controller = BuildController(Scope.MembersInvite);

        var result = await controller.ListInvites();

        result.Should().BeOfType<OkObjectResult>();
        _inviteService.Verify(s => s.GetInvitesForTenantAsync(_tenantId), Times.Once);
    }

    [Fact]
    public void ListInvites_withoutMembersInvite_isForbidden()
    {
        Gate(nameof(MemberInviteController.ListInvites), CaretakerScopes)
            .ShouldBeScopeRefusal(Scope.MembersInvite);
    }

    [Fact]
    public void RevokeInvite_withoutMembersInvite_isForbidden()
    {
        Gate(nameof(MemberInviteController.RevokeInvite), CaretakerScopes)
            .ShouldBeScopeRefusal(Scope.MembersInvite);
    }

    /// <summary>
    /// Revocation is bounded by the request tenant, so an invite id from another tenant answers
    /// 404 rather than deleting across the boundary.
    /// </summary>
    [Fact]
    public async Task RevokeInvite_scopesTheRevocationToTheRequestTenant()
    {
        var inviteId = Guid.CreateVersion7();
        _inviteService.Setup(s => s.RevokeInviteAsync(inviteId, _tenantId)).ReturnsAsync(false);

        var controller = BuildController(Scope.MembersInvite);

        var result = await controller.RevokeInvite(inviteId);

        result.Should().BeOfType<NotFoundResult>();
        _inviteService.Verify(s => s.RevokeInviteAsync(inviteId, _tenantId), Times.Once);
    }

    /// <summary>An invite as the tenant-bounded lookup returns it.</summary>
    private MemberInviteInfo Invite(
        bool isValid = true,
        bool isExpired = false,
        bool isRevoked = false,
        List<InviteUsageInfo>? usedBy = null) => new(
        Guid.CreateVersion7(),
        _tenantId,
        "Chris",
        "Chris",
        [],
        [Scope.GlucoseRead],
        "Dr. Smith",
        false,
        DateTime.UtcNow.AddDays(7),
        null,
        0,
        isValid,
        isExpired,
        isRevoked,
        DateTime.UtcNow,
        usedBy ?? [],
        [],
        [Scope.GlucoseRead], null);

    /// <summary>
    /// The invitee's browser resolves the tenant by host, and the invite belongs to exactly one
    /// tenant. Looking a token up unbounded would let tenant A's link be redeemed on tenant B.
    /// </summary>
    [Fact]
    public async Task GetInviteInfo_scopesTheLookupToTheRequestTenant()
    {
        _inviteService.Setup(s => s.GetInviteByTokenAsync("tok", _tenantId)).ReturnsAsync(Invite());

        var controller = BuildController();

        var result = await controller.GetInviteInfo("tok", CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        _inviteService.Verify(s => s.GetInviteByTokenAsync("tok", _tenantId), Times.Once);
    }

    /// <summary>
    /// The join page decides between "accept" and "register" from this. Session cookies are
    /// domain-wide, so an invitee who already follows another patient on the instance arrives
    /// signed in — and the general session state reports them unauthenticated here, because they
    /// are not a member of the tenant they are being invited to.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetInviteInfo_reportsTheSignedInViewer(bool alreadyMember)
    {
        _inviteService.Setup(s => s.GetInviteByTokenAsync("tok", _tenantId)).ReturnsAsync(Invite());
        _tenantMemberService
            .Setup(s => s.IsDirectMemberAsync(_callerSubjectId, _tenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(alreadyMember);

        var controller = BuildController();

        var result = await controller.GetInviteInfo("tok", CancellationToken.None);

        var info = result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<JoinInviteInfo>().Subject;
        info.Viewer.Should().NotBeNull();
        info.Viewer!.SubjectId.Should().Be(_callerSubjectId);
        info.Viewer.IsMember.Should().Be(alreadyMember);
    }

    /// <summary>
    /// The invitee with no account at all is the case that already worked; the page must still
    /// offer them registration.
    /// </summary>
    [Fact]
    public async Task GetInviteInfo_withoutASubject_reportsNoViewer()
    {
        _inviteService.Setup(s => s.GetInviteByTokenAsync("tok", _tenantId)).ReturnsAsync(Invite());

        var controller = BuildController();
        controller.HttpContext.Items["AuthContext"] = AuthContext.Unauthenticated();

        var result = await controller.GetInviteInfo("tok", CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<JoinInviteInfo>().Which.Viewer.Should().BeNull();
        _tenantMemberService.VerifyNoOtherCalls();
    }

    /// <summary>
    /// The accept page names the tenant and the inviter and lists what is being granted, so an
    /// invite that can still be accepted keeps returning all of it — the redaction below must not
    /// reach the case the page exists for.
    /// </summary>
    [Fact]
    public async Task GetInviteInfo_forAnAcceptableInvite_returnsWhatTheAcceptPageNeeds()
    {
        _inviteService.Setup(s => s.GetInviteByTokenAsync("tok", _tenantId)).ReturnsAsync(Invite());

        var controller = BuildController();

        var result = await controller.GetInviteInfo("tok", CancellationToken.None);

        var info = result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<JoinInviteInfo>().Subject;
        info.TenantName.Should().Be("Chris");
        info.CreatedByName.Should().Be("Chris");
        info.Permissions.Should().Equal(Scope.GlucoseRead);
        info.ExpiresAt.Should().BeAfter(DateTime.UtcNow);
        info.GrantsAccess.Should().BeTrue();
        info.IsViewOnlyForRecordsAndAccess.Should().BeTrue();
    }

    [Theory]
    [InlineData(Scope.AlertsReadWrite, true)]
    [InlineData(Scope.AlertsRead, false)]
    [InlineData(Scope.GlucoseRead, false)]
    public async Task GetInviteInfo_saysWhetherTheInviteesAcknowledgementReachesEveryone(string permission, bool everyone)
    {
        _inviteService.Setup(s => s.GetInviteByTokenAsync("tok", _tenantId)).ReturnsAsync(Invite() with { Permissions = [Scope.GlucoseRead, permission] });

        var controller = BuildController();

        var result = await controller.GetInviteInfo("tok", CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<JoinInviteInfo>().Which.AcknowledgesForEveryone.Should().Be(everyone);
    }

    [Fact]
    public async Task GetInviteInfo_carriesTheEndOfTheAccessTheInviteGives()
    {
        var end = DateTime.UtcNow.AddDays(30);
        _inviteService.Setup(s => s.GetInviteByTokenAsync("tok", _tenantId)).ReturnsAsync(Invite() with { AccessEndsAt = end });

        var controller = BuildController();

        var result = await controller.GetInviteInfo("tok", CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<JoinInviteInfo>().Which.AccessEndsAt.Should().Be(end);
    }

    /// <summary>
    /// Anyone holding the link reaches this anonymously. The invite's label is the inviter's own
    /// note, and the joiners are other people; the invitee needs neither.
    /// </summary>
    [Fact]
    public async Task GetInviteInfo_forAnAcceptableInvite_carriesNeitherTheLabelNorTheJoiners()
    {
        var joinedSubjectId = Guid.CreateVersion7();
        var invite = Invite(usedBy: [new InviteUsageInfo(joinedSubjectId, "Prior Joiner", DateTime.UtcNow)])
            with
        { Label = "Private label" };
        _inviteService.Setup(s => s.GetInviteByTokenAsync("tok", _tenantId)).ReturnsAsync(invite);

        var controller = BuildController();
        controller.HttpContext.Items["AuthContext"] = AuthContext.Unauthenticated();

        var result = await controller.GetInviteInfo("tok", CancellationToken.None);

        var body = JsonSerializer.Serialize(result.Should().BeOfType<OkObjectResult>().Which.Value);
        body.Should().NotContain("Private label");
        body.Should().NotContain("Prior Joiner");
        body.Should().NotContain(joinedSubjectId.ToString());
    }

    /// <summary>
    /// Every role on the invite was deleted and it carries no direct permission, so acceptance
    /// grants nothing. The page must not describe it as a view-only invite.
    /// </summary>
    [Fact]
    public async Task GetInviteInfo_whenTheInviteGrantsNothing_saysSo()
    {
        var invite = Invite() with { DirectPermissions = null, Permissions = [] };
        _inviteService.Setup(s => s.GetInviteByTokenAsync("tok", _tenantId)).ReturnsAsync(invite);

        var controller = BuildController();
        controller.HttpContext.Items["AuthContext"] = AuthContext.Unauthenticated();

        var result = await controller.GetInviteInfo("tok", CancellationToken.None);

        var info = result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<JoinInviteInfo>().Subject;
        info.GrantsAccess.Should().BeFalse();
        info.IsViewOnlyForRecordsAndAccess.Should().BeFalse();
    }

    [Fact]
    public async Task GetInviteInfo_ofAnInviteItsMakerMayNoLongerGive_answersItsCode()
    {
        _inviteService.Setup(s => s.GetInviteByTokenAsync("tok", _tenantId))
            .ReturnsAsync(Invite(isValid: false) with { MakerMayNotGive = true });

        var result = await BuildController().GetInviteInfo("tok", CancellationToken.None);

        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Extensions["code"]
            .Should().Be(IMemberInviteService.MakerMayNotGiveCode);
    }

    /// <summary>
    /// The token is the only thing gating this endpoint, and a link outlives the invite behind it.
    /// An invite that can no longer be accepted answers with the reason alone: the record names the
    /// tenant, the inviter, the roles and permissions being granted, and every subject that has
    /// already joined through it.
    /// <para>
    /// 400, like the acceptance refusal: the generated client passes a 400 ProblemDetails through
    /// to the join page, where the reason is shown; other 4xx statuses collapse to the generic
    /// message.
    /// </para>
    /// </summary>
    [Theory]
    [InlineData(true, false, "This invite has expired.")]
    [InlineData(false, true, "This invite has been revoked.")]
    [InlineData(false, false, "This invite has reached its maximum uses.")]
    public async Task GetInviteInfo_forAnUnacceptableInvite_returnsTheReasonAndNothingElse(
        bool isExpired, bool isRevoked, string expectedReason)
    {
        var joinedSubjectId = Guid.CreateVersion7();
        var invite = Invite(
            isValid: false,
            isExpired: isExpired,
            isRevoked: isRevoked,
            usedBy: [new InviteUsageInfo(joinedSubjectId, "Prior Joiner", DateTime.UtcNow)])
            with
        { TenantName = "Acme Clinic", CreatedByName = "Invite Author" };
        _inviteService.Setup(s => s.GetInviteByTokenAsync("tok", _tenantId)).ReturnsAsync(invite);

        var controller = BuildController();

        var result = await controller.GetInviteInfo("tok", CancellationToken.None);

        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var details = problem.Value.Should().BeOfType<ProblemDetails>().Subject;
        details.Detail.Should().Be(expectedReason);

        var body = JsonSerializer.Serialize(problem.Value);
        body.Should().NotContain("Acme Clinic");
        body.Should().NotContain("Invite Author");
        body.Should().NotContain("Prior Joiner");
        body.Should().NotContain(joinedSubjectId.ToString());
        body.Should().NotContain(Scope.GlucoseRead);
    }

    /// <summary>
    /// Membership is not consulted for an invite nobody can accept — the viewer block exists to
    /// let the page offer acceptance.
    /// </summary>
    [Fact]
    public async Task GetInviteInfo_forAnUnacceptableInvite_doesNotReportTheViewer()
    {
        _inviteService
            .Setup(s => s.GetInviteByTokenAsync("tok", _tenantId))
            .ReturnsAsync(Invite(isValid: false, isExpired: true));

        var controller = BuildController();

        await controller.GetInviteInfo("tok", CancellationToken.None);

        _tenantMemberService.VerifyNoOtherCalls();
    }

    /// <summary>
    /// The acceptance writes a membership, so it is bounded by the tenant the request resolved to
    /// rather than by the tenant the token names.
    /// </summary>
    [Fact]
    public async Task AcceptInvite_scopesTheAcceptanceToTheRequestTenant()
    {
        _inviteService
            .Setup(s => s.AcceptInviteAsync("tok", _callerSubjectId, _tenantId))
            .ReturnsAsync(new AcceptMemberInviteResult(true, MembershipId: Guid.CreateVersion7()));

        var controller = BuildController();

        var result = await controller.AcceptInvite("tok");

        result.Should().BeOfType<OkObjectResult>();
        _inviteService.Verify(s => s.AcceptInviteAsync("tok", _callerSubjectId, _tenantId), Times.Once);
    }

    /// <summary>
    /// The refusal reason is written for the invitee, so it is the reason and not the status
    /// phrase that has to survive the trip to the join page.
    /// </summary>
    [Fact]
    public async Task AcceptInvite_surfacesTheRefusalReason()
    {
        _inviteService
            .Setup(s => s.AcceptInviteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid>()))
            .ReturnsAsync(new AcceptMemberInviteResult(
                false, "already_member", "You are already a member of this tenant."));

        var controller = BuildController();

        var result = await controller.AcceptInvite("tok");

        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var details = problem.Value.Should().BeOfType<ProblemDetails>().Subject;
        details.Detail.Should().Be("You are already a member of this tenant.");
    }

    /// <summary>
    /// <see cref="InviteTokenAuthorizedAttribute"/> suspends the tenant-membership requirement for
    /// the action it marks, and an exempted endpoint carries no permission gate of its own — the
    /// invite token is the only thing authorizing the caller. Pin the exact set: a third endpoint
    /// acquiring the marker is a non-member gaining a capability, and would be invisible in review.
    /// </summary>
    [Fact]
    public void OnlyTheJoinEndpointsCarryTheInviteTokenExemption()
    {
        var marked = typeof(MemberInviteController).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttribute<InviteTokenAuthorizedAttribute>(inherit: true) != null)
            .Select(m => $"{m.DeclaringType!.Name}.{m.Name}")
            .OrderBy(n => n)
            .ToList();

        marked.Should().Equal(
            $"{nameof(MemberInviteController)}.{nameof(MemberInviteController.AcceptInvite)}",
            $"{nameof(MemberInviteController)}.{nameof(MemberInviteController.GetInviteInfo)}");
    }

    /// <summary>
    /// The exemption is keyed on the <c>{token}</c> route value, so a marked action whose route
    /// does not carry one can never be exempted — and would silently 401 every invitee.
    /// </summary>
    [Fact]
    public void EveryExemptedEndpointTakesTheTokenInItsRoute()
    {
        var routesWithoutToken = typeof(MemberInviteController).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttribute<InviteTokenAuthorizedAttribute>(inherit: true) != null)
            .Where(m => !m.GetCustomAttributes<HttpMethodAttribute>().Any(
                a => a.Template?.Contains(
                    $"{{{InviteTokenAuthorizedAttribute.TokenRouteValue}}}", StringComparison.Ordinal) == true))
            .Select(m => $"{m.DeclaringType!.Name}.{m.Name}")
            .ToList();

        routesWithoutToken.Should().BeEmpty();
    }

    private static readonly DateTimeOffset AccessEndNow = new(2026, 11, 22, 9, 0, 0, TimeSpan.Zero);

    private async Task<(IActionResult Result, DateTime? Passed)> CreateInviteEndingAsync(
        DateTime? callerAccessEndsAt, DateTimeOffset? requested)
    {
        DateTime? passed = null;
        _inviteService
            .Setup(s => s.CreateInviteAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<IEnumerable<string>>(), It.IsAny<List<Guid>>(),
                It.IsAny<DateTime?>(), It.IsAny<string>(), It.IsAny<CallerStanding?>(), It.IsAny<List<string>?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<bool>()))
            .Callback(new InvocationAction(i => passed = (DateTime?)i.Arguments[4]))
            .ReturnsAsync(new MemberInviteOutcome(new MemberInviteResult(Guid.CreateVersion7(), "tok", "/join?token=tok", DateTime.UtcNow, "Chris"), null));

        var controller = BuildController(Scope.MembersInvite);
        new RequestMembership(
                _callerSubjectId,
                _tenantId,
                new MembershipFacts(Guid.CreateVersion7(), new TenantMemberAccess(new HashSet<string> { Scope.MembersInvite }, false, callerAccessEndsAt), new TenantMemberAccess(new HashSet<string> { Scope.MembersInvite }, false, callerAccessEndsAt), null))
            .StoreOn(controller.HttpContext);
        var invite = ClinicianInvite(Guid.CreateVersion7());
        invite.AccessEndsAt = requested;

        return (await controller.CreateInvite(invite, new FakeTimeProvider(AccessEndNow)), passed);
    }

    [Fact]
    public async Task CreateInvite_byACallerWhoseAccessEnds_inheritsTheirEndWhenItNamesNone()
    {
        var (_, passed) = await CreateInviteEndingAsync(AccessEndNow.UtcDateTime.AddDays(10), requested: null);

        passed.Should().Be(AccessEndNow.UtcDateTime.AddDays(10));
    }

    [Fact]
    public async Task CreateInvite_byACallerWhoseAccessEnds_passesAnEarlierEnd()
    {
        var (_, passed) = await CreateInviteEndingAsync(AccessEndNow.UtcDateTime.AddDays(10), AccessEndNow.AddDays(2));

        passed.Should().Be(AccessEndNow.UtcDateTime.AddDays(2));
    }

    [Fact]
    public async Task CreateInvite_byACallerWhoseAccessEnds_refusesALaterEnd()
    {
        var (result, passed) = await CreateInviteEndingAsync(AccessEndNow.UtcDateTime.AddDays(10), AccessEndNow.AddDays(11));

        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be(HttpContextExtensions.AccessEndCeilingDetail);
        passed.Should().BeNull("no invite was created");
        _inviteService.Invocations.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(500)]
    public async Task CreateInvite_byACallerWithNoEnd_passesWhatItAsksFor(int? daysAhead)
    {
        var requested = daysAhead is { } days ? AccessEndNow.AddDays(days) : (DateTimeOffset?)null;

        var (result, passed) = await CreateInviteEndingAsync(callerAccessEndsAt: null, requested);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status201Created);
        passed.Should().Be(requested?.UtcDateTime);
    }

    [Fact]
    public async Task CreateInvite_refusesAnEndAtOrBeforeNow()
    {
        var (result, _) = await CreateInviteEndingAsync(callerAccessEndsAt: null, AccessEndNow);

        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be(AccessEndRequest.PastDetail);
        _inviteService.Invocations.Should().BeEmpty();
    }

    [Theory]
    [InlineData(nameof(MemberInviteController.UpdateMember))]
    [InlineData(nameof(MemberInviteController.SetMemberAccessEnd))]
    public void ChangingAMember_withoutMembersManage_isForbidden(string action)
    {
        Gate(action, Scope.MembersInvite)
            .ShouldBeScopeRefusal(Scope.MembersManage);
    }

    public void Dispose() => _dbContext.Dispose();
}
