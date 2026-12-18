using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Tests.Controllers.Admin;

public class TenantControllerProvisionTests
{
    private readonly Mock<ITenantService> _tenantService = new();
    private readonly Mock<ITenantRoleService> _roleService = new();
    private const string RelayIssuer = "https://relay.nocturne.test/api/v1/signin";
    private static readonly IRelaySignIn RelaySignIn = Mock.Of<IRelaySignIn>(r => r.Issuer == RelayIssuer);
    private readonly TenantController _controller;

    public TenantControllerProvisionTests()
    {
        _controller = new TenantController(_tenantService.Object, _roleService.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
    }

    [Fact]
    public async Task Provision_WithPasskeyCredential_Returns201()
    {
        var credential = new ProvisionCredentialData(
            CredentialId: Convert.ToBase64String(new byte[32]),
            PublicKey: Convert.ToBase64String(new byte[64]),
            SignCount: 0,
            Transports: ["internal"],
            AaGuid: Guid.NewGuid(),
            SubjectId: null);

        var expected = new ProvisionResult(Guid.NewGuid(), Guid.NewGuid(), "test-slug");

        _tenantService
            .Setup(s => s.ProvisionWithOwnerAsync(
                "test-slug", "Test", "owner", "owner@test.com",
                credential, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);

        var request = new ProvisionRequest("test-slug", "Test", "owner", "owner@test.com", credential);

        var result = await _controller.Provision(request, RelaySignIn, CancellationToken.None);

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status201Created);
        objectResult.Value.Should().Be(expected);
    }

    [Fact]
    public async Task Provision_WithAnOwnerUsernameTheRulesRefuse_Returns400WithTheReason()
    {
        _tenantService
            .Setup(s => s.ProvisionWithOwnerAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<ProvisionCredentialData?>(), It.IsAny<ProvisionOidcIdentityData?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ProvisionRefusedException(UsernameRules.ReservedMessage));
        var credential = new ProvisionCredentialData(
            Convert.ToBase64String(new byte[32]), Convert.ToBase64String(new byte[64]), 0, ["internal"], null, null);

        var result = await _controller.Provision(
            new ProvisionRequest("test-slug", "Test", "admin", "owner@test.com", credential), RelaySignIn, CancellationToken.None);

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        objectResult.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be(UsernameRules.ReservedMessage);
    }

    [Fact]
    public void Provision_DeclaresItsBadRequestAsTheProblemDetailsItReturns()
    {
        var declared = typeof(TenantController).GetMethod(nameof(TenantController.Provision))!
            .GetCustomAttributes(typeof(ProducesResponseTypeAttribute), inherit: false)
            .Cast<ProducesResponseTypeAttribute>()
            .Single(a => a.StatusCode == StatusCodes.Status400BadRequest);

        declared.Type.Should().Be<ProblemDetails>();
    }

    [Fact]
    public async Task Provision_WithOidcIdentity_Returns201()
    {
        var oidcIdentity = new ProvisionOidcIdentityData(
            Provider: "Google",
            OidcSubjectId: "google-sub-123",
            Issuer: "https://accounts.google.com",
            Email: "owner@test.com",
            SubjectId: null);

        var expected = new ProvisionResult(Guid.NewGuid(), Guid.NewGuid(), "test-slug");

        _tenantService
            .Setup(s => s.ProvisionWithOwnerAsync(
                "test-slug", "Test", "owner", "owner@test.com",
                null, oidcIdentity, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);

        var request = new ProvisionRequest("test-slug", "Test", "owner", "owner@test.com", OidcIdentity: oidcIdentity);

        var result = await _controller.Provision(request, RelaySignIn, CancellationToken.None);

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status201Created);
        objectResult.Value.Should().Be(expected);
    }

    [Theory]
    [InlineData(RelayIssuer)]
    [InlineData(RelayIssuer + "/")]
    public async Task Provision_WithARelayIdentity_Returns400AndProvisionsNothing(string issuer)
    {
        var oidcIdentity = new ProvisionOidcIdentityData(
            Provider: "Nocturne Relay", OidcSubjectId: "pairwise-sub", Issuer: issuer, Email: null, SubjectId: null);
        var request = new ProvisionRequest("test-slug", "Test", "owner", "owner@test.com", OidcIdentity: oidcIdentity);

        var result = await _controller.Provision(request, RelaySignIn, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        _tenantService.Verify(
            s => s.ProvisionWithOwnerAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<ProvisionCredentialData?>(), It.IsAny<ProvisionOidcIdentityData?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Provision_NeitherCredentialNorOidc_Returns400()
    {
        var request = new ProvisionRequest("test-slug", "Test", "owner", "owner@test.com");

        var result = await _controller.Provision(request, RelaySignIn, CancellationToken.None);

        var badRequest = result.Should().BeOfType<ObjectResult>().Subject;
        badRequest.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        badRequest.Value.Should().BeOfType<ProblemDetails>()
            .Which.Detail.Should().Be("Either Credential or OidcIdentity must be provided");
    }

    [Fact]
    public async Task Provision_BothCredentialAndOidc_Returns400()
    {
        var credential = new ProvisionCredentialData(
            CredentialId: Convert.ToBase64String(new byte[32]),
            PublicKey: Convert.ToBase64String(new byte[64]),
            SignCount: 0,
            Transports: ["internal"],
            AaGuid: Guid.NewGuid(),
            SubjectId: null);

        var oidcIdentity = new ProvisionOidcIdentityData(
            Provider: "Google",
            OidcSubjectId: "google-sub-123",
            Issuer: "https://accounts.google.com",
            Email: "owner@test.com",
            SubjectId: null);

        var request = new ProvisionRequest("test-slug", "Test", "owner", "owner@test.com", credential, oidcIdentity);

        var result = await _controller.Provision(request, RelaySignIn, CancellationToken.None);

        var badRequest = result.Should().BeOfType<ObjectResult>().Subject;
        badRequest.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        badRequest.Value.Should().BeOfType<ProblemDetails>()
            .Which.Detail.Should().Be("Provide either Credential or OidcIdentity, not both");
    }
}
