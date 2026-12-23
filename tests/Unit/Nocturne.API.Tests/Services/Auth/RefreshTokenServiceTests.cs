using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// Unit tests for RefreshTokenService covering token creation, validation,
/// rotation (including theft detection), revocation, and pruning.
/// </summary>
public class RefreshTokenServiceTests
{
    private readonly Mock<IFirstPartyTokenRepository> _repository = new();
    private readonly Mock<IJwtService> _jwtService = new();
    private readonly Mock<IRotationSuccessorCache> _successorCache = new();
    private readonly JwtOptions _options = new() { RefreshTokenLifetimeDays = 7 };
    private readonly Guid _subjectId = Guid.CreateVersion7();

    private RefreshTokenService CreateService() =>
        new(
            _repository.Object,
            _jwtService.Object,
            _successorCache.Object,
            Options.Create(_options),
            NullLogger<RefreshTokenService>.Instance);

    #region CreateRefreshTokenAsync

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateRefreshTokenAsync_ReturnsPlaintextToken_PersistsHash()
    {
        // Arrange
        _jwtService.Setup(j => j.GenerateRefreshToken()).Returns("plaintext-token");
        _jwtService.Setup(j => j.HashRefreshToken("plaintext-token")).Returns("hashed");

        var service = CreateService();

        // Act
        var result = await service.CreateRefreshTokenAsync(_subjectId);

        // Assert
        result.Should().Be("plaintext-token");
        _repository.Verify(r => r.CreateAsync(
            It.Is<RefreshTokenRecord>(rec =>
                rec.TokenHash == "hashed" &&
                rec.SubjectId == _subjectId),
            default));
    }

    #endregion

