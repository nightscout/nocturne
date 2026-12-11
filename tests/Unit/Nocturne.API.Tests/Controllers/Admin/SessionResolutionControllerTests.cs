using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.PlatformAdmin;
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
        _refreshTokens.Setup(r => r.ValidateRefreshTokenAsync(Token))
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
    public async Task Only_the_instance_key_may_resolve_a_session()
    {
        Session();
        Subject();
        var platformAdminSession = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            IsPlatformAdmin = true,
            SubjectId = Guid.CreateVersion7(),
        };

        var result = await ResolveAsync(Token, platformAdminSession);

        result.Should().BeOfType<ForbidResult>();
        _refreshTokens.Verify(r => r.ValidateRefreshTokenAsync(It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_missing_token_is_no_session(string? token)
    {
        ShouldBeNoSession(await ResolveAsync(token));
        _refreshTokens.Verify(r => r.ValidateRefreshTokenAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task An_unknown_expired_or_revoked_token_is_no_session()
    {
        _refreshTokens.Setup(r => r.ValidateRefreshTokenAsync(Token)).ReturnsAsync((RefreshTokenSession?)null);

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
