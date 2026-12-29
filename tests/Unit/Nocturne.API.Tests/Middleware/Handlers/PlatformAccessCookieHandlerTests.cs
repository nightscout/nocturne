using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Middleware.Handlers;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Cache.Configuration;
using Nocturne.Infrastructure.Cache.Services;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Middleware.Handlers;

/// <summary>
/// Verifies that <see cref="PlatformAccessCookieHandler"/> only confers platform-access
/// authentication for a genuine, platform-access-marked grant pinned to the resolved tenant,
/// whose subject is still a platform admin and whose token has not been revoked — and skips (falls through to the normal auth chain)
/// for anything else.
/// </summary>
public class PlatformAccessCookieHandlerTests : IDisposable
{
    private const string Session = "operator-session";

    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly Guid _otherTenantId = Guid.CreateVersion7();
    private readonly Guid _subjectId = Guid.CreateVersion7();
    private readonly Guid _revokedSubjectId = Guid.CreateVersion7();

    private readonly SqliteTestDatabase _db;
    private readonly IJwtService _jwt;
    private readonly IOAuthTokenRevocationCache _revocations;
    private readonly PlatformAccessCookieHandler _handler;
    private readonly OidcOptions _oidc = new();

    public PlatformAccessCookieHandlerTests()
    {
        var jwtOptions = Options.Create(new JwtOptions
        {
            SecretKey = "platform-access-test-secret-key-32+chars",
            Issuer = "nocturne",
            Audience = "nocturne-api",
            AccessTokenLifetimeMinutes = 15,
        });
        _jwt = new JwtService(jwtOptions, NullLogger<JwtService>.Instance, TimeProvider.System);

        _db = TestDbContextFactory.CreateSqlite();
        using (var ctx = _db.CreateContext())
        {
            ctx.Subjects.Add(new SubjectEntity { Id = _subjectId, Name = "Operator", IsActive = true, IsPlatformAdmin = true });
            ctx.Subjects.Add(new SubjectEntity { Id = _revokedSubjectId, Name = "Ex-Operator", IsActive = true, IsPlatformAdmin = false });
            foreach (var subject in new[] { _subjectId, _revokedSubjectId })
            {
                ctx.RefreshTokens.Add(new RefreshTokenEntity
                {
                    Id = Guid.CreateVersion7(), SubjectId = subject, OidcSessionId = Session, TokenHash = $"hash-{subject}",
                    ExpiresAt = DateTime.UtcNow.AddDays(1),
                });
            }
            ctx.SaveChanges();
        }

        _revocations = new OAuthTokenRevocationCache(
            new MemoryCacheService(
                new MemoryCache(new MemoryCacheOptions()),
                Options.Create(new CacheConfiguration()),
                NullLogger<MemoryCacheService>.Instance),
            NullLogger<OAuthTokenRevocationCache>.Instance);

        var services = new ServiceCollection();
        services.AddSingleton(_jwt);
        services.AddSingleton(_revocations);
        services.AddSingleton(Mock.Of<IOAuthGrantService>());
        services.AddSingleton<ILogger<JwtCredentialValidator>>(NullLogger<JwtCredentialValidator>.Instance);
        services.AddScoped<IJwtCredentialValidator, JwtCredentialValidator>();
        services.AddDbContextFactory<NocturneDbContext>(o => o
            .UseSqlite(_db.Connection)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));
        services.AddDataServices();
        services.AddSingleton(AccountLinkRoutes.Off);
        services.AddSingleton<IFirstPartyTokenRepository>(
            new EfFirstPartyTokenRepository(_db.ContextFactory.AsNocturneFactory()));
        var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        _handler = new PlatformAccessCookieHandler(
            scopeFactory,
            NullLogger<PlatformAccessCookieHandler>.Instance,
            Options.Create(_oidc),
            TimeProvider.System);
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task ValidGrant_MatchingTenant_PlatformAdmin_AuthenticatesAsPlatformAccess()
    {
        var token = MintGrant(_subjectId, tenantId: _tenantId, platformAccess: true);
        var context = BuildContext(_tenantId, cookieValue: token);

        var result = await _handler.AuthenticateAsync(context);

        result.Succeeded.Should().BeTrue();
        result.AuthContext!.AuthType.Should().Be(AuthType.PlatformAccess);
        result.AuthContext.SubjectId.Should().Be(_subjectId);
        result.AuthContext.Permissions.Should().Contain("*");
    }

    [Fact]
    public async Task GrantOfAnEndedSession_Skips()
    {
        var context = BuildContext(_tenantId, cookieValue: MintGrant(_subjectId, _tenantId, platformAccess: true));
        (await _handler.AuthenticateAsync(context)).AuthContext!.SessionId.Should().Be(Session);

        using (var ctx = _db.CreateContext())
        {
            ctx.RefreshTokens.Single(t => t.SubjectId == _subjectId).RevokedAt = DateTime.UtcNow;
            ctx.SaveChanges();
        }

        (await _handler.AuthenticateAsync(context)).ShouldSkip.Should().BeTrue();
    }

    [Fact]
    public async Task GrantThatNamesNoSession_Skips()
    {
        var context = BuildContext(
            _tenantId, cookieValue: MintGrant(_subjectId, _tenantId, platformAccess: true, sessionId: null));

        (await _handler.AuthenticateAsync(context)).ShouldSkip.Should().BeTrue();
    }

