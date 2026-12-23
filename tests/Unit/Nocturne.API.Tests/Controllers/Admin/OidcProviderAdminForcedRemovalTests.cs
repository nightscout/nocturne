using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Controllers.V4.TenantAdmin;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.API.Services.Relay;
using Moq;

namespace Nocturne.API.Tests.Controllers.Admin;

/// <summary>
/// A forced removal of the only provider a tenant's owner signs in with strands the owner into
/// recovery mode and never sends the tenant back to first-run setup, which would let an anonymous
/// visitor make themselves its owner.
/// </summary>
[Trait("Category", "Unit")]
public sealed class OidcProviderAdminForcedRemovalTests : IDisposable
{
    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqlite();
    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly Guid _owner = Guid.CreateVersion7();
    private readonly Guid _provider = Guid.CreateVersion7();
    private readonly TenantMembershipRepository _members;
    private readonly InstanceSetupState _setupState;
    private readonly OidcProviderAdminController _controller;

    public OidcProviderAdminForcedRemovalTests()
    {
        var contexts = _db.ContextFactory.AsNocturneFactory();
        var subjects = new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System);
        _members = new TenantMembershipRepository(contexts, AccountLinkRoutes.Off);
        _setupState = new InstanceSetupState(new TenantRepository(contexts), subjects);
        var providers = new OidcProviderService(
            new OidcProviderRepository(contexts),
            Mock.Of<IHttpClientFactory>(),
            NullLogger<OidcProviderService>.Instance,
            new EphemeralDataProtectionProvider(),
            Options.Create(new OidcOptions()),
            new ConfiguredOidcProviderIds(), Mock.Of<IRelaySignIn>());
        _controller = new OidcProviderAdminController(providers, subjects, Mock.Of<IHttpClientFactory>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Nocturne.API.Controllers.V4.TenantAdmin.OidcProviderAdminController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    public void Dispose() => _db.Dispose();

    /// <summary>The sole tenant, whose only member is its owner, holding only an identity at the provider.</summary>
    private async Task SeedOwnerWhoSignsInOnlyThroughTheProviderAsync()
    {
        await using (var db = _db.CreateContext())
        {
            db.Tenants.Add(new TenantEntity { Id = _tenant, Slug = "only", DisplayName = "Only" });
            db.OidcProviders.Add(new OidcProviderEntity
            {
                Id = _provider,
                Name = "Keycloak",
                IssuerUrl = "https://idp.example",
                ClientId = "c",
                IsEnabled = true,
            });
            db.Subjects.Add(new SubjectEntity { Id = _owner, Name = "Owner", IsActive = true });
            db.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
            {
                Id = Guid.CreateVersion7(),
                SubjectId = _owner,
                ProviderId = _provider,
                Issuer = "https://idp.example",
                OidcSubjectId = "ext-owner",
                LinkedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        await _members.SeedRolesAsync(_tenant, CancellationToken.None);
        var ownerRole = (await _members.FindRoleIdBySlugAsync(_tenant, RoleSeeds.Owner, CancellationToken.None))!.Value;
        (await _members.AddMemberAsync(
            new NewTenantMember(_tenant, _owner, [ownerRole]) { How = MembershipJoinHow.Direct, By = null },
            CancellationToken.None)).Should().BeTrue();
        (await GateAsync()).Should().Be(new SetupGate(HasCredentials: true, RecoveryMode: false));
    }

    private Task<SetupGate?> GateAsync() => _members.ReadSetupGateAsync(_tenant, DateTime.UtcNow, CancellationToken.None);

    private async Task<bool> ProviderEnabledAsync()
    {
        await using var db = _db.CreateContext();
        return await db.OidcProviders.Where(p => p.Id == _provider).Select(p => p.IsEnabled).SingleAsync();
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("update")]
    public async Task A_forced_disable_puts_the_site_in_recovery_mode_and_keeps_setup_closed(string route)
    {
        await SeedOwnerWhoSignsInOnlyThroughTheProviderAsync();

        var result = route == "disable"
            ? await _controller.Disable(_provider, force: true)
            : await _controller.Update(
                _provider, new UpdateOidcProviderRequest("Keycloak", "https://idp.example", "c", IsEnabled: false), force: true);

        result.Should().Match<IActionResult>(r => r is NoContentResult || r is OkObjectResult);
        (await ProviderEnabledAsync()).Should().BeFalse();
        (await GateAsync()).Should().Be(new SetupGate(HasCredentials: true, RecoveryMode: true));
        (await _setupState.TenantHasCredentialedMemberAsync(_tenant)).Should().BeTrue();
        (await _setupState.IsSetupCompleteAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task A_forced_delete_of_a_provider_an_identity_points_at_fails_and_leaves_both_in_place()
    {
        await SeedOwnerWhoSignsInOnlyThroughTheProviderAsync();

        var delete = () => _controller.Delete(_provider, force: true);

        await delete.Should().ThrowAsync<DbUpdateException>("the identity's foreign key restricts the provider's delete");
        (await ProviderEnabledAsync()).Should().BeTrue();
        (await GateAsync()).Should().Be(new SetupGate(HasCredentials: true, RecoveryMode: false));
        (await _setupState.TenantHasCredentialedMemberAsync(_tenant)).Should().BeTrue();
    }
}
