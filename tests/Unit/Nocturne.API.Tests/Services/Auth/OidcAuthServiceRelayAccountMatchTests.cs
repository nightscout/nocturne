using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Relay;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// A sign-in through Nocturne Relay is never matched to an account by its address, whatever the relay
/// row's <c>trust_email_for_account_matching</c> holds: it stores no offer and is refused as a stranger
/// is. An offer stored for the relay all the same cannot be answered, so it never adds the relay to an
/// account. Over the real provider, subject and offer stores.
/// </summary>
[Trait("Category", "Unit")]
public sealed class OidcAuthServiceRelayAccountMatchTests : IDisposable
{
    private const string RelayIssuer = "https://relay.example/api/v1/signin";
    private const string DirectIssuer = "https://idp.example";
    private const string Address = "owner@example.com";
    private const string Pairwise = "pairwise-1";

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqlite();
    private readonly TenantContext _tenant;
    private readonly Guid _relay = Guid.CreateVersion7();
    private readonly Guid _direct = Guid.CreateVersion7();
    private readonly Guid _owner = Guid.CreateVersion7();
    private readonly string _clientId = Guid.NewGuid().ToString("D");
    private readonly Mock<IRelaySignIn> _relaySignIn = new();
    private readonly OidcProviderRepository _rows;
    private readonly OidcProviderService _providers;
    private readonly PendingIdentityLinkRepository _links;
    private readonly PendingIdentityLinkService _pendingLinks;
    private readonly EphemeralDataProtectionProvider _dataProtection = new();
    private readonly OidcAuthService _service;

    public OidcAuthServiceRelayAccountMatchTests()
    {
        var contexts = _db.ContextFactory.AsNocturneFactory();
        _tenant = new TenantContext(Guid.CreateVersion7(), "erik", "Erik", IsActive: true, IsDemo: false);
        _rows = new OidcProviderRepository(contexts);
        _links = new PendingIdentityLinkRepository(contexts);
        _providers = new OidcProviderService(
            _rows,
            Mock.Of<IHttpClientFactory>(),
            NullLogger<OidcProviderService>.Instance,
            new EphemeralDataProtectionProvider(),
            Options.Create(new OidcOptions()),
            new ConfiguredOidcProviderIds(),
            _relaySignIn.Object);
        var subjects = new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System);
        var subjectService = new SubjectService(
            subjects, Mock.Of<IAuthAuditService>(), Mock.Of<IRecoveryCodeService>(), new NoProviderGrants(), NullLogger<SubjectService>.Instance,
            TimeProvider.System, Mock.Of<IEmailConfirmedNotifier>());
        _pendingLinks = PendingIdentityLinks.Build(_links, subjects, subjectService, _providers, dataProtection: _dataProtection);
        _service = new OidcAuthService(
            _providers,
            subjectService,
            Mock.Of<ISessionService>(),
            Mock.Of<IJwtService>(),
            Mock.Of<IRefreshTokenService>(),
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<ITenantMemberService>(),
            Mock.Of<IMemberInviteService>(),
            Mock.Of<ITenantCreationInviteService>(),
            Mock.Of<ITenantRepository>(),
            new SignInCompletion(Mock.Of<ITotpService>(), Mock.Of<ITenantMemberService>(), Mock.Of<ISessionService>(),
                subjectService, Mock.Of<IAuthAuditService>()),
            new NoProviderGrants(),
            _relaySignIn.Object,
            _pendingLinks,
            _dataProtection,
            Options.Create(new OidcOptions()),
            Options.Create(new BaseDomainOptions { BaseDomain = "nocturne.example.com" }),
            NullLogger<OidcAuthService>.Instance);

