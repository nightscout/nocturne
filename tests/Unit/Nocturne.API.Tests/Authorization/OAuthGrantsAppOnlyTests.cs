using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Extensions;
using Nocturne.API.Models.OAuth;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Authorization;

/// <summary>
/// <c>/api/oauth/grants</c> serves the caller's own live App grants for GET, PATCH and DELETE, by the
/// one rule of <see cref="IOAuthGrantService.RevokeOwnAppGrantAsync"/>, driven through the controller
/// over the real service. A grant the rule refuses is answered as an absent one and stays as stored.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "OAuth")]
public class OAuthGrantsAppOnlyTests : IDisposable
{
    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly Guid _callerSubjectId = Guid.CreateVersion7();
    private readonly Guid _otherSubjectId = Guid.CreateVersion7();
    private readonly Guid _clientEntityId = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;

    public OAuthGrantsAppOnlyTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenantId);
    }

    public void Dispose() => _db.Dispose();

    public static TheoryData<string> RefusedTypes => new()
    {
        OAuthGrantTypes.Guest,
        OAuthGrantTypes.Direct,
        OAuthGrantTypes.Follower,
    };

    [Fact]
    public async Task Get_lists_the_callers_live_app_grant()
    {
        var grantId = await SeedGrantAsync(OAuthGrantTypes.App, _callerSubjectId);

        var listed = await ListAsync();

        listed.Should().ContainSingle().Which.Id.Should().Be(grantId);
    }

    [Theory]
    [MemberData(nameof(RefusedTypes))]
    public async Task Get_omits_the_callers_grant_of_another_type(string grantType)
    {
        await SeedGrantAsync(grantType, _callerSubjectId);

        (await ListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Get_omits_a_revoked_app_grant_and_another_subjects_app_grant()
    {
        await SeedGrantAsync(OAuthGrantTypes.App, _callerSubjectId, revoked: true);
        await SeedGrantAsync(OAuthGrantTypes.App, _otherSubjectId);

        (await ListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Get_lists_only_the_app_grant_among_grants_of_every_type()
    {
        var appId = await SeedGrantAsync(OAuthGrantTypes.App, _callerSubjectId);
        foreach (var type in new[] { OAuthGrantTypes.Guest, OAuthGrantTypes.Direct, OAuthGrantTypes.Follower })
            await SeedGrantAsync(type, _callerSubjectId);

        (await ListAsync()).Should().ContainSingle().Which.Id.Should().Be(appId);
    }

    [Fact]
    public async Task Patch_edits_the_callers_app_grant()
    {
        var grantId = await SeedGrantAsync(OAuthGrantTypes.App, _callerSubjectId);

        var result = await UpdateAsync(grantId, "Renamed", [Scope.TreatmentsRead]);

        var dto = result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<OAuthGrantDto>().Subject;
        dto.Label.Should().Be("Renamed");
        var stored = await StoredAsync(grantId);
        stored.Label.Should().Be("Renamed");
        stored.Scopes.Should().Equal([Scope.TreatmentsRead]);
    }

    [Theory]
    [MemberData(nameof(RefusedTypes))]
    public async Task Patch_answers_not_found_for_the_callers_grant_of_another_type_and_leaves_it(string grantType)
    {
        var grantId = await SeedGrantAsync(grantType, _callerSubjectId, label: "Before");

        var result = await UpdateAsync(grantId, "After", [Scope.GlucoseRead]);

        result.Result.Should().BeOfType<NotFoundObjectResult>();
        var stored = await StoredAsync(grantId);
        stored.Label.Should().Be("Before");
        stored.Scopes.Should().Equal([Scope.HealthRead]);
    }

    [Fact]
    public async Task Patch_answers_not_found_for_another_subjects_app_grant_and_leaves_it()
    {
        var grantId = await SeedGrantAsync(OAuthGrantTypes.App, _otherSubjectId, label: "Before");

        var result = await UpdateAsync(grantId, "After", null);

        result.Result.Should().BeOfType<NotFoundObjectResult>();
        (await StoredAsync(grantId)).Label.Should().Be("Before");
    }

    [Fact]
    public async Task Delete_revokes_the_callers_app_grant()
    {
        var grantId = await SeedGrantAsync(OAuthGrantTypes.App, _callerSubjectId);

        var result = await DeleteAsync(grantId);

        result.Should().BeOfType<NoContentResult>();
        (await StoredAsync(grantId)).RevokedAt.Should().NotBeNull();
    }

    [Theory]
    [MemberData(nameof(RefusedTypes))]
    public async Task Delete_answers_not_found_for_the_callers_grant_of_another_type_and_leaves_it(string grantType)
    {
        var grantId = await SeedGrantAsync(grantType, _callerSubjectId);

        var result = await DeleteAsync(grantId);

        result.Should().BeOfType<NotFoundObjectResult>();
        (await StoredAsync(grantId)).RevokedAt.Should().BeNull();
    }

    private async Task<IReadOnlyList<OAuthGrantDto>> ListAsync()
    {
        var result = await CreateController().GetGrants();
        return result.Result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<OAuthGrantListResponse>().Subject.Grants;
    }

    private Task<ActionResult<OAuthGrantDto>> UpdateAsync(Guid grantId, string? label, List<string>? scopes) =>
        CreateController().UpdateGrant(grantId, new UpdateGrantRequest { Label = label, Scopes = scopes });

    private Task<ActionResult> DeleteAsync(Guid grantId) => CreateController().DeleteGrant(grantId);

    private OAuthController CreateController()
    {
        var sessions = new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions()));
        var grants = new OAuthGrantService(
            _db.ContextFactory.AsNocturneFactory(),
            new OAuthGrantRepository(_db.ContextFactory.AsNocturneFactory()),
            Mock.Of<IOAuthClientService>(),
            new GrantRevocationService(sessions, new MemoryCache(new MemoryCacheOptions())),
            new GrantConsentService(NullLogger<GrantConsentService>.Instance),
            TimeProvider.System,
            NullLogger<OAuthGrantService>.Instance);

        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = _callerSubjectId,
        };
        httpContext.SetGrantedScopes((IReadOnlySet<string>)new HashSet<string> { Scope.FullAccess });

        return new OAuthController(
            Mock.Of<IOAuthClientService>(),
            grants,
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

    private async Task<Guid> SeedGrantAsync(
        string grantType, Guid subjectId, bool revoked = false, string? label = null)
    {
        using var db = _db.CreateContext();
        if (!await db.Subjects.AnyAsync())
        {
            db.Subjects.AddRange(
                new SubjectEntity { Id = _callerSubjectId, Name = "Caller" },
                new SubjectEntity { Id = _otherSubjectId, Name = "Other" });
            db.OAuthClients.Add(new OAuthClientEntity
            {
                Id = _clientEntityId,
                ClientId = "app-only-test-client",
                DisplayName = "Test App",
                RedirectUris = "[]",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
        }

        var grant = new OAuthGrantEntity
        {
            Id = Guid.CreateVersion7(),
            ClientEntityId = grantType == OAuthGrantTypes.App ? _clientEntityId : null,
            SubjectId = subjectId,
            GrantType = grantType,
            Scopes = [Scope.HealthRead],
            Label = label,
            RevokedAt = revoked ? DateTime.UtcNow : null,
            CreatedAt = DateTime.UtcNow,
        };
        db.OAuthGrants.Add(grant);
        await db.SaveChangesAsync();
        return grant.Id;
    }

    private async Task<OAuthGrantEntity> StoredAsync(Guid grantId)
    {
        using var db = _db.CreateContext();
        return await db.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == grantId);
    }
}
