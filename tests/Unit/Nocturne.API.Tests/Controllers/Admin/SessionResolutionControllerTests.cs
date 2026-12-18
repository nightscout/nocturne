using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Nocturne.API.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Cache.Configuration;
using Nocturne.Infrastructure.Cache.Services;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Controllers.Admin;

public class SessionResolutionControllerTests
{
    private const string Token = "refresh-token-value";
    private static readonly DateTime Earlier = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private readonly Mock<IRefreshTokenService> _refreshTokens = new();
    private readonly Mock<ISubjectRepository> _subjects = new();
    private readonly Guid _subjectId = Guid.CreateVersion7();

    private SessionResolutionController Controller(AuthContext auth) => new(_refreshTokens.Object, _subjects.Object)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { Items = { ["AuthContext"] = auth } },
        },
    };

    private static AuthContext InstanceKey() => new()
    {
        IsAuthenticated = true,
        AuthType = AuthType.InstanceKey,
        IsPlatformAdmin = true,
        CredentialFingerprint = "0123456789abcdef",
    };

    private void Session(bool handedOff = false) =>
        _refreshTokens.Setup(r => r.FindLiveSessionAsync(Token))
            .ReturnsAsync(new RefreshTokenSession(_subjectId, "sid", handedOff));

    private void Subject(bool isActive = true, bool isSystem = false, bool isDemo = false, SubjectKind kind = SubjectKind.Local) =>
        _subjects.Setup(s => s.GetAsync(_subjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubjectRecord(
                _subjectId, "alice", null, null, null, null, isActive, isSystem, isDemo, kind, false,
                "Approved", null, null, null, null, Earlier, Earlier, null, []));

    private Task<IActionResult> ResolveAsync(string? token, AuthContext? auth = null) =>
        Controller(auth ?? InstanceKey()).Resolve(new ResolveSessionRequest(token), CancellationToken.None);

    private static void ShouldBeNoSession(IActionResult result)
    {
        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        problem.Value.Should().BeOfType<ProblemDetails>()
            .Which.Extensions.Should().ContainKey("error").WhoseValue.Should().Be("NoSession");
    }

    [Fact]
    public async Task A_live_session_of_an_account_in_standing_resolves_to_its_subject()
    {
        Session();
        Subject();

        var result = await ResolveAsync($"  {Token} ");

        result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().Be(new ResolvedSessionDto(_subjectId));
    }

    [Fact]
    public void Only_the_instance_key_may_resolve_a_session()
    {
        var filter = typeof(SessionResolutionController)
            .GetCustomAttributes(typeof(RequireInstanceKeyAuthAttribute), inherit: false)
            .Should().ContainSingle().Which.Should().BeOfType<RequireInstanceKeyAuthAttribute>().Subject;
        var platformAdminSession = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            IsPlatformAdmin = true,
            SubjectId = Guid.CreateVersion7(),
        };

        FilterResult(filter, platformAdminSession).Should().BeOfType<ForbidResult>();
        FilterResult(filter, InstanceKey()).Should().BeNull();
    }

    private static IActionResult? FilterResult(RequireInstanceKeyAuthAttribute filter, AuthContext auth)
    {
        var context = new AuthorizationFilterContext(
            new ActionContext(
                new DefaultHttpContext { Items = { ["AuthContext"] = auth } }, new RouteData(), new ActionDescriptor()),
            new List<IFilterMetadata>());
        filter.OnAuthorization(context);
        return context.Result;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_missing_token_is_no_session(string? token)
    {
        ShouldBeNoSession(await ResolveAsync(token));
        _refreshTokens.Verify(r => r.FindLiveSessionAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task An_unknown_expired_or_revoked_token_is_no_session()
    {
        _refreshTokens.Setup(r => r.FindLiveSessionAsync(Token)).ReturnsAsync((RefreshTokenSession?)null);

        ShouldBeNoSession(await ResolveAsync(Token));
    }

    [Fact]
    public async Task A_session_redeemed_from_an_operator_login_code_is_no_session()
    {
        Session(handedOff: true);
        Subject();

        ShouldBeNoSession(await ResolveAsync(Token));
    }

    [Theory]
    [InlineData(false, false, false, SubjectKind.Local)]
    [InlineData(true, true, false, SubjectKind.Local)]
    [InlineData(true, false, true, SubjectKind.Local)]
    [InlineData(true, false, false, SubjectKind.Remote)]
    public async Task A_session_of_an_account_without_standing_is_no_session(
        bool isActive, bool isSystem, bool isDemo, SubjectKind kind)
    {
        Session();
        Subject(isActive, isSystem, isDemo, kind);

        ShouldBeNoSession(await ResolveAsync(Token));
    }

    [Fact]
    public async Task A_session_whose_account_is_gone_is_no_session()
    {
        Session();
        _subjects.Setup(s => s.GetAsync(_subjectId, It.IsAny<CancellationToken>())).ReturnsAsync((SubjectRecord?)null);

        ShouldBeNoSession(await ResolveAsync(Token));
    }
}

/// <summary>
/// Resolution over the real token store: reading a token neither uses it nor reads as a replay.
/// </summary>
[Trait("Category", "Unit")]
public class SessionResolutionPersistenceTests : IDisposable
{
    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqlite();
    private readonly Guid _subjectId = Guid.CreateVersion7();
    private readonly Mock<IJwtService> _jwtService = new();
    private readonly ListLogger<RefreshTokenService> _logger = new();
    private readonly RefreshTokenService _refreshTokens;
    private readonly SessionResolutionController _controller;

    public SessionResolutionPersistenceTests()
    {
        _jwtService.Setup(j => j.HashRefreshToken(It.IsAny<string>())).Returns((string t) => $"hash:{t}");
        _jwtService.Setup(j => j.GenerateRefreshToken()).Returns(() => Guid.NewGuid().ToString("N"));

        using (var seed = _db.CreateContext())
        {
            seed.Subjects.Add(new SubjectEntity { Id = _subjectId, Name = "Member", IsActive = true });
            seed.SaveChanges();
        }

        var factory = TestDbContextFactory.ForOptions(_db.Options);
        _refreshTokens = new RefreshTokenService(
            new EfFirstPartyTokenRepository(factory),
            _jwtService.Object,
            new RotationSuccessorCache(new MemoryCacheService(
                new MemoryCache(new MemoryCacheOptions()),
                Options.Create(new CacheConfiguration()),
                NullLogger<MemoryCacheService>.Instance)),
            Options.Create(new JwtOptions { RefreshTokenLifetimeDays = 7 }),
            _logger);
        _controller = new SessionResolutionController(
            _refreshTokens, new SubjectRepository(_db.ContextFactory.AsNocturneFactory(), AccountLinkRoutes.Off, time: TimeProvider.System))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    public void Dispose() => _db.Dispose();

    private async Task<RefreshTokenEntity> RowAsync(string token)
    {
        await using var db = _db.CreateContext();
        return await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.TokenHash == $"hash:{token}");
    }

    private Task<IActionResult> ResolveAsync(string token) =>
        _controller.Resolve(new ResolveSessionRequest(token), CancellationToken.None);

    [Fact]
    public async Task A_live_token_resolves_and_a_rotated_one_is_no_session_without_a_reuse_warning_or_a_write()
    {
        var presented = await _refreshTokens.CreateRefreshTokenAsync(_subjectId, "session-a");
        var live = await RowAsync(presented);

        (await ResolveAsync(presented)).Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().Be(new ResolvedSessionDto(_subjectId));
        (await RowAsync(presented)).Should().BeEquivalentTo(live);

        var successor = await _refreshTokens.RotateRefreshTokenAsync(presented);
        successor.Should().NotBeNull();
        var replaced = await RowAsync(presented);
        _logger.Entries.Clear();

        var result = await ResolveAsync(presented);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        (await RowAsync(presented)).Should().BeEquivalentTo(replaced);
        _logger.Warnings.Should().BeEmpty();
        (await _refreshTokens.ValidateRefreshTokenAsync(successor!))
            .Should().Be(new RefreshTokenSession(_subjectId, "session-a"));
    }
}
