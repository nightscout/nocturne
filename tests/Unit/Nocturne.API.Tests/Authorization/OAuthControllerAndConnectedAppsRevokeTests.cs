using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.ClientDevices;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Authorization;

/// <summary>
/// <c>DELETE /api/oauth/grants/{id}</c> and <c>DELETE /api/v4/account/connected-apps/{id}</c> revoke
/// by <see cref="IOAuthGrantService.RevokeOwnAppGrantAsync"/>, driven here through each route over the
/// real service: the caller's own app grant only, from the person's own sign-in.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "OAuth")]
public class OAuthControllerAndConnectedAppsRevokeTests : IDisposable
{
    public enum Route
    {
        OAuthGrants,
        ConnectedApps,
    }

    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly Guid _callerSubjectId = Guid.CreateVersion7();
    private readonly Guid _otherSubjectId = Guid.CreateVersion7();
    private readonly Guid _clientEntityId = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;
    private readonly GuestSessionCacheService _sessionCache = new(new MemoryCache(new MemoryCacheOptions()));

    public OAuthControllerAndConnectedAppsRevokeTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenantId);
    }

    public void Dispose() => _db.Dispose();

    public static TheoryData<Route> Routes => new() { Route.OAuthGrants, Route.ConnectedApps };

    public static TheoryData<Route, string> RoutesAndOtherGrantTypes
    {
        get
        {
            var data = new TheoryData<Route, string>();
            foreach (var route in Enum.GetValues<Route>())
            {
                data.Add(route, OAuthGrantTypes.Guest);
                data.Add(route, OAuthGrantTypes.Direct);
                data.Add(route, OAuthGrantTypes.Follower);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task The_callers_own_app_grant_is_revoked(Route route)
    {
        var grantId = await SeedGrantAsync(OAuthGrantTypes.App, _callerSubjectId);

        var result = await RevokeAsync(route, grantId);

        StatusOf(result).Should().Be(StatusCodes.Status204NoContent);
        (await IsRevokedAsync(grantId)).Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(RoutesAndOtherGrantTypes))]
    public async Task The_callers_own_grant_of_another_type_is_not_found_and_stays_live(Route route, string grantType)
    {
        var grantId = await SeedGrantAsync(grantType, _callerSubjectId);

        var result = await RevokeAsync(route, grantId);

        StatusOf(result).Should().Be(StatusCodes.Status404NotFound,
            "guest links and direct grants are revoked through their own routes, with their own rules");
        (await IsRevokedAsync(grantId)).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Another_subjects_app_grant_is_not_found_and_stays_live(Route route)
    {
        var grantId = await SeedGrantAsync(OAuthGrantTypes.App, _otherSubjectId);

        var result = await RevokeAsync(route, grantId);

        StatusOf(result).Should().Be(StatusCodes.Status404NotFound);
        (await IsRevokedAsync(grantId)).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public void A_delegated_credential_is_refused(Route route)
    {
        var refusal = RunFilters(route, new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.OAuthAccessToken,
            SubjectId = _callerSubjectId,
        });

        refusal.Should().BeOfType<ForbidResult>("an app holding a token is not the person");
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public void A_handed_off_session_is_asked_to_sign_in(Route route)
    {
        var refusal = RunFilters(route, new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = _callerSubjectId,
            IsHandedOff = true,
        });

        refusal.Should().BeOfType<ObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>()
            .Which.Extensions["code"].Should().Be(RequireInteractiveSessionAttribute.SignInRequiredCode);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public void The_persons_own_sign_in_passes(Route route) =>
        RunFilters(route, new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = _callerSubjectId,
        }).Should().BeNull();

    private async Task<IActionResult> RevokeAsync(Route route, Guid grantId)
    {
        var grants = new OAuthGrantService(
            _db.ContextFactory.AsNocturneFactory(),
            new OAuthGrantRepository(_db.ContextFactory.AsNocturneFactory()),
            Mock.Of<IOAuthClientService>(),
            _sessionCache,
            new GrantRevocationService(_sessionCache, new MemoryCache(new MemoryCacheOptions())),
            new GrantConsentService(NullLogger<GrantConsentService>.Instance),
            TimeProvider.System,
            NullLogger<OAuthGrantService>.Instance);
        var context = new ControllerContext { HttpContext = CallerContext(SignedIn()) };

        return route switch
        {
            Route.OAuthGrants => await new OAuthController(
                Mock.Of<IOAuthClientService>(),
                grants,
                Mock.Of<IOAuthTokenService>(),
                Mock.Of<IOAuthDeviceCodeService>(),
                Mock.Of<ISubjectService>(),
                Mock.Of<IJwtService>(),
                Mock.Of<IOAuthTokenRevocationCache>(),
                NullLogger<OAuthController>.Instance) { ControllerContext = context }.DeleteGrant(grantId),
            Route.ConnectedApps => await new ConnectedAppsController(
                grants,
                Mock.Of<IOAuthTokenService>(),
                Mock.Of<IClientDeviceService>(),
                NullLogger<ConnectedAppsController>.Instance) { ControllerContext = context }
                .Revoke(grantId, CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(route)),
        };
    }

    /// <summary>Runs the authorization filters MVC runs before the action, as it runs them.</summary>
    private static IActionResult? RunFilters(Route route, AuthContext auth)
    {
        var (controller, action) = route switch
        {
            Route.OAuthGrants => (typeof(OAuthController), nameof(OAuthController.DeleteGrant)),
            Route.ConnectedApps => (typeof(ConnectedAppsController), nameof(ConnectedAppsController.Revoke)),
            _ => throw new ArgumentOutOfRangeException(nameof(route)),
        };
        var method = controller.GetMethod(action, BindingFlags.Public | BindingFlags.Instance)!;
        var filters = controller.GetCustomAttributes(inherit: true)
            .Concat(method.GetCustomAttributes(inherit: true))
            .OfType<IAuthorizationFilter>()
            .ToList();
        filters.Should().NotBeEmpty("the route must carry the gate this test runs");

        var context = new AuthorizationFilterContext(
            new ActionContext(CallerContext(auth), new RouteData(), new ActionDescriptor()),
            []);
        foreach (var filter in filters)
        {
            filter.OnAuthorization(context);
            if (context.Result is not null)
                break;
        }

        return context.Result;
    }

    private AuthContext SignedIn() => new()
    {
        IsAuthenticated = true,
        AuthType = AuthType.SessionCookie,
        SubjectId = _callerSubjectId,
    };

    private static DefaultHttpContext CallerContext(AuthContext auth)
    {
        var httpContext = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddMvcCore().Services.BuildServiceProvider(),
        };
        httpContext.Items["AuthContext"] = auth;
        return httpContext;
    }

    private static int? StatusOf(IActionResult result) => (result as IStatusCodeActionResult)?.StatusCode;

    private async Task<Guid> SeedGrantAsync(string grantType, Guid subjectId)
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
                ClientId = "revoke-test-client",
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
            Scopes = [Scope.GlucoseRead],
            CreatedAt = DateTime.UtcNow,
        };
        db.OAuthGrants.Add(grant);
        await db.SaveChangesAsync();
        return grant.Id;
    }

    private async Task<bool> IsRevokedAsync(Guid grantId)
    {
        using var db = _db.CreateContext();
        return (await db.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == grantId)).RevokedAt is not null;
    }
}
