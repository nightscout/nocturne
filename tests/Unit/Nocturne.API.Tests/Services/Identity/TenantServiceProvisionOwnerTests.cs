using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// Which subject <see cref="TenantService.ProvisionWithOwnerAsync"/> makes the owner of a new tenant.
/// </summary>
[Trait("Category", "Unit")]
public sealed class TenantServiceProvisionOwnerTests : IDisposable
{
    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqlite();

    public void Dispose() => _db.Dispose();

    /// <param name="units">The factory the provision commits through, the database's own by default.</param>
    /// <param name="configured">What the provider sync left, nothing by default.</param>
    private TenantService Provisioner(INocturneDbContextFactory? units = null, ConfiguredOidcProviderIds? configured = null) => TestTenantService.Build(units ?? _db.ContextFactory.AsNocturneFactory(), _db.ContextFactory.AsNocturneFactory(), configuredProviders: configured);

    private async Task<Guid> SeedSubjectAsync(string email)
    {
        await using var db = _db.CreateContext();
        var subject = new SubjectEntity
        {
            Id = Guid.CreateVersion7(),
            Name = email,
            IsActive = true,
            ApprovalStatus = "Approved",
        };
        subject.SetEmail(email);
        db.Subjects.Add(subject);
        await db.SaveChangesAsync();
        return subject.Id;
    }

    private static ProvisionCredentialData Passkey(Guid subjectId) => new(
        CredentialId: Convert.ToBase64String([1, 2, 3]),
        PublicKey: Convert.ToBase64String([4, 5, 6]),
        SignCount: 0,
        Transports: [],
        AaGuid: null,
        SubjectId: subjectId);

    [Fact]
    public async Task A_passkey_owner_is_never_resolved_to_an_existing_subject_by_email()
    {
        var existing = await SeedSubjectAsync("owner@example.com");
        var credentialSubject = Guid.CreateVersion7();

        var result = await Provisioner().ProvisionWithOwnerAsync(
            "alpha", "Alpha", "alpha-owner", "owner@example.com",
            Passkey(credentialSubject), oidcIdentity: null);

        result.SubjectId.Should().Be(credentialSubject);

        await using var db = _db.CreateContext();
        (await db.PasskeyCredentials.AnyAsync(p => p.SubjectId == existing))
            .Should().BeFalse("the new owner's passkey belongs to the new owner");
        (await db.TenantMembers.AnyAsync(m => m.SubjectId == existing))
            .Should().BeFalse();
    }

    [Fact]
    public async Task The_owners_passkey_is_recorded_on_the_tenant_the_provision_makes()
    {
        var owner = Guid.CreateVersion7();

        var result = await Provisioner().ProvisionWithOwnerAsync(
            "alpha", "Alpha", "alpha-owner", "owner@example.com", Passkey(owner), oidcIdentity: null);

        await using var db = _db.CreateContext();
        var row = await db.AuthAuditLog.AsNoTracking().SingleAsync(a => a.EventType == AuthAuditEventType.PasskeyAdded);
        row.TargetSubjectId.Should().Be(owner);
        row.TenantId.Should().Be(result.TenantId);
    }

    [Fact]
    public async Task A_provision_whose_commit_landed_but_reported_failure_answers_with_the_tenant_it_made()
    {
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit);
        var owner = Guid.CreateVersion7();

        var result = await Provisioner(
                TestDbContextFactory.ForOptions(TransactionFaultOptions.RetryingSqlite(_db.Connection, fault)))
            .ProvisionWithOwnerAsync(
                "alpha", "Alpha", "alpha-owner", "owner@example.com", Passkey(owner), oidcIdentity: null);

