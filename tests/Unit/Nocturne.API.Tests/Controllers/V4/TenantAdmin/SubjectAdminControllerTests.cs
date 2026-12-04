using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.TenantAdmin;
using Nocturne.Core.Models.Authorization;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Tests.Controllers.V4.TenantAdmin;

[Trait("Category", "Unit")]
public sealed class SubjectAdminControllerTests
{
    private readonly Mock<ISubjectRepository> _subjects = new();

    private SubjectAdminController Controller() => new(_subjects.Object)
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
    };

    private Guid Arrange(bool isPlatformAdmin, int platformAdmins, SubjectKind kind = SubjectKind.Local)
    {
        var id = Guid.CreateVersion7();
        _subjects.Setup(s => s.GetAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(new SubjectRecord(
            id, "admin", "admin", null, null, null, true, false, false, kind, isPlatformAdmin, "approved", null, null,
            null, null, DateTime.UtcNow, DateTime.UtcNow, null, []));
        _subjects.Setup(s => s.CountPlatformAdminsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(platformAdmins);
        return id;
    }

    [Fact]
    public async Task Demoting_the_last_platform_admin_is_a_409_carrying_last_platform_admin()
    {
        var id = Arrange(isPlatformAdmin: true, platformAdmins: 1);

        var result = await Controller().SetPlatformAdmin(id, new SetPlatformAdminRequest(false));

        result.ShouldBeProblem(StatusCodes.Status409Conflict, "last_platform_admin");
        _subjects.Verify(s => s.UpdateAsync(It.IsAny<Guid>(), It.IsAny<SubjectEdit>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Demoting_one_of_several_platform_admins_is_allowed()
    {
        var id = Arrange(isPlatformAdmin: true, platformAdmins: 2);

        var result = await Controller().SetPlatformAdmin(id, new SetPlatformAdminRequest(false));

        result.Should().BeOfType<NoContentResult>();
        _subjects.Verify(s => s.UpdateAsync(id, It.Is<SubjectEdit>(e => e.IsPlatformAdmin == false), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_remote_account_is_not_found_and_its_flag_is_not_written(bool isPlatformAdmin)
    {
        var id = Arrange(isPlatformAdmin: false, platformAdmins: 1, SubjectKind.Remote);

        var result = await Controller().SetPlatformAdmin(id, new SetPlatformAdminRequest(isPlatformAdmin));

        result.Should().BeOfType<NotFoundResult>();
        _subjects.Verify(s => s.UpdateAsync(It.IsAny<Guid>(), It.IsAny<SubjectEdit>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static MethodInfo SetPlatformAdminAction =>
        typeof(SubjectAdminController).GetMethod(nameof(SubjectAdminController.SetPlatformAdmin))!;

    [Fact]
    public void SetPlatformAdmin_is_a_remote_command()
    {
        SetPlatformAdminAction.GetCustomAttribute<RemoteCommandAttribute>().Should().NotBeNull();
    }

    [Theory]
    [InlineData(StatusCodes.Status404NotFound)]
    [InlineData(StatusCodes.Status409Conflict)]
    public void SetPlatformAdmin_declares_its_refusals_as_problem_details(int status)
    {
        SetPlatformAdminAction.GetCustomAttributes<ProducesResponseTypeAttribute>()
            .Should().Contain(a => a.StatusCode == status && a.Type == typeof(ProblemDetails));
    }
}
