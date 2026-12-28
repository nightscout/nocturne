using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using FluentAssertions;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using AuthSubjectModel = Nocturne.Core.Models.Authorization.Subject;
using AuthRoleModel = Nocturne.Core.Models.Authorization.Role;
using LegacySubject = Nocturne.Core.Models.Subject;
using LegacyRole = Nocturne.Core.Models.Role;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// Tests for authorization service CRUD operations
/// </summary>
public class AuthorizationServiceCrudTests : IDisposable
{
    private readonly Mock<IConfiguration> _mockConfiguration;
    private readonly Mock<ILogger<AuthorizationService>> _mockLogger;
    private readonly Mock<ISubjectService> _mockSubjectService;
    private readonly Mock<IRoleService> _mockRoleService;
    private readonly Mock<IJwtService> _mockJwtService;
    private readonly Mock<IDirectGrantService> _mockDirectGrantService;
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;
    private readonly Nocturne.Infrastructure.Data.Services.CategoryReadContext _categoryReadContext = new();
    private readonly AuthorizationService _authorizationService;

    private static readonly SubjectTokenCeiling Unbounded = new(AccessEndsAt: null, HistoryClamped: false);

    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly Guid _deviceSubjectId;

    public AuthorizationServiceCrudTests()
    {
        _mockConfiguration = new Mock<IConfiguration>();
        _mockLogger = new Mock<ILogger<AuthorizationService>>();
        _mockSubjectService = new Mock<ISubjectService>();
        _mockRoleService = new Mock<IRoleService>();
        _mockJwtService = new Mock<IJwtService>();
        _mockDirectGrantService = new Mock<IDirectGrantService>();

        _db = TestDbContextFactory.CreateSqlite();

        // Grants are tenant-scoped, so the context has to carry a tenant before anything can be
        // written to oauth_grants at all.
        _dbContext = _db.CreateContext(_tenantId);
        _dbContext.Tenants.Add(new TenantEntity
        {
            Id = _tenantId,
            Slug = "default",
            DisplayName = "Default",
            IsActive = true,
        });
        _dbContext.SaveChanges();

        _deviceSubjectId = SeedDeviceSubject();

        // Setup configuration
        _mockConfiguration
            .Setup(c => c["JwtSettings:SecretKey"])
            .Returns("TestSecretKeyForNightscout");

        _authorizationService = new AuthorizationService(
            _mockConfiguration.Object,
            _mockLogger.Object,
            _mockSubjectService.Object,
            _mockRoleService.Object,
            _mockDirectGrantService.Object,
            new OAuthGrantRepository(_dbContext.AsFactory()),
            _mockJwtService.Object,
            new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            _categoryReadContext,
            TimeProvider.System
        );
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _db.Dispose();
    }

