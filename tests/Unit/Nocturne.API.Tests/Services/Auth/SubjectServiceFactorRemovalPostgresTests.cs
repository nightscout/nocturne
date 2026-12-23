using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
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
/// Runs <see cref="SubjectService.TryRemovePasskeyCredentialAsync"/> and
/// <see cref="SubjectService.TryRemoveOidcIdentityAsync"/> on PostgreSQL with retry on failure
/// enabled, as the runtime context is configured. The retrying strategy rejects a
/// user-initiated transaction that is not wrapped in it, which the InMemory provider cannot show.
/// </summary>
[Trait("Category", "Integration")]
public class SubjectServiceFactorRemovalPostgresTests(SubjectServiceFactorRemovalPostgresTests.Database database)
    : IClassFixture<SubjectServiceFactorRemovalPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("subject_factor_removal")
    {
        // Subjects, passkeys and OIDC identities are not tenant-scoped, so the migrator role
        // reaches them without a tenant pinned.
        public NocturneDbContext CreateContext(params IInterceptor[] interceptors) =>
            new(new DbContextOptionsBuilder<NocturneDbContext>()
                .UseNpgsql(MigratorConnectionString, npgsql => npgsql.EnableRetryOnFailure(
                    maxRetryCount: 5,
                    maxRetryDelay: TimeSpan.FromSeconds(1),
                    errorCodesToAdd: null))
                .AddInterceptors(interceptors)
                .Options);
    }

    private static SubjectService CreateService(NocturneDbContext db, IOidcProviderGrantService? grants = null) =>
        new(new SubjectRepository(db.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System), Mock.Of<IAuthAuditService>(), Mock.Of<IRecoveryCodeService>(),
            grants ?? new NoProviderGrants(), NullLogger<SubjectService>.Instance, TimeProvider.System, Mock.Of<IEmailConfirmedNotifier>());

    private static Mock<IOidcProviderGrantService> GrantsHolding(Guid subjectId, Guid identityId, HeldProviderGrant grant)
    {
        var grants = new Mock<IOidcProviderGrantService>();
        grants.Setup(g => g.CaptureAsync(subjectId, identityId, It.IsAny<CancellationToken>())).ReturnsAsync([grant]);
        return grants;
    }

    private async Task<Guid> SeedSubjectAsync()
    {
        await using var db = database.CreateContext();
        var subjectId = Guid.CreateVersion7();
        db.Subjects.Add(new SubjectEntity
        {
            Id = subjectId,
            Name = $"subject-{subjectId:N}",
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return subjectId;
    }

    private async Task<Guid> AddPasskeyAsync(Guid subjectId)
    {
        await using var db = database.CreateContext();
        var passkeyId = Guid.CreateVersion7();
        db.PasskeyCredentials.Add(new PasskeyCredentialEntity
        {
            Id = passkeyId,
            SubjectId = subjectId,
            CredentialId = passkeyId.ToByteArray(),
            PublicKey = [4, 5, 6],
            SignCount = 0,
            Label = "pk",
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return passkeyId;
    }

    private async Task<Guid> AddIdentityAsync(Guid subjectId, bool providerEnabled = true)
    {
        await using var db = database.CreateContext();
        var providerId = Guid.CreateVersion7();
        var issuer = $"https://{providerId:N}.issuer.example";
        db.OidcProviders.Add(new OidcProviderEntity
        {
            Id = providerId,
            Name = $"provider-{providerId:N}",
            IssuerUrl = issuer,
            ClientId = "nocturne",
            IsEnabled = providerEnabled,
        });
        var identityId = Guid.CreateVersion7();
        db.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
        {
            Id = identityId,
            SubjectId = subjectId,
            ProviderId = providerId,
            OidcSubjectId = $"ext-{identityId:N}",
            Issuer = issuer,
            LinkedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return identityId;
    }

    private async Task<int> CountFactorsAsync(Guid subjectId)
    {
        await using var db = database.CreateContext();
        return await db.PasskeyCredentials.CountAsync(p => p.SubjectId == subjectId)
            + await db.SubjectOidcIdentities.CountAsync(i => i.SubjectId == subjectId);
    }

    /// <summary>The rows that record a passkey, or another <paramref name="eventType"/>, removed from <paramref name="subjectId"/>.</summary>
    private async Task<List<AuthAuditLogEntity>> RemovalRowsAsync(
        Guid subjectId, string eventType = AuthAuditEventType.PasskeyRemoved)
    {
        await using var db = database.CreateContext();
        return await db.AuthAuditLog.AsNoTracking()
            .Where(a => a.TargetSubjectId == subjectId && a.EventType == eventType)
            .ToListAsync();
    }

    [Fact]
    public async Task RemovingAPasskey_WhenAnIdentityRemains_RemovesIt()
    {
        var subjectId = await SeedSubjectAsync();
        var passkeyId = await AddPasskeyAsync(subjectId);
        await AddIdentityAsync(subjectId);
        var tenantId = Guid.CreateVersion7();
        await using var db = database.CreateContext();

        var result = await CreateService(db).TryRemovePasskeyCredentialAsync(subjectId, passkeyId, tenantId);

        result.Should().Be(FactorRemovalResult.Removed);
        (await CountFactorsAsync(subjectId)).Should().Be(1);
        var row = (await RemovalRowsAsync(subjectId)).Should().ContainSingle().Subject;
        row.TenantId.Should().Be(tenantId);
        var details = JsonDocument.Parse(row.DetailsJson!).RootElement;
        details.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()).Should().BeEquivalentTo(
            new Dictionary<string, string?> { ["credential_kind"] = "passkey", ["credential"] = passkeyId.ToString() });
    }

    [Fact]
    public async Task RemovingAnIdentity_WhenAPasskeyRemains_RemovesIt()
    {
        var subjectId = await SeedSubjectAsync();
        await AddPasskeyAsync(subjectId);
        var identityId = await AddIdentityAsync(subjectId);
        var tenantId = Guid.CreateVersion7();
        await using var db = database.CreateContext();
        var service = CreateService(db);

        var result = await service.TryRemoveOidcIdentityAsync(subjectId, identityId, tenantId);
        var again = await service.TryRemoveOidcIdentityAsync(subjectId, identityId, tenantId);

        result.Should().Be(FactorRemovalResult.Removed);
        again.Should().Be(FactorRemovalResult.NotFound);
        (await CountFactorsAsync(subjectId)).Should().Be(1);
        var row = (await RemovalRowsAsync(subjectId, AuthAuditEventType.OidcIdentityUnlinked)).Should().ContainSingle().Subject;
        row.TenantId.Should().Be(tenantId);
        JsonDocument.Parse(row.DetailsJson!).RootElement.GetProperty("identityId").GetString().Should().Be(identityId.ToString());
    }

    [Fact]
    public async Task RemovingAnIdentity_WhoseAuditRowIsRefused_KeepsItAndItsGrant()
    {
        var subjectId = await SeedSubjectAsync();
        await AddPasskeyAsync(subjectId);
        var identityId = await AddIdentityAsync(subjectId);
        var grants = GrantsHolding(subjectId, identityId, new HeldProviderGrant(Guid.NewGuid(), "apple-refresh"));
        await using var db = database.CreateContext(new AuditRowRejector());

        var remove = () => CreateService(db, grants.Object).TryRemoveOidcIdentityAsync(subjectId, identityId);

        await remove.Should().ThrowAsync<DbUpdateException>();
        (await CountFactorsAsync(subjectId)).Should().Be(2);
        (await RemovalRowsAsync(subjectId, AuthAuditEventType.OidcIdentityUnlinked)).Should().BeEmpty();
        grants.Verify(g => g.RevokeAsync(
            It.IsAny<IReadOnlyCollection<HeldProviderGrant>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task LinkingAnIdentity_WhoseAuditRowIsRefused_LinksNothing()
    {
        var subjectId = await SeedSubjectAsync();
        var providerId = await ProviderOfAsync(await AddIdentityAsync(await SeedSubjectAsync()));
        await using var db = database.CreateContext(new AuditRowRejector());

        var link = () => CreateService(db).AttachOidcIdentityAsync(
            subjectId, providerId, $"ext-{subjectId:N}", "https://issuer.example", email: null, emailVerified: false);

        await link.Should().ThrowAsync<DbUpdateException>();
        (await CountFactorsAsync(subjectId)).Should().Be(0);
    }

    private async Task<Guid> ProviderOfAsync(Guid identityId)
    {
        await using var db = database.CreateContext();
        return await db.SubjectOidcIdentities.Where(i => i.Id == identityId).Select(i => i.ProviderId).SingleAsync();
    }

    [Fact]
    public async Task RemovingTheOnlyPasskey_IsRefused()
    {
        var subjectId = await SeedSubjectAsync();
        var passkeyId = await AddPasskeyAsync(subjectId);
        await using var db = database.CreateContext();

        var result = await CreateService(db).TryRemovePasskeyCredentialAsync(subjectId, passkeyId);

        result.Should().Be(FactorRemovalResult.LastPrimaryFactor);
        (await CountFactorsAsync(subjectId)).Should().Be(1);
        (await RemovalRowsAsync(subjectId)).Should().BeEmpty();
    }

    [Fact]
    public async Task RemovingTheOnlyIdentity_IsRefused()
    {
        var subjectId = await SeedSubjectAsync();
        var identityId = await AddIdentityAsync(subjectId);
        await using var db = database.CreateContext();

        var result = await CreateService(db).TryRemoveOidcIdentityAsync(subjectId, identityId);

        result.Should().Be(FactorRemovalResult.LastPrimaryFactor);
        (await CountFactorsAsync(subjectId)).Should().Be(1);
    }

    [Fact]
    public async Task RemovingAPasskey_WhenTheOnlyIdentityIsOnADisabledProvider_IsRefused()
    {
        var subjectId = await SeedSubjectAsync();
        var passkeyId = await AddPasskeyAsync(subjectId);
        await AddIdentityAsync(subjectId, providerEnabled: false);
        await using var db = database.CreateContext();

        var result = await CreateService(db).TryRemovePasskeyCredentialAsync(subjectId, passkeyId);

        result.Should().Be(FactorRemovalResult.LastPrimaryFactor);
        (await CountFactorsAsync(subjectId)).Should().Be(2);
    }

    [Fact]
    public async Task RemovingAnIdentity_WhenTheOtherIsOnADisabledProvider_IsRefused()
    {
        var subjectId = await SeedSubjectAsync();
        var identityId = await AddIdentityAsync(subjectId);
        await AddIdentityAsync(subjectId, providerEnabled: false);
        await using var db = database.CreateContext();

        var result = await CreateService(db).TryRemoveOidcIdentityAsync(subjectId, identityId);

        result.Should().Be(FactorRemovalResult.LastPrimaryFactor);
        (await CountFactorsAsync(subjectId)).Should().Be(2);
    }

    [Fact]
    public async Task RemovingAnotherSubjectsFactors_IsNotFound()
    {
        var owner = await SeedSubjectAsync();
        var passkeyId = await AddPasskeyAsync(owner);
        var identityId = await AddIdentityAsync(owner);
        var caller = await SeedSubjectAsync();
        await AddPasskeyAsync(caller);
        await AddIdentityAsync(caller);
        await using var db = database.CreateContext();
        var service = CreateService(db);

        (await service.TryRemovePasskeyCredentialAsync(caller, passkeyId)).Should().Be(FactorRemovalResult.NotFound);
        (await service.TryRemoveOidcIdentityAsync(caller, identityId)).Should().Be(FactorRemovalResult.NotFound);
        (await CountFactorsAsync(owner)).Should().Be(2);
        (await CountFactorsAsync(caller)).Should().Be(2);
    }

    [Fact]
    public async Task RemovingBothFactorsAtOnce_LeavesOne()
    {
        var subjectId = await SeedSubjectAsync();
        var passkeyId = await AddPasskeyAsync(subjectId);
        var identityId = await AddIdentityAsync(subjectId);
        await using var passkeyDb = database.CreateContext();
        await using var identityDb = database.CreateContext();

        var results = await Task.WhenAll(
            Task.Run(() => CreateService(passkeyDb).TryRemovePasskeyCredentialAsync(subjectId, passkeyId)),
            Task.Run(() => CreateService(identityDb).TryRemoveOidcIdentityAsync(subjectId, identityId)));

        results.Should().BeEquivalentTo([FactorRemovalResult.Removed, FactorRemovalResult.LastPrimaryFactor]);
        (await CountFactorsAsync(subjectId)).Should().Be(1);
    }

    [Fact]
    public async Task RemovingAnIdentity_RevokesTheGrantItsProviderHolds()
    {
        var subjectId = await SeedSubjectAsync();
        await AddPasskeyAsync(subjectId);
        var identityId = await AddIdentityAsync(subjectId);
        var grant = new HeldProviderGrant(Guid.NewGuid(), "apple-refresh");
        var grants = GrantsHolding(subjectId, identityId, grant);
        await using var db = database.CreateContext();

        await CreateService(db, grants.Object).TryRemoveOidcIdentityAsync(subjectId, identityId);

        grants.Verify(g => g.RevokeAsync(
            It.Is<IReadOnlyCollection<HeldProviderGrant>>(c => c.Single() == grant), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task RefusingToRemoveAnIdentity_LeavesItsGrantAlone()
    {
        var subjectId = await SeedSubjectAsync();
        var identityId = await AddIdentityAsync(subjectId);
        var grants = GrantsHolding(subjectId, identityId, new HeldProviderGrant(Guid.NewGuid(), "apple-refresh"));
        await using var db = database.CreateContext();

        await CreateService(db, grants.Object).TryRemoveOidcIdentityAsync(subjectId, identityId);

        grants.Verify(g => g.RevokeAsync(
            It.IsAny<IReadOnlyCollection<HeldProviderGrant>>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
