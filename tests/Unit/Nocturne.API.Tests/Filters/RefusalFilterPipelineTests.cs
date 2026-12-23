using System.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.GoldenFiles.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.SetupHub;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Filters;

/// <summary>
/// Runs the refusal filter through the real pipeline: it is registered for every controller, so any
/// action can carry a refusal a service throws. The setup hub's confirm action stands in for the
/// action, and its service throws what the rule under test names.
/// </summary>
[Trait("Category", "Unit")]
public class RefusalFilterPipelineTests : IClassFixture<GoldenFileWebAppFactory>
{
    private const string Confirm = "/api/v4/setup-hub/items/about/confirm";

    private const string Leak = "https://idp.example/token?code=s3cret-fragment&client_secret=hunter2";

    private readonly Mock<ISetupHubService> _setupHub = new();
    private readonly HttpClient _client;

    public RefusalFilterPipelineTests(GoldenFileWebAppFactory factory) =>
        _client = factory
            .WithWebHostBuilder(builder =>
                builder.ConfigureServices(services => services.AddScoped(_ => _setupHub.Object)))
            .CreateClient();

    private async Task<(HttpResponseMessage Response, string Body)> ConfirmThrowing(Exception exception)
    {
        _setupHub
            .Setup(s => s.ConfirmAboutAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(exception);

        var response = await _client.PostAsync(Confirm, null);
        return (response, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AnIdentityInputRefusal_Is400WithItsOwnText()
    {
        var (response, body) = await ConfirmThrowing(new InputRefusedException("Maximum of 5 active guest links reached."));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the body was: {0}", body);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem!.Status.Should().Be(400);
        problem.Title.Should().Be("Bad Request");
        problem.Detail.Should().Be("Maximum of 5 active guest links reached.");
    }

    [Fact]
    public async Task AnIdentityConflictRefusal_Is409WithItsOwnText()
    {
        var (response, body) = await ConfirmThrowing(new ConflictRefusedException("That install id belongs to another member."));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, "the body was: {0}", body);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem!.Status.Should().Be(409);
        problem.Title.Should().Be("Conflict");
        problem.Detail.Should().Be("That install id belongs to another member.");
    }

    [Fact]
    public async Task SecretEncryptionNotConfigured_IsTheCoded400WithAFixedDetail()
    {
        var (response, body) = await ConfirmThrowing(new SecretEncryptionNotConfiguredException());

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the body was: {0}", body);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem!.Status.Should().Be(400);
        problem.Title.Should().Be("Bad Request");
        problem.Detail.Should().Be(V4Problems.SecretEncryptionNotConfiguredDetail);
        Convert.ToString(problem.Extensions[ProblemCodeExtensions.CodeExtension]).Should().Be(V4Problems.SecretEncryptionNotConfiguredCode);
        body.Should().NotContain("instance key");
    }

    [Fact]
    public async Task AContendedTeamWrite_IsTheCoded409WithoutTheNameOfTheWrite()
    {
        var (response, body) = await ConfirmThrowing(new TeamWriteContendedException("probe", 5));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, "the body was: {0}", body);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem!.Status.Should().Be(409);
        Convert.ToString(problem.Extensions[ProblemCodeExtensions.CodeExtension]).Should().Be("team_changed_meanwhile");
        body.Should().NotContain("probe");
    }

    [Theory]
    [InlineData(typeof(ArgumentException))]
    [InlineData(typeof(InvalidOperationException))]
    public async Task AFrameworkExceptionWhoseTextHoldsAToken_IsA5xxCarryingNoText(Type exception)
    {
        var (response, body) = await ConfirmThrowing((Exception)Activator.CreateInstance(exception, Leak)!);

        ((int)response.StatusCode).Should().BeGreaterThanOrEqualTo(500, "the body was: {0}", body);
        body.Should().NotContain("s3cret-fragment").And.NotContain("hunter2");
    }
}
