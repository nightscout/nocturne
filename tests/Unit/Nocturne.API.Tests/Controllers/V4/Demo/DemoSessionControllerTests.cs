using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Controllers.V4.Demo;
using Nocturne.API.Services.Demo;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.Demo;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Xunit;
using Nocturne.API.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.API.Services.Caching;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Controllers.V4.Demo;

/// <summary>
/// Gating tests for the demo sign-in endpoint. The endpoint hands an anonymous
/// visitor a real session, so every guard that keeps it off non-demo tenants and
/// off the public share host is load-bearing.
/// </summary>
public class DemoSessionControllerTests : IDisposable
{
    private readonly SqliteTestDatabase _db;
    private readonly Mock<ISessionService> _sessionService = new();

    public DemoSessionControllerTests()
    {
        _db = TestDbContextFactory.CreateSqlite();

        _sessionService
            .Setup(s => s.IssueSessionAsync(
                It.IsAny<Guid>(), It.IsAny<SessionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SessionTokenPair("access", "refresh", 3600, Guid.Empty));
    }

    [Fact]
    public async Task CreateSession_IssuesSessionAndRedirects_ForDemoTenantWithDemoMember()
    {
        var tenantId = SeedTenant(isDemo: true, withDemoMember: true);
        var controller = BuildController(tenantId, isDemo: true);

        var result = await controller.CreateSession(redirect: "/reports", format: null, persona: null, CancellationToken.None);

        result.Should().BeOfType<RedirectResult>()
            .Which.Url.Should().Be("/reports");
        _sessionService.Verify(
            s => s.IssueSessionAsync(It.IsAny<Guid>(), It.IsAny<SessionContext>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task CreateSession_ReturnsNotFound_ForNonDemoTenant()
    {
        var tenantId = SeedTenant(isDemo: false, withDemoMember: true);
        var controller = BuildController(tenantId, isDemo: false);

        var result = await controller.CreateSession(redirect: null, format: null, persona: null, CancellationToken.None);

        result.Should().BeOfType<NotFoundResult>();
        VerifyNoSessionIssued();
    }

    [Fact]
    public async Task CreateSession_ReturnsNotFound_OnShareHost()
    {
        var tenantId = SeedTenant(isDemo: true, withDemoMember: true);
        var controller = BuildController(tenantId, isDemo: true, shareAccess: true);

        var result = await controller.CreateSession(redirect: null, format: null, persona: null, CancellationToken.None);

        result.Should().BeOfType<NotFoundResult>();
        VerifyNoSessionIssued();
    }

    [Fact]
    public async Task CreateSession_ReturnsNotFound_WhenDemoTenantHasNoDemoMember()
    {
        var tenantId = SeedTenant(isDemo: true, withDemoMember: false);
        var controller = BuildController(tenantId, isDemo: true);

        var result = await controller.CreateSession(redirect: null, format: null, persona: null, CancellationToken.None);

        result.Should().BeOfType<NotFoundResult>();
        VerifyNoSessionIssued();
    }

    [Fact]
    public async Task CreateSession_IgnoresOffSiteRedirect()
    {
        var tenantId = SeedTenant(isDemo: true, withDemoMember: true);
        var controller = BuildController(tenantId, isDemo: true);

        var result = await controller.CreateSession(
            redirect: "https://evil.example/steal", format: null, persona: null, CancellationToken.None);

        result.Should().BeOfType<RedirectResult>()
            .Which.Url.Should().Be("/");
    }

    [Fact]
    public async Task CreateSession_RecordsNoVisitorIpOrUserAgent()
    {
        // Every visitor shares this subject, and /api/v4/account/sessions is readable by any
        // member of it — so recording the caller's address would show each visitor where
        // everyone else currently using the demo is connecting from. Asserted rather than left
        // to the absence of an argument, because putting IpAddress back would break nothing.
        var tenantId = SeedTenant(isDemo: true, withDemoMember: true);
        var controller = BuildController(tenantId, isDemo: true);

        await controller.CreateSession(redirect: null, format: null, persona: null, CancellationToken.None);

        _sessionService.Verify(
            s => s.IssueSessionAsync(
                It.IsAny<Guid>(),
                It.Is<SessionContext>(c => c.IpAddress == null && c.UserAgent == null),
                It.IsAny<CancellationToken>()),
            Times.Once,
            "a shared account must not accumulate the addresses of the people using it");
    }

    /// <summary>
    /// Holding the demo membership must not be enough on its own — the subject has to carry the flag
    /// too. Nothing downstream of the lookup re-examines whose subject it resolved, so without the
    /// check a real account under that username would be handed a session to whoever asked.
    /// </summary>
    [Fact]
    public async Task CreateSession_ReturnsNotFound_WhenTheDemoMemberIsNotADemoSubject()
    {
        var tenantId = SeedTenant(isDemo: true, withDemoMember: true);

        // Mutate only the flag: the membership still matches on username, so nothing but the
        // flag can account for the 404.
        await using (var db = _db.CreateContext())
        {
            var subject = await db.Subjects.SingleAsync(s => s.IsDemoSubject);
            subject.IsDemoSubject = false;
            await db.SaveChangesAsync();
        }

        var controller = BuildController(tenantId, isDemo: true);

        var result = await controller.CreateSession(redirect: null, format: null, persona: null, CancellationToken.None);

        result.Should().BeOfType<NotFoundResult>();
        VerifyNoSessionIssued();
    }

    [Fact]
    public async Task CreateSession_SignsInTheClinicPersona_AsClinic()
    {
        var tenantId = SeedTenant(isDemo: true, withDemoMember: true);
        var persona = SeedClinic(tenantId, personaIsDemoSubject: true);
        var controller = BuildController(tenantId, isDemo: true);

        var result = await controller.CreateSession(
            redirect: "/people", format: null, persona: DemoClinic.SessionPersona, CancellationToken.None);

        result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be("/people");
        _sessionService.Verify(
            s => s.IssueSessionAsync(persona, It.IsAny<SessionContext>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateSession_ReturnsNotFound_WhenTheClinicStaffIsNotADemoSubject()
    {
        var tenantId = SeedTenant(isDemo: true, withDemoMember: true);
        SeedClinic(tenantId, personaIsDemoSubject: false);
        var controller = BuildController(tenantId, isDemo: true);

        var result = await controller.CreateSession(
            redirect: null, format: null, persona: DemoClinic.SessionPersona, CancellationToken.None);

        result.Should().BeOfType<NotFoundResult>();
        VerifyNoSessionIssued();
    }

    [Fact]
    public async Task CreateSession_ReturnsNotFound_AsClinic_BeforeTheClinicIsProvisioned()
    {
        var tenantId = SeedTenant(isDemo: true, withDemoMember: true);
        var controller = BuildController(tenantId, isDemo: true);

        var result = await controller.CreateSession(
            redirect: null, format: null, persona: DemoClinic.SessionPersona, CancellationToken.None);

        result.Should().BeOfType<NotFoundResult>();
        VerifyNoSessionIssued();
    }

    [Theory]
    [InlineData("manager")]
    [InlineData("Clinic")]
    public async Task CreateSession_ReturnsNotFound_ForAnyOtherPersona(string persona)
    {
        var tenantId = SeedTenant(isDemo: true, withDemoMember: true);
        SeedClinic(tenantId, personaIsDemoSubject: true);
        var controller = BuildController(tenantId, isDemo: true);

        var result = await controller.CreateSession(redirect: null, format: null, persona, CancellationToken.None);

        result.Should().BeOfType<NotFoundResult>();
        VerifyNoSessionIssued();
    }

    /// <summary>
    /// A person tenant is a demo tenant with no demo member, so the member lookup alone would 404; the clinic's
    /// persona is a member of it, so only the host check keeps <c>as=clinic</c> off it.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(DemoClinic.SessionPersona)]
    public async Task CreateSession_ReturnsNotFound_OnAClinicPersonsTenant(string? persona)
    {
        var hostId = SeedTenant(isDemo: true, withDemoMember: true);
        SeedClinic(hostId, personaIsDemoSubject: true);
        var personId = SeedTenant(isDemo: true, withDemoMember: true, kind: DemoTenantKind.Person, slug: "demo-john");
        var controller = BuildController(personId, isDemo: true);

        var result = await controller.CreateSession(redirect: null, format: null, persona, CancellationToken.None);

        result.Should().BeOfType<NotFoundResult>();
        VerifyNoSessionIssued();
    }

    [Fact]
    public async Task CreateSession_ReturnsTokenPair_WhenFormatIsJson()
    {
        var tenantId = SeedTenant(isDemo: true, withDemoMember: true);
        var controller = BuildController(tenantId, isDemo: true);

        var result = await controller.CreateSession(redirect: null, format: "json", persona: null, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<DemoSessionResponse>()
            .Which.AccessToken.Should().Be("access");
    }

    private Guid SeedTenant(bool isDemo, bool withDemoMember, string kind = DemoTenantKind.Host, string? slug = null)
    {
        using var db = _db.CreateContext();

        var tenant = new TenantEntity
        {
            Id = Guid.CreateVersion7(),
            Slug = slug ?? (isDemo ? "demo" : "real"),
            DisplayName = isDemo ? "Nocturne Demo" : "Real Tenant",
            IsActive = true,
            IsDemo = isDemo,
        };
        db.Add(tenant);
        if (isDemo)
            db.TenantDemoConfigs.Add(new TenantDemoConfigEntity { TenantId = tenant.Id, Kind = kind });

        if (withDemoMember)
        {
            var subject = new SubjectEntity
            {
                Id = Guid.CreateVersion7(),
                Name = DemoTenantService.DemoMemberName,
                IsActive = true,
                // As provisioning creates it. The lookup requires the flag, not just the
                // membership, so seeding it false would model a state the endpoint refuses.
                IsDemoSubject = true,
            };
            db.Subjects.Add(subject);
            db.TenantMembers.Add(new TenantMemberEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                SubjectId = subject.Id,
                Username = DemoTenantService.DemoMemberUsername,
            });
        }

        db.SaveChanges();
        return tenant.Id;
    }

    /// <summary>The host's clinic team, with one staff member, whom it returns.</summary>
    private Guid SeedClinic(Guid hostId, bool personaIsDemoSubject)
    {
        using var db = _db.CreateContext();
        var team = new TeamEntity { Id = Guid.CreateVersion7(), Name = DemoClinic.TeamName };
        var persona = new SubjectEntity
        {
            Id = Guid.CreateVersion7(), Name = DemoClinic.PersonaName, IsActive = true, IsDemoSubject = personaIsDemoSubject,
        };
        db.Teams.Add(team);
        db.Subjects.Add(persona);
        db.TeamMembers.Add(new TeamMemberEntity
        {
            Id = Guid.CreateVersion7(), TeamId = team.Id, SubjectId = persona.Id, Kind = TeamMemberKind.Staff,
        });
        db.TenantDemoConfigs.Single(c => c.TenantId == hostId).ClinicTeamId = team.Id;
        db.SaveChanges();
        return persona.Id;
    }

    private IDbContextFactory<NocturneDbContext> BuildDbFactory()
    {
        var dbFactory = new Mock<IDbContextFactory<NocturneDbContext>>();
        dbFactory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _db.CreateContext());
        return dbFactory.Object;
    }

    private DemoSessionController BuildController(Guid tenantId, bool isDemo, bool shareAccess = false)
    {
        var demoTenantService = new DemoTenantService(
            BuildDbFactory().AsNocturneFactory(), new TenantRepository(BuildDbFactory().AsNocturneFactory()), new TenantMembershipRepository(BuildDbFactory().AsNocturneFactory(), AccountLinkRoutes.Off), new SubjectRepository(BuildDbFactory().AsNocturneFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            Mock.Of<ISubjectDeletion>(),
            new EfFirstPartyTokenRepository(BuildDbFactory().AsNocturneFactory()),
            new Mock<ITenantService>().Object,
            TestPublicAccessCache.Create(),
            Mock.Of<ITenantCache>(),
            TimeProvider.System,
            new Mock<ILogger<DemoTenantService>>().Object, AccountLinkRoutes.Off,
            new Nocturne.API.Services.Auth.GrantRevocationService(new Nocturne.API.Services.Auth.GuestSessionCacheService(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())), new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())),
            new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
            Mock.Of<IPeopleViewRepository>(),
            Mock.Of<IFlagRuleRepository>(),
            new Nocturne.API.Tests.Services.Demo.InMemoryGoals(TimeProvider.System).Scopes());

        var controller = new DemoSessionController(
            demoTenantService,
            SettableTenantAccessor.Resolved(tenantId: tenantId, isDemo: isDemo),
            _sessionService.Object,
            Options.Create(new OidcOptions
            {
                Cookie = new CookieSettings
                {
                    AccessTokenName = ".Nocturne.AccessToken",
                    RefreshTokenName = ".Nocturne.RefreshToken",
                    Secure = true,
                },
            }),
            new Mock<ILogger<DemoSessionController>>().Object);

        var httpContext = new DefaultHttpContext();
        if (shareAccess)
            httpContext.SetShareAccess();

        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        // Stand in for the framework's local-URL check so the redirect-target
        // assertions exercise the controller's own guard.
        var urlHelper = new Mock<IUrlHelper>();
        urlHelper.Setup(u => u.IsLocalUrl(It.IsAny<string>()))
            .Returns((string? url) => url is not null && url.StartsWith('/') && !url.StartsWith("//"));
        controller.Url = urlHelper.Object;

        return controller;
    }

    private void VerifyNoSessionIssued() => _sessionService.Verify(
        s => s.IssueSessionAsync(It.IsAny<Guid>(), It.IsAny<SessionContext>(), It.IsAny<CancellationToken>()),
        Times.Never);

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }
}
