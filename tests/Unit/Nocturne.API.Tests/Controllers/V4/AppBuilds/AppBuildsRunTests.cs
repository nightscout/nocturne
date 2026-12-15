using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Controllers.V4.AppBuilds;
using Nocturne.API.Extensions;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.AppBuilds;
using Nocturne.API.Tests.Services.AppBuilds;
using Nocturne.Core.Contracts.AppBuilds;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.AppBuilds;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Controllers.V4.AppBuilds;

[Trait("Category", "Unit")]
public class AppBuildsRunTests
{
    private readonly FakeGitHub _github = new();
    private readonly Mock<IAppBuildLinkRepository> _links = new();

    public AppBuildsRunTests()
    {
        _links.Setup(l => l.GetAsync("aaps", It.IsAny<CancellationToken>())).ReturnsAsync(new AppBuildLink(
            "aaps", FakeGitHub.InstallationId, "alice", false, FakeGitHub.Repository, [FakeGitHub.Repository],
            Guid.NewGuid(), FakeGitHub.LinkerLogin, FakeGitHub.LinkerId, default, default));
    }

    [Fact]
    public async Task A_run_is_read_by_the_id_in_the_route()
    {
        _github.OnRun(77).OnRunJobs(77).OnRunArtifacts(77);

        var result = await Controller().GetAppBuildRun("aaps", "77", default);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<AppBuildRunDetails>()
            .Which.Run.Id.Should().Be(77);
    }

    [Fact]
    public async Task A_refusal_that_is_not_a_404_carries_its_code_too()
    {
        _links.Setup(l => l.GetAsync("aaps", It.IsAny<CancellationToken>())).ReturnsAsync(new AppBuildLink(
            "aaps", FakeGitHub.InstallationId, "alice", false, null, [FakeGitHub.Repository],
            Guid.NewGuid(), FakeGitHub.LinkerLogin, FakeGitHub.LinkerId, default, default));

        var result = await Controller().GetAppBuildRun("aaps", "77", default);

        var problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(409);
        var details = problem.Value.Should().BeOfType<ProblemDetails>().Subject;
        details.Detail.Should().Be(AppBuildException.RepositoryNotChosen);
        details.Extensions[ProblemCodeExtensions.CodeExtension].Should().Be(AppBuildException.RepositoryNotChosen);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-77")]
    [InlineData("+77")]
    [InlineData(" 77")]
    [InlineData("77/jobs")]
    [InlineData("77?x=1")]
    [InlineData("../../secrets")]
    [InlineData("7e3")]
    [InlineData("1,000")]
    [InlineData("99999999999999999999")]
    [InlineData("")]
    public async Task A_run_id_that_is_not_a_positive_whole_number_is_not_found_and_never_reaches_GitHub(string runId)
    {
        var result = await Controller().GetAppBuildRun("aaps", runId, default);

        var problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(404);
        var details = problem.Value.Should().BeOfType<ProblemDetails>().Subject;
        details.Detail.Should().Be(AppBuildException.RunNotFound);
        details.Extensions[ProblemCodeExtensions.CodeExtension].Should().Be(AppBuildException.RunNotFound,
            "the web app's generated wrapper forwards a 404's code, not its detail");
        _github.Requests.Should().BeEmpty();
    }

    private AppBuildsController Controller()
    {
        var tenant = new Mock<ITenantAccessor>();
        tenant.SetupGet(t => t.TenantId).Returns(Guid.NewGuid());
        var service = new AppBuildService(_links.Object, _github.CreateClient(),
            new AppBuildInstallState(new EphemeralDataProtectionProvider(), new MemoryCache(new MemoryCacheOptions()), TimeProvider.System),
            Options.Create(_github.Options), tenant.Object, _github.Time, NullLogger<AppBuildService>.Instance);

        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = Guid.NewGuid() };
        return new AppBuildsController(service, Options.Create(new BaseDomainOptions()))
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}