    #region ValidateRefreshTokenAsync

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ValidateRefreshTokenAsync_ValidToken_ReturnsSubjectId()
    {
        // Arrange
        _jwtService.Setup(j => j.HashRefreshToken("valid-token")).Returns("hash-valid");
        _repository.Setup(r => r.FindByHashAsync("hash-valid", default))
            .ReturnsAsync(MakeRecord(revokedAt: null, expiresAt: DateTime.UtcNow.AddHours(1), oidcSessionId: "family"));

        var service = CreateService();

        // Act
        var result = await service.ValidateRefreshTokenAsync("valid-token");

        // Assert
        result.Should().Be(new RefreshTokenSession(_subjectId, "family"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ValidateRefreshTokenAsync_LegacyToken_NamesTheSameSessionAsFindOwner()
    {
        var tokenId = Guid.CreateVersion7();
        _jwtService.Setup(j => j.HashRefreshToken("legacy")).Returns("hash-legacy");
        _repository.Setup(r => r.FindByHashAsync("hash-legacy", default))
            .ReturnsAsync(MakeRecord(id: tokenId, oidcSessionId: null));
        var service = CreateService();

        var validated = await service.ValidateRefreshTokenAsync("legacy");

        validated.Should().Be(new RefreshTokenSession(_subjectId, tokenId.ToString()));
        validated.Should().Be(await service.FindOwnerAsync("legacy"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ValidateRefreshTokenAsync_ExpiredToken_ReturnsNull()
    {
        // Arrange
        _jwtService.Setup(j => j.HashRefreshToken("expired")).Returns("hash-expired");
        _repository.Setup(r => r.FindByHashAsync("hash-expired", default))
            .ReturnsAsync(MakeRecord(revokedAt: null, expiresAt: DateTime.UtcNow.AddHours(-1)));

        var service = CreateService();

        // Act
        var result = await service.ValidateRefreshTokenAsync("expired");

        // Assert
        result.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ValidateRefreshTokenAsync_RevokedToken_ReturnsNull()
    {
        // Arrange
        _jwtService.Setup(j => j.HashRefreshToken("revoked")).Returns("hash-revoked");
        _repository.Setup(r => r.FindByHashAsync("hash-revoked", default))
            .ReturnsAsync(MakeRecord(revokedAt: DateTime.UtcNow.AddMinutes(-5), expiresAt: DateTime.UtcNow.AddHours(1)));

        var service = CreateService();

        // Act
        var result = await service.ValidateRefreshTokenAsync("revoked");

        // Assert
        result.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ValidateRefreshTokenAsync_NotFound_ReturnsNull()
    {
        // Arrange
        _jwtService.Setup(j => j.HashRefreshToken("missing")).Returns("hash-missing");
        _repository.Setup(r => r.FindByHashAsync("hash-missing", default))
            .ReturnsAsync((RefreshTokenRecord?)null);

        var service = CreateService();

        // Act
        var result = await service.ValidateRefreshTokenAsync("missing");

        // Assert
        result.Should().BeNull();
    }

    #endregion

    #region RotateRefreshTokenAsync

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RotateRefreshTokenAsync_ValidToken_StoresAndReturnsTheSuccessor()
    {
        // Arrange
        var oldTokenId = Guid.CreateVersion7();
        _jwtService.Setup(j => j.HashRefreshToken("old-token")).Returns("hash-old");
        _jwtService.Setup(j => j.GenerateRefreshToken()).Returns("new-token");
        _jwtService.Setup(j => j.HashRefreshToken("new-token")).Returns("hash-new");

        _repository.Setup(r => r.FindByHashAsync("hash-old", default))
            .ReturnsAsync(MakeRecord(
                id: oldTokenId,
                revokedAt: null,
                expiresAt: DateTime.UtcNow.AddHours(1)));

        _repository.Setup(r => r.RedeemSessionTokenAsync(oldTokenId, It.IsAny<RefreshTokenRecord>(), default))
            .ReturnsAsync(RefreshTokenStanding.Live);

        var service = CreateService();

        // Act
        var result = await service.RotateRefreshTokenAsync("old-token");

        // Assert
        result.Should().Be("new-token");

        _repository.Verify(r => r.RedeemSessionTokenAsync(
            oldTokenId,
            It.Is<RefreshTokenRecord>(rec =>
                rec.TokenHash == "hash-new" &&
                rec.SubjectId == _subjectId),
            default));
        _repository.Verify(r => r.CreateAsync(It.IsAny<RefreshTokenRecord>(), It.IsAny<SignInProof?>(), default), Times.Never);

        // The successor is published for the grace window so concurrent requests still
        // carrying the old cookie can converge on the same token.
        _successorCache.Verify(c => c.StoreAsync(
            "hash-old",
            "new-token",
            It.IsAny<TimeSpan>(),
            default));
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("session-a")]
    [InlineData(null)]
    public async Task RotateRefreshTokenAsync_SuccessorKeepsThePresentedTokensSession(string? oldSession)
    {
        var oldTokenId = Guid.CreateVersion7();
        _jwtService.Setup(j => j.HashRefreshToken("old-token")).Returns("hash-old");
        _jwtService.Setup(j => j.GenerateRefreshToken()).Returns("new-token");
        _jwtService.Setup(j => j.HashRefreshToken("new-token")).Returns("hash-new");
        _repository.Setup(r => r.FindByHashAsync("hash-old", default))
            .ReturnsAsync(MakeRecord(id: oldTokenId, oidcSessionId: oldSession));
        _repository.Setup(r => r.RedeemSessionTokenAsync(oldTokenId, It.IsAny<RefreshTokenRecord>(), default))
            .ReturnsAsync(RefreshTokenStanding.Live);

        var service = CreateService();
        var owner = await service.FindOwnerAsync("old-token");

        await service.RotateRefreshTokenAsync("old-token");

        owner!.SessionId.Should().Be(oldSession ?? oldTokenId.ToString());
        _repository.Verify(r => r.RedeemSessionTokenAsync(
            oldTokenId,
            It.Is<RefreshTokenRecord>(rec => rec.OidcSessionId == owner.SessionId),
            default));
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(RefreshTokenStanding.Reused, "session-abc")]
    [InlineData(RefreshTokenStanding.Retired, "session-abc")]
    [InlineData(RefreshTokenStanding.Reused, null)]
    [InlineData(RefreshTokenStanding.Retired, null)]
    public async Task RotateRefreshTokenAsync_TokenHeldTwice_EndsItsSession_OrEverySessionWhenItNamesNone(
        RefreshTokenStanding standing, string? sessionId)
    {
        PresentedStandsAs(standing, sessionId);

        (await CreateService().RotateRefreshTokenAsync("presented")).Should().BeNull();

        _repository.Verify(
            r => r.RevokeSessionForSubjectAsync(_subjectId, "session-abc", "Token reuse detected", default),
            sessionId is null ? Times.Never : Times.Once);
        _repository.Verify(
            r => r.RevokeAllForSubjectAsync(_subjectId, "Token reuse detected", default),
            sessionId is null ? Times.Once : Times.Never);
        NothingIsPublished();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RotateRefreshTokenAsync_SignedOut_ReturnsNull_EndsNothing_AndDoesNotConsultTheCache()
    {
        PresentedStandsAs(RefreshTokenStanding.SignedOut, "session-abc");

        (await CreateService().RotateRefreshTokenAsync("presented")).Should().BeNull();

        NothingIsRevoked();
        _successorCache.Verify(c => c.GetAsync(It.IsAny<string>(), default), Times.Never);
        NothingIsPublished();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RotateRefreshTokenAsync_AnswerLost_ReturnsTheNewTokenAndPublishesItToRequestsBesideThisOne()
    {
        PresentedStandsAs(RefreshTokenStanding.AnswerLost, "session-abc");

        (await CreateService().RotateRefreshTokenAsync("presented")).Should().Be("minted");

        NothingIsRevoked();
        _successorCache.Verify(
            c => c.StoreAsync("hash-presented", "minted", RefreshTokenRotation.GracePeriod, default), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RotateRefreshTokenAsync_Concurrent_WithNoCachedSuccessor_ThrowsRaceAndRevokesNothing()
    {
        PresentedStandsAs(RefreshTokenStanding.Concurrent, "session-abc");

        await CreateService().Invoking(s => s.RotateRefreshTokenAsync("presented"))
            .Should().ThrowAsync<TokenRotationRaceException>();

        NothingIsRevoked();
        NothingIsPublished();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(false, false, "winners-token")]
    [InlineData(true, false, null)]
    [InlineData(false, true, null)]
    public async Task RotateRefreshTokenAsync_Concurrent_ReplaysTheCachedSuccessorOnlyWhileItIsLive(
        bool revoked, bool expired, string? replayed)
    {
        PresentedStandsAs(RefreshTokenStanding.Concurrent, "session-abc");
        _successorCache.Setup(c => c.GetAsync("hash-presented", default)).ReturnsAsync("winners-token");
        SetupSuccessor(
            "winners-token",
            revokedAt: revoked ? DateTime.UtcNow.AddSeconds(-1) : null,
            expiresAt: expired ? DateTime.UtcNow.AddSeconds(-1) : DateTime.UtcNow.AddDays(7));

        (await CreateService().RotateRefreshTokenAsync("presented")).Should().Be(replayed);

        NothingIsRevoked();
        NothingIsPublished();
    }

    private void PresentedStandsAs(RefreshTokenStanding standing, string? sessionId)
    {
        var tokenId = Guid.CreateVersion7();
        _jwtService.Setup(j => j.HashRefreshToken("presented")).Returns("hash-presented");
        _jwtService.Setup(j => j.GenerateRefreshToken()).Returns("minted");
        _jwtService.Setup(j => j.HashRefreshToken("minted")).Returns("hash-minted");
        _repository.Setup(r => r.FindByHashAsync("hash-presented", default))
            .ReturnsAsync(MakeRecord(
                id: tokenId,
                revokedAt: DateTime.UtcNow.AddMinutes(-5),
                replacedByTokenId: Guid.CreateVersion7(),
                oidcSessionId: sessionId) with
            { TokenHash = "hash-presented" });
        _repository.Setup(r => r.RedeemSessionTokenAsync(tokenId, It.IsAny<RefreshTokenRecord>(), default)).ReturnsAsync(standing);
    }

    private void NothingIsRevoked()
    {
        _repository.Verify(
            r => r.RevokeAllForSubjectAsync(It.IsAny<Guid>(), It.IsAny<string>(), default), Times.Never);
        _repository.Verify(
            r => r.RevokeSessionForSubjectAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), default),
            Times.Never);
    }

    private void NothingIsPublished() =>
        _successorCache.Verify(
            c => c.StoreAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), default), Times.Never);

    #endregion

    #region GetActiveSessionsForSubjectAsync

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetActiveSessionsForSubjectAsync_GroupsTokensBySessionId()
    {
        // Arrange — one session with two live tokens (rotation grace overlap) and one
        // other session.
        var older = new RefreshTokenInfo
        {
            Id = Guid.CreateVersion7(),
            OidcSessionId = "session-a",
            DeviceDescription = "Windows",
            IssuedAt = DateTime.UtcNow.AddHours(-2),
            LastUsedAt = DateTime.UtcNow.AddHours(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(6),
        };
        var newer = new RefreshTokenInfo
        {
            Id = Guid.CreateVersion7(),
            OidcSessionId = "session-a",
            DeviceDescription = "Windows",
            IssuedAt = DateTime.UtcNow.AddMinutes(-1),
            LastUsedAt = null,
            ExpiresAt = DateTime.UtcNow.AddDays(7),
        };
        var other = new RefreshTokenInfo
        {
            Id = Guid.CreateVersion7(),
            OidcSessionId = "session-b",
            DeviceDescription = "iPhone",
            IssuedAt = DateTime.UtcNow.AddDays(-1),
            LastUsedAt = DateTime.UtcNow.AddDays(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(5),
        };

        _repository.Setup(r => r.GetActiveSessionsAsync(_subjectId, default))
            .ReturnsAsync([older, newer, other]);

        var service = CreateService();

        // Act
        var sessions = await service.GetActiveSessionsForSubjectAsync(_subjectId);

        // Assert — two sessions, most recently active first.
        sessions.Should().HaveCount(2);
        sessions[0].OidcSessionId.Should().Be("session-a");
        sessions[0].Id.Should().Be(newer.Id);
        sessions[0].LastUsedAt.Should().Be(newer.IssuedAt);
        sessions[0].ExpiresAt.Should().Be(newer.ExpiresAt);
        sessions[1].OidcSessionId.Should().Be("session-b");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetActiveSessionsForSubjectAsync_LegacyTokensWithoutSessionId_KeyedByTokenId()
    {
        // Arrange
        var legacy = new RefreshTokenInfo
        {
            Id = Guid.CreateVersion7(),
            OidcSessionId = null,
            IssuedAt = DateTime.UtcNow.AddHours(-3),
            ExpiresAt = DateTime.UtcNow.AddDays(4),
        };

        _repository.Setup(r => r.GetActiveSessionsAsync(_subjectId, default))
            .ReturnsAsync([legacy]);

        var service = CreateService();

        // Act
        var sessions = await service.GetActiveSessionsForSubjectAsync(_subjectId);

        // Assert
        sessions.Should().ContainSingle();
        sessions[0].OidcSessionId.Should().Be(legacy.Id.ToString());
    }

    #endregion

    #region FindOwnerAsync

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FindOwnerAsync_ReturnsSubjectAndOidcSessionId()
    {
        // Arrange
        _jwtService.Setup(j => j.HashRefreshToken("token")).Returns("hash-token");
        _repository.Setup(r => r.FindByHashAsync("hash-token", default))
            .ReturnsAsync(MakeRecord(oidcSessionId: "session-a"));

        var service = CreateService();

        // Act & Assert
        (await service.FindOwnerAsync("token")).Should().Be(new RefreshTokenSession(_subjectId, "session-a"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FindOwnerAsync_LegacyToken_FallsBackToTokenId()
    {
        // Arrange
        var tokenId = Guid.CreateVersion7();
        _jwtService.Setup(j => j.HashRefreshToken("legacy")).Returns("hash-legacy");
        _repository.Setup(r => r.FindByHashAsync("hash-legacy", default))
            .ReturnsAsync(MakeRecord(id: tokenId, oidcSessionId: null));

        var service = CreateService();

        // Act & Assert
        (await service.FindOwnerAsync("legacy"))!.SessionId.Should().Be(tokenId.ToString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FindOwnerAsync_RevokedToken_StillNamesItsOwner()
    {
        _jwtService.Setup(j => j.HashRefreshToken("rotated")).Returns("hash-rotated");
        _repository.Setup(r => r.FindByHashAsync("hash-rotated", default))
            .ReturnsAsync(MakeRecord(
                oidcSessionId: "session-a",
                revokedAt: DateTime.UtcNow.AddSeconds(-5),
                replacedByTokenId: Guid.CreateVersion7()));

        (await CreateService().FindOwnerAsync("rotated"))
            .Should().Be(new RefreshTokenSession(_subjectId, "session-a"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FindOwnerAsync_UnknownToken_ReturnsNull()
    {
        // Arrange
        _jwtService.Setup(j => j.HashRefreshToken("missing")).Returns("hash-missing");
        _repository.Setup(r => r.FindByHashAsync("hash-missing", default))
            .ReturnsAsync((RefreshTokenRecord?)null);

        var service = CreateService();

        // Act & Assert
        (await service.FindOwnerAsync("missing")).Should().BeNull();
    }

    #endregion

    private void SetupSuccessor(string successor, DateTime? revokedAt, DateTime expiresAt)
    {
        _jwtService.Setup(j => j.HashRefreshToken(successor)).Returns($"hash-{successor}");
        _repository.Setup(r => r.FindByHashAsync($"hash-{successor}", default))
            .ReturnsAsync(MakeRecord(revokedAt: revokedAt, expiresAt: expiresAt));
    }

    /// <summary>
    /// Helper to build a <see cref="RefreshTokenRecord"/> with sensible defaults.
    /// </summary>
    private RefreshTokenRecord MakeRecord(
        Guid? id = null,
        DateTime? revokedAt = null,
        DateTime? expiresAt = null,
        Guid? replacedByTokenId = null,
        string? oidcSessionId = null) =>
        new(
            Id: id ?? Guid.CreateVersion7(),
            TokenHash: "hash",
            SubjectId: _subjectId,
            OidcSessionId: oidcSessionId,
            DeviceDescription: null,
            IpAddress: null,
            UserAgent: null,
            IssuedAt: DateTime.UtcNow.AddHours(-1),
            ExpiresAt: expiresAt ?? DateTime.UtcNow.AddHours(1),
            RevokedAt: revokedAt,
            RevokedReason: revokedAt.HasValue ? "test" : null,
            ReplacedByTokenId: replacedByTokenId,
            LastUsedAt: null);
}
