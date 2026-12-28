using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Extensions;
using Nocturne.API.Models.OAuth;
using Nocturne.API.Services.Auth;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Infrastructure.Data.Repositories;
using Xunit;

namespace Nocturne.API.Tests.Authorization;

/// <summary>
/// Unit tests for OAuthGrantService covering grant management,
/// scope updates, and ownership checks.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "OAuth")]
public class OAuthGrantServiceTests : IDisposable
{
    private readonly SqliteTestDatabase _db;
    private readonly Mock<IOAuthClientService> _mockClientService;
    private readonly Mock<ILogger<OAuthGrantService>> _mockLogger;
    private readonly GuestSessionCacheService _guestSessionCache =
        new(new MemoryCache(new MemoryCacheOptions()));

    private const string TestClientId = "test-client-id";

    private readonly Guid _testTenantId = Guid.CreateVersion7();
    private readonly Guid _testClientEntityId = Guid.CreateVersion7();
    private readonly Guid _ownerSubjectId = Guid.CreateVersion7();
    private static readonly IReadOnlySet<string> FullAccessCeiling = new HashSet<string> { Scope.FullAccess };

    public OAuthGrantServiceTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_testTenantId);

        _mockClientService = new Mock<IOAuthClientService>();
        _mockLogger = new Mock<ILogger<OAuthGrantService>>();

        SetupDefaultMocks();
    }

    public void Dispose()
    {
        _db.Dispose();
    }

    private void SetupDefaultMocks()
    {
        _mockClientService.Setup(c => c.GetClientAsync(
                TestClientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OAuthClientInfo
            {
                Id = _testClientEntityId,
                ClientId = TestClientId,
                DisplayName = "Test App",
                IsKnown = false,
            });
    }

    private OAuthGrantService CreateService(NocturneDbContext dbContext, TimeProvider? time = null)
    {
        return new OAuthGrantService(
            _db.ContextFactory.AsNocturneFactory(), new OAuthGrantRepository(_db.ContextFactory.AsNocturneFactory()),
            _mockClientService.Object,
            new GrantRevocationService(_guestSessionCache, new MemoryCache(new MemoryCacheOptions())),
            new GrantConsentService(NullLogger<GrantConsentService>.Instance),
            time ?? TimeProvider.System,
            _mockLogger.Object);
    }

    /// <summary>
    /// Hands out tenant-pinned contexts over the shared in-memory connection, standing in for the
    /// registered <see cref="IDbContextFactory{TContext}"/>.
    /// </summary>
    private NocturneDbContext CreateDbContext()
    {
        return _db.CreateContext();
    }

    private async Task SeedClientAsync(
        NocturneDbContext db, Guid? id = null, string? clientId = null, bool isKnown = false)
    {
        db.OAuthClients.Add(new OAuthClientEntity
        {
            Id = id ?? _testClientEntityId,
            ClientId = clientId ?? TestClientId,
            DisplayName = "Test App",
            IsKnown = isKnown,
            RedirectUris = "[]",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private async Task SeedSubjectAsync(NocturneDbContext db, Guid id, string name, string? email = null)
    {
        var subject = new SubjectEntity { Id = id, Name = name };
        subject.SetEmail(email);
        db.Subjects.Add(subject);
        db.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = db.TenantId,
            SubjectId = id,
        });
        await db.SaveChangesAsync();
    }

    private async Task<Guid> SeedGrantAsync(
        NocturneDbContext db,
        Guid? clientEntityId = null,
        Guid? subjectId = null,
        string grantType = "app",
        List<string>? scopes = null,
        string? label = null,
        DateTime? revokedAt = null)
    {
        var id = Guid.CreateVersion7();
        db.OAuthGrants.Add(new OAuthGrantEntity
        {
            Id = id,
            ClientEntityId = clientEntityId ?? _testClientEntityId,
            SubjectId = subjectId ?? _ownerSubjectId,
            GrantType = grantType,
            Scopes = scopes ?? new List<string> { "glucose.read" },
            Label = label,
            RevokedAt = revokedAt,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>A consent the way a device-code approval stages it, committed on its own unit.</summary>
    private async Task<OAuthGrantInfo> StageConsentAsync(string[] scopes, bool approvedByDeviceCode)
    {
        var contexts = _db.ContextFactory.AsNocturneFactory();
        await using var unit = await DbUnitOfWork.OpenAsync(contexts);
        var consent = new GrantConsentService(NullLogger<GrantConsentService>.Instance);
        var staged = await unit.CommitAsync(token => consent.StageAsync(
            unit, _testClientEntityId, _ownerSubjectId, scopes, approvedByDeviceCode: approvedByDeviceCode, ct: token));
        return staged.Grant;
    }

    // ---------------------------------------------------------------
    // ClientIdentity
    // ---------------------------------------------------------------

    [Theory]
    [InlineData(true, false, OAuthClientIdentity.Claimed)]
    [InlineData(true, true, OAuthClientIdentity.Unverified)]
    [InlineData(false, false, OAuthClientIdentity.SelfRegistered)]
    [InlineData(false, true, OAuthClientIdentity.SelfRegistered)]
    public async Task AGrantSaysHowFarItsClientIsTheAppItNames(
        bool isKnown, bool approvedByDeviceCode, OAuthClientIdentity identity)
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db, isKnown: isKnown);
        await SeedSubjectAsync(db, _ownerSubjectId, "Owner");
        var service = CreateService(db);

        var created = await StageConsentAsync([Scope.GlucoseRead], approvedByDeviceCode);
        var listed = await service.GetOwnAppGrantsAsync(_ownerSubjectId);

        created.ClientIdentity.Should().Be(identity);
        listed.Should().ContainSingle().Which.ClientIdentity.Should().Be(identity);
    }

    [Fact]
    public async Task AGrantADeviceCodeApprovedStaysUnverifiedAfterALaterConsent()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db, isKnown: true);
        await SeedSubjectAsync(db, _ownerSubjectId, "Owner");
        var service = CreateService(db);

        await StageConsentAsync([Scope.GlucoseRead], approvedByDeviceCode: true);
        var consented = await service.CreateOrUpdateGrantAsync(
            _testClientEntityId, _ownerSubjectId, [Scope.TreatmentsRead]);

        Assert.NotNull(consented);
        consented.ClientIdentity.Should().Be(OAuthClientIdentity.Unverified);
    }

    // ---------------------------------------------------------------
    // GetOwnAppGrantsAsync
    // ---------------------------------------------------------------

    [Fact]
    public async Task GetOwnAppGrantsAsync_ReturnsOnlyActiveGrants()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db, _ownerSubjectId, "Owner");
        await SeedGrantAsync(db, subjectId: _ownerSubjectId);
        await SeedGrantAsync(db, subjectId: _ownerSubjectId, revokedAt: DateTime.UtcNow);

        var service = CreateService(db);
        var grants = await service.GetOwnAppGrantsAsync(_ownerSubjectId);

        Assert.Single(grants);
    }

    [Fact]
    public async Task GetOwnAppGrantsAsync_ReturnsEmptyWhenNoGrants()
    {
        using var db = CreateDbContext();
        var service = CreateService(db);
        var grants = await service.GetOwnAppGrantsAsync(Guid.CreateVersion7());

        Assert.Empty(grants);
    }

    // ---------------------------------------------------------------
    // RevokeOwnAppGrantAsync
    // ---------------------------------------------------------------

    [Fact]
    public async Task RevokeOwnAppGrantAsync_RevokesTheSubjectsAppGrantAndReturnsIt()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db, _ownerSubjectId, "Owner");
        var grantId = await SeedGrantAsync(db, subjectId: _ownerSubjectId);

        var grant = await CreateService(db).RevokeOwnAppGrantAsync(grantId, _ownerSubjectId);

        grant.Should().NotBeNull();
        grant!.Id.Should().Be(grantId);
        grant.ClientId.Should().Be(TestClientId, "the caller audits the revocation by client id");
        (await db.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == grantId))
            .RevokedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task RevokeOwnAppGrantAsync_ReturnsNullForARevokedGrant()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db, _ownerSubjectId, "Owner");
        var revokedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var grantId = await SeedGrantAsync(db, subjectId: _ownerSubjectId, revokedAt: revokedAt);

        (await CreateService(db).RevokeOwnAppGrantAsync(grantId, _ownerSubjectId)).Should().BeNull();
        (await db.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == grantId))
            .RevokedAt.Should().Be(revokedAt, "a revoked grant is not revoked again");
    }

    // ---------------------------------------------------------------
    // UpdateOwnAppGrantAsync
    // ---------------------------------------------------------------

    [Fact]
    public async Task UpdateOwnAppGrantAsync_UpdatesLabel()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db, _ownerSubjectId, "Owner");
        var grantId = await SeedGrantAsync(db, label: "Old Label");

        var service = CreateService(db);
        var result = await service.UpdateOwnAppGrantAsync(grantId, _ownerSubjectId, FullAccessCeiling, label: "New Label");

        Assert.NotNull(result);
        Assert.Equal("New Label", result.Label);
    }

    [Fact]
    public async Task UpdateLastUsedAsync_RecordsTheInjectedTime()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db, _ownerSubjectId, "Owner");
        var grantId = await SeedGrantAsync(db);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var service = CreateService(db, time);

        await service.UpdateLastUsedAsync(grantId, ipAddress: null, userAgent: null);

        var grant = await db.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == grantId);
        Assert.Equal(time.GetUtcNow().UtcDateTime, grant.LastUsedAt);
    }

    [Fact]
    public async Task UpdateOwnAppGrantAsync_UpdatesScopes()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db, _ownerSubjectId, "Owner");
        var grantId = await SeedGrantAsync(db,
            scopes: new List<string> { "glucose.read" });

        var service = CreateService(db);
        var result = await service.UpdateOwnAppGrantAsync(grantId, _ownerSubjectId, FullAccessCeiling,
            scopes: new[] { "glucose.read", "treatments.readwrite" });

        Assert.NotNull(result);
        Assert.Contains("glucose.read", result.Scopes);
        Assert.Contains("treatments.readwrite", result.Scopes);
    }

    [Fact]
    public async Task UpdateOwnAppGrantAsync_ToNoScopes_IsRefusedAndLeavesTheGrant()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db, _ownerSubjectId, "Owner");
        var grantId = await SeedGrantAsync(db, scopes: new List<string> { "glucose.read" });

        var service = CreateService(db);

        await Assert.ThrowsAsync<InputRefusedException>(
            () => service.UpdateOwnAppGrantAsync(grantId, _ownerSubjectId, FullAccessCeiling, scopes: []));

        var grant = await db.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == grantId);
        Assert.Equal(["glucose.read"], grant.Scopes);
    }

    [Fact]
    public async Task UpdateOwnAppGrantAsync_RefusesAnUnrecognisedScope()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db, _ownerSubjectId, "Owner");
        var grantId = await SeedGrantAsync(db, scopes: [Scope.GlucoseRead]);

        var service = CreateService(db);

        var attempt = () => service.UpdateOwnAppGrantAsync(
            grantId, _ownerSubjectId, FullAccessCeiling, scopes: ["glucose.everything"]);

        await attempt.Should().ThrowAsync<InputRefusedException>()
            .Where(e => e.Message.Contains("not a recognised scope"));

        var entity = await db.OAuthGrants.AsNoTracking().FirstAsync(g => g.Id == grantId);
        entity.Scopes.Should().Equal([Scope.GlucoseRead]);
    }

    [Fact]
    public async Task UpdateOwnAppGrantAsync_AllowsAWriteScopeOnAnAppGrant()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db, _ownerSubjectId, "Owner");
        var grantId = await SeedGrantAsync(db,
            grantType: OAuthGrantTypes.App,
            scopes: [Scope.GlucoseRead]);

        var service = CreateService(db);
        var result = await service.UpdateOwnAppGrantAsync(
            grantId, _ownerSubjectId, FullAccessCeiling, scopes: [Scope.FullAccess]);

        // The guest cap is scoped to guest grants: an app grant is still whatever the user consented
        // to, including full access.
        result!.Scopes.Should().Equal([Scope.FullAccess]);
    }

    [Fact]
    public async Task UpdateGrant_BoundsAnAppGrantByEverythingTheCallerHolds()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db, _ownerSubjectId, "Owner");
        var grantId = await SeedGrantAsync(db, grantType: OAuthGrantTypes.App, scopes: [Scope.GlucoseRead]);
        var controller = CreateController(
            db, [Scope.GlucoseRead, Scope.TreatmentsRead], new GrantCeiling(new HashSet<string> { Scope.GlucoseRead }, null, false));

        var wider = await controller.UpdateGrant(grantId, new UpdateGrantRequest { Scopes = [Scope.DevicesRead] });
        wider.Result.Should().BeOfType<BadRequestObjectResult>()
            .Which.Value.Should().BeOfType<OAuthError>().Which.Error.Should().Be(OAuthErrorCode.InvalidScope);

        var held = await controller.UpdateGrant(grantId, new UpdateGrantRequest { Scopes = [Scope.TreatmentsRead] });
        held.Result.Should().BeOfType<OkObjectResult>();
        (await db.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == grantId)).Scopes.Should().Equal([Scope.TreatmentsRead]);
    }

    private static OAuthAuthorizationCodeEntity Code(Guid clientEntityId, Guid subjectId, DateTime? redeemedAt = null) => new()
    {
        Id = Guid.CreateVersion7(),
        ClientEntityId = clientEntityId,
        SubjectId = subjectId,
        CodeHash = Guid.NewGuid().ToString("N"),
        Scopes = [Scope.GlucoseRead, Scope.TreatmentsRead],
        RedirectUri = "https://app.example/callback",
        CodeChallenge = "challenge",
        ExpiresAt = DateTime.UtcNow.AddMinutes(5),
        RedeemedAt = redeemedAt,
    };

    /// <summary>
    /// Seeds an app grant, and for its app and person one unused and one used code, beside an unused code
    /// of another app and of another person. Returns the grant, the unused code and the other three.
    /// </summary>
    private async Task<(Guid Grant, Guid Unused, Guid[] Others)> SeedCodesAsync(NocturneDbContext db)
    {
        var otherClient = Guid.CreateVersion7();
        var otherSubject = Guid.CreateVersion7();
        await SeedClientAsync(db);
        await SeedClientAsync(db, otherClient, "other-client");
        await SeedSubjectAsync(db, _ownerSubjectId, "Owner");
        await SeedSubjectAsync(db, otherSubject, "Other");
        var grant = await SeedGrantAsync(db, scopes: [Scope.GlucoseRead, Scope.TreatmentsRead]);
        var unused = Code(_testClientEntityId, _ownerSubjectId);
        OAuthAuthorizationCodeEntity[] others =
        [
            Code(_testClientEntityId, _ownerSubjectId, redeemedAt: DateTime.UtcNow),
            Code(otherClient, _ownerSubjectId),
            Code(_testClientEntityId, otherSubject),
        ];
        db.OAuthAuthorizationCodes.Add(unused);
        db.OAuthAuthorizationCodes.AddRange(others);
        await db.SaveChangesAsync();
        return (grant, unused.Id, [.. others.Select(c => c.Id)]);
    }

    /// <summary>The codes that have not expired.</summary>
    /// <remarks>The present time is a parameter: SQLite's own cuts it to the millisecond, so a code ended just now still counts.</remarks>
    private static Task<List<Guid>> CodesAsync(NocturneDbContext db)
    {
        var now = DateTime.UtcNow;
        return db.OAuthAuthorizationCodes.AsNoTracking().Where(c => c.ExpiresAt > now).Select(c => c.Id).ToListAsync();
    }

    [Fact]
    public async Task Revoking_a_grant_ends_the_code_its_app_has_not_used_and_no_other()
    {
        using var db = CreateDbContext();
        var (grant, _, others) = await SeedCodesAsync(db);

        await CreateService(db).RevokeOwnAppGrantAsync(grant, _ownerSubjectId);

        (await CodesAsync(db)).Should().BeEquivalentTo(others);
    }

    [Fact]
    public async Task Narrowing_a_grant_ends_the_code_its_app_has_not_used_and_no_other()
    {
        using var db = CreateDbContext();
        var (grant, _, others) = await SeedCodesAsync(db);

        await CreateService(db).UpdateOwnAppGrantAsync(
            grant, _ownerSubjectId, FullAccessCeiling, scopes: [Scope.GlucoseRead]);

        (await CodesAsync(db)).Should().BeEquivalentTo(others);
        (await db.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == grant)).Scopes.Should().Equal(Scope.GlucoseRead);
    }

    [Fact]
    public async Task Naming_or_widening_a_grant_keeps_the_code_its_app_has_not_used()
    {
        using var db = CreateDbContext();
        var (grant, unused, others) = await SeedCodesAsync(db);
        var service = CreateService(db);

        await service.UpdateOwnAppGrantAsync(grant, _ownerSubjectId, FullAccessCeiling, label: "Phone");
        await service.UpdateOwnAppGrantAsync(
            grant, _ownerSubjectId, FullAccessCeiling, scopes: [Scope.GlucoseReadWrite, Scope.TreatmentsRead]);

        (await CodesAsync(db)).Should().BeEquivalentTo([unused, .. others]);
    }

    private OAuthController CreateController(NocturneDbContext db, IReadOnlyList<string> heldScopes, GrantCeiling? ceiling)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = _ownerSubjectId,
        };
        httpContext.SetGrantedScopes((IReadOnlySet<string>)heldScopes.ToHashSet());
        httpContext.SetGrantCeiling(ceiling);

        return new OAuthController(
            Mock.Of<IOAuthClientService>(),
            CreateService(db),
            Mock.Of<IOAuthTokenService>(),
            Mock.Of<IOAuthDeviceCodeService>(),
            Mock.Of<ISubjectService>(),
            Mock.Of<IJwtService>(),
            Mock.Of<IOAuthTokenRevocationCache>(),
            NullLogger<OAuthController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    [Fact]
    public async Task UpdateOwnAppGrantAsync_ReturnsNullForARevokedGrantAndWritesNothing()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db, _ownerSubjectId, "Owner");
        var grantId = await SeedGrantAsync(
            db, label: "Old Label", scopes: [Scope.GlucoseRead], revokedAt: DateTime.UtcNow);
        var service = CreateService(db);

        var result = await service.UpdateOwnAppGrantAsync(
            grantId, _ownerSubjectId, FullAccessCeiling, label: "New Label", scopes: [Scope.TreatmentsRead]);

        result.Should().BeNull();
        var stored = await db.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == grantId);
        stored.Label.Should().Be("Old Label");
        stored.Scopes.Should().Equal([Scope.GlucoseRead]);
    }

    [Fact]
    public async Task UpdateGrant_ForARevokedGrant_AnswersNotFoundAsForAMissingOne()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db, _ownerSubjectId, "Owner");
        var revokedId = await SeedGrantAsync(db, revokedAt: DateTime.UtcNow);
        var controller = CreateController(db, [Scope.GlucoseRead], ceiling: null);

        var revoked = await controller.UpdateGrant(revokedId, new UpdateGrantRequest { Label = "Renamed" });
        var missing = await controller.UpdateGrant(Guid.CreateVersion7(), new UpdateGrantRequest { Label = "Renamed" });

        revoked.Result.Should().BeOfType<NotFoundObjectResult>()
            .Which.Value.Should().BeEquivalentTo(
                missing.Result.Should().BeOfType<NotFoundObjectResult>().Which.Value);
    }

    [Fact]
    public async Task UpdateOwnAppGrantAsync_ReturnsNullForWrongOwner()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db, _ownerSubjectId, "Owner");
        var grantId = await SeedGrantAsync(db);

        var service = CreateService(db);
        var wrongOwnerId = Guid.CreateVersion7();
        var result = await service.UpdateOwnAppGrantAsync(grantId, wrongOwnerId, FullAccessCeiling, label: "Hacked");

        Assert.Null(result);
    }
}