        fault.Fired.Should().BeTrue();
        result.SubjectId.Should().Be(owner);
        await using var db = _db.CreateContext();
        (await db.Tenants.SingleAsync(t => t.Slug == "alpha")).Id.Should().Be(result.TenantId);
    }

    [Theory]
    [InlineData("ab", UsernameRules.FormatMessage)]
    [InlineData("alpha owner", UsernameRules.FormatMessage)]
    [InlineData("-alpha", UsernameRules.FormatMessage)]
    [InlineData(" Admin ", UsernameRules.ReservedMessage)]
    public async Task An_owner_username_the_username_rules_refuse_is_refused_with_their_reason_and_creates_nothing(
        string ownerUsername, string reason)
    {
        var owner = Guid.CreateVersion7();

        var act = () => Provisioner().ProvisionWithOwnerAsync(
            "alpha", "Alpha", ownerUsername, "owner@example.com", Passkey(owner), oidcIdentity: null);

        (await act.Should().ThrowAsync<ProvisionRefusedException>()).WithMessage(reason);
        await using var db = _db.CreateContext();
        (await db.Tenants.AnyAsync(t => t.Slug == "alpha")).Should().BeFalse();
        (await db.Subjects.AnyAsync(s => s.Id == owner)).Should().BeFalse();
    }

    [Fact]
    public async Task The_owner_username_is_stored_trimmed_and_lower_cased()
    {
        var owner = Guid.CreateVersion7();

        await Provisioner().ProvisionWithOwnerAsync(
            "alpha", "Alpha", "  Alpha-Owner  ", "owner@example.com", Passkey(owner), oidcIdentity: null);

        await using var db = _db.CreateContext();
        (await db.Subjects.SingleAsync(s => s.Id == owner)).Username.Should().Be("alpha-owner");
    }

    [Fact]
    public async Task A_credential_naming_an_existing_subject_is_refused_and_creates_nothing()
    {
        var existing = await SeedSubjectAsync("someone@example.com");

        var act = () => Provisioner().ProvisionWithOwnerAsync(
            "alpha", "Alpha", "alpha-owner", "owner@example.com",
            Passkey(existing), oidcIdentity: null);

        (await act.Should().ThrowAsync<ProvisionConflictException>()).Which.Message.Should().NotContain(existing.ToString());
        await using var db = _db.CreateContext();
        (await db.Tenants.AnyAsync(t => t.Slug == "alpha")).Should().BeFalse();
        (await db.PasskeyCredentials.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task An_already_linked_oidc_identity_names_the_owner_even_with_a_different_email()
    {
        var linked = await SeedSubjectAsync("owner@gmail.com");
        await SeedSubjectAsync("owner@mac.com");
        await using (var db = _db.CreateContext())
        {
            var provider = new OidcProviderEntity
            {
                Id = Guid.CreateVersion7(),
                Name = "Google",
                IssuerUrl = "https://accounts.google.com",
                ClientId = "client",
                IsEnabled = true,
            };
            db.OidcProviders.Add(provider);
            db.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
            {
                Id = Guid.CreateVersion7(),
                SubjectId = linked,
                ProviderId = provider.Id,
                OidcSubjectId = "google-sub",
                Issuer = "https://accounts.google.com",
                LinkedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var result = await Provisioner().ProvisionWithOwnerAsync(
            "alpha", "Alpha", "alpha-owner", "owner@mac.com",
            credential: null,
            new ProvisionOidcIdentityData(
                "Google", "google-sub", "https://accounts.google.com/", "owner@gmail.com", SubjectId: null));

        result.SubjectId.Should().Be(linked);
        await using var check = _db.CreateContext();
        (await check.AuthAuditLog.AnyAsync(a => a.EventType == AuthAuditEventType.OidcIdentityLinked))
            .Should().BeFalse("the identity was linked before");
    }

    /// <remarks>Its row is locked after Public's, which the order allows whatever its id, since no one else can see it.</remarks>
    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000001")]
    [InlineData("ffffffff-ffff-ffff-ffff-ffffffffffff")]
    public async Task A_new_owner_and_the_Public_subject_both_become_members_whichever_id_is_lower(string owner)
    {
        var publicSubject = await SeedPublicAsync();

        var result = await Provisioner().ProvisionWithOwnerAsync(
            "alpha", "Alpha", "alpha-owner", "owner@example.test", Passkey(Guid.Parse(owner)), oidcIdentity: null);

        (await MembersAsync(result.TenantId)).Should().BeEquivalentTo([Guid.Parse(owner), publicSubject]);
    }

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000001")]
    [InlineData("ffffffff-ffff-ffff-ffff-ffffffffffff")]
    public async Task An_existing_owner_and_the_Public_subject_both_become_members_whichever_id_is_lower(string owner)
    {
        var publicSubject = await SeedPublicAsync();
        await using (var db = _db.CreateContext())
        {
            db.Subjects.Add(new SubjectEntity { Id = Guid.Parse(owner), Name = "Existing", IsActive = true });
            await db.SaveChangesAsync();
        }

        var created = await Provisioner().CreateWithOwnerAsync("alpha", "Alpha", Guid.Parse(owner));

        (await MembersAsync(created.Id)).Should().BeEquivalentTo([Guid.Parse(owner), publicSubject]);
    }

    private async Task<Guid> SeedPublicAsync()
    {
        await using var db = _db.CreateContext();
        if (await db.Subjects.FirstOrDefaultAsync(s => s.IsSystemSubject && s.Name == PublicSubjectFilter.PublicSubjectName) is { } seeded)
            return seeded.Id;

        var subject = new SubjectEntity
        {
            Id = Guid.CreateVersion7(),
            Name = PublicSubjectFilter.PublicSubjectName,
            IsActive = true,
            IsSystemSubject = true,
        };
        db.Subjects.Add(subject);
        await db.SaveChangesAsync();
        return subject.Id;
    }

    private async Task<List<Guid>> MembersAsync(Guid tenant)
    {
        await using var db = _db.CreateContext(tenant);
        return await db.TenantMembers.AsNoTracking().Where(m => m.TenantId == tenant).Select(m => m.SubjectId).ToListAsync();
    }

    [Fact]
    public async Task The_address_given_for_a_new_owner_is_stored_unconfirmed()
    {
        var result = await Provisioner().ProvisionWithOwnerAsync(
            "alpha", "Alpha", "alpha-owner", "owner@example.test",
            Passkey(Guid.CreateVersion7()), oidcIdentity: null);

        await using var db = _db.CreateContext();
        var owner = await db.Subjects.AsNoTracking().SingleAsync(s => s.Id == result.SubjectId);
        owner.Email.Should().Be("owner@example.test");
        owner.EmailConfirmedAt.Should().BeNull();
    }

    private const string Issuer = "https://idp.example";

    private static ProvisionOidcIdentityData OidcOwner(string issuer) =>
        new("Keycloak", "oidc-sub", issuer, "owner@example.com", SubjectId: null);

    private static ConfiguredOidcProviderIds Synced(string issuer, Guid? servedId)
    {
        var ids = new ConfiguredOidcProviderIds();
        ids.Replace([issuer], servedId is { } id ? new Dictionary<string, Guid> { [issuer] = id } : new Dictionary<string, Guid>());
        return ids;
    }

    private async Task<Guid> SeedProviderAsync(string issuer)
    {
        await using var db = _db.CreateContext();
        var provider = new OidcProviderEntity { Id = Guid.CreateVersion7(), Name = "Keycloak", IssuerUrl = issuer, ClientId = "nocturne" };
        db.OidcProviders.Add(provider);
        await db.SaveChangesAsync();
        return provider.Id;
    }

    private async Task<Guid> LinkedProviderAsync(Guid subjectId)
    {
        await using var db = _db.CreateContext();
        return await db.SubjectOidcIdentities.Where(i => i.SubjectId == subjectId).Select(i => i.ProviderId).SingleAsync();
    }

    private async Task<string?> OwnerMembershipUsernameAsync(ProvisionResult result)
    {
        await using var db = _db.CreateContext();
        return await db.TenantMembers.IgnoreQueryFilters()
            .Where(m => m.TenantId == result.TenantId && m.SubjectId == result.SubjectId)
            .Select(m => m.Username)
            .SingleAsync();
    }

    [Fact]
    public async Task An_owner_identity_at_a_configured_issuer_links_to_the_row_the_sync_serves_not_another_row_holding_the_issuer()
    {
        var served = await SeedProviderAsync("https://old-idp.example");
        await SeedProviderAsync(Issuer);

        var result = await Provisioner(configured: Synced(Issuer, served)).ProvisionWithOwnerAsync(
            "alpha", "Alpha", "alpha-owner", "owner@example.com", credential: null, OidcOwner(Issuer + "/"));

        (await LinkedProviderAsync(result.SubjectId)).Should().Be(served);
        await using var db = _db.CreateContext();
        var row = await db.AuthAuditLog.AsNoTracking().SingleAsync(a => a.EventType == AuthAuditEventType.OidcIdentityLinked);
        row.TargetSubjectId.Should().Be(result.SubjectId);
        row.TenantId.Should().Be(result.TenantId);
        (await db.OidcProviders.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task An_owner_identity_at_a_configured_issuer_the_sync_gave_no_row_is_refused_and_creates_nothing()
    {
        await SeedProviderAsync(Issuer);

        var act = () => Provisioner(configured: Synced(Issuer, servedId: null)).ProvisionWithOwnerAsync(
            "alpha", "Alpha", "alpha-owner", "owner@example.com", credential: null, OidcOwner(Issuer));

        (await act.Should().ThrowAsync<ProvisionConflictException>()).Which.Message.Should().Contain(Issuer);
        await using var db = _db.CreateContext();
        (await db.Tenants.AnyAsync(t => t.Slug == "alpha")).Should().BeFalse();
        (await db.SubjectOidcIdentities.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task An_owner_identity_at_an_issuer_no_provider_is_configured_at_links_to_the_row_holding_it()
    {
        var holder = await SeedProviderAsync(Issuer);

        var result = await Provisioner(configured: Synced("https://other-idp.example", Guid.CreateVersion7()))
            .ProvisionWithOwnerAsync(
                "alpha", "Alpha", "alpha-owner", "owner@example.com", credential: null, OidcOwner(Issuer + "/"));

        (await LinkedProviderAsync(result.SubjectId)).Should().Be(holder);
    }

    [Fact]
    public async Task An_owner_identity_at_an_issuer_a_legacy_row_holds_with_a_slash_links_to_that_row_and_stores_no_second()
    {
        var legacy = await SeedProviderAsync(Issuer + "/");

        var result = await Provisioner().ProvisionWithOwnerAsync(
            "alpha", "Alpha", "alpha-owner", "owner@example.com", credential: null, OidcOwner(Issuer));

        (await LinkedProviderAsync(result.SubjectId)).Should().Be(legacy);
        await using var db = _db.CreateContext();
        (await db.OidcProviders.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task An_owner_identity_at_an_issuer_with_no_row_stores_one_under_the_id_and_issuer_the_sync_would_give_it()
    {
        var result = await Provisioner().ProvisionWithOwnerAsync(
            "alpha", "Alpha", "alpha-owner", "owner@example.com", credential: null, OidcOwner($" {Issuer}/ "));

        var expected = OidcProviderService.CreateDeterministicGuid(Issuer);
        (await LinkedProviderAsync(result.SubjectId)).Should().Be(expected);
        await using var db = _db.CreateContext();
        (await db.OidcProviders.SingleAsync()).Should().Match<OidcProviderEntity>(p =>
            p.Id == expected && p.IssuerUrl == Issuer && p.Name == "Keycloak" && p.ProviderType == "oidc" && p.ClientId == "");
    }

    [Fact]
    public async Task A_provisioned_owner_holds_their_username_on_the_membership_and_a_later_request_for_it_gets_a_variant()
    {
        var result = await Provisioner().ProvisionWithOwnerAsync(
            "alpha", "Alpha", " Alpha-Owner ", "owner@example.com", Passkey(Guid.CreateVersion7()), oidcIdentity: null);

        (await OwnerMembershipUsernameAsync(result)).Should().Be("alpha-owner");
        var members = new TenantMembershipRepository(_db.ContextFactory.AsNocturneFactory(), AccountLinkRoutes.Off);
        (await UsernameRules.FirstFreeAsync(
                "Alpha Owner", candidate => members.MemberHoldsUsernameAsync(result.TenantId, candidate, CancellationToken.None)))
            .Should().Be("alpha-owner-2");
    }

    [Fact]
    public async Task An_owner_named_by_an_already_linked_identity_owns_the_tenant_under_that_subjects_username()
    {
        var provider = await SeedProviderAsync(Issuer);
        var linked = Guid.CreateVersion7();
        await using (var db = _db.CreateContext())
        {
            db.Subjects.Add(new SubjectEntity { Id = linked, Name = "Linked", Username = "linked.owner", IsActive = true, ApprovalStatus = "Approved" });
            db.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
            {
                Id = Guid.CreateVersion7(),
                SubjectId = linked,
                ProviderId = provider,
                OidcSubjectId = "oidc-sub",
                Issuer = Issuer,
                LinkedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var result = await Provisioner().ProvisionWithOwnerAsync(
            "alpha", "Alpha", "alpha-owner", "owner@example.com", credential: null, OidcOwner(Issuer));

        result.SubjectId.Should().Be(linked);
        (await OwnerMembershipUsernameAsync(result)).Should().Be("linked.owner");
    }
}
