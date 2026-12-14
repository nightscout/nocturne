using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Infrastructure.Data.Repositories;
using Xunit;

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
    private TenantService Provisioner(INocturneDbContextFactory? units = null) => new(
        units ?? _db.ContextFactory.AsNocturneFactory(),
        new TenantRepository(_db.ContextFactory.AsNocturneFactory()),
        new TenantMembershipRepository(_db.ContextFactory.AsNocturneFactory(), AccountLinkRoutes.Off),
        new SubjectRepository(_db.ContextFactory.AsNocturneFactory(), AccountLinkRoutes.Off),
        new MemoryCache(new MemoryCacheOptions()),
        Options.Create(new OperatorConfiguration()),
        Mock.Of<IHttpClientFactory>(),
        Mock.Of<ITenantRoleService>(),
        new GrantRevocationService(
            new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())), new MemoryCache(new MemoryCacheOptions())),
        TimeProvider.System,
        NullLogger<TenantService>.Instance, AccountLinkRoutes.Off, InertTeamStaff.Announcer());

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
}
