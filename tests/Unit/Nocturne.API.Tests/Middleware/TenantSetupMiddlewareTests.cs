using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.API.Middleware;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Middleware;

public class TenantSetupMiddlewareTests : IDisposable
{
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;
    private readonly IDbContextFactory<NocturneDbContext> _dbFactory;
    private readonly SettableTenantAccessor _tenantAccessor;

    private readonly Guid _tenantId = Guid.CreateVersion7();

    // Default validator with no instance key configured — Classify() always returns
    // Absent, so it never bypasses. Used by every test that isn't exercising the bypass.
    private readonly IInstanceKeyValidator _noInstanceKey =
        new InstanceKeyValidator(new ConfigurationBuilder().Build());


    public TenantSetupMiddlewareTests()
    {
        _db = TestDbContextFactory.CreateSqlite();

        _dbContext = _db.CreateContext();
        _dbContext.TenantId = _tenantId;
        _dbFactory = _db.ContextFactory;

        // Seed the tenant entity so FK constraints are satisfied for TenantMembers
        _dbContext.Set<TenantEntity>().Add(new TenantEntity
        {
            Id = _tenantId,
            Slug = "test",
            DisplayName = "Test Tenant",
        });
        _dbContext.SaveChanges();

        _tenantAccessor = SettableTenantAccessor.Resolved(_tenantId);
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _db.Dispose();
    }

    private (TenantSetupMiddleware middleware, DefaultHttpContext context) Build(
        string path = "/api/status",
        Action? onNext = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = path;
        ctx.Response.Body = new MemoryStream();
        var mw = new TenantSetupMiddleware(
            _ => { onNext?.Invoke(); return Task.CompletedTask; },
            NullLogger<TenantSetupMiddleware>.Instance,
            TimeProvider.System);
        return (mw, ctx);
    }

