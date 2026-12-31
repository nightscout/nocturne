using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Relay;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Xunit;
using Subject = Nocturne.Core.Models.Authorization.Subject;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// A provider identity no account holds, whose provider asserts a verified address that is one
/// account's confirmed address, is offered to that account by
/// <see cref="OidcAuthService.CompleteLoginAsync"/>, and linked to nothing. What adds it is in
/// <see cref="PendingIdentityLinkServiceTests"/>.
/// </summary>
[Trait("Category", "Unit")]
public class OidcAuthServiceAccountMatchTests
{
    private const string Address = "member@example.com";
    private const string GitHubSub = "github-42";

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _memberId = Guid.NewGuid();
    private readonly Mock<ISubjectService> _subjectService = new Mock<ISubjectService>().FindsLocalAccounts();
    private readonly Mock<ISubjectRepository> _subjects = new();
    private readonly Mock<IOidcProviderService> _providers = new();
    private readonly Mock<ITenantMemberService> _members = new();
    private readonly Mock<ISessionService> _sessions = new();
    private readonly Mock<ITotpService> _totp = new();
    private readonly Mock<IAuthAuditService> _audit = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));
    private readonly InMemoryPendingIdentityLinks _links = new();
    private readonly EphemeralDataProtectionProvider _dataProtection = new();
    private readonly OidcProvider _gitHub = new()
    {
        Id = Guid.NewGuid(),
        Name = "GitHub",
        ProviderType = OidcProviderType.OAuth2,
        IssuerUrl = "https://github.com",
        ClientId = "nocturne",
        IsEnabled = true,
        TrustEmailForAccountMatching = true,
    };
    private readonly PendingIdentityLinkService _pendingLinks;
    private readonly OidcAuthService _service;

    public OidcAuthServiceAccountMatchTests()
    {
        _totp.Setup(t => t.GetSecondFactorRequirementAsync(It.IsAny<Guid>(), It.IsAny<string?>()))
            .ReturnsAsync(SecondFactorRequirement.NotEnrolled);
        _providers.Setup(p => p.GetProviderByIdAsync(_gitHub.Id)).ReturnsAsync(() => _gitHub);

        _pendingLinks = PendingIdentityLinks.Build(
            _links,
            _subjects.Object,
            _subjectService.Object,
            _providers.Object,
            notifier: null,
            _dataProtection,
            _time);

        _service = new OidcAuthService(
            _providers.Object,
            _subjectService.Object,
            _sessions.Object,
            new Mock<IJwtService>().Object,
            new Mock<IRefreshTokenService>().Object,
            new Mock<IHttpClientFactory>().Object,
            _members.Object,
            new Mock<IMemberInviteService>().Object,
            new Mock<ITenantCreationInviteService>().Object,
            new Mock<ITenantRepository>().Object,
            new SignInCompletion(_totp.Object, _members.Object, _sessions.Object, _subjectService.Object, _audit.Object),
            new NoProviderGrants(),
            Mock.Of<IRelaySignIn>(),
            _pendingLinks,
            _dataProtection,
            Options.Create(new OidcOptions()),
            Options.Create(new BaseDomainOptions { BaseDomain = "nocturne.example.com" }),
            NullLogger<OidcAuthService>.Instance);
    }

    private static SubjectRecord Account(Guid id, bool confirmed = true, bool active = true, string address = Address) => new(
        id, "Member", null, address, confirmed ? DateTime.UtcNow.AddDays(-3) : null, null, IsActive: active,
        IsSystemSubject: false, IsDemoSubject: false, SubjectKind.Local, IsPlatformAdmin: false, "Approved",
        null, null, null, null, DateTime.UtcNow, DateTime.UtcNow, null, []);

    private void MembersWithAddress(params SubjectRecord[] members) =>
        _subjects
            .Setup(s => s.FindMembersByConfirmedEmailAsync(_tenantId, Address, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(members);

    private static OidcAuthService.OidcStateData LoginState(string? tenantSlug = "erik") => new()
    {
        Intent = "login",
        ReturnUrl = "/reports",
        ProviderId = Guid.NewGuid(),
        Nonce = "n",
        TenantSlug = tenantSlug,
        CreatedAt = DateTimeOffset.UtcNow,
        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
    };

    private static OidcAuthService.OidcIdTokenClaims GitHubClaims(bool? verified = true, string email = Address) =>
        new() { Sub = GitHubSub, Email = email, EmailVerified = verified, Name = "Member" };

    private Task<OidcCallbackResult> SignInWithGitHubAsync(
        OidcAuthService.OidcIdTokenClaims? claims = null, bool tenantless = false) =>
        _service.CompleteLoginAsync(
            LoginState(tenantless ? null : "erik"), _gitHub, claims ?? GitHubClaims(),
            tenantless ? null : _tenantId, ipAddress: "203.0.113.9", userAgent: "test");

    private void AssertNotOffered(OidcCallbackResult result)
    {
        result.IsAccessDenied.Should().BeTrue("the person is refused exactly as when no account has the address");
        result.PendingIdentityLinkToken.Should().BeNull();
        _links.Stored.Should().BeEmpty();
    }

    // --- The offer ---

    [Fact]
    public async Task An_unlinked_identity_whose_verified_address_is_one_members_confirmed_address_is_offered_to_that_member()
    {
        MembersWithAddress(Account(_memberId));

        var result = await SignInWithGitHubAsync();

        result.Success.Should().BeFalse();
        result.IsAccessDenied.Should().BeFalse();
        result.PendingIdentityLinkToken.Should().NotBeNull();
        result.Error.Should().BeNull();
        result.SubjectId.Should().Be(_memberId);
        result.ProviderId.Should().Be(_gitHub.Id);
        result.ReturnUrl.Should().Be("/reports");
        result.PendingIdentityLinkToken.Should().NotBeNullOrEmpty();
        result.PendingIdentityLinkExpiresAt.Should().Be(_time.GetUtcNow().UtcDateTime + PendingIdentityLinkService.Lifetime);
        result.Tokens.Should().BeNull("the offer issues no session");

        var offered = _links.Stored.Should().ContainSingle().Subject.Value;
        offered.Should().Be(new PendingIdentityLink(
            _memberId, _gitHub.Id, GitHubSub, _gitHub.IssuerUrl, Address, new OidcAccountName(null, "Member"), _tenantId,
            _time.GetUtcNow().UtcDateTime, _time.GetUtcNow().UtcDateTime + PendingIdentityLinkService.Lifetime));
        _subjectService.Verify(s => s.FindOrCreateFromOidcAsync(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>(),
            It.IsAny<string?>(), It.IsAny<IEnumerable<string>?>(), It.IsAny<OidcAccountName?>()), Times.Never, "no account is created");
        _subjectService.Verify(s => s.AttachOidcIdentityAsync(
            It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<bool>(), It.IsAny<OidcAccountName?>(), It.IsAny<string?>(), It.IsAny<OidcLinkAudit?>()), Times.Never, "nothing is linked before the account's owner answers");
        _sessions.Verify(s => s.IssueSessionAsync(
            It.IsAny<Guid>(), It.IsAny<SessionContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task An_address_the_provider_does_not_assert_as_verified_is_not_offered(bool? verified)
    {
        MembersWithAddress(Account(_memberId));

        AssertNotOffered(await SignInWithGitHubAsync(GitHubClaims(verified)));
    }

    [Fact]
    public async Task An_account_whose_address_is_not_confirmed_is_not_offered_the_identity()
    {
        MembersWithAddress(Account(_memberId, confirmed: false));

        AssertNotOffered(await SignInWithGitHubAsync());
    }

    [Fact]
    public async Task A_provider_not_trusted_for_email_matching_offers_nothing()
    {
        _gitHub.TrustEmailForAccountMatching = false;
        MembersWithAddress(Account(_memberId));

        AssertNotOffered(await SignInWithGitHubAsync());
        _subjects.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_account_that_is_not_a_member_of_the_tenant_is_not_offered_the_identity()
    {
        // The member lookup is scoped to the tenant; an account of another site is not in it.
        MembersWithAddress();
        _subjects.Setup(s => s.FindByConfirmedEmailAsync(Address, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Account(_memberId)]);

        AssertNotOffered(await SignInWithGitHubAsync());
        _subjects.Verify(s => s.FindByConfirmedEmailAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never,
            "on a tenant host only the tenant's members are looked at");
    }

    [Fact]
    public async Task A_deactivated_account_is_not_offered_the_identity()
    {
        MembersWithAddress(Account(_memberId, active: false));

        AssertNotOffered(await SignInWithGitHubAsync());
    }

    [Fact]
    public async Task An_address_held_by_several_accounts_offers_the_identity_to_none()
    {
        MembersWithAddress(Account(_memberId), Account(Guid.NewGuid()));

        AssertNotOffered(await SignInWithGitHubAsync());
    }

    [Fact]
    public async Task An_identity_an_account_already_holds_is_not_offered_to_another()
    {
        _subjectService.Setup(s => s.FindFromOidcAsync(GitHubSub, _gitHub.IssuerUrl))
            .ReturnsAsync(new Subject { Id = Guid.NewGuid(), Name = "Someone else", Email = Address });
        MembersWithAddress(Account(_memberId));

        var result = await SignInWithGitHubAsync();

        result.IsAccessDenied.Should().BeTrue();
        _links.Stored.Should().BeEmpty();
    }

    [Fact]
    public async Task On_a_host_with_no_tenant_the_identity_is_offered_to_the_one_account_with_the_address()
    {
        _subjects.Setup(s => s.FindByConfirmedEmailAsync(Address, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Account(_memberId)]);

        var result = await SignInWithGitHubAsync(tenantless: true);

        result.PendingIdentityLinkToken.Should().NotBeNull();
        result.Error.Should().BeNull();
        _links.Stored.Should().ContainSingle().Which.Value.BoundTenantId.Should().BeNull();
    }

    [Fact]
    public async Task An_apple_private_relay_address_simply_matches_no_account()
    {
        MembersWithAddress();

        AssertNotOffered(await SignInWithGitHubAsync(GitHubClaims(email: "abc123@privaterelay.appleid.com")));
    }

    [Fact]
    public async Task The_offer_names_the_account_as_the_provider_does()
    {
        MembersWithAddress(Account(_memberId));

        await SignInWithGitHubAsync(new OidcAuthService.OidcIdTokenClaims
        {
            Sub = GitHubSub,
            Email = Address,
            EmailVerified = true,
            Name = "Member",
            PreferredUsername = "octocat",
        });

        _links.Stored.Should().ContainSingle().Which.Value.AccountName.Should().Be(new OidcAccountName("octocat", null));
    }

    [Theory]
    [InlineData("member@gmail.com", null, true)]
    [InlineData("member@GoogleMail.com", null, true)]
    [InlineData("member@example.com", "example.com", true)]
    [InlineData("member@example.com", null, false)]
    [InlineData("member@gmail.com.example.com", null, false)]
    public async Task Google_is_believed_only_for_an_address_whose_mailbox_it_runs(string address, string? hostedDomain, bool offered)
    {
        _gitHub.Name = "Google";
        _gitHub.IssuerUrl = "https://accounts.google.com";
        _subjects
            .Setup(s => s.FindMembersByConfirmedEmailAsync(_tenantId, address, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Account(_memberId, address: address)]);

        await SignInWithGitHubAsync(new OidcAuthService.OidcIdTokenClaims
        {
            Sub = "google-7",
            Email = address,
            EmailVerified = true,
            HostedDomain = hostedDomain,
        });

        _links.Stored.Should().HaveCount(offered ? 1 : 0);
    }
}
