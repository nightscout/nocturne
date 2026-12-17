using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// A tenant is stored under the slug <see cref="TenantService.ValidateSlugAsync(string, CancellationToken)"/>
/// judged, whatever padding or case the caller sent.
/// </summary>
[Trait("Category", "Unit")]
public sealed class TenantSlugNormalizationTests : IDisposable
{
    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqlite();

    public void Dispose() => _db.Dispose();

    private TenantRepository Tenants() => new(_db.ContextFactory.AsNocturneFactory());

    private TenantService Service()
    {
        var contexts = _db.ContextFactory.AsNocturneFactory();
        var revocation = new GrantRevocationService(
            new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())), new MemoryCache(new MemoryCacheOptions()));
        return new TenantService(
            contexts,
            Tenants(),
            new TenantMembershipRepository(contexts, AccountLinkRoutes.Off),
            new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System),
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new OperatorConfiguration()),
            Mock.Of<IHttpClientFactory>(),
            new TenantRoleService(
                new TenantMembershipRepository(contexts, AccountLinkRoutes.Off), TimeProvider.System,
                Mock.Of<IMemberInviteRepository>(), new TeamRepository(contexts), contexts, revocation),
            revocation,
            TimeProvider.System,
            NullLogger<TenantService>.Instance, AccountLinkRoutes.Off, InertTeamStaff.Announcer(), new ConfiguredOidcProviderIds());
    }

    private async Task<Guid> SeedSubjectAsync()
    {
        await using var db = _db.CreateContext();
        var subject = new SubjectEntity
        {
            Id = Guid.CreateVersion7(),
            Name = "creator",
            IsActive = true,
            ApprovalStatus = "Approved",
        };
        db.Subjects.Add(subject);
        await db.SaveChangesAsync();
        return subject.Id;
    }

    private static ProvisionCredentialData Passkey() => new(
        CredentialId: Convert.ToBase64String([1, 2, 3]),
        PublicKey: Convert.ToBase64String([4, 5, 6]),
        SignCount: 0,
        Transports: [],
        AaGuid: null,
        SubjectId: Guid.CreateVersion7());

    [Theory]
    [InlineData(" sam")]
    [InlineData("Sam ")]
    public async Task CreateAsync_StoresThePaddedSlugAsValidated(string given)
    {
        (await Service().ValidateSlugAsync(given)).IsValid.Should().BeTrue();

        var created = await Service().CreateAsync(given, "Sam", await SeedSubjectAsync());

        created.Slug.Should().Be("sam");
        (await Tenants().FindBySlugAsync("sam", CancellationToken.None))!.Id.Should().Be(created.Id);
    }

    [Theory]
    [InlineData(" sam")]
    [InlineData("Sam ")]
    public async Task CreateWithOwnerAsync_StoresThePaddedSlugAsValidated(string given)
    {
        var created = await Service().CreateWithOwnerAsync(given, "Sam", await SeedSubjectAsync());

        created.Slug.Should().Be("sam");
        (await Tenants().FindBySlugAsync("sam", CancellationToken.None))!.Id.Should().Be(created.Id);
    }

    [Theory]
    [InlineData(" sam")]
    [InlineData("Sam ")]
    public async Task ProvisionWithOwnerAsync_StoresAndReturnsThePaddedSlugAsValidated(string given)
    {
        var result = await Service().ProvisionWithOwnerAsync(
            given, "Sam", "sam-owner", "owner@example.test", Passkey(), oidcIdentity: null);

        result.Slug.Should().Be("sam");
        (await Tenants().FindBySlugAsync("sam", CancellationToken.None))!.Id.Should().Be(result.TenantId);
    }

    [Fact]
    public async Task ASlugTakenWithPaddingIsTakenUnpadded()
    {
        var owner = await SeedSubjectAsync();
        await Service().CreateAsync(" sam", "Sam", owner);

        var validation = await Service().ValidateSlugAsync("sam");
        validation.IsValid.Should().BeFalse();
        validation.Message.Should().Be("This name is already taken");

        var second = () => Service().CreateWithOwnerAsync("sam", "Sam again", owner);
        await second.Should().ThrowAsync<DbUpdateException>();
        await using var db = _db.CreateContext();
        (await db.Tenants.CountAsync(t => t.DisplayName == "Sam again")).Should().Be(0);
    }
}
