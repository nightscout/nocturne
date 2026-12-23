using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Controllers.Admin;

public class TenantControllerAttachOidcTests
{
    private static readonly Guid ProviderId = Guid.NewGuid();

    private readonly Mock<ISubjectService> _subjectService = new();
    private readonly Mock<IOidcProviderService> _providers = new();
    private readonly TenantController _controller;

    public TenantControllerAttachOidcTests()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.InstanceKey,
            IsPlatformAdmin = true,
        };

        _controller = new TenantController(new Mock<ITenantService>().Object, new Mock<ITenantRoleService>().Object)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
        _providers.Setup(p => p.GetProviderByIdAsync(ProviderId))
            .ReturnsAsync(new OidcProvider { Id = ProviderId, IssuerUrl = "https://issuer.example" });
    }

    private static Mock<ISubjectRepository> LocalSubject(Guid subjectId)
    {
        var subjects = new Mock<ISubjectRepository>();
        subjects.Setup(s => s.GetSignInStateAsync(subjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubjectSignInState(IsActive: true, IsPlatformAdmin: false, SubjectKind.Local));
        return subjects;
    }

    private void VerifyNothingAttached() =>
        _subjectService.Verify(
            s => s.AttachOidcIdentityAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<OidcAccountName?>(), It.IsAny<string?>(), It.IsAny<OidcLinkAudit?>()),
            Times.Never);

    private static void AssertBadRequest(IActionResult result, string code, string detail)
    {
        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var problem = objectResult.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Extensions.Should().ContainKey("code").WhoseValue.Should().Be(code);
        problem.Detail.Should().Be(detail);
    }

    [Fact]
    public async Task AttachOidcIdentity_with_a_provider_id_that_names_no_provider_is_a_bad_request_and_attaches_nothing()
    {
        var local = Guid.NewGuid();

        var result = await _controller.AttachOidcIdentity(
            Guid.NewGuid(),
            local,
            new AdminAttachOidcRequest(Guid.NewGuid(), "oidc-sub", "https://issuer.example", null),
            _subjectService.Object,
            LocalSubject(local).Object,
            _providers.Object,
            CancellationToken.None);

        AssertBadRequest(result, AdminOidcAttachProblemCodes.UnknownProvider, "No sign-in provider has this id.");
        VerifyNothingAttached();
    }

    [Fact]
    public async Task AttachOidcIdentity_to_the_relay_is_a_bad_request_and_attaches_nothing()
    {
        var local = Guid.NewGuid();
        var relayId = Guid.NewGuid();
        _providers.Setup(p => p.GetProviderByIdAsync(relayId)).ReturnsAsync(new OidcProvider
        {
            Id = relayId, IssuerUrl = "https://relay.example/api/v1/signin", IsNocturneRelay = true,
        });

        var result = await _controller.AttachOidcIdentity(
            Guid.NewGuid(),
            local,
            new AdminAttachOidcRequest(relayId, "pairwise-sub", "https://relay.example/api/v1/signin", null),
            _subjectService.Object,
            LocalSubject(local).Object,
            _providers.Object,
            CancellationToken.None);

        AssertBadRequest(result, AdminOidcAttachProblemCodes.UnknownProvider, "No sign-in provider has this id.");
        VerifyNothingAttached();
    }

    [Fact]
    public async Task AttachOidcIdentity_with_an_issuer_that_is_not_the_providers_is_a_bad_request_and_attaches_nothing()
    {
        var local = Guid.NewGuid();

        var result = await _controller.AttachOidcIdentity(
            Guid.NewGuid(),
            local,
            new AdminAttachOidcRequest(ProviderId, "oidc-sub", "https://other-issuer.example", null),
            _subjectService.Object,
            LocalSubject(local).Object,
            _providers.Object,
            CancellationToken.None);

        AssertBadRequest(result, AdminOidcAttachProblemCodes.IssuerMismatch, "The issuer is not the issuer of this provider.");
        VerifyNothingAttached();
    }

    [Theory]
    [InlineData("https://issuer.example/")]
    [InlineData("  https://issuer.example  ")]
    public async Task AttachOidcIdentity_with_the_providers_issuer_in_another_stored_form_attaches_for_the_tenant_in_the_route(string issuer)
    {
        var tenantId = Guid.NewGuid();
        var local = Guid.NewGuid();
        _subjectService
            .Setup(s => s.AttachOidcIdentityAsync(local, ProviderId, "oidc-sub", issuer, null, false, null, null, new OidcLinkAudit(tenantId, null)))
            .ReturnsAsync((OidcLinkOutcome.Created, (Guid?)Guid.NewGuid()));

        var result = await _controller.AttachOidcIdentity(
            tenantId,
            local,
            new AdminAttachOidcRequest(ProviderId, "oidc-sub", issuer, null),
            _subjectService.Object,
            LocalSubject(local).Object,
            _providers.Object,
            CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
    }

    [Fact]
    public async Task AttachOidcIdentity_linked_to_another_subject_carries_the_code_an_external_client_reads()
    {
        _subjectService
            .Setup(s => s.AttachOidcIdentityAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<OidcAccountName?>(), It.IsAny<string?>(), It.IsAny<OidcLinkAudit?>()))
            .ReturnsAsync((OidcLinkOutcome.AlreadyLinkedToOther, (Guid?)null));
        var local = Guid.NewGuid();
        var subjects = new Mock<ISubjectRepository>();
        subjects.Setup(s => s.GetSignInStateAsync(local, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubjectSignInState(IsActive: true, IsPlatformAdmin: false, SubjectKind.Local));

        var result = await _controller.AttachOidcIdentity(
            Guid.NewGuid(),
            local,
            new AdminAttachOidcRequest(ProviderId, "oidc-sub", "https://issuer.example", null),
            _subjectService.Object,
            subjects.Object,
            _providers.Object,
            CancellationToken.None);

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var problem = objectResult.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Be("This provider account is already linked to another Nocturne user.");
        problem.Extensions.Should().ContainKey("error").WhoseValue.Should().Be("AlreadyLinkedToOther");
    }

    [Fact]
    public async Task AttachOidcIdentity_to_an_account_of_another_server_is_not_found_and_attaches_nothing()
    {
        var remote = Guid.NewGuid();
        var subjects = new Mock<ISubjectRepository>();
        subjects.Setup(s => s.GetSignInStateAsync(remote, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubjectSignInState(IsActive: true, IsPlatformAdmin: false, SubjectKind.Remote));

        var result = await _controller.AttachOidcIdentity(
            Guid.NewGuid(),
            remote,
            new AdminAttachOidcRequest(ProviderId, "oidc-sub", "https://issuer.example", null),
            _subjectService.Object,
            subjects.Object,
            _providers.Object,
            CancellationToken.None);

        result.Should().BeOfType<NotFoundResult>();
        _subjectService.Verify(
            s => s.AttachOidcIdentityAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<OidcAccountName?>(), It.IsAny<string?>(), It.IsAny<OidcLinkAudit?>()),
            Times.Never);
    }

    [Fact]
    public async Task AttachOidcIdentity_to_a_subject_with_no_row_is_not_found_and_attaches_nothing()
    {
        var result = await _controller.AttachOidcIdentity(
            Guid.NewGuid(),
            Guid.NewGuid(),
            new AdminAttachOidcRequest(ProviderId, "oidc-sub", "https://issuer.example", null),
            _subjectService.Object,
            Mock.Of<ISubjectRepository>(),
            _providers.Object,
            CancellationToken.None);

        result.Should().BeOfType<NotFoundResult>();
        _subjectService.Verify(
            s => s.AttachOidcIdentityAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<OidcAccountName?>(), It.IsAny<string?>(), It.IsAny<OidcLinkAudit?>()),
            Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Removing_a_members_last_factor_answers_409_with_the_code_a_client_reads(bool passkey)
    {
        var tenantId = Guid.NewGuid();
        var subjectId = Guid.NewGuid();
        var factorId = Guid.NewGuid();
        _subjectService.Setup(s => s.TryRemovePasskeyCredentialAsync(subjectId, factorId, tenantId))
            .ReturnsAsync(FactorRemovalResult.LastPrimaryFactor);
        _subjectService.Setup(s => s.TryRemoveOidcIdentityAsync(subjectId, factorId, tenantId))
            .ReturnsAsync(FactorRemovalResult.LastPrimaryFactor);

        var result = passkey
            ? await _controller.RemovePasskeyCredential(tenantId, subjectId, factorId, _subjectService.Object, CancellationToken.None)
            : await _controller.RemoveOidcIdentity(tenantId, subjectId, factorId, _subjectService.Object, CancellationToken.None);

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        var problem = objectResult.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().NotBeNullOrWhiteSpace();
        problem.Extensions.Should().ContainKey("error").WhoseValue.Should().Be("last_factor");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Removing_a_factor_the_member_does_not_have_answers_404(bool passkey)
    {
        var tenantId = Guid.NewGuid();
        var subjectId = Guid.NewGuid();
        var factorId = Guid.NewGuid();
        _subjectService.Setup(s => s.TryRemovePasskeyCredentialAsync(subjectId, factorId, tenantId))
            .ReturnsAsync(FactorRemovalResult.NotFound);
        _subjectService.Setup(s => s.TryRemoveOidcIdentityAsync(subjectId, factorId, tenantId))
            .ReturnsAsync(FactorRemovalResult.NotFound);

        var result = passkey
            ? await _controller.RemovePasskeyCredential(tenantId, subjectId, factorId, _subjectService.Object, CancellationToken.None)
            : await _controller.RemoveOidcIdentity(tenantId, subjectId, factorId, _subjectService.Object, CancellationToken.None);

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        objectResult.Value.Should().BeOfType<ProblemDetails>();
    }
}