    [Fact]
    public async Task WhenTenantHasNoCredentials_Returns503WithSetupRequired()
    {
        // Arrange — no passkey credentials in db
        var mw = new TenantSetupMiddleware(
            _ => Task.CompletedTask,
            NullLogger<TenantSetupMiddleware>.Instance,
            TimeProvider.System);

        var ctx = new DefaultHttpContext();
        ctx.Request.Path = "/api/status";
        ctx.Response.Body = new MemoryStream();

        // Act
        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), _noInstanceKey);

        // Assert
        ctx.Response.StatusCode.Should().Be(503);
        ctx.Response.Body.Seek(0, SeekOrigin.Begin);
        var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
        body.Should().Contain("setup_required");
        body.Should().Contain("\"setupRequired\":true");
    }

    [Fact]
    public async Task A_refused_setup_logs_how_many_members_the_tenant_has_and_no_credential_count()
    {
        foreach (var name in new[] { "First", "Second" })
        {
            var subjectId = Guid.CreateVersion7();
            _dbContext.Subjects.Add(new SubjectEntity { Id = subjectId, Name = name, IsActive = true });
            _dbContext.TenantMembers.Add(new TenantMemberEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = _tenantId,
                SubjectId = subjectId,
            });
        }
        await _dbContext.SaveChangesAsync();
        var logger = new ListLogger<TenantSetupMiddleware>();
        var mw = new TenantSetupMiddleware(_ => Task.CompletedTask, logger, TimeProvider.System);
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = "/api/status";
        ctx.Response.Body = new MemoryStream();

        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), _noInstanceKey);

        ctx.Response.StatusCode.Should().Be(503);
        var properties = logger.WarningEvents.Should().ContainSingle().Which.Properties;
        properties.Should().Contain("MemberCount", 2);
        properties.Keys.Should().NotContain(key => key.Contains("Passkey") || key.Contains("Oidc"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_request_writes_no_line_break_of_its_path_to_the_log(bool recovery)
    {
        var members = new Mock<ITenantMembershipRepository>();
        members
            .Setup(m => m.ReadSetupGateAsync(_tenantId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(recovery ? new SetupGate(HasCredentials: true, RecoveryMode: true) : null);
        members.Setup(m => m.ListOrphanedMembersAsync(_tenantId, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var logger = new ListLogger<TenantSetupMiddleware>();
        var ctx = new DefaultHttpContext { Request = { Path = "/api/a\nb" }, Response = { Body = new MemoryStream() } };

        await new TenantSetupMiddleware(_ => Task.CompletedTask, logger, TimeProvider.System)
            .InvokeAsync(ctx, _tenantAccessor, members.Object, _noInstanceKey);

        logger.Warnings.Should().ContainSingle().Which.Should().Contain("Path=/api/a b");
    }

    [Fact]
    public async Task WhenTenantHasCredential_CallsNext()
    {
        // Arrange — seed a subject and passkey credential for this tenant
        var subjectId = Guid.CreateVersion7();
        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = subjectId,
            Name = "Test User",
            IsActive = true,
            IsSystemSubject = false,
        });
        _dbContext.PasskeyCredentials.Add(new PasskeyCredentialEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = subjectId,
            CredentialId = System.Text.Encoding.UTF8.GetBytes("cred-id"),
            PublicKey = [],
            SignCount = 0,
        });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = subjectId,
        });
        await _dbContext.SaveChangesAsync();

        var nextCalled = false;
        var (mw, ctx) = Build(onNext: () => nextCalled = true);

        // Act
        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), _noInstanceKey);

        // Assert
        nextCalled.Should().BeTrue();
        ctx.Response.StatusCode.Should().NotBe(503);
    }

    [Fact]
    public async Task WhenTenantNotResolved_CallsNext()
    {
        // Arrange — unresolved tenant
        var unresolved = new SettableTenantAccessor();
        var nextCalled = false;
        var (mw, ctx) = Build(onNext: () => nextCalled = true);

        // Act
        await mw.InvokeAsync(ctx, unresolved, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), _noInstanceKey);

        // Assert
        nextCalled.Should().BeTrue();
    }

    [Fact]
    public async Task WhenTenantHasOrphanedSubject_Returns503WithRecoveryMode()
    {
        // Arrange — tenant has a passkey (setup is done) but also an orphaned subject
        var healthySubjectId = Guid.CreateVersion7();
        var orphanedSubjectId = Guid.CreateVersion7();

        // Healthy subject with passkey
        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = healthySubjectId,
            Name = "Healthy User",
            IsActive = true,
            IsSystemSubject = false,
        });
        _dbContext.PasskeyCredentials.Add(new PasskeyCredentialEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = healthySubjectId,
            CredentialId = System.Text.Encoding.UTF8.GetBytes("cred-1"),
            PublicKey = [],
            SignCount = 0,
        });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = healthySubjectId,
        });

        // Orphaned subject — member of this tenant, no passkey, no OIDC
        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = orphanedSubjectId,
            Name = "Orphaned User",
            IsActive = true,
            IsSystemSubject = false,
        });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = orphanedSubjectId,
        });

        await _dbContext.SaveChangesAsync();

        var (mw, ctx) = Build();

        // Act
        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), _noInstanceKey);

        // Assert
        ctx.Response.StatusCode.Should().Be(503);
        ctx.Response.Body.Seek(0, SeekOrigin.Begin);
        var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
        body.Should().Contain("recovery_mode_active");
        body.Should().Contain("\"recoveryMode\":true");
    }

    [Fact]
    public async Task WhenOnlyAFollowerIsStuckAndAnAdministratorCanSignIn_CallsNextAndLogsNothing()
    {
        var ownerId = Guid.CreateVersion7();
        var followerId = Guid.CreateVersion7();
        _dbContext.Subjects.Add(new SubjectEntity { Id = ownerId, Name = "Owner", IsActive = true });
        _dbContext.PasskeyCredentials.Add(new PasskeyCredentialEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = ownerId,
            CredentialId = System.Text.Encoding.UTF8.GetBytes("cred-owner"),
            PublicKey = [],
            SignCount = 0,
        });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = ownerId,
            DirectPermissions = [Nocturne.Core.Models.Authorization.Scope.MembersManage],
        });
        _dbContext.Subjects.Add(new SubjectEntity { Id = followerId, Name = "Follower", IsActive = true });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = followerId,
            DirectPermissions = [Nocturne.Core.Models.Authorization.Scope.GlucoseRead],
        });
        await _dbContext.SaveChangesAsync();

        var logger = new Mock<ILogger<TenantSetupMiddleware>>();
        var nextCalled = false;
        var mw = new TenantSetupMiddleware(_ => { nextCalled = true; return Task.CompletedTask; }, logger.Object, TimeProvider.System);
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = "/api/v1/entries";
        ctx.Response.Body = new MemoryStream();

        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), _noInstanceKey);

        nextCalled.Should().BeTrue();
        ctx.Response.StatusCode.Should().NotBe(503);
        logger.Invocations.Where(i => i.Method.Name == nameof(ILogger.Log)).Should().BeEmpty();
    }

    [Fact]
    public async Task WhenALockedOutOwnerHoldsOnlyADisabledProviderIdentity_Returns503WithRecoveryMode()
    {
        // Arrange — the tenant has a healthy passkey member, so an account whose only identity is
        // on a disabled provider is an orphan rather than a configured member.
        var healthySubjectId = Guid.CreateVersion7();
        var lockedOutSubjectId = Guid.CreateVersion7();
        var disabledProviderId = SeedOidcProvider(isEnabled: false);

        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = healthySubjectId,
            Name = "Healthy User",
            IsActive = true,
            IsSystemSubject = false,
        });
        _dbContext.PasskeyCredentials.Add(new PasskeyCredentialEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = healthySubjectId,
            CredentialId = System.Text.Encoding.UTF8.GetBytes("cred-1"),
            PublicKey = [],
            SignCount = 0,
        });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = healthySubjectId,
        });

        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = lockedOutSubjectId,
            Name = "Locked Out Owner",
            IsActive = true,
            IsSystemSubject = false,
        });
        _dbContext.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = lockedOutSubjectId,
            ProviderId = disabledProviderId,
            OidcSubjectId = "google-123",
            Issuer = "https://accounts.google.com",
            LinkedAt = DateTime.UtcNow,
        });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = lockedOutSubjectId,
        });

        await _dbContext.SaveChangesAsync();

        var (mw, ctx) = Build();

        // Act
        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), _noInstanceKey);

        // Assert
        ctx.Response.StatusCode.Should().Be(503);
        ctx.Response.Body.Seek(0, SeekOrigin.Begin);
        var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
        body.Should().Contain("recovery_mode_active");
    }

    [Fact]
    public async Task WhenOrphanedSubjectBelongsToDifferentTenant_PassesThrough()
    {
        // Arrange — this tenant is healthy, orphaned subject is on another tenant
        var subjectId = Guid.CreateVersion7();
        var orphanedSubjectId = Guid.CreateVersion7();
        var otherTenantId = Guid.CreateVersion7();

        // Seed the other tenant for FK constraint
        _dbContext.Set<TenantEntity>().Add(new TenantEntity
        {
            Id = otherTenantId,
            Slug = "other",
            DisplayName = "Other Tenant",
        });

        // Healthy subject with passkey on our tenant
        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = subjectId,
            Name = "Healthy User",
            IsActive = true,
            IsSystemSubject = false,
        });
        _dbContext.PasskeyCredentials.Add(new PasskeyCredentialEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = subjectId,
            CredentialId = System.Text.Encoding.UTF8.GetBytes("cred-1"),
            PublicKey = [],
            SignCount = 0,
        });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = subjectId,
        });

        // Orphaned subject on a different tenant
        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = orphanedSubjectId,
            Name = "Orphaned User",
            IsActive = true,
            IsSystemSubject = false,
        });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = otherTenantId,
            SubjectId = orphanedSubjectId,
        });

        await _dbContext.SaveChangesAsync();

        var nextCalled = false;
        var (mw, ctx) = Build(onNext: () => nextCalled = true);

        // Act
        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), _noInstanceKey);

        // Assert
        nextCalled.Should().BeTrue();
        ctx.Response.StatusCode.Should().NotBe(503);
    }

    [Fact]
    public async Task WhenOrphanedSubjectHasOidc_PassesThrough()
    {
        // Arrange — subject has OIDC binding, no passkey needed
        var subjectId = Guid.CreateVersion7();

        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = subjectId,
            Name = "OIDC User",
            IsActive = true,
            IsSystemSubject = false,
        });
        _dbContext.PasskeyCredentials.Add(new PasskeyCredentialEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = subjectId,
            CredentialId = System.Text.Encoding.UTF8.GetBytes("cred-1"),
            PublicKey = [],
            SignCount = 0,
        });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = subjectId,
        });

        await _dbContext.SaveChangesAsync();

        var nextCalled = false;
        var (mw, ctx) = Build(onNext: () => nextCalled = true);

        // Act
        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), _noInstanceKey);

        // Assert
        nextCalled.Should().BeTrue();
    }

    private static Endpoint CreateEndpoint(params object[] metadata)
        => new(
            requestDelegate: _ => Task.CompletedTask,
            metadata: new EndpointMetadataCollection(metadata),
            displayName: "test-endpoint");

    [Fact]
    public async Task WhenEndpointHasAllowDuringSetupAttribute_CallsNext_EvenWithNoCredentials()
    {
        // Arrange — no credentials, but endpoint is marked [AllowDuringSetup]
        var nextCalled = false;
        var (mw, ctx) = Build(onNext: () => nextCalled = true);
        ctx.SetEndpoint(CreateEndpoint(new AllowDuringSetupAttribute()));

        // Act
        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), _noInstanceKey);

        // Assert
        nextCalled.Should().BeTrue();
        ctx.Response.StatusCode.Should().NotBe(503);
    }

    [Fact]
    public async Task WhenEndpointWithoutAttribute_AndNoCredentials_Blocks()
    {
        // Arrange — endpoint has no metadata, tenant has no credentials
        var (mw, ctx) = Build();
        ctx.SetEndpoint(CreateEndpoint());

        // Act
        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), _noInstanceKey);

        // Assert
        ctx.Response.StatusCode.Should().Be(503);
    }

    [Fact]
    public async Task WhenNoEndpointMatched_AndNotApiPath_CallsNext()
    {
        // Arrange — no endpoint (e.g. static file), non-API path
        var nextCalled = false;
        var (mw, ctx) = Build(path: "/favicon.ico", onNext: () => nextCalled = true);
        // (no SetEndpoint call)

        // Act
        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), _noInstanceKey);

        // Assert
        nextCalled.Should().BeTrue();
    }

    [Fact]
    public async Task WhenTenantResolved_InSingleTenantMode_NoCredentials_Returns503()
    {
        // Arrange — simulates single-tenant mode where TenantResolutionMiddleware
        // has resolved the sole tenant. The middleware should still check setup state.
        var mw = new TenantSetupMiddleware(
            _ => Task.CompletedTask,
            NullLogger<TenantSetupMiddleware>.Instance,
            TimeProvider.System);

        var ctx = new DefaultHttpContext();
        ctx.Request.Path = "/api/status";
        ctx.Response.Body = new MemoryStream();

        // Act — tenant is resolved (simulating single-tenant auto-resolution)
        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), _noInstanceKey);

        // Assert
        ctx.Response.StatusCode.Should().Be(503);
        ctx.Response.Body.Seek(0, SeekOrigin.Begin);
        var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
        body.Should().Contain("setup_required");
    }

    [Fact]
    public async Task WhenTenantResolved_InSingleTenantMode_WithCredentials_CallsNext()
    {
        // Arrange — single-tenant mode with a fully set up tenant
        var subjectId = Guid.CreateVersion7();
        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = subjectId,
            Name = "Single Tenant User",
            IsActive = true,
            IsSystemSubject = false,
        });
        _dbContext.PasskeyCredentials.Add(new PasskeyCredentialEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = subjectId,
            CredentialId = System.Text.Encoding.UTF8.GetBytes("cred-single"),
            PublicKey = [],
            SignCount = 0,
        });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = subjectId,
        });
        await _dbContext.SaveChangesAsync();

        var nextCalled = false;
        var (mw, ctx) = Build(onNext: () => nextCalled = true);

        // Act
        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), _noInstanceKey);

        // Assert
        nextCalled.Should().BeTrue();
        ctx.Response.StatusCode.Should().NotBe(503);
    }

    private Guid SeedOidcProvider(string name = "Google", bool isEnabled = true)
    {
        var providerId = Guid.CreateVersion7();
        _dbContext.Set<OidcProviderEntity>().Add(new OidcProviderEntity
        {
            Id = providerId,
            Name = name,
            IssuerUrl = $"https://accounts.{name.ToLowerInvariant()}.com",
            ClientId = "test-client-id",
            IsEnabled = isEnabled,
        });
        _dbContext.SaveChanges();
        return providerId;
    }

    [Fact]
    public async Task WhenTenantMemberHasOnlyOidcIdentity_CallsNext()
    {
        // Arrange — subject has OIDC identity but no passkey; should still satisfy setup check
        var subjectId = Guid.CreateVersion7();
        var providerId = SeedOidcProvider();

        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = subjectId,
            Name = "OIDC-Only User",
            IsActive = true,
            IsSystemSubject = false,
        });
        _dbContext.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = subjectId,
            ProviderId = providerId,
            OidcSubjectId = "google-123",
            Issuer = "https://accounts.google.com",
            Email = "user@example.com",
            LinkedAt = DateTime.UtcNow,
        });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = subjectId,
        });
        await _dbContext.SaveChangesAsync();

        var nextCalled = false;
        var (mw, ctx) = Build(onNext: () => nextCalled = true);

        // Act
        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), _noInstanceKey);

        // Assert
        nextCalled.Should().BeTrue("OIDC identity alone should satisfy the setup check");
        ctx.Response.StatusCode.Should().NotBe(503);
    }

    [Fact]
    public async Task WhenTenantMembersOnlyOidcIdentityIsOnADisabledProvider_Returns503WithRecoveryModeNotSetup()
    {
        var subjectId = Guid.CreateVersion7();
        var providerId = SeedOidcProvider(isEnabled: false);

        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = subjectId,
            Name = "Locked Out User",
            IsActive = true,
            IsSystemSubject = false,
        });
        _dbContext.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = subjectId,
            ProviderId = providerId,
            OidcSubjectId = "google-123",
            Issuer = "https://accounts.google.com",
            LinkedAt = DateTime.UtcNow,
        });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = subjectId,
        });
        await _dbContext.SaveChangesAsync();

        var nextCalled = false;
        var (mw, ctx) = Build(onNext: () => nextCalled = true);

        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), _noInstanceKey);

        ctx.Response.StatusCode.Should().Be(503);
        nextCalled.Should().BeFalse("an identity on a disabled provider is not a sign-in method");
        ctx.Response.Body.Seek(0, SeekOrigin.Begin);
        var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
        body.Should().Contain("recovery_mode_active", "the member set the tenant up, so it is not sent back to setup");
    }

    [Fact]
    public async Task WhenSubjectSharedAcrossTenants_OidcFromFirstTenant_SecondTenantPassesSetup()
    {
        // Arrange — reproduces Nocturne Cloud scenario: subject created an OIDC identity
        // while provisioning tenant A, then the same subject was added to tenant B.
        // Tenant B's setup check must find the OIDC identity (which is not tenant-scoped).
        var sharedSubjectId = Guid.CreateVersion7();
        var tenantA = Guid.CreateVersion7();
        var tenantB = _tenantId; // the tenant under test
        var providerId = SeedOidcProvider();

        // Seed tenant A
        _dbContext.Set<TenantEntity>().Add(new TenantEntity
        {
            Id = tenantA,
            Slug = "tenant-a",
            DisplayName = "First Tenant",
        });

        // Shared subject with OIDC identity
        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = sharedSubjectId,
            Name = "Shared User",
            IsActive = true,
            IsSystemSubject = false,
        });
        _dbContext.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = sharedSubjectId,
            ProviderId = providerId,
            OidcSubjectId = "google-456",
            Issuer = "https://accounts.google.com",
            Email = "user@example.com",
            LinkedAt = DateTime.UtcNow.AddHours(-10), // created earlier with tenant A
        });

        // Subject is a member of both tenants
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantA,
            SubjectId = sharedSubjectId,
        });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantB,
            SubjectId = sharedSubjectId,
        });

        // Tenant B also has a system subject (Public Access) with no credentials — typical
        var publicSubjectId = Guid.CreateVersion7();
        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = publicSubjectId,
            Name = "Public",
            IsActive = true,
            IsSystemSubject = true,
        });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantB,
            SubjectId = publicSubjectId,
        });

        await _dbContext.SaveChangesAsync();

        var nextCalled = false;
        var (mw, ctx) = Build(onNext: () => nextCalled = true);

        // Act — middleware checks tenant B
        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), _noInstanceKey);

        // Assert
        nextCalled.Should().BeTrue(
            "OIDC identity is subject-scoped, not tenant-scoped — " +
            "a shared subject's OIDC identity from tenant A should satisfy tenant B's setup check");
        ctx.Response.StatusCode.Should().NotBe(503);
    }

    [Fact]
    public async Task WhenSubjectSharedAcrossTenants_NoOrphanedSubjectOnSecondTenant()
    {
        // Arrange — same cross-tenant scenario, but also verifies the orphaned subject
        // check (check 2) doesn't false-positive. The shared subject has an OIDC identity,
        // so it should NOT be considered orphaned on tenant B.
        var sharedSubjectId = Guid.CreateVersion7();
        var tenantA = Guid.CreateVersion7();
        var tenantB = _tenantId;
        var providerId = SeedOidcProvider();

        _dbContext.Set<TenantEntity>().Add(new TenantEntity
        {
            Id = tenantA,
            Slug = "tenant-a",
            DisplayName = "First Tenant",
        });

        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = sharedSubjectId,
            Name = "Shared User",
            IsActive = true,
            IsSystemSubject = false,
        });
        _dbContext.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = sharedSubjectId,
            ProviderId = providerId,
            OidcSubjectId = "google-789",
            Issuer = "https://accounts.google.com",
            Email = "user@example.com",
            LinkedAt = DateTime.UtcNow.AddHours(-10),
        });

        // Member of both tenants
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantA,
            SubjectId = sharedSubjectId,
        });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantB,
            SubjectId = sharedSubjectId,
        });

        await _dbContext.SaveChangesAsync();

        var nextCalled = false;
        var (mw, ctx) = Build(onNext: () => nextCalled = true);

        // Act
        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), _noInstanceKey);

        // Assert — should pass through cleanly, no 503, no recovery mode
        nextCalled.Should().BeTrue();
        ctx.Response.StatusCode.Should().NotBe(503,
            "subject with OIDC identity should not trigger recovery mode on the second tenant");
    }

    [Fact]
    public async Task WhenOnlyPublicSystemSubjectExists_Returns503()
    {
        // Arrange — tenant has only the system "Public Access" subject, no human members.
        // This is a partially provisioned tenant (provisioner created tenant + public subject
        // but failed before creating the owner).
        var publicSubjectId = Guid.CreateVersion7();
        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = publicSubjectId,
            Name = "Public",
            IsActive = true,
            IsSystemSubject = true,
        });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = publicSubjectId,
        });
        await _dbContext.SaveChangesAsync();

        var (mw, ctx) = Build();

        // Act
        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), _noInstanceKey);

        // Assert
        ctx.Response.StatusCode.Should().Be(503);
        ctx.Response.Body.Seek(0, SeekOrigin.Begin);
        var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
        body.Should().Contain("setup_required");
    }

    private static IInstanceKeyValidator ValidatorFor(string instanceKey)
        => new InstanceKeyValidator(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ServiceNames.ConfigKeys.InstanceKey] = instanceKey,
            })
            .Build());

    [Fact]
    public async Task WhenValidInstanceKeyRequest_BypassesSetupGate_WithNoCredentials()
    {
        // Arrange — tenant has no owner credential (would normally 503), but the caller
        // presents a valid instance-key service credential (header + service marker).
        const string key = "bootstrap-key";
        var nextCalled = false;
        var (mw, ctx) = Build(onNext: () => nextCalled = true);
        ctx.Request.Headers[ServiceNames.Headers.InstanceKey] = HashUtils.Sha256Hex(key);
        ctx.Request.Headers[ServiceNames.Headers.InstanceService] = "nocturne-setup-agent";

        // Act
        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), ValidatorFor(key));

        // Assert
        nextCalled.Should().BeTrue("a trusted instance-key caller must reach config endpoints during setup");
        ctx.Response.StatusCode.Should().NotBe(503);
    }

    [Fact]
    public async Task WhenInstanceKeyRequest_DuringRecoveryMode_BypassesGate()
    {
        // Arrange — tenant is in recovery mode (a healthy member plus an orphaned subject),
        // which normally 503s. A valid instance-key caller must still get through.
        var healthySubjectId = Guid.CreateVersion7();
        var orphanedSubjectId = Guid.CreateVersion7();
        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = healthySubjectId,
            Name = "Healthy",
            IsActive = true,
            IsSystemSubject = false,
        });
        _dbContext.PasskeyCredentials.Add(new PasskeyCredentialEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = healthySubjectId,
            CredentialId = System.Text.Encoding.UTF8.GetBytes("cred-1"),
            PublicKey = [],
            SignCount = 0,
        });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = healthySubjectId,
        });
        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = orphanedSubjectId,
            Name = "Orphaned",
            IsActive = true,
            IsSystemSubject = false,
        });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = orphanedSubjectId,
        });
        await _dbContext.SaveChangesAsync();

        const string key = "bootstrap-key";
        var nextCalled = false;
        var (mw, ctx) = Build(onNext: () => nextCalled = true);
        ctx.Request.Headers[ServiceNames.Headers.InstanceKey] = HashUtils.Sha256Hex(key);
        ctx.Request.Headers[ServiceNames.Headers.InstanceService] = "nocturne-setup-agent";

        // Act
        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), ValidatorFor(key));

        // Assert
        nextCalled.Should().BeTrue();
        ctx.Response.StatusCode.Should().NotBe(503);
    }

    [Fact]
    public async Task WhenInstanceKeyHeaderHasNoServiceMarker_StillBlocks()
    {
        // Arrange — a bare instance key without the X-Instance-Service marker must NOT
        // bypass, mirroring InstanceKeyHandler: a key accidentally forwarded onto a
        // browser request should not slip past the setup gate.
        const string key = "bootstrap-key";
        var (mw, ctx) = Build();
        ctx.Request.Headers[ServiceNames.Headers.InstanceKey] = HashUtils.Sha256Hex(key);
        // no X-Instance-Service marker

        // Act
        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), ValidatorFor(key));

        // Assert
        ctx.Response.StatusCode.Should().Be(503);
    }

    [Fact]
    public async Task WhenInstanceKeyHashIsWrong_StillBlocks()
    {
        // Arrange — a service marker plus a non-matching key hash must not bypass.
        var (mw, ctx) = Build();
        ctx.Request.Headers[ServiceNames.Headers.InstanceKey] = HashUtils.Sha256Hex("not-the-key");
        ctx.Request.Headers[ServiceNames.Headers.InstanceService] = "nocturne-setup-agent";

        // Act
        await mw.InvokeAsync(ctx, _tenantAccessor, new TenantMembershipRepository(_dbFactory.AsNocturneFactory(), AccountLinkRoutes.Off), ValidatorFor("bootstrap-key"));

        // Assert
        ctx.Response.StatusCode.Should().Be(503);
    }
}
