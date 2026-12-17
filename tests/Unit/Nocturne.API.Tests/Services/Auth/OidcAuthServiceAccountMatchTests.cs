using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Extensions;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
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
/// <see cref="OidcAuthService.CompleteLoginAsync"/> and added only once the account's owner signs in
/// the usual way (<see cref="PendingIdentityLinkService.RedeemAsync"/>, run by
/// <see cref="SignInOutcomeExtensions.ApplySignInAsync"/>). Nothing is linked on the address alone.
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
    private readonly Mock<IAccountLinkDelivery> _delivery = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));
    private readonly InMemoryPendingIdentityLinks _links = new();
    private readonly TaskCompletionSource<AccountLinkMessage> _delivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
        _subjectService
            .Setup(s => s.AttachOidcIdentityAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<bool>()))
            .ReturnsAsync((OidcLinkOutcome.Created, Guid.NewGuid()));
        _subjects.Setup(s => s.GetAsync(_memberId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Account(_memberId));
        _delivery.SetupGet(d => d.IsConfigured).Returns(true);
        _delivery.Setup(d => d.DeliverAsync(It.IsAny<AccountLinkMessage>(), It.IsAny<CancellationToken>()))
            .Callback((AccountLinkMessage message, CancellationToken _) => _delivered.TrySetResult(message))
            .ReturnsAsync(true);

        _pendingLinks = PendingIdentityLinks.Build(
            _links,
            _subjects.Object,
            _subjectService.Object,
            _providers.Object,
            _audit.Object,
            new SignInMethodAddedNotifier(
                _delivery.Object,
                Options.Create(new BaseDomainOptions { BaseDomain = "nocturne.example.com" }),
                NullLogger<SignInMethodAddedNotifier>.Instance),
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
            _pendingLinks,
            _dataProtection,
            Options.Create(new OidcOptions()),
            Options.Create(new BaseDomainOptions { BaseDomain = "nocturne.example.com" }),
            NullLogger<OidcAuthService>.Instance);
    }

    private TenantContext Tenant => new(_tenantId, "erik", "Erik", IsActive: true, IsDemo: false);

    private static SubjectRecord Account(Guid id, bool confirmed = true, bool active = true) => new(
        id, "Member", null, Address, confirmed ? DateTime.UtcNow.AddDays(-3) : null, null, IsActive: active,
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
        result.Error.Should().Be("not_a_member");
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
        result.Error.Should().Be(OidcCallbackResult.AccountMatchError);
        result.SubjectId.Should().Be(_memberId);
        result.ProviderId.Should().Be(_gitHub.Id);
        result.ReturnUrl.Should().Be("/reports");
        result.PendingIdentityLinkToken.Should().NotBeNullOrEmpty();
        result.PendingIdentityLinkExpiresAt.Should().Be(_time.GetUtcNow().UtcDateTime + PendingIdentityLinkService.Lifetime);
        result.Tokens.Should().BeNull("the offer issues no session");

        var offered = _links.Stored.Should().ContainSingle().Subject.Value;
        offered.Should().Be(new PendingIdentityLink(
            _memberId, _gitHub.Id, GitHubSub, _gitHub.IssuerUrl, Address, _tenantId,
            _time.GetUtcNow().UtcDateTime, _time.GetUtcNow().UtcDateTime + PendingIdentityLinkService.Lifetime));
        _subjectService.Verify(s => s.FindOrCreateFromOidcAsync(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>(),
            It.IsAny<string?>(), It.IsAny<IEnumerable<string>?>()), Times.Never, "no account is created");
        _subjectService.Verify(s => s.AttachOidcIdentityAsync(
            It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<bool>()), Times.Never, "nothing is linked before the account's owner signs in");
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

        result.Error.Should().Be("not_a_member");
        _links.Stored.Should().BeEmpty();
    }

    [Fact]
    public async Task On_a_host_with_no_tenant_the_identity_is_offered_to_the_one_account_with_the_address()
    {
        _subjects.Setup(s => s.FindByConfirmedEmailAsync(Address, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Account(_memberId)]);

        var result = await SignInWithGitHubAsync(tenantless: true);

        result.Error.Should().Be(OidcCallbackResult.AccountMatchError);
        _links.Stored.Should().ContainSingle().Which.Value.BoundTenantId.Should().BeNull();
    }

    [Fact]
    public async Task An_apple_private_relay_address_simply_matches_no_account()
    {
        MembersWithAddress();

        AssertNotOffered(await SignInWithGitHubAsync(GitHubClaims(email: "abc123@privaterelay.appleid.com")));
    }

    // --- The sign-in that completes it ---

    private async Task<string> OfferAsync()
    {
        MembersWithAddress(Account(_memberId));
        var offered = await SignInWithGitHubAsync();
        return offered.PendingIdentityLinkToken!;
    }

    private HttpContext Request(string? token, TenantContext? tenant)
    {
        var services = new ServiceCollection().AddSingleton(_pendingLinks).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        if (token is not null)
            context.Request.Headers.Cookie = $"{SessionCookieExtensions.PendingIdentityLinkCookieName}={token}";
        if (tenant is not null)
            context.SetTenantContext(tenant);
        return context;
    }

    private static SignInOutcome.SignedIn SignedInAs(Guid subjectId, SignInMethod method = SignInMethod.Passkey) =>
        new(new SessionTokenPair("access", "refresh", 3600, subjectId), TrustedDevice: false, method, ProviderId: null);

    private void VerifyAttached(Times times) =>
        _subjectService.Verify(s => s.AttachOidcIdentityAsync(
            _memberId, _gitHub.Id, GitHubSub, _gitHub.IssuerUrl, Address, true), times);

    [Fact]
    public async Task The_offered_accounts_own_sign_in_adds_the_identity_audits_it_and_tells_the_address()
    {
        var token = await OfferAsync();
        var context = Request(token, Tenant);

        await context.ApplySignInAsync(SignedInAs(_memberId), new OidcOptions());

        VerifyAttached(Times.Once());
        _audit.Verify(a => a.LogAsync(
            AuthAuditEventType.OidcIdentityLinked, _memberId, true, It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.Is<string?>(d => d!.Contains("\"method\":\"email_match\"")),
            It.IsAny<Guid?>(), It.IsAny<AuthAuditActor?>(), It.IsAny<Guid?>()), Times.Once);
        var notice = await _delivered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        notice.Should().BeEquivalentTo(new AccountLinkMessage(
            AccountLinkKind.SignInMethodAdded,
            Address,
            "https://erik.nocturne.example.com/settings/account",
            ExpiresAt: null,
            "erik",
            "Erik",
            "Member",
            "GitHub"));

        var setCookie = context.Response.Headers.SetCookie.ToString();
        setCookie.Should().Contain($"{SessionCookieExtensions.PendingIdentityLinkCookieName}=;", "the offer is spent");
        setCookie.Should().Contain($"{SessionCookieExtensions.IdentityLinkedCookieName}=GitHub");
        _links.Stored.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_accounts_sign_in_spends_the_offer_and_adds_nothing()
    {
        var token = await OfferAsync();
        var context = Request(token, Tenant);

        await context.ApplySignInAsync(SignedInAs(Guid.NewGuid()), new OidcOptions());

        _subjectService.Verify(s => s.AttachOidcIdentityAsync(
            It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<bool>()), Times.Never);
        context.Response.Headers.SetCookie.ToString().Should().NotContain(SessionCookieExtensions.IdentityLinkedCookieName);
        _links.Stored.Should().BeEmpty("a mismatched sign-in spends the offer");

        await Request(token, Tenant).ApplySignInAsync(SignedInAs(_memberId), new OidcOptions());
        VerifyAttached(Times.Never());
    }

    [Fact]
    public async Task A_code_still_owed_leaves_the_offer_for_the_code_step_which_adds_it()
    {
        _totp.Setup(t => t.GetSecondFactorRequirementAsync(_memberId, It.IsAny<string?>()))
            .ReturnsAsync(SecondFactorRequirement.CodeRequired);
        _totp.Setup(t => t.CreateStepUpTokenAsync(_memberId, It.IsAny<Guid?>(), It.IsAny<bool>())).ReturnsAsync("step-up");
        var token = await OfferAsync();
        var outcome = await new SignInCompletion(_totp.Object, _members.Object, _sessions.Object, _subjectService.Object, _audit.Object)
            .CompleteAsync(new SignInAttempt(
                _memberId, SignInMethod.Passkey, new SignInAdmission.Account(), new SecondFactorProof.Primary(null),
                new SessionContext()));
        var primary = Request(token, Tenant);

        await primary.ApplySignInAsync(outcome, new OidcOptions());

        outcome.Should().BeOfType<SignInOutcome.SecondFactorRequired>();
        VerifyAttached(Times.Never());
        primary.Response.Headers.SetCookie.ToString().Should().NotContain(SessionCookieExtensions.PendingIdentityLinkCookieName);
        _links.Stored.Should().ContainSingle("the offer waits for the code");

        await Request(token, Tenant).ApplySignInAsync(SignedInAs(_memberId, SignInMethod.Totp), new OidcOptions());

        VerifyAttached(Times.Once());
    }

    [Fact]
    public async Task An_offer_adds_the_identity_once()
    {
        var token = await OfferAsync();

        await Request(token, Tenant).ApplySignInAsync(SignedInAs(_memberId), new OidcOptions());
        var replay = await _pendingLinks.RedeemAsync(token, _memberId, Tenant, null, null);

        replay.Outcome.Should().Be(PendingIdentityLinkOutcome.NotLinked);
        VerifyAttached(Times.Once());
    }

    [Fact]
    public async Task An_expired_offer_adds_nothing()
    {
        var token = await OfferAsync();
        _time.Advance(PendingIdentityLinkService.Lifetime + TimeSpan.FromSeconds(1));

        var redemption = await _pendingLinks.RedeemAsync(token, _memberId, Tenant, null, null);

        redemption.Outcome.Should().Be(PendingIdentityLinkOutcome.NotLinked);
        VerifyAttached(Times.Never());
    }

    [Fact]
    public async Task An_offer_made_on_one_site_adds_nothing_on_another()
    {
        var token = await OfferAsync();

        var redemption = await _pendingLinks.RedeemAsync(
            token, _memberId, new TenantContext(Guid.NewGuid(), "other", "Other", true, false), null, null);

        redemption.Outcome.Should().Be(PendingIdentityLinkOutcome.NotLinked);
        VerifyAttached(Times.Never());
    }

    [Fact]
    public async Task A_provider_no_longer_trusted_when_the_account_signs_in_adds_nothing()
    {
        var token = await OfferAsync();
        _gitHub.TrustEmailForAccountMatching = false;

        var redemption = await _pendingLinks.RedeemAsync(token, _memberId, Tenant, null, null);

        redemption.Outcome.Should().Be(PendingIdentityLinkOutcome.NotLinked);
        VerifyAttached(Times.Never());
    }

    [Fact]
    public async Task A_token_this_instance_did_not_mint_adds_nothing()
    {
        await OfferAsync();
        var forged = new EphemeralDataProtectionProvider().CreateProtector("Nocturne.Oidc.PendingIdentityLink")
            .Protect(JsonSerializer.Serialize(new { Id = _links.Stored.Keys.Single(), ExpiresAt = DateTime.UtcNow.AddHours(1) }));

        var redemption = await _pendingLinks.RedeemAsync(forged, _memberId, Tenant, null, null);

        redemption.Outcome.Should().Be(PendingIdentityLinkOutcome.NotLinked);
        _links.Stored.Should().ContainSingle("an unreadable token spends nothing");
    }

    [Fact]
    public async Task A_sign_in_with_no_offer_cookie_reads_no_offer()
    {
        var context = Request(token: null, Tenant);
        context.RequestServices = new ServiceCollection().BuildServiceProvider();

        await context.ApplySignInAsync(SignedInAs(_memberId), new OidcOptions());

        VerifyAttached(Times.Never());
    }

    /// <summary>The store's contract, in memory: a consumed or expired link is never returned again.</summary>
    private sealed class InMemoryPendingIdentityLinks : IPendingIdentityLinkRepository
    {
        public ConcurrentDictionary<Guid, PendingIdentityLink> Stored { get; } = new();

        public Task<Guid> CreateAsync(PendingIdentityLink link, CancellationToken ct)
        {
            var id = Guid.CreateVersion7();
            Stored[id] = link;
            return Task.FromResult(id);
        }

        public Task<PendingIdentityLink?> ConsumeAsync(Guid id, DateTime now, CancellationToken ct) =>
            Task.FromResult(Stored.TryRemove(id, out var link) && link.ExpiresAt > now ? link : null);

        public Task<int> DeleteExpiredAsync(DateTime cutoff, int batchSize, CancellationToken ct) => Task.FromResult(0);
    }
}
