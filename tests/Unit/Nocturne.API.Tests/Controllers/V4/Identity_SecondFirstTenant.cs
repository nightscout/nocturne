// Target project: tests/Unit/Nocturne.API.Tests (folder Controllers/V4)
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V4;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Demo;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.Services.Connectors;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Controllers.V4;

/// <summary>
/// The instance step of first-run setup submitted a second time, with another slug, before the owner has a
/// credential. Setup must still be able to end.
/// </summary>
public sealed class Identity_SecondFirstTenant : IDisposable
{
    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqlite();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task A_second_instance_step_before_the_owner_exists_does_not_close_setup()
    {
        await AddTenantAsync("first-name");

        var tenantService = new Mock<ITenantService>();
        tenantService.Setup(s => s.ValidateSlugAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SlugValidationResult(true));
        tenantService.Setup(s => s.CreateWithoutOwnerAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string slug, string name, CancellationToken _) =>
                new TenantCreatedDto(await AddTenantAsync(slug), slug, name, true, DateTime.UtcNow));
        var controller = Controller(tenantService.Object);

        // Whether this is refused or adopts the first tenant is the fix's choice.
        await controller.CreateTenant(new SetupTenantRequest("second-name", "Second"), CancellationToken.None);

        // With setup open, an owner step with no challenge is refused for the challenge (400), not as closed (409).
        var owner = await controller.OwnerComplete(new SetupOwnerCompleteRequest(), CancellationToken.None);
        owner.Should().BeAssignableTo<ObjectResult>().Which.StatusCode
            .Should().Be(StatusCodes.Status400BadRequest, "nobody has an account yet, so setup is not complete");
    }

    private async Task<Guid> AddTenantAsync(string slug)
    {
        await using var db = _db.CreateContext();
        var id = Guid.CreateVersion7();
        db.Set<TenantEntity>().Add(new TenantEntity { Id = id, Slug = slug, DisplayName = slug, IsActive = true });
        await db.SaveChangesAsync();
        return id;
    }

    private SetupController Controller(ITenantService tenantService)
    {
        var factory = new Mock<IDbContextFactory<NocturneDbContext>>();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _db.CreateContext());
        var contexts = factory.Object.AsNocturneFactory();
        var tenants = new TenantRepository(contexts);
        var members = new TenantMembershipRepository(contexts, AccountLinkRoutes.Off);
        var subjects = new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System);
        var passkeys = Mock.Of<IPasskeyService>();
        var subjectService = new Mock<ISubjectService>().FindsLocalAccounts().Object;
        var memberService = new TenantMemberService(members, TimeProvider.System);
        var signIn = new SignInCompletion(
            Mock.Of<ITotpService>(), memberService, Mock.Of<ISessionService>(), subjectService, Mock.Of<IAuthAuditService>());

        return new SetupController(
            tenantService,
            passkeys,
            new PasskeyEnrolment(
                passkeys, Mock.Of<IPasskeyCredentialRepository>(), subjects, memberService, signIn,
                Mock.Of<IRecoveryCodeService>(), NullLogger<PasskeyEnrolment>.Instance),
            signIn,
            subjectService,
            subjects,
            tenants,
            members,
            Options.Create(new OidcOptions()),
            Mock.Of<IOidcAuthService>(),
            Options.Create(new OperatorConfiguration()),
            Mock.Of<IHttpClientFactory>(),
            new PlatformAdminBootstrapService(
                tenants, members, subjects, Options.Create(new PlatformOptions()),
                NullLogger<PlatformAdminBootstrapService>.Instance),
            new InstanceSetupState(tenants, subjects),
            NullLogger<SetupController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };
    }
}