    #region Subject CRUD Tests
    /// <summary>
    /// Gives the context's tenant the device subject a newly minted token is issued to, matching
    /// what <see cref="DeviceSubjectFilter"/> creates on demand.
    /// </summary>
    private Guid SeedDeviceSubject()
    {
        var subjectId = Guid.CreateVersion7();

        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = subjectId,
            Name = "Devices",
            IsActive = true,
            IsSystemSubject = true,
            ApprovalStatus = "Approved",
        });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = subjectId,
            DirectPermissions = [Scope.FullAccess],
            SysCreatedAt = DateTime.UtcNow,
            SysUpdatedAt = DateTime.UtcNow,
        });

        _dbContext.SaveChanges();
        return subjectId;
    }

    /// <summary>
    /// Puts a live direct grant on the context's tenant, which is what the Nightscout-compatible
    /// subjects API reads and writes now that a "subject" is a token rather than an account.
    /// </summary>
    private async Task<OAuthGrantEntity> SeedGrantAsync(
        string label, List<string> scopes, DateTime? revokedAt = null,
        string? digest = null, DateTime? expiresAt = null, bool limitTo24Hours = false)
    {
        var grant = new OAuthGrantEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = _deviceSubjectId,
            GrantType = OAuthGrantTypes.Direct,
            Scopes = scopes,
            Label = label,
            RevokedAt = revokedAt,
            LegacyTokenDigest = digest,
            ExpiresAt = expiresAt,
            LimitTo24Hours = limitTo24Hours,
            CreatedAt = DateTime.UtcNow,
        };

        _dbContext.OAuthGrants.Add(grant);
        await _dbContext.SaveChangesAsync();
        return grant;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAllSubjectsAsync_ReturnsLiveGrantsAsSubjects()
    {
        await SeedGrantAsync("Pump uploader", [Scope.GlucoseRead]);
        await SeedGrantAsync("Retired phone", [Scope.GlucoseRead], revokedAt: DateTime.UtcNow);

        var result = await _authorizationService.GetAllSubjectsAsync(Unbounded);

        // A revoked grant is gone as far as the API is concerned, but the row stays for audit.
        result.Should().ContainSingle().Which.Name.Should().Be("Pump uploader");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAllSubjectsAsync_RendersScopesAsLegacyPermissions()
    {
        await SeedGrantAsync("Pump uploader", [Scope.GlucoseRead]);

        var result = await _authorizationService.GetAllSubjectsAsync(Unbounded);

        // Round-trippable: what the list reports can be written straight back through
        // UpdateSubjectAsync without the grant losing authority.
        result.Single().Roles.Should().Contain("api:entries:read");
    }

    private const string Digest = "318030bcdc470b9d05518755491a80239a640400";

    private static DateTime InDays(int days) => new(2099, 1, 1 + days, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>A null caller end or token end is one that never comes.</summary>
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(null, false, null, false, true)]
    [InlineData(null, false, 3, true, true)]
    [InlineData(null, true, null, false, false)]
    [InlineData(null, true, null, true, true)]
    [InlineData(3, false, null, false, false)]
    [InlineData(3, false, 4, false, false)]
    [InlineData(3, false, 3, false, true)]
    [InlineData(3, false, 2, false, true)]
    [InlineData(3, true, 2, false, false)]
    public async Task ATokenIsShown_OnlyToACallerWhoCouldCreateIt(
        int? callerEndsInDays, bool callerClamped, int? tokenEndsInDays, bool tokenClamped, bool shown)
    {
        var grant = await SeedGrantAsync(
            "My Phone", [Scope.GlucoseRead], digest: Digest,
            expiresAt: tokenEndsInDays is { } tokenDays ? InDays(tokenDays) : null, limitTo24Hours: tokenClamped);
        var ceiling = new SubjectTokenCeiling(callerEndsInDays is { } days ? InDays(days) : null, callerClamped);
        var expected = shown ? "myphone-318030bcdc470b9d" : null;

        (await _authorizationService.GetAllSubjectsAsync(ceiling)).Single().AccessToken.Should().Be(expected);
        (await _authorizationService.UpdateSubjectAsync(
                new LegacySubject { Id = grant.Id.ToString(), Name = "My Phone" }, ceiling))!
            .AccessToken.Should().Be(expected);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ATokenIsNotShown_ToACallerWithNoCeiling()
    {
        var grant = await SeedGrantAsync("My Phone", [Scope.GlucoseRead], digest: Digest);

        (await _authorizationService.GetAllSubjectsAsync(tokens: null)).Single().AccessToken.Should().BeNull();
        (await _authorizationService.UpdateSubjectAsync(
                new LegacySubject { Id = grant.Id.ToString(), Name = "My Phone" }, tokens: null))!
            .AccessToken.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAllSubjectsAsync_DoesNotReportAnotherMembersOwnTokens()
    {
        var member = Guid.CreateVersion7();
        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = member,
            Name = "Mum",
            IsActive = true,
            ApprovalStatus = "Approved",
        });
        _dbContext.OAuthGrants.Add(new OAuthGrantEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = member,
            GrantType = OAuthGrantTypes.Direct,
            Scopes = [Scope.GlucoseRead],
            Label = "Mum's phone",
            CreatedAt = DateTime.UtcNow,
        });
        await _dbContext.SaveChangesAsync();

        var result = await _authorizationService.GetAllSubjectsAsync(Unbounded);

        // A member's own tokens are theirs to manage. Listing them on an admin screen would also
        // put them within reach of DeleteSubjectAsync, which revokes whatever it is handed.
        result.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteSubjectAsync_WillNotRevokeAnotherMembersToken()
    {
        var otherMembersGrant = Guid.CreateVersion7();

        var result = await _authorizationService.DeleteSubjectAsync(otherMembersGrant.ToString());

        result.Should().BeFalse();
        _mockDirectGrantService.Verify(
            d => d.RevokeAsync(
                It.IsAny<Guid?>(), otherMembersGrant, It.Is<Guid?>(id => id == null),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<AuthAuditActor>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateSubjectAsync_WithNoTranslatableRoles_IsRejectedRatherThanMinted()
    {
        _mockRoleService.Setup(r => r.GetAllRolesAsync()).ReturnsAsync([]);

        // Nightscout will create a subject that holds nothing. A grant cannot, so the caller has to
        // hear about it rather than receive a token that refuses every request it is used for.
        var create = () => _authorizationService.CreateSubjectAsync(new LegacySubject
        {
            Name = "Holds nothing",
            Roles = ["a-role-nocturne-cannot-translate"],
        }, maker: null, hashedSecret: null);

        await create.Should().ThrowAsync<InputRefusedException>();
        _mockDirectGrantService.Verify(
            d => d.CreateNightscoutTokenAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetSubjectByIdAsync_WithValidId_ReturnsGrant()
    {
        var grant = await SeedGrantAsync("Pump uploader", [Scope.GlucoseRead]);

        var result = await _authorizationService.GetSubjectByIdAsync(grant.Id.ToString());

        result.Should().NotBeNull();
        result!.Name.Should().Be("Pump uploader");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetSubjectByIdAsync_WithNonExistentId_ReturnsNull()
    {
        var result = await _authorizationService.GetSubjectByIdAsync(Guid.NewGuid().ToString());

        result.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetSubjectByIdAsync_WithInvalidGuidFormat_ReturnsNull()
    {
        var result = await _authorizationService.GetSubjectByIdAsync("not-a-guid");

        result.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateSubjectAsync_MintsAGrantOnTheDeviceSubjectThatStopsWhenItsMakerDoes()
    {
        var grantId = Guid.CreateVersion7();

        _mockRoleService
            .Setup(r => r.GetAllRolesAsync())
            .ReturnsAsync([new AuthRoleModel
            {
                Id = Guid.NewGuid(),
                Name = "readable",
                Permissions = ["*:*:read"],
            }]);

        _mockDirectGrantService
            .Setup(d => d.CreateNightscoutTokenAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DirectGrantCreationResult.Created(new CreateDirectGrantResponse
            {
                Id = grantId,
                Token = "newdevices-0123456789abcdef",
                Label = "New Device Subject",
                Scopes = [Scope.GlucoseRead],
                CreatedAt = DateTime.UtcNow,
            }));

        var makerId = Guid.CreateVersion7();
        var accessEndsAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var maker = new CredentialMaker(makerId, accessEndsAt, ReadAsMember: true);
        var result = await _authorizationService.CreateSubjectAsync(new LegacySubject
        {
            Name = "New Device Subject",
            Roles = ["readable"],
            Notes = "By the bed",
        }, maker, "hashed-secret");

        result.Id.Should().Be(grantId.ToString());
        result.AccessToken.Should().Be("newdevices-0123456789abcdef");

        // The token hangs off the device subject, which is a member, so MemberScopeMiddleware has a
        // membership to intersect the grant's scopes with. A grant on a non-member would
        // authenticate and then be dropped straight back to unauthenticated.
        _mockDirectGrantService.Verify(
            d => d.CreateNightscoutTokenAsync(
                _deviceSubjectId,
                "New Device Subject",
                It.Is<IReadOnlyCollection<string>>(scopes => scopes.Contains(Scope.GlucoseRead)),
                It.Is<IReadOnlyList<string>>(names => names.SequenceEqual(new[] { "readable" })), "By the bed",
                false, "hashed-secret", maker, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateSubjectAsync_LogsAFailureAsAnErrorButNotAMakerRemovedBeforeTheTokenIsStored(bool failure)
    {
        _mockRoleService
            .Setup(r => r.GetAllRolesAsync())
            .ReturnsAsync([new AuthRoleModel { Id = Guid.NewGuid(), Name = "readable", Permissions = ["*:*:read"] }]);
        Exception thrown = failure ? new InvalidOperationException("store down") : new MemberAccessChangedException();
        _mockDirectGrantService
            .Setup(d => d.CreateNightscoutTokenAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(thrown);

        var act = () => _authorizationService.CreateSubjectAsync(
            new LegacySubject { Name = "Removed", Roles = ["readable"] },
            new CredentialMaker(Guid.CreateVersion7(), null, ReadAsMember: true),
            hashedSecret: null);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(thrown);
        _mockLogger.Verify(
            l => l.Log(LogLevel.Error, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            failure ? Times.Once() : Times.Never());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateSubjectAsync_ByAClampedCaller_MintsAClampedToken()
    {
        _categoryReadContext.ClampMemberHistory();
        _mockRoleService
            .Setup(r => r.GetAllRolesAsync())
            .ReturnsAsync([new AuthRoleModel
            {
                Id = Guid.NewGuid(),
                Name = "readable",
                Permissions = ["*:*:read"],
            }]);
        _mockDirectGrantService
            .Setup(d => d.CreateNightscoutTokenAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DirectGrantCreationResult.Created(new CreateDirectGrantResponse
            {
                Id = Guid.CreateVersion7(),
                Token = "newdevices-0123456789abcdef",
                Label = "Clamped",
                Scopes = [Scope.GlucoseRead],
                CreatedAt = DateTime.UtcNow,
            }));

        await _authorizationService.CreateSubjectAsync(new LegacySubject
        {
            Name = "Clamped",
            Roles = ["readable"],
        }, maker: null, hashedSecret: null);

        _mockDirectGrantService.Verify(
            d => d.CreateNightscoutTokenAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(), true,
                It.IsAny<string?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateSubjectAsync_WithExistingGrant_RelabelsAndRescopesIt()
    {
        var grant = await SeedGrantAsync("Old name", [Scope.GlucoseRead]);

        _mockRoleService.Setup(r => r.GetAllRolesAsync()).ReturnsAsync([]);

        var result = await _authorizationService.UpdateSubjectAsync(new LegacySubject
        {
            Id = grant.Id.ToString(),
            Name = "New name",
            Roles = ["api:treatments:read"],
        }, Unbounded);

        result.Should().NotBeNull();
        result!.Name.Should().Be("New name");

        var reloaded = await _dbContext.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == grant.Id);
        reloaded.Scopes.Should().Equal(Scope.TreatmentsRead);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateSubjectAsync_WhenTheGrantIsRefused_ThrowsTheRefusalWithItsText()
    {
        ReturnsRolesDifferingByCase();
        _mockDirectGrantService
            .Setup(d => d.CreateNightscoutTokenAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DirectGrantCreationResult.Invalid("That label is taken."));

        var create = () => _authorizationService.CreateSubjectAsync(new LegacySubject
        {
            Name = "Cased",
            Roles = ["Foo"],
        }, maker: null, hashedSecret: null);

        (await create.Should().ThrowAsync<InputRefusedException>()).Which.Message.Should().Be("That label is taken.");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateSubjectAsync_WithRolesThatDifferOnlyByCase_GrantsTheScopesOfTheNamesGiven()
    {
        ReturnsRolesDifferingByCase();
        IReadOnlyCollection<string>? minted = null;

        _mockDirectGrantService
            .Setup(d => d.CreateNightscoutTokenAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, IReadOnlyCollection<string>, IReadOnlyList<string>, string?, bool, string?, CredentialMaker?, CancellationToken>(
                (_, _, scopes, _, _, _, _, _, _) => minted = scopes)
            .ReturnsAsync(DirectGrantCreationResult.Created(new CreateDirectGrantResponse
            {
                Id = Guid.CreateVersion7(),
                Token = "newdevices-0123456789abcdef",
                Label = "Cased",
                Scopes = [Scope.GlucoseRead],
                CreatedAt = DateTime.UtcNow,
            }));

        await _authorizationService.CreateSubjectAsync(
            new LegacySubject { Name = "Cased", Roles = ["Foo"] }, maker: null, hashedSecret: null);
        minted.Should().Equal(Scope.TreatmentsRead);

        await _authorizationService.CreateSubjectAsync(
            new LegacySubject { Name = "Cased", Roles = ["foo"] }, maker: null, hashedSecret: null);
        minted.Should().Equal(Scope.GlucoseRead);

        await _authorizationService.CreateSubjectAsync(
            new LegacySubject { Name = "Cased", Roles = ["Foo", "foo"] }, maker: null, hashedSecret: null);
        minted.Should().BeEquivalentTo(Scope.TreatmentsRead, Scope.GlucoseRead);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateSubjectAsync_WithRolesThatDifferOnlyByCase_GrantsTheScopesOfTheNamesGiven()
    {
        var grant = await SeedGrantAsync("Cased", [Scope.GlucoseRead]);
        ReturnsRolesDifferingByCase();

        await _authorizationService.UpdateSubjectAsync(new LegacySubject
        {
            Id = grant.Id.ToString(),
            Roles = ["Foo"],
        }, Unbounded);
        (await StoredScopesAsync(grant.Id)).Should().Equal(Scope.TreatmentsRead);

        await _authorizationService.UpdateSubjectAsync(new LegacySubject
        {
            Id = grant.Id.ToString(),
            Roles = ["foo"],
        }, Unbounded);
        (await StoredScopesAsync(grant.Id)).Should().Equal(Scope.GlucoseRead);

        await _authorizationService.UpdateSubjectAsync(new LegacySubject
        {
            Id = grant.Id.ToString(),
            Roles = ["Foo", "foo"],
        }, Unbounded);
        (await StoredScopesAsync(grant.Id)).Should().BeEquivalentTo(Scope.TreatmentsRead, Scope.GlucoseRead);
    }

    private void ReturnsRolesDifferingByCase() =>
        _mockRoleService
            .Setup(r => r.GetAllRolesAsync())
            .ReturnsAsync(
            [
                new AuthRoleModel { Id = Guid.NewGuid(), Name = "Foo", Permissions = ["api:treatments:read"] },
                new AuthRoleModel { Id = Guid.NewGuid(), Name = "foo", Permissions = ["api:entries:read"] },
            ]);

    private async Task<List<string>> StoredScopesAsync(Guid grantId) =>
        (await _dbContext.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == grantId)).Scopes;

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("ADMIN")]
    [InlineData("Admin")]
    [InlineData("READABLE")]
    [InlineData("Readable")]
    public async Task CreateSubjectAsync_WithASeededRoleNameInAnotherCase_IsRefusedAsAnUnknownRole(string name)
    {
        _mockRoleService
            .Setup(r => r.GetAllRolesAsync())
            .ReturnsAsync(
            [
                new AuthRoleModel { Id = Guid.NewGuid(), Name = "admin", Permissions = ["*"] },
                new AuthRoleModel { Id = Guid.NewGuid(), Name = "readable", Permissions = ["*:*:read"] },
            ]);

        var create = () => _authorizationService.CreateSubjectAsync(
            new LegacySubject { Name = "Cased", Roles = [name] }, maker: null, hashedSecret: null);

        await create.Should().ThrowAsync<InputRefusedException>();
        _mockDirectGrantService.Verify(
            d => d.CreateNightscoutTokenAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("admin", Scope.FullAccess)]
    [InlineData("readable", Scope.GlucoseRead)]
    public async Task CreateSubjectAsync_WithASeededRoleNameNotStored_ResolvesItExactly(string name, string expected)
    {
        _mockRoleService.Setup(r => r.GetAllRolesAsync()).ReturnsAsync([]);
        IReadOnlyCollection<string>? minted = null;

        _mockDirectGrantService
            .Setup(d => d.CreateNightscoutTokenAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, IReadOnlyCollection<string>, IReadOnlyList<string>, string?, bool, string?, CredentialMaker?, CancellationToken>(
                (_, _, scopes, _, _, _, _, _, _) => minted = scopes)
            .ReturnsAsync(DirectGrantCreationResult.Created(new CreateDirectGrantResponse
            {
                Id = Guid.CreateVersion7(),
                Token = "newdevices-0123456789abcdef",
                Label = "Seeded",
                Scopes = [Scope.GlucoseRead],
                CreatedAt = DateTime.UtcNow,
            }));

        await _authorizationService.CreateSubjectAsync(
            new LegacySubject { Name = "Seeded", Roles = [name] }, maker: null, hashedSecret: null);

        minted.Should().Contain(expected);
        if (expected == Scope.FullAccess)
        {
            minted.Should().Contain(Scope.AllScopes);
        }
        else
        {
            minted.Should().NotContain(Scope.FullAccess);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateSubjectAsync_ReadingBackAFullAccessGrant_DoesNotFreezeItsScopes()
    {
        var grant = await SeedGrantAsync("Boss", [Scope.FullAccess]);

        _mockRoleService.Setup(r => r.GetAllRolesAsync()).ReturnsAsync([]);

        // A client that reads a subject and writes it straight back changes nothing it meant to
        // change.
        var read = await _authorizationService.GetSubjectByIdAsync(grant.Id.ToString());

        await _authorizationService.UpdateSubjectAsync(new LegacySubject
        {
            Id = grant.Id.ToString(),
            Name = read!.Name,
            Roles = read.Roles,
        }, Unbounded);

        var reloaded = await _dbContext.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == grant.Id);
        reloaded.Scopes.Should().Equal(Scope.FullAccess);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateSubjectAsync_WithoutRoles_LeavesTheGrantsAuthorityAlone()
    {
        var grant = await SeedGrantAsync("Pump uploader", [Scope.GlucoseRead]);

        var result = await _authorizationService.UpdateSubjectAsync(new LegacySubject
        {
            Id = grant.Id.ToString(),
            Name = "Renamed",
        }, Unbounded);

        result.Should().NotBeNull();

        // Omitting roles is not the same as asking for none; a client that only renames must not
        // silently strip the token of everything it could do.
        var reloaded = await _dbContext.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == grant.Id);
        reloaded.Scopes.Should().Equal(Scope.GlucoseRead);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateSubjectAsync_WithNoTranslatableRoles_IsRejectedRatherThanZeroed()
    {
        var grant = await SeedGrantAsync("Pump uploader", [Scope.GlucoseRead]);
        _mockRoleService.Setup(r => r.GetAllRolesAsync()).ReturnsAsync([]);

        var update = () => _authorizationService.UpdateSubjectAsync(new LegacySubject
        {
            Id = grant.Id.ToString(),
            Name = "Pump uploader",
            Roles = ["a-role-nocturne-cannot-translate"],
        }, Unbounded);

        await update.Should().ThrowAsync<InputRefusedException>();

        // Answering 200 here leaves a token that authenticates and then refuses every request it is
        // used for, with nothing said about why.
        var reloaded = await _dbContext.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == grant.Id);
        reloaded.Scopes.Should().Equal(Scope.GlucoseRead);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateSubjectAsync_ByACallerLimitedTo24Hours_DoesNotWidenATokenWithoutTheLimit()
    {
        var grant = await SeedGrantAsync("Pump", [Scope.GlucoseReadWrite]);
        _mockRoleService.Setup(r => r.GetAllRolesAsync()).ReturnsAsync([]);
        var clamped = Unbounded with { HistoryClamped = true };

        LegacySubject With(string role) => new() { Id = grant.Id.ToString(), Name = "Renamed", Roles = [role] };

        await _authorizationService.Invoking(s => s.UpdateSubjectAsync(With("api:treatments:read"), clamped))
            .Should().ThrowAsync<GrantCeilingViolationException>();
        (await StoredScopesAsync(grant.Id)).Should().Equal(Scope.GlucoseReadWrite);

        (await _authorizationService.UpdateSubjectAsync(With("api:entries:read"), clamped))!.Name.Should().Be("Renamed");
        (await StoredScopesAsync(grant.Id)).Should().Equal([Scope.GlucoseRead], "a narrower token is no more than it was");
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(60, false)]
    [InlineData(null, false)]
    [Trait("Category", "Unit")]
    public async Task UpdateSubjectAsync_ByACallerWhoseAccessEnds_WidensOnlyATokenThatEndsNoLater(
        int? callerDaysLeft, bool refused)
    {
        var now = DateTime.UtcNow;
        var grant = await SeedGrantAsync("Pump", [Scope.GlucoseRead]);
        await _dbContext.OAuthGrants.Where(g => g.Id == grant.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(g => g.ExpiresAt, now.AddDays(30)));
        _mockRoleService.Setup(r => r.GetAllRolesAsync()).ReturnsAsync([]);
        var tokens = Unbounded with { AccessEndsAt = callerDaysLeft is { } days ? now.AddDays(days) : null };

        var update = () => _authorizationService.UpdateSubjectAsync(
            new LegacySubject { Id = grant.Id.ToString(), Roles = ["api:entries:read", "api:treatments:read"] }, tokens);

        if (refused)
            await update.Should().ThrowAsync<GrantCeilingViolationException>();
        else
            await update.Should().NotThrowAsync();
        (await StoredScopesAsync(grant.Id)).Should().HaveCount(refused ? 1 : 2);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateSubjectAsync_WithNonExistentSubject_ReturnsNull()
    {
        var result = await _authorizationService.UpdateSubjectAsync(new LegacySubject
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Nobody",
        }, Unbounded);

        result.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteSubjectAsync_WithValidId_RevokesTheGrant()
    {
        var grantId = Guid.CreateVersion7();

        _mockDirectGrantService
            .Setup(d => d.RevokeAsync(
                It.IsAny<Guid?>(), grantId, _deviceSubjectId, null, null,
                It.IsAny<AuthAuditActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await _authorizationService.DeleteSubjectAsync(grantId.ToString());

        result.Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteSubjectAsync_WithNonExistentId_ReturnsFalse()
    {
        _mockDirectGrantService
            .Setup(d => d.RevokeAsync(
                It.IsAny<Guid?>(), It.IsAny<Guid>(), _deviceSubjectId, null, null,
                It.IsAny<AuthAuditActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var result = await _authorizationService.DeleteSubjectAsync(Guid.NewGuid().ToString());

        result.Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteSubjectAsync_WithInvalidGuidFormat_ReturnsFalse()
    {
        var result = await _authorizationService.DeleteSubjectAsync("not-a-guid");

        result.Should().BeFalse();
    }

    #endregion

    #region Role CRUD Tests

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAllRolesAsync_ReturnsRolesFromService()
    {
        // Arrange
        var authRoles = new List<AuthRoleModel>
        {
            new AuthRoleModel
            {
                Id = Guid.NewGuid(),
                Name = "admin",
                Description = "Full administrative access",
                Permissions = new List<string> { "*" },
                IsSystemRole = true
            },
            new AuthRoleModel
            {
                Id = Guid.NewGuid(),
                Name = "readable",
                Description = "Read-only access",
                Permissions = new List<string> { "api:*:read" },
                IsSystemRole = true
            }
        };

        _mockRoleService
            .Setup(r => r.GetAllRolesAsync())
            .ReturnsAsync(authRoles);

        // Act
        var result = await _authorizationService.GetAllRolesAsync();

        // Assert
        Assert.NotNull(result);
        Assert.Equal(2, result.Count);
        Assert.Equal("admin", result[0].Name);
        Assert.Equal("readable", result[1].Name);
        _mockRoleService.Verify(r => r.GetAllRolesAsync(), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetRoleByIdAsync_WithValidId_ReturnsRole()
    {
        // Arrange
        var roleId = Guid.NewGuid();
        var authRole = new AuthRoleModel
        {
            Id = roleId,
            Name = "custom-role",
            Description = "A custom role",
            Permissions = new List<string> { "api:entries:read" },
            IsSystemRole = false
        };

        _mockRoleService
            .Setup(r => r.GetRoleByIdAsync(roleId))
            .ReturnsAsync(authRole);

        // Act
        var result = await _authorizationService.GetRoleByIdAsync(roleId.ToString());

        // Assert
        Assert.NotNull(result);
        Assert.Equal("custom-role", result.Name);
        Assert.Equal(roleId.ToString(), result.Id);
        _mockRoleService.Verify(r => r.GetRoleByIdAsync(roleId), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetRoleByIdAsync_WithNonExistentId_ReturnsNull()
    {
        // Arrange
        var roleId = Guid.NewGuid();

        _mockRoleService
            .Setup(r => r.GetRoleByIdAsync(roleId))
            .ReturnsAsync((AuthRoleModel?)null);

        // Act
        var result = await _authorizationService.GetRoleByIdAsync(roleId.ToString());

        // Assert
        Assert.Null(result);
        _mockRoleService.Verify(r => r.GetRoleByIdAsync(roleId), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetRoleByIdAsync_WithInvalidGuidFormat_ReturnsNull()
    {
        // Arrange
        var invalidId = "not-a-valid-guid";

        // Act
        var result = await _authorizationService.GetRoleByIdAsync(invalidId);

        // Assert
        Assert.Null(result);
        _mockRoleService.Verify(r => r.GetRoleByIdAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateRoleAsync_CreatesAndReturnsRole()
    {
        // Arrange
        var legacyRole = new LegacyRole
        {
            Name = "editor",
            Permissions = new List<string> { "api:treatments:*", "api:entries:read" },
            Notes = "Editor role description"
        };

        var createdRole = new AuthRoleModel
        {
            Id = Guid.NewGuid(),
            Name = "editor",
            Description = "Editor role description",
            Permissions = new List<string> { "api:treatments:*", "api:entries:read" },
            IsSystemRole = false
        };

        _mockRoleService
            .Setup(r => r.CreateRoleAsync(It.IsAny<AuthRoleModel>()))
            .ReturnsAsync(createdRole);

        // Act
        var result = await _authorizationService.CreateRoleAsync(legacyRole);

        // Assert
        Assert.NotNull(result);
        Assert.Equal("editor", result.Name);
        Assert.NotNull(result.Id);
        _mockRoleService.Verify(r => r.CreateRoleAsync(It.Is<AuthRoleModel>(role =>
            role.Name == "editor" &&
            role.Description == "Editor role description" &&
            role.IsSystemRole == false
        )), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateRoleAsync_WithExistingRole_ReturnsUpdated()
    {
        // Arrange
        var roleId = Guid.NewGuid();
        var legacyRole = new LegacyRole
        {
            Id = roleId.ToString(),
            Name = "updated-role",
            Permissions = new List<string> { "api:*:read" },
            Notes = "Updated description"
        };

        var existingRole = new AuthRoleModel
        {
            Id = roleId,
            Name = "original-role",
            Description = "Original description",
            Permissions = new List<string> { "api:entries:read" },
            IsSystemRole = false
        };

        var updatedRole = new AuthRoleModel
        {
            Id = roleId,
            Name = "updated-role",
            Description = "Updated description",
            Permissions = new List<string> { "api:*:read" },
            IsSystemRole = false
        };

        _mockRoleService
            .Setup(r => r.GetRoleByIdAsync(roleId))
            .ReturnsAsync(existingRole);

        _mockRoleService
            .Setup(r => r.UpdateRoleAsync(It.IsAny<AuthRoleModel>()))
            .ReturnsAsync(updatedRole);

        // Act
        var result = await _authorizationService.UpdateRoleAsync(legacyRole);

        // Assert
        Assert.NotNull(result);
        Assert.Equal("updated-role", result.Name);
        _mockRoleService.Verify(r => r.UpdateRoleAsync(It.IsAny<AuthRoleModel>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateRoleAsync_WithNonExistentRole_ReturnsNull()
    {
        // Arrange
        var roleId = Guid.NewGuid();
        var legacyRole = new LegacyRole
        {
            Id = roleId.ToString(),
            Name = "non-existent-role"
        };

        _mockRoleService
            .Setup(r => r.GetRoleByIdAsync(roleId))
            .ReturnsAsync((AuthRoleModel?)null);

        // Act
        var result = await _authorizationService.UpdateRoleAsync(legacyRole);

        // Assert
        Assert.Null(result);
        _mockRoleService.Verify(r => r.UpdateRoleAsync(It.IsAny<AuthRoleModel>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteRoleAsync_WithValidId_ReturnsTrue()
    {
        // Arrange
        var roleId = Guid.NewGuid();

        _mockRoleService
            .Setup(r => r.DeleteRoleAsync(roleId))
            .ReturnsAsync(true);

        // Act
        var result = await _authorizationService.DeleteRoleAsync(roleId.ToString());

        // Assert
        Assert.True(result);
        _mockRoleService.Verify(r => r.DeleteRoleAsync(roleId), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteRoleAsync_WithSystemRole_ReturnsFalse()
    {
        // Arrange
        var roleId = Guid.NewGuid();

        // The RoleService returns false for system roles
        _mockRoleService
            .Setup(r => r.DeleteRoleAsync(roleId))
            .ReturnsAsync(false);

        // Act
        var result = await _authorizationService.DeleteRoleAsync(roleId.ToString());

        // Assert
        Assert.False(result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteRoleAsync_WithInvalidGuidFormat_ReturnsFalse()
    {
        // Arrange
        var invalidId = "not-a-valid-guid";

        // Act
        var result = await _authorizationService.DeleteRoleAsync(invalidId);

        // Assert
        Assert.False(result);
        _mockRoleService.Verify(r => r.DeleteRoleAsync(It.IsAny<Guid>()), Times.Never);
    }

    #endregion
}
