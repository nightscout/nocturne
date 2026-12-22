using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Middleware;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Identity;

public sealed class RoleControllerNameCollisionTests
{
    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly Mock<ITenantRoleService> _roles = new();

    public RoleControllerNameCollisionTests()
    {
        _roles
            .Setup(s => s.GetRoleHoldersAsync(It.IsAny<Guid>(), It.IsAny<DateTime?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RoleHolders([], [], [], new HashSet<Guid>()));
        _roles
            .Setup(s => s.GetRoleByIdAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, Guid id, IReadOnlyCollection<string> _, CancellationToken _) =>
                new TenantRoleDto(id, "Night Shift", "night-shift", null, ["glucose.read"], false, 0, DateTime.UtcNow, true));
    }

    private RoleController BuildController()
    {
        var tenantAccessor = SettableTenantAccessor.Resolved(_tenantId);

        var httpContext = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLiveSession().BuildServiceProvider(),
        };
        httpContext.Items["GrantedScopes"] = (IReadOnlySet<string>)new HashSet<string>([Scope.RolesManage, "glucose.read"]);

        return new RoleController(_roles.Object, tenantAccessor)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };
    }

    private static void ShouldBeConflictProblem(IActionResult result, SaveRoleResult expected) =>
        result.ShouldBeProblem(StatusCodes.Status409Conflict, expected.ErrorCode, expected.ErrorDescription)
            .Title.Should().Be(expected.ErrorCode);

    [Theory]
    [InlineData(SaveRoleResult.NameTaken)]
    [InlineData(SaveRoleResult.NameReserved)]
    public async Task CreateRole_whenTheNameIsRefused_isAConflictProblem(string code)
    {
        var refusal = code == SaveRoleResult.NameTaken ? SaveRoleResult.Taken : SaveRoleResult.Reserved;
        _roles
            .Setup(s => s.CreateRoleAsync(
                _tenantId, "Owner", null, It.IsAny<List<string>>(),
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(refusal);

        var result = await BuildController()
            .CreateRole(new CreateRoleRequest("Owner", null, ["glucose.read"]), CancellationToken.None);

        ShouldBeConflictProblem(result, refusal);
    }

    [Theory]
    [InlineData(SaveRoleResult.NameTaken)]
    [InlineData(SaveRoleResult.NameReserved)]
    public async Task UpdateRole_whenTheNameIsRefused_isAConflictProblem(string code)
    {
        var refusal = code == SaveRoleResult.NameTaken ? SaveRoleResult.Taken : SaveRoleResult.Reserved;
        var roleId = Guid.CreateVersion7();
        _roles
            .Setup(s => s.UpdateRoleAsync(
                _tenantId, roleId, "Day Shift", null, It.IsAny<List<string>>(), It.IsAny<IReadOnlyList<string>>(),
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(refusal);

        var result = await BuildController()
            .UpdateRole(roleId, new UpdateRoleRequest("Day Shift", null, ["glucose.read"]), TestPublicAccessCache.Create(), CancellationToken.None);

        ShouldBeConflictProblem(result, refusal);
    }

    [Theory]
    [InlineData(SaveRoleResult.RoleHeldByTeam)]
    [InlineData(SaveRoleResult.RoleHeldByTeamOwnerOnly)]
    public async Task UpdateRole_ofARoleATeamHolds_isAConflictProblemWithItsCode(string code)
    {
        var refusal = code == SaveRoleResult.RoleHeldByTeam ? SaveRoleResult.HeldByTeam : SaveRoleResult.HeldByTeamOwnerOnly;
        var roleId = Guid.CreateVersion7();
        var editor = Guid.CreateVersion7();
        _roles
            .Setup(s => s.UpdateRoleAsync(
                _tenantId, roleId, "Nights", null, It.IsAny<List<string>>(),
                It.Is<IReadOnlyList<string>>(read => read.SequenceEqual(new[] { "glucose.read" })),
                It.IsAny<IReadOnlyCollection<string>>(), It.Is<CallerStanding?>(c => c != null && c.SubjectId == editor), It.IsAny<CancellationToken>()))
            .ReturnsAsync(refusal);
        var controller = BuildController();
        controller.HttpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true, AuthType = AuthType.SessionCookie, SubjectId = editor, TenantId = _tenantId,
            SessionId = LiveSession.Id,
        };
        var access = new TenantMemberAccess(new HashSet<string> { Scope.RolesManage, Scope.GlucoseRead }, false, null);
        new RequestMembership(editor, _tenantId, new MembershipFacts(Guid.CreateVersion7(), access, access, null))
            .StoreOn(controller.HttpContext);

        var result = await controller
            .UpdateRole(roleId, new UpdateRoleRequest("Nights", null, ["glucose.read"]), TestPublicAccessCache.Create(), CancellationToken.None);

        ShouldBeConflictProblem(result, refusal);
    }

    [Fact]
    public async Task UpdateRole_byAPlatformCredentialOfAPerson_isMadeAsNoMember()
    {
        var roleId = Guid.CreateVersion7();
        var person = Guid.CreateVersion7();
        var controller = BuildController();
        controller.HttpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true, AuthType = AuthType.PlatformAccess, SubjectId = person, TenantId = _tenantId,
        };
        new RequestMembership(person, _tenantId, null).StoreOn(controller.HttpContext);

        await controller.UpdateRole(
            roleId, new UpdateRoleRequest("Nights", null, []), TestPublicAccessCache.Create(), CancellationToken.None);

        _roles.Verify(
            s => s.UpdateRoleAsync(
                _tenantId, roleId, "Nights", null, It.IsAny<List<string>>(), It.IsAny<IReadOnlyList<string>>(),
                It.IsAny<IReadOnlyCollection<string>>(), null, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task CreateRole_whenSaved_isCreated()
    {
        var role = new TenantRoleDto(Guid.CreateVersion7(), "Night Shift", "night-shift", null, ["glucose.read"], false, 0, DateTime.UtcNow, true);
        _roles
            .Setup(s => s.CreateRoleAsync(
                _tenantId, "Night Shift", null, It.IsAny<List<string>>(),
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaveRoleResult.Saved(role));

        var result = await BuildController()
            .CreateRole(new CreateRoleRequest("Night Shift", null, ["glucose.read"]), CancellationToken.None);

        var created = result.Should().BeOfType<ObjectResult>().Subject;
        created.StatusCode.Should().Be(StatusCodes.Status201Created);
        created.Value.Should().Be(role);
    }

    [Fact]
    public async Task UpdateRole_whenTheRoleIsUnknown_isNotFound()
    {
        _roles
            .Setup(s => s.UpdateRoleAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<List<string>>(),
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SaveRoleResult?)null);

        var result = await BuildController()
            .UpdateRole(Guid.CreateVersion7(), new UpdateRoleRequest("x", null, ["glucose.read"]), TestPublicAccessCache.Create(), CancellationToken.None);

        result.Should().BeOfType<NotFoundResult>();
    }
}