        using var db = _db.CreateContext(_tenant.TenantId);
        db.Tenants.Add(new TenantEntity { Id = _tenant.TenantId, Slug = _tenant.Slug, DisplayName = _tenant.DisplayName, IsActive = true });
        var owner = new SubjectEntity { Id = _owner, Name = "Owner" };
        owner.SetEmail(Address);
        owner.ConfirmEmail(Address, DateTime.UtcNow.AddDays(-1));
        db.Subjects.Add(owner);
        db.TenantMembers.Add(new TenantMemberEntity { Id = Guid.CreateVersion7(), TenantId = _tenant.TenantId, SubjectId = _owner });
        db.OidcProviders.Add(new OidcProviderEntity
        {
            Id = _direct,
            Name = "Direct",
            IssuerUrl = DirectIssuer,
            ClientId = "d",
            IsEnabled = true,
            TrustEmailForAccountMatching = true,
        });
        db.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = _owner,
            ProviderId = _direct,
            OidcSubjectId = "direct-owner",
            Issuer = DirectIssuer,
        });
        db.SaveChanges();
        Offer(on: true);
    }

    public void Dispose() => _db.Dispose();

    private void Offer(bool on) =>
        _relaySignIn.Setup(r => r.OfferAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(on ? new RelaySignInClient(RelayIssuer, _clientId) : null);

    /// <summary>The row as an administrator's direct provider held it before the relay took it over.</summary>
    private async Task SeedRowAsync(bool? trust)
    {
        await using var db = _db.CreateContext();
        db.OidcProviders.Add(new OidcProviderEntity
        {
            Id = _relay,
            Name = "Mine",
            IssuerUrl = RelayIssuer,
            ClientId = "mine",
            IsEnabled = true,
            TrustEmailForAccountMatching = trust,
        });
        await db.SaveChangesAsync();
    }

    private Task SaveRelayAsync(bool enabled) =>
        _rows.SaveNocturneRelayAsync(RelayIssuer, _clientId, enabled, DateTime.UtcNow, CancellationToken.None);

    private Task<OidcCallbackResult> SignInAsync(OidcProvider provider, string sub, bool tenantless) =>
        _service.CompleteLoginAsync(
            new OidcAuthService.OidcStateData
            {
                Intent = "login",
                ReturnUrl = "/reports",
                ProviderId = provider.Id,
                Nonce = "n",
                TenantSlug = tenantless ? null : _tenant.Slug,
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            },
            provider,
            new OidcAuthService.OidcIdTokenClaims { Sub = sub, Email = Address, EmailVerified = true, Name = "Owner", Idp = "google" },
            tenantless ? null : _tenant.TenantId, ipAddress: "203.0.113.9", userAgent: "test");

    private async Task<int> StoredOffersAsync()
    {
        await using var db = _db.CreateContext();
        return await db.PendingIdentityLinks.CountAsync();
    }

    private async Task<List<string>> IdentitiesOfOwnerAsync()
    {
        await using var db = _db.CreateContext();
        return await db.SubjectOidcIdentities.Where(i => i.SubjectId == _owner).Select(i => i.OidcSubjectId).ToListAsync();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_relay_sign_in_with_an_accounts_verified_address_is_refused_and_offered_to_no_one(bool? trust, bool tenantless)
    {
        await SeedRowAsync(trust);
        await SaveRelayAsync(enabled: true);
        var relay = (await _providers.GetProviderByIdAsync(_relay))!;
        relay.IsNocturneRelay.Should().BeTrue();

        var result = await SignInAsync(relay, Pairwise, tenantless);

        result.IsAccessDenied.Should().BeTrue();
        result.PendingIdentityLinkToken.Should().BeNull("no question is put to the account");
        (await StoredOffersAsync()).Should().Be(0);
        (await IdentitiesOfOwnerAsync()).Should().Equal("direct-owner");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_same_sign_in_through_a_direct_provider_is_offered(bool tenantless)
    {
        var result = await SignInAsync((await _providers.GetProviderByIdAsync(_direct))!, "direct-2", tenantless);

        result.PendingIdentityLinkToken.Should().NotBeNull();
        result.Error.Should().BeNull();
        (await StoredOffersAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_offer_made_before_the_relay_took_the_row_over_adds_no_relay_identity_to_the_owner(bool relaySignInOn)
    {
        await SeedRowAsync(trust: true);
        var offer = await _pendingLinks.OfferAsync(
            (await _providers.GetProviderByIdAsync(_relay))!, new ProvedIdentity(Pairwise, Address, EmailVerified: true), _tenant.TenantId);
        offer.Should().NotBeNull("the row is an ordinary provider still");
        Guid offerId;
        await using (var db = _db.CreateContext())
            offerId = (await db.PendingIdentityLinks.SingleAsync()).Id;

        await SaveRelayAsync(relaySignInOn);
        Offer(relaySignInOn);

        (await _pendingLinks.FindOpenAsync(offer!.Token, _tenant.TenantId, default)).Should().BeNull();
        (await _pendingLinks.AddAsync(offer.Token, offerId, _owner, _tenant)).Should().Be(IdentityOfferAnswer.NotOpen);
        (await IdentitiesOfOwnerAsync()).Should().Equal("direct-owner");
    }
}
