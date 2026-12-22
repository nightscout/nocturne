using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Nocturne.API.Services.Auth;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// Sign in with Apple server-to-server notifications: only one Apple signed for this Services ID
/// is acted on, and each event changes the identity and sessions it names.
/// </summary>
public class AppleNotificationServiceTests : IDisposable
{
    private const string Issuer = AppleNotices.Issuer;

    private readonly NocturneDbContext _db = TestDbContextFactory.CreateInMemoryContext();
    private readonly Mock<IRefreshTokenService> _sessions = new();
    private readonly Mock<IAuthAuditService> _audit = new();
    private readonly AppleNotices _apple;
    private readonly AppleNotificationService _service;
    private readonly Guid _subjectId = Guid.CreateVersion7();
    private readonly Guid _providerId = Guid.NewGuid();

    public AppleNotificationServiceTests()
    {
        _apple = new AppleNotices(_providerId);
        _service = _apple.Service(
            new SubjectRepository(_db.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System), _sessions.Object, _audit.Object);

        _db.Subjects.Add(new SubjectEntity { Id = _subjectId, Name = "ada", IsActive = true });
        _db.OidcProviders.Add(new OidcProviderEntity { Id = _providerId, Name = "Apple", ProviderType = "apple", IssuerUrl = Issuer, ClientId = AppleNotices.ServicesId });
        _db.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = _subjectId,
            ProviderId = _providerId,
            OidcSubjectId = AppleNotices.AppleSub,
            Issuer = Issuer,
            Email = "old@privaterelay.appleid.com",
            ProviderRefreshTokenEncrypted = [1, 2, 3],
            LinkedAt = DateTime.UtcNow,
        });
        _db.RefreshTokens.Add(new RefreshTokenEntity
        {
            Id = Guid.CreateVersion7(),
            TokenHash = "live",
            SubjectId = _subjectId,
            IssuedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(7),
        });
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConsentRevoked_DropsTheTokenAndEndsSessions_ButKeepsTheIdentity()
    {
        (await _service.HandleAsync(_apple.Notification("consent-revoked"))).Should().BeTrue();

        var identity = _db.SubjectOidcIdentities.Single();
        await _db.Entry(identity).ReloadAsync();
        identity.ProviderRefreshTokenEncrypted.Should().BeNull();
        _sessions.Verify(s => s.RevokeAllSessionsForSubjectAsync(_subjectId, It.IsAny<string>(), It.IsAny<CancellationToken>()));
        var details = $$"""{"method":"apple_notification","appleEvent":"consent-revoked","identityId":"{{identity.Id}}"}""";
        _audit.Verify(a => a.LogAsync(
            AuthAuditEventType.TokenRevoked, _subjectId, true, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            details,
            It.IsAny<Guid?>(), It.IsAny<AuthAuditActor?>(), It.IsAny<Guid?>()), Times.Once);
        _db.AuthAuditLog.Should().BeEmpty("no identity was linked or unlinked");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AccountDeleted_RemovesTheIdentityWithItsAuditRowAndEndsSessions()
    {
        var identityId = _db.SubjectOidcIdentities.Single().Id;

        (await _service.HandleAsync(_apple.Notification("account-deleted"))).Should().BeTrue();

        _db.ChangeTracker.Clear();
        _db.SubjectOidcIdentities.Should().BeEmpty();
        var session = _db.RefreshTokens.Single();
        session.RevokedAt.Should().NotBeNull();
        session.RevokedReason.Should().Be("Apple account-deleted");
        var row = _db.AuthAuditLog.Single();
        row.EventType.Should().Be(AuthAuditEventType.OidcIdentityUnlinked);
        row.TargetSubjectId.Should().Be(_subjectId);
        row.DetailsJson.Should().Be(
            $$"""{"identityId":"{{identityId}}","providerId":"{{_providerId}}","method":"apple_notification","appleEvent":"account-deleted"}""");
        _audit.VerifyNoOtherCalls();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EmailEnabled_UpdatesTheIdentityEmail()
    {
        (await _service.HandleAsync(_apple.Notification("email-enabled", email: "new@privaterelay.appleid.com"))).Should().BeTrue();

        _db.ChangeTracker.Clear();
        _db.SubjectOidcIdentities.Single().Email.Should().Be("new@privaterelay.appleid.com");
        _sessions.VerifyNoOtherCalls();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EventsSentAsAnObject_AreReadToo()
    {
        (await _service.HandleAsync(_apple.Notification("account-deleted", eventsAsString: false))).Should().BeTrue();

        _db.ChangeTracker.Clear();
        _db.SubjectOidcIdentities.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ThePrimaryAppIdIsAnAcceptedAudience()
    {
        (await _service.HandleAsync(_apple.Notification("consent-revoked", audience: "run.nocturne.app"))).Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AnUnknownUser_IsAcceptedAndChangesNothing()
    {
        (await _service.HandleAsync(_apple.Notification("account-deleted", sub: "someone-else"))).Should().BeTrue();

        _db.SubjectOidcIdentities.Should().HaveCount(1);
        _sessions.VerifyNoOtherCalls();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ANotificationSignedWithAnotherKey_IsRefused()
    {
        var forged = _apple.Notification("account-deleted", key: new RsaSecurityKey(RSA.Create(2048)) { KeyId = "apple-key" });

        (await _service.HandleAsync(forged)).Should().BeFalse();

        _db.SubjectOidcIdentities.Should().HaveCount(1);
        _sessions.VerifyNoOtherCalls();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ANotificationForAnotherApp_IsRefused()
    {
        (await _service.HandleAsync(_apple.Notification("account-deleted", audience: "com.example.other"))).Should().BeFalse();

        _db.SubjectOidcIdentities.Should().HaveCount(1);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WithNoAppleProvider_EveryNotificationIsRefused()
    {
        _apple.Providers.Setup(p => p.GetEnabledProvidersAsync()).ReturnsAsync([]);

        (await _service.HandleAsync(_apple.Notification("account-deleted"))).Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AnExpiredNotification_IsRefused()
    {
        (await _service.HandleAsync(_apple.Notification("account-deleted", expires: DateTime.UtcNow.AddHours(-1))))
            .Should().BeFalse();

        _db.SubjectOidcIdentities.Should().HaveCount(1);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TheOlderAccountDeleteName_IsActedOn()
    {
        (await _service.HandleAsync(_apple.Notification("account-delete"))).Should().BeTrue();

        _db.ChangeTracker.Clear();
        _db.SubjectOidcIdentities.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ANewAppleKey_RefreshesTheKeysAndValidates()
    {
        var rotated = new RsaSecurityKey(RSA.Create(2048)) { KeyId = "rotated" };
        var stale = new OpenIdConnectConfiguration { Issuer = Issuer };
        stale.SigningKeys.Add(_apple.Key);
        var fresh = new OpenIdConnectConfiguration { Issuer = Issuer };
        fresh.SigningKeys.Add(rotated);
        _apple.Configurations.SetupSequence(c => c.GetAsync(Issuer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(stale)
            .ReturnsAsync(fresh);

        (await _service.HandleAsync(_apple.Notification("consent-revoked", key: rotated))).Should().BeTrue();

        _apple.Configurations.Verify(c => c.RequestRefresh(Issuer));
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(-25 * 60)]
    [InlineData(10)]
    public async Task ANotificationIssuedOutsideTheWindow_IsRefused(int minutesFromNow)
    {
        (await _service.HandleAsync(_apple.Notification("consent-revoked", issuedAt: DateTime.UtcNow.AddMinutes(minutesFromNow))))
            .Should().BeFalse();

        _sessions.VerifyNoOtherCalls();
    }
}
