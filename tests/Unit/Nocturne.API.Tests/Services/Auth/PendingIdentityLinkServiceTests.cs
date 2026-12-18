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

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// An identity offered to an account is added by that account's answer to the question it was shown,
/// and by nothing else: no sign-in adds it, whoever put the cookie in the browser.
/// </summary>
[Trait("Category", "Unit")]
public class PendingIdentityLinkServiceTests
{
    private const string Address = "member@example.com";

    private readonly TenantContext _tenant = new(Guid.NewGuid(), "erik", "Erik", IsActive: true, IsDemo: false);
    private readonly Guid _memberId = Guid.NewGuid();
    private readonly Mock<ISubjectRepository> _subjects = new();
    private readonly Mock<ISubjectService> _subjectService = new();
    private readonly Mock<IOidcProviderService> _providers = new();
    private readonly Mock<IAuthAuditService> _audit = new();
    private readonly Mock<IAccountLinkDelivery> _delivery = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));
    private readonly InMemoryPendingIdentityLinks _links = new();
    private readonly TaskCompletionSource<AccountLinkMessage> _delivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly OidcProvider _gitHub = new()
    {
        Id = Guid.NewGuid(), Name = "GitHub", IssuerUrl = "https://github.com", ClientId = "nocturne",
        IsEnabled = true, TrustEmailForAccountMatching = true,
    };
    private readonly PendingIdentityLinkService _service;
    private SubjectRecord _account;

    public PendingIdentityLinkServiceTests()
    {
        _account = Account(Address);
        _subjects.Setup(s => s.GetAsync(_memberId, It.IsAny<CancellationToken>())).ReturnsAsync(() => _account);
        _subjects
            .Setup(s => s.FindMembersByConfirmedEmailAsync(_tenant.TenantId, Address, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [_account]);
        _subjects.Setup(s => s.FindByConfirmedEmailAsync(Address, It.IsAny<CancellationToken>())).ReturnsAsync(() => [_account]);
        _providers.Setup(p => p.GetProviderByIdAsync(_gitHub.Id)).ReturnsAsync(() => _gitHub);
        AttachAnswers(OidcLinkOutcome.Created);
        _delivery.SetupGet(d => d.IsConfigured).Returns(true);
        _delivery.Setup(d => d.DeliverAsync(It.IsAny<AccountLinkMessage>(), It.IsAny<CancellationToken>()))
            .Callback((AccountLinkMessage message, CancellationToken _) => _delivered.TrySetResult(message))
            .ReturnsAsync(true);

        _service = PendingIdentityLinks.Build(
            _links, _subjects.Object, _subjectService.Object, _providers.Object, _audit.Object,
            new SignInMethodAddedNotifier(
                _delivery.Object,
                Options.Create(new BaseDomainOptions { BaseDomain = "nocturne.example.com" }),
                NullLogger<SignInMethodAddedNotifier>.Instance),
            time: _time);
    }

    private SubjectRecord Account(string? email, bool confirmed = true, bool active = true) => new(
        _memberId, "Member", null, email, confirmed ? DateTime.UtcNow.AddDays(-3) : null, null, IsActive: active,
        IsSystemSubject: false, IsDemoSubject: false, SubjectKind.Local, IsPlatformAdmin: false, "Approved",
        null, null, null, null, DateTime.UtcNow, DateTime.UtcNow, null, []);

    private void AttachAnswers(OidcLinkOutcome outcome) =>
        _subjectService
            .Setup(s => s.AttachOidcIdentityAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<OidcAccountName?>()))
            .ReturnsAsync((outcome, outcome is OidcLinkOutcome.AlreadyLinkedToOther ? null : Guid.NewGuid()));

    private async Task<(string Token, Guid OfferId)> OfferAsync(bool tenantless = false)
    {
        var offer = await _service.OfferAsync(
            _gitHub, new ProvedIdentity("github-42", Address, EmailVerified: true, AccountName: new OidcAccountName("octocat", null)),
            tenantless ? null : _tenant.TenantId);
        return (offer!.Token, _links.Stored.Keys.Single());
    }

    private Task<IdentityOfferAnswer> AddAsync(string token, Guid offerId, Guid? by = null, TenantContext? on = null) =>
        _service.AddAsync(token, offerId, by ?? _memberId, on ?? _tenant, "203.0.113.9", "test");

    private void VerifyAttached(Times times) =>
        _subjectService.Verify(s => s.AttachOidcIdentityAsync(
            It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<bool>(), It.IsAny<OidcAccountName?>()), times);

    // --- A sign-in is not an answer ---

    [Theory]
    [InlineData(SignInMethod.Passkey)]
    [InlineData(SignInMethod.Oidc)]
    [InlineData(SignInMethod.Totp)]
    public async Task The_accounts_own_sign_in_adds_nothing_and_leaves_the_question(SignInMethod method)
    {
        var (token, _) = await OfferAsync();
        // No service behind the request: a sign-in that looked at the offer would fail here.
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        context.Request.Headers.Cookie = $"{SessionCookieExtensions.PendingIdentityLinkCookieName(new OidcOptions())}={token}";
        context.SetTenantContext(_tenant);

        await context.ApplySignInAsync(
            new SignInOutcome.SignedIn(new SessionTokenPair("a", "r", 3600, _memberId), TrustedDevice: false, method, ProviderId: null),
            new OidcOptions());

        VerifyAttached(Times.Never());
        (await _service.FindOpenAsync(token, _tenant.TenantId, default)).Should().NotBeNull();
        context.Response.Headers.SetCookie.ToString().Should().NotContain("PendingIdentityLink");
    }

    // --- The question ---

    [Fact]
    public async Task The_question_names_the_account_at_the_provider()
    {
        var (token, offerId) = await OfferAsync();

        var open = await _service.FindOpenAsync(token, _tenant.TenantId, default);

        open.Should().Be(new OpenIdentityOffer(offerId, _memberId, "GitHub", new OidcAccountName("octocat", null), Address));
        _links.Stored.Should().ContainSingle("asking spends nothing");
    }

    // --- The answer ---

    [Fact]
    public async Task The_accounts_answer_adds_the_identity_audits_it_and_tells_the_address()
    {
        var (token, offerId) = await OfferAsync();

        (await AddAsync(token, offerId)).Should().Be(IdentityOfferAnswer.Added);

        _subjectService.Verify(s => s.AttachOidcIdentityAsync(
            _memberId, _gitHub.Id, "github-42", _gitHub.IssuerUrl, Address, true, new OidcAccountName("octocat", null)), Times.Once);
        _audit.Verify(a => a.LogAsync(
            AuthAuditEventType.OidcIdentityLinked, _memberId, true, It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.Is<string?>(d => d!.Contains("\"method\":\"email_match\"")),
            It.IsAny<Guid?>(), It.IsAny<AuthAuditActor?>(), It.IsAny<Guid?>()), Times.Once);
        (await _delivered.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(new AccountLinkMessage(
            AccountLinkKind.SignInMethodAdded, Address, "https://erik.nocturne.example.com/settings/account",
            ExpiresAt: null, "erik", "Erik", "Member", "GitHub"));
        _links.Stored.Should().BeEmpty();
    }

    [Fact]
    public async Task An_offer_is_answered_once()
    {
        var (token, offerId) = await OfferAsync();

        await AddAsync(token, offerId);

        (await AddAsync(token, offerId)).Should().Be(IdentityOfferAnswer.NotOpen);
        VerifyAttached(Times.Once());
    }

    [Fact]
    public async Task Declining_ends_the_offer()
    {
        var (token, offerId) = await OfferAsync();

        (await _service.DeclineAsync(token, offerId, _memberId, _tenant.TenantId)).Should().BeTrue();

        _links.Stored.Should().BeEmpty();
        (await AddAsync(token, offerId)).Should().Be(IdentityOfferAnswer.NotOpen);
        VerifyAttached(Times.Never());
    }

    [Fact]
    public async Task Another_account_can_neither_add_nor_decline_the_offer()
    {
        var (token, offerId) = await OfferAsync();

        (await AddAsync(token, offerId, by: Guid.NewGuid())).Should().Be(IdentityOfferAnswer.NotOpen);
        (await _service.DeclineAsync(token, offerId, Guid.NewGuid(), _tenant.TenantId)).Should().BeFalse();

        VerifyAttached(Times.Never());
        _links.Stored.Should().ContainSingle("the offer is still its own account's to answer");
    }

    [Fact]
    public async Task An_answer_to_another_question_than_the_cookies_changes_nothing()
    {
        var (token, _) = await OfferAsync();

        (await AddAsync(token, Guid.NewGuid())).Should().Be(IdentityOfferAnswer.NotOpen);

        VerifyAttached(Times.Never());
        _links.Stored.Should().ContainSingle();
    }

    [Fact]
    public async Task An_identity_another_account_took_meanwhile_stays_theirs()
    {
        var (token, offerId) = await OfferAsync();
        AttachAnswers(OidcLinkOutcome.AlreadyLinkedToOther);

        (await AddAsync(token, offerId)).Should().Be(IdentityOfferAnswer.HeldByAnother);

        _audit.VerifyNoOtherCalls();
        _delivery.Verify(d => d.DeliverAsync(It.IsAny<AccountLinkMessage>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // --- What ends an offer ---

    private async Task AssertEndedAsync(string token, Guid offerId, TenantContext? on = null)
    {
        (await _service.FindOpenAsync(token, (on ?? _tenant).TenantId, default)).Should().BeNull();
        (await AddAsync(token, offerId, on: on)).Should().Be(IdentityOfferAnswer.NotOpen);
        VerifyAttached(Times.Never());
    }

    [Fact]
    public async Task Time_ends_it()
    {
        var (token, offerId) = await OfferAsync();
        _time.Advance(PendingIdentityLinkService.Lifetime + TimeSpan.FromSeconds(1));

        await AssertEndedAsync(token, offerId);
    }

    [Theory]
    [InlineData("new@example.com", true, true)]
    [InlineData(null, false, true)]
    [InlineData(Address, false, true)]
    [InlineData(Address, true, false)]
    public async Task The_account_leaving_the_address_or_being_deactivated_ends_it(string? email, bool confirmed, bool active)
    {
        var (token, offerId) = await OfferAsync();
        _account = Account(email, confirmed, active);

        await AssertEndedAsync(token, offerId);
    }

    [Fact]
    public async Task A_provider_no_longer_trusted_ends_it()
    {
        var (token, offerId) = await OfferAsync();
        _gitHub.TrustEmailForAccountMatching = false;

        await AssertEndedAsync(token, offerId);
    }

    [Fact]
    public async Task A_provider_switched_off_ends_it()
    {
        var (token, offerId) = await OfferAsync();
        _gitHub.IsEnabled = false;

        await AssertEndedAsync(token, offerId);
    }

    [Fact]
    public async Task A_provider_moved_to_another_issuer_ends_it()
    {
        var (token, offerId) = await OfferAsync();
        _gitHub.IssuerUrl = "https://idp.example.net";

        await AssertEndedAsync(token, offerId);
    }

    [Fact]
    public async Task It_is_not_open_on_another_site()
    {
        var (token, offerId) = await OfferAsync();

        await AssertEndedAsync(token, offerId, new TenantContext(Guid.NewGuid(), "other", "Other", true, false));
    }

    [Fact]
    public async Task A_token_this_instance_did_not_mint_names_none()
    {
        var (_, offerId) = await OfferAsync();
        var forged = new EphemeralDataProtectionProvider().CreateProtector("Nocturne.Oidc.PendingIdentityLink")
            .Protect(JsonSerializer.Serialize(new { Id = offerId, ExpiresAt = DateTime.UtcNow.AddHours(1) }));

        await AssertEndedAsync(forged, offerId);
        _links.Stored.Should().ContainSingle("an unreadable token ends nothing");
    }

    [Fact]
    public async Task On_a_host_with_no_site_the_identity_is_added_without_a_notice()
    {
        var (token, offerId) = await OfferAsync(tenantless: true);

        (await _service.AddAsync(token, offerId, _memberId, tenant: null, null, null)).Should().Be(IdentityOfferAnswer.Added);

        VerifyAttached(Times.Once());
        _delivery.Verify(d => d.DeliverAsync(It.IsAny<AccountLinkMessage>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
