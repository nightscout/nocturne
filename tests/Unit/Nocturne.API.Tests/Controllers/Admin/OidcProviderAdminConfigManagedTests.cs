using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Controllers.V4.TenantAdmin;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Controllers.Admin;

/// <summary>
/// While the providers come from configuration, no write endpoint changes a row: the next start's
/// sync owns them, and an update would store the configured secret.
/// </summary>
[Trait("Category", "Unit")]
public sealed class OidcProviderAdminConfigManagedTests
{
    private const string Code = "oidc_provider_config_managed";

    private readonly Guid _id = Guid.CreateVersion7();
    private readonly Mock<IOidcProviderService> _providers = new(MockBehavior.Strict);
    private readonly Mock<ISubjectRepository> _subjects = new(MockBehavior.Strict);
    private readonly OidcProviderAdminController _controller;

    public OidcProviderAdminConfigManagedTests()
    {
        _providers.SetupGet(p => p.IsConfigManaged).Returns(true);
        _controller = new OidcProviderAdminController(_providers.Object, _subjects.Object, Mock.Of<IHttpClientFactory>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<OidcProviderAdminController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    private void ShouldBeRefusedWithNothingWritten(IActionResult result)
    {
        var problem = result.ShouldBeProblem(StatusCodes.Status409Conflict, Code);
        problem.Detail.Should().Contain("configuration");
        _providers.Invocations.Select(i => i.Method.Name).Should().OnlyContain(name => name == "get_IsConfigManaged");
        _subjects.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task Create_is_refused() =>
        ShouldBeRefusedWithNothingWritten(await _controller.Create(new CreateOidcProviderRequest("Google", "https://accounts.google.com", "c")));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_is_refused(bool force) =>
        ShouldBeRefusedWithNothingWritten(
            await _controller.Update(_id, new UpdateOidcProviderRequest("Google", "https://accounts.google.com", "c"), force));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_is_refused(bool force) =>
        ShouldBeRefusedWithNothingWritten(await _controller.Delete(_id, force));

    [Fact]
    public async Task Enable_is_refused() =>
        ShouldBeRefusedWithNothingWritten(await _controller.Enable(_id));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disable_is_refused(bool force) =>
        ShouldBeRefusedWithNothingWritten(await _controller.Disable(_id, force));
}