    [Fact]
    public async Task RevokedGrant_Skips()
    {
        var token = MintGrant(_subjectId, tenantId: _tenantId, platformAccess: true);
        var claims = _jwt.ValidateAccessToken(token).Claims!;
        await _revocations.RevokeAsync(claims.JwtId!, claims.ExpiresAt - DateTimeOffset.UtcNow);
        var context = BuildContext(_tenantId, cookieValue: token);

        var result = await _handler.AuthenticateAsync(context);

        result.ShouldSkip.Should().BeTrue();
        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task RevokingAnotherGrant_LeavesThisOneWorking()
    {
        var other = MintGrant(_subjectId, tenantId: _tenantId, platformAccess: true);
        var otherClaims = _jwt.ValidateAccessToken(other).Claims!;
        await _revocations.RevokeAsync(otherClaims.JwtId!, otherClaims.ExpiresAt - DateTimeOffset.UtcNow);
        var token = MintGrant(_subjectId, tenantId: _tenantId, platformAccess: true);
        var context = BuildContext(_tenantId, cookieValue: token);

        var result = await _handler.AuthenticateAsync(context);

        result.Succeeded.Should().BeTrue();
        result.AuthContext!.AuthType.Should().Be(AuthType.PlatformAccess);
    }

    [Fact]
    public async Task SubjectNoLongerPlatformAdmin_Skips()
    {
        // Grant is otherwise valid (marker + matching tenant) but the subject's platform-admin
        // flag has since been revoked — the live re-check must reject it.
        var token = MintGrant(_revokedSubjectId, tenantId: _tenantId, platformAccess: true);
        var context = BuildContext(_tenantId, cookieValue: token);

        var result = await _handler.AuthenticateAsync(context);

        result.ShouldSkip.Should().BeTrue();
        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task DeactivatedPlatformAdmin_SkipsAsOneWhoIsNoLongerAnAdmin()
    {
        var deactivatedId = Guid.CreateVersion7();
        using (var ctx = _db.CreateContext())
        {
            ctx.Subjects.Add(new SubjectEntity
            {
                Id = deactivatedId, Name = "Deactivated Operator", IsActive = false, IsPlatformAdmin = true,
            });
            ctx.SaveChanges();
        }
        var token = MintGrant(deactivatedId, tenantId: _tenantId, platformAccess: true);
        var context = BuildContext(_tenantId, cookieValue: token);

        var result = await _handler.AuthenticateAsync(context);

        result.ShouldSkip.Should().BeTrue();
        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task Grant_PinnedToDifferentTenant_Skips()
    {
        var token = MintGrant(_subjectId, tenantId: _otherTenantId, platformAccess: true);
        var context = BuildContext(_tenantId, cookieValue: token);

        var result = await _handler.AuthenticateAsync(context);

        result.ShouldSkip.Should().BeTrue();
        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task TenantPinnedToken_WithoutPlatformAccessMarker_Skips()
    {
        // Escalation guard: an ordinary tenant-pinned token (e.g. an OAuth token) moved into
        // the platform-access cookie must NOT confer god mode.
        var token = MintGrant(_subjectId, tenantId: _tenantId, platformAccess: false);
        var context = BuildContext(_tenantId, cookieValue: token);

        var result = await _handler.AuthenticateAsync(context);

        result.ShouldSkip.Should().BeTrue();
    }

    [Fact]
    public async Task NoCookie_Skips()
    {
        var context = BuildContext(_tenantId, cookieValue: null);

        var result = await _handler.AuthenticateAsync(context);

        result.ShouldSkip.Should().BeTrue();
    }

    [Fact]
    public async Task NoResolvedTenant_Skips()
    {
        var token = MintGrant(_subjectId, tenantId: _tenantId, platformAccess: true);
        var context = BuildContext(tenant: null, cookieValue: token);

        var result = await _handler.AuthenticateAsync(context);

        result.ShouldSkip.Should().BeTrue();
    }

    [Fact]
    public async Task InvalidToken_Skips()
    {
        var context = BuildContext(_tenantId, cookieValue: "not-a-real-jwt");

        var result = await _handler.AuthenticateAsync(context);

        result.ShouldSkip.Should().BeTrue();
    }

    private string MintGrant(Guid subjectId, Guid tenantId, bool platformAccess, string? sessionId = Session) =>
        _jwt.GenerateAccessToken(
            new SubjectInfo { Id = subjectId, Name = "Platform Operator", Email = "ops@example.com" },
            permissions: ["*"],
            roles: [],
            scopes: [],
            clientId: null,
            limitTo24Hours: false,
            tenantId: tenantId,
            lifetime: TimeSpan.FromMinutes(30),
            platformAccess: platformAccess,
            sessionId: sessionId);

    private DefaultHttpContext BuildContext(Guid? tenant, string? cookieValue)
    {
        var context = new DefaultHttpContext();
        if (cookieValue is not null)
        {
            context.Request.Headers["Cookie"] =
                $"{_oidc.Cookie.PlatformAccessName}={cookieValue}";
        }
        if (tenant is not null)
        {
            context.Items["TenantContext"] =
                new TenantContext(tenant.Value, "acme", "Acme", IsActive: true, IsDemo: false);
        }
        return context;
    }
}
