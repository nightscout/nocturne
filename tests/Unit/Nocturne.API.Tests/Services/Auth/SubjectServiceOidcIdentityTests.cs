using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// Exercises the OIDC identity management methods on <see cref="SubjectService"/>
/// against a real EF InMemory DbContext.
/// </summary>
public class SubjectServiceOidcIdentityTests : IDisposable
{
    private readonly NocturneDbContext _db;
    private readonly SubjectService _service;
    private readonly Mock<IAuthAuditService> _audit = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2031, 4, 5, 6, 7, 8, TimeSpan.Zero));

    public SubjectServiceOidcIdentityTests()
    {
        _db = TestDbContextFactory.CreateInMemoryContext();
        _service = new SubjectService(
            new SubjectRepository(_db.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            _audit.Object,
            Mock.Of<IRecoveryCodeService>(),
            new NoProviderGrants(),
            NullLogger<SubjectService>.Instance,
            _time, Mock.Of<IEmailConfirmedNotifier>()
        );
    }

    public void Dispose() => _db.Dispose();

    private async Task<Guid> SeedSubjectAsync(string name = "alice")
    {
        var id = Guid.CreateVersion7();
        _db.Subjects.Add(new SubjectEntity
        {
            Id = id,
            Name = name,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();
        return id;
    }

    private async Task<Guid> SeedProviderAsync(string name = "Keycloak", bool isEnabled = true)
    {
        var id = Guid.CreateVersion7();
        _db.OidcProviders.Add(new OidcProviderEntity
        {
            Id = id,
            Name = name,
            IssuerUrl = "https://issuer.example",
            ClientId = "nocturne",
            IsEnabled = isEnabled,
        });
        await _db.SaveChangesAsync();
        return id;
    }

    private async Task<Guid> SeedIdentityAsync(
        Guid subjectId, Guid providerId, string extSub, string issuer = "https://issuer.example",
        string? email = null)
    {
        var id = Guid.CreateVersion7();
        _db.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
        {
            Id = id,
            SubjectId = subjectId,
            ProviderId = providerId,
            OidcSubjectId = extSub,
            Issuer = issuer,
            Email = email,
            LinkedAt = DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();
        return id;
    }

    // -- UpdateLastLoginAsync ----------------------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateLastLoginAsync_StampsTheClockTime()
    {
        var subjectId = await SeedSubjectAsync();

        await _service.UpdateLastLoginAsync(subjectId);

        var stored = await _db.Subjects.AsNoTracking().SingleAsync(s => s.Id == subjectId);
        stored.LastLoginAt.Should().Be(_time.GetUtcNow().UtcDateTime);
    }

    // -- AttachOidcIdentityAsync -------------------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AttachOidcIdentityAsync_WhenNotLinked_CreatesRowAndReturnsCreated()
    {
        var subjectId = await SeedSubjectAsync();
        var providerId = await SeedProviderAsync();

        var (outcome, identityId) = await _service.AttachOidcIdentityAsync(
            subjectId, providerId, "ext-sub-1", "https://issuer.example", "a@b.com", emailVerified: false);

        outcome.Should().Be(OidcLinkOutcome.Created);
        identityId.Should().NotBeNull();

        var row = await _db.SubjectOidcIdentities.AsNoTracking()
            .SingleAsync(x => x.Id == identityId!.Value);
        row.SubjectId.Should().Be(subjectId);
        row.ProviderId.Should().Be(providerId);
        row.OidcSubjectId.Should().Be("ext-sub-1");
        row.Issuer.Should().Be("https://issuer.example");
        row.Email.Should().Be("a@b.com");
        row.LinkedAt.Should().NotBe(default);
        row.LastUsedAt.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AttachOidcIdentityAsync_StoresTheIssuerInItsStoredFormSoTheLinkIsFoundByIt()
    {
        var subjectId = await SeedSubjectAsync();
        var providerId = await SeedProviderAsync();

        var (outcome, _) = await _service.AttachOidcIdentityAsync(
            subjectId, providerId, "ext-sub-1", "https://issuer.example/", null, emailVerified: false);

        outcome.Should().Be(OidcLinkOutcome.Created);
        (await _service.FindFromOidcAsync("ext-sub-1", "https://issuer.example"))!.Id.Should().Be(subjectId);
        var again = await _service.AttachOidcIdentityAsync(
            subjectId, providerId, "ext-sub-1", " https://issuer.example// ", null, emailVerified: false);
        again.Outcome.Should().Be(OidcLinkOutcome.AlreadyLinkedToSelf);
        (await _db.SubjectOidcIdentities.CountAsync()).Should().Be(1);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AttachOidcIdentityAsync_WhenAlreadyLinkedToSameSubject_ReturnsIdempotent()
    {
        var subjectId = await SeedSubjectAsync();
        var providerId = await SeedProviderAsync();
        var existingId = await SeedIdentityAsync(subjectId, providerId, "ext-sub-1", email: "old@x");

        var (outcome, identityId) = await _service.AttachOidcIdentityAsync(
            subjectId, providerId, "ext-sub-1", "https://issuer.example", "new@x", emailVerified: false);

        outcome.Should().Be(OidcLinkOutcome.AlreadyLinkedToSelf);
        identityId.Should().Be(existingId);

        var row = await _db.SubjectOidcIdentities.AsNoTracking().SingleAsync(x => x.Id == existingId);
        row.LastUsedAt.Should().NotBeNull();
        row.Email.Should().Be("new@x");

        (await _db.AuthAuditLog.CountAsync()).Should().Be(0, "the link was there already");
        var count = await _db.SubjectOidcIdentities.CountAsync();
        count.Should().Be(1);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AttachOidcIdentityAsync_WhenLinkedToDifferentSubject_ReturnsAlreadyLinkedToOther()
    {
        var subjectA = await SeedSubjectAsync("alice");
        var subjectB = await SeedSubjectAsync("bob");
        var providerId = await SeedProviderAsync();
        await SeedIdentityAsync(subjectA, providerId, "ext-sub-1");

        var (outcome, identityId) = await _service.AttachOidcIdentityAsync(
            subjectB, providerId, "ext-sub-1", "https://issuer.example", "x@y", emailVerified: false);

        outcome.Should().Be(OidcLinkOutcome.AlreadyLinkedToOther);
        identityId.Should().BeNull();

        var rows = await _db.SubjectOidcIdentities.AsNoTracking().ToListAsync();
        rows.Should().HaveCount(1);
        rows[0].SubjectId.Should().Be(subjectA);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AttachOidcIdentityAsync_RecordsTheLinkOnTheTenantAndWithTheMethodItIsGiven()
    {
        var subjectId = await SeedSubjectAsync();
        var providerId = await SeedProviderAsync();
        var tenantId = Guid.CreateVersion7();

        var (_, identityId) = await _service.AttachOidcIdentityAsync(
            subjectId, providerId, "ext-sub-1", "https://issuer.example", null, emailVerified: false,
            audit: new OidcLinkAudit(tenantId, OidcIdentityAuditMethod.Recovery));

        ShouldRecordTheLink(await _db.AuthAuditLog.AsNoTracking().SingleAsync(), subjectId, tenantId, identityId, providerId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TakeUnclaimedOidcIdentityAsync_RecordsTheLinkOnTheTenantAndWithTheMethodItIsGiven()
    {
        // The take opens a serializable transaction, which the InMemory provider has not.
        using var sqlite = TestDbContextFactory.CreateSqliteWithTenant(Guid.CreateVersion7());
        var (holder, taker, providerId, tenantId) =
            (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await using (var seed = sqlite.CreateContext())
        {
            seed.Subjects.Add(new SubjectEntity { Id = holder, Name = "Holder", IsActive = true });
            seed.Subjects.Add(new SubjectEntity { Id = taker, Name = "Taker", IsActive = true });
            seed.OidcProviders.Add(new OidcProviderEntity
            {
                Id = providerId,
                Name = "Keycloak",
                IssuerUrl = "https://issuer.example",
                ClientId = "nocturne",
                IsEnabled = true,
            });
            seed.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
            {
                Id = Guid.CreateVersion7(),
                SubjectId = holder,
                ProviderId = providerId,
                OidcSubjectId = "ext-sub-1",
                Issuer = "https://issuer.example",
                LinkedAt = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        await using var context = sqlite.CreateContext();
        var service = new SubjectService(
            new SubjectRepository(context.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            _audit.Object,
            Mock.Of<IRecoveryCodeService>(),
            new NoProviderGrants(),
            NullLogger<SubjectService>.Instance,
            _time, Mock.Of<IEmailConfirmedNotifier>());

        var takenId = await service.TakeUnclaimedOidcIdentityAsync(
            taker, "ext-sub-1", "https://issuer.example", null, emailVerified: false,
            new OidcLinkAudit(tenantId, OidcIdentityAuditMethod.Recovery));

        takenId.Should().NotBeNull();
        await using var db = sqlite.CreateContext();
        ShouldRecordTheLink(
            await db.AuthAuditLog.AsNoTracking().SingleAsync(a => a.EventType == AuthAuditEventType.OidcIdentityLinked), taker, tenantId, takenId, providerId);
    }

    private static void ShouldRecordTheLink(
        AuthAuditLogEntity row, Guid subjectId, Guid tenantId, Guid? identityId, Guid providerId)
    {
        row.EventType.Should().Be(AuthAuditEventType.OidcIdentityLinked);
        row.TargetSubjectId.Should().Be(subjectId);
        row.TenantId.Should().Be(tenantId);
        row.DetailsJson.Should().Be(
            $$"""{"identityId":"{{identityId}}","providerId":"{{providerId}}","method":"recovery"}""");
    }

    // -- AttachSetupOwnerOidcIdentityAsync ---------------------------------------

    private async Task<Guid> SeedTenantRecordingAsync(Guid? setupOwner)
    {
        var id = Guid.CreateVersion7();
        _db.Tenants.Add(new TenantEntity
        {
            Id = id, Slug = $"t-{id:N}"[..12], DisplayName = "Tenant", SetupOwnerSubjectId = setupOwner,
        });
        await _db.SaveChangesAsync();
        return id;
    }

    private Task<Guid?> SetupOwnerRecordAsync(Guid tenantId) =>
        _db.Tenants.AsNoTracking().Where(t => t.Id == tenantId).Select(t => t.SetupOwnerSubjectId).SingleAsync();

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AttachSetupOwnerOidcIdentityAsync_ForTheRecordedSubject_LinksItAndEndsTheRecord()
    {
        var subjectId = await SeedSubjectAsync();
        var providerId = await SeedProviderAsync();
        var tenantId = await SeedTenantRecordingAsync(subjectId);

        var outcome = await _service.AttachSetupOwnerOidcIdentityAsync(
            tenantId, subjectId, providerId, "ext-sub-1", "https://issuer.example", "a@b.com", emailVerified: false);

        outcome.Should().Be(OidcLinkOutcome.Created);
        (await _db.SubjectOidcIdentities.AsNoTracking().SingleAsync()).SubjectId.Should().Be(subjectId);
        (await SetupOwnerRecordAsync(tenantId)).Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AttachSetupOwnerOidcIdentityAsync_WithAVerifiedEmail_ConfirmsItOnTheSubject()
    {
        var subjectId = Guid.CreateVersion7();
        var tenantId = Guid.CreateVersion7();
        var subjects = new Mock<ISubjectRepository>();
        subjects.Setup(s => s.AddSetupOwnerOidcIdentityAsync(tenantId, It.IsAny<NewSubjectOidcIdentity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.CreateVersion7());
        var service = new SubjectService(
            subjects.Object, _audit.Object, Mock.Of<IRecoveryCodeService>(), Mock.Of<IOidcProviderGrantService>(), NullLogger<SubjectService>.Instance,
            _time, Mock.Of<IEmailConfirmedNotifier>());

        var outcome = await service.AttachSetupOwnerOidcIdentityAsync(
            tenantId, subjectId, Guid.CreateVersion7(), "ext-sub-1", "https://issuer.example", "owner@example.test", emailVerified: true);

        outcome.Should().Be(OidcLinkOutcome.Created);
        subjects.Verify(s => s.SetConfirmedEmailAsync(
            subjectId, "owner@example.test", It.IsAny<DateTime>(), EmailReplacement.None, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AttachSetupOwnerOidcIdentityAsync_WhenTheRecordNamesAnotherSubject_LinksNothing()
    {
        var subjectId = await SeedSubjectAsync("alice");
        var recorded = await SeedSubjectAsync("bob");
        var providerId = await SeedProviderAsync();
        var tenantId = await SeedTenantRecordingAsync(recorded);

        var outcome = await _service.AttachSetupOwnerOidcIdentityAsync(
            tenantId, subjectId, providerId, "ext-sub-1", "https://issuer.example", "a@b.com", emailVerified: false);

        outcome.Should().BeNull();
        (await _db.SubjectOidcIdentities.CountAsync()).Should().Be(0);
        (await SetupOwnerRecordAsync(tenantId)).Should().Be(recorded);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AttachSetupOwnerOidcIdentityAsync_WhenTheSetupIsAlreadyClaimed_LinksNothing()
    {
        var subjectId = await SeedSubjectAsync();
        var providerId = await SeedProviderAsync();
        var tenantId = await SeedTenantRecordingAsync(setupOwner: null);

        var outcome = await _service.AttachSetupOwnerOidcIdentityAsync(
            tenantId, subjectId, providerId, "ext-sub-1", "https://issuer.example", "a@b.com", emailVerified: false);

        outcome.Should().BeNull();
        (await _db.SubjectOidcIdentities.CountAsync()).Should().Be(0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AttachSetupOwnerOidcIdentityAsync_WhenAnotherSubjectHoldsTheIdentity_AnswersSoAndKeepsTheRecord()
    {
        var subjectId = await SeedSubjectAsync("alice");
        var holder = await SeedSubjectAsync("bob");
        var providerId = await SeedProviderAsync();
        await SeedIdentityAsync(holder, providerId, "ext-sub-1");
        var tenantId = await SeedTenantRecordingAsync(subjectId);

        var outcome = await _service.AttachSetupOwnerOidcIdentityAsync(
            tenantId, subjectId, providerId, "ext-sub-1", "https://issuer.example", "a@b.com", emailVerified: false);

        outcome.Should().Be(OidcLinkOutcome.AlreadyLinkedToOther);
        (await _db.SubjectOidcIdentities.AsNoTracking().SingleAsync()).SubjectId.Should().Be(holder);
        (await SetupOwnerRecordAsync(tenantId)).Should().Be(subjectId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AttachSetupOwnerOidcIdentityAsync_WhenTheSubjectAlreadyHoldsTheIdentity_AnswersTheSetupClaimed()
    {
        var subjectId = await SeedSubjectAsync();
        var providerId = await SeedProviderAsync();
        await SeedIdentityAsync(subjectId, providerId, "ext-sub-1");
        var tenantId = await SeedTenantRecordingAsync(subjectId);

        var outcome = await _service.AttachSetupOwnerOidcIdentityAsync(
            tenantId, subjectId, providerId, "ext-sub-1", "https://issuer.example", "a@b.com", emailVerified: false);

        outcome.Should().BeNull();
        (await _db.SubjectOidcIdentities.CountAsync()).Should().Be(1);
        (await SetupOwnerRecordAsync(tenantId)).Should().Be(subjectId);
    }

    // -- CountPrimaryAuthFactorsAsync --------------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CountPrimaryAuthFactorsAsync_ReturnsSumOfPasskeysAndOidcIdentities()
    {
        var subjectId = await SeedSubjectAsync();
        var providerId = await SeedProviderAsync();

        for (var i = 0; i < 2; i++)
        {
            _db.PasskeyCredentials.Add(new PasskeyCredentialEntity
            {
                Id = Guid.CreateVersion7(),
                SubjectId = subjectId,
                CredentialId = new byte[] { (byte)i, 1, 2, 3 },
                PublicKey = new byte[] { 4, 5, 6 },
                SignCount = 0,
                Label = $"pk{i}",
                CreatedAt = DateTime.UtcNow,
            });
        }
        await _db.SaveChangesAsync();

        await SeedIdentityAsync(subjectId, providerId, "e1");
        await SeedIdentityAsync(subjectId, providerId, "e2");
        await SeedIdentityAsync(subjectId, providerId, "e3");

        var count = await _service.CountPrimaryAuthFactorsAsync(subjectId);
        count.Should().Be(5);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CountPrimaryAuthFactorsAsync_ExcludesIdentitiesOnDisabledProviders()
    {
        var subjectId = await SeedSubjectAsync();
        var enabledProvider = await SeedProviderAsync("Enabled");
        var disabledProvider = await SeedProviderAsync("Disabled", isEnabled: false);
        await SeedIdentityAsync(subjectId, enabledProvider, "e1");
        await SeedIdentityAsync(subjectId, disabledProvider, "d1");

        var count = await _service.CountPrimaryAuthFactorsAsync(subjectId);
        count.Should().Be(1);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CountPrimaryAuthFactorsAsync_DoesNotCountTotps()
    {
        var subjectId = await SeedSubjectAsync();
        _db.TotpCredentials.Add(new TotpCredentialEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = subjectId,
            SecretKey = new byte[] { 1, 2, 3 },
            Label = "authenticator",
            CreatedAt = DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();

        var count = await _service.CountPrimaryAuthFactorsAsync(subjectId);
        count.Should().Be(0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CountPrimaryAuthFactorsAsync_ReturnsZeroWhenNoFactors()
    {
        var subjectId = await SeedSubjectAsync();
        var count = await _service.CountPrimaryAuthFactorsAsync(subjectId);
        count.Should().Be(0);
    }

    // -- GetLinkedOidcIdentitiesAsync --------------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetLinkedOidcIdentitiesAsync_ReturnsOnlyCallerIdentities()
    {
        var a = await SeedSubjectAsync("a");
        var b = await SeedSubjectAsync("b");
        var providerId = await SeedProviderAsync();
        await SeedIdentityAsync(a, providerId, "a-1");
        await SeedIdentityAsync(a, providerId, "a-2");
        await SeedIdentityAsync(b, providerId, "b-1");

        var result = await _service.GetLinkedOidcIdentitiesAsync(a);

        result.Should().HaveCount(2);
        result.Select(i => i.OidcSubjectId).Should().BeEquivalentTo(new[] { "a-1", "a-2" });
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetLinkedOidcIdentitiesAsync_IncludesProviderNameFromNavigation()
    {
        var subjectId = await SeedSubjectAsync();
        var providerId = await SeedProviderAsync("MyIdP");
        await SeedIdentityAsync(subjectId, providerId, "ext-1");

        var result = await _service.GetLinkedOidcIdentitiesAsync(subjectId);

        result.Should().HaveCount(1);
        result[0].ProviderName.Should().Be("MyIdP");
    }

    // -- FindOrCreateFromOidcAsync -----------------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FindOrCreateFromOidcAsync_OnCreate_InsertsSubjectAndIdentityAtomically()
    {
        var providerId = await SeedProviderAsync();

        var subject = await _service.FindOrCreateFromOidcAsync(
            providerId, "new-ext", "https://issuer.example", "new@x", emailVerified: true, "New User");

        subject.Should().NotBeNull();
        var sRow = await _db.Subjects.AsNoTracking().SingleAsync(s => s.Id == subject.Id);
        sRow.Email.Should().Be("new@x");
        sRow.Name.Should().Be("New User");

        var iRow = await _db.SubjectOidcIdentities.AsNoTracking().SingleAsync();
        iRow.SubjectId.Should().Be(subject.Id);
        iRow.OidcSubjectId.Should().Be("new-ext");
        (await _db.SubjectRoles.AsNoTracking().AnyAsync(r => r.SubjectId == subject.Id)).Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FindOrCreateFromOidcAsync_OnFind_ReturnsExistingSubjectAndUpdatesLastUsedAt()
    {
        var subjectId = await SeedSubjectAsync("alice");
        var providerId = await SeedProviderAsync();
        var identityId = await SeedIdentityAsync(subjectId, providerId, "ext-1");

        var subject = await _service.FindOrCreateFromOidcAsync(
            providerId, "ext-1", "https://issuer.example");

        subject.Id.Should().Be(subjectId);

        var row = await _db.SubjectOidcIdentities.AsNoTracking().SingleAsync(x => x.Id == identityId);
        row.LastUsedAt.Should().NotBeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FindOrCreateFromOidcAsync_OnFind_KeepsTheSubjectEmailWhenTheProviderEmailIsUnverified()
    {
        var subjectId = await SeedSubjectAsync("alice");
        var providerId = await SeedProviderAsync();
        await SeedIdentityAsync(subjectId, providerId, "ext-1");
        var before = (await _db.Subjects.AsNoTracking().SingleAsync(s => s.Id == subjectId)).Email;

        await _service.FindOrCreateFromOidcAsync(
            providerId, "ext-1", "https://issuer.example", "someone-else@e", emailVerified: false);

        var sRow = await _db.Subjects.AsNoTracking().SingleAsync(s => s.Id == subjectId);
        sRow.Email.Should().Be(before);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FindOrCreateFromOidcAsync_OnCreate_RecordsAnUnverifiedEmailOnlyOnTheIdentity()
    {
        var providerId = await SeedProviderAsync();

        var subject = await _service.FindOrCreateFromOidcAsync(
            providerId, "new-ext", "https://issuer.example", "unverified@x", emailVerified: false, "New User");

        var sRow = await _db.Subjects.AsNoTracking().SingleAsync(s => s.Id == subject.Id);
        sRow.Email.Should().BeNull();
        var iRow = await _db.SubjectOidcIdentities.AsNoTracking().SingleAsync();
        iRow.Email.Should().Be("unverified@x");
    }

    // -- UpdateOidcIdentityLastUsedAsync -----------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateOidcIdentityLastUsedAsync_WhenExists_UpdatesTimestamp()
    {
        var subjectId = await SeedSubjectAsync();
        var providerId = await SeedProviderAsync();
        var identityId = await SeedIdentityAsync(subjectId, providerId, "ext-1");

        await _service.UpdateOidcIdentityLastUsedAsync(identityId);

        var row = await _db.SubjectOidcIdentities.AsNoTracking().SingleAsync(x => x.Id == identityId);
        row.LastUsedAt.Should().NotBeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateOidcIdentityLastUsedAsync_WhenNotExists_NoOp_DoesNotThrow()
    {
        var act = async () => await _service.UpdateOidcIdentityLastUsedAsync(Guid.NewGuid());
        await act.Should().NotThrowAsync();
    }
}
