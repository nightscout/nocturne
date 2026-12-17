using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// The provider row a provisioned owner's OIDC identity links to, on PostgreSQL under the runtime
/// role, beside the configured-provider sync of the same or another process.
/// </summary>
[Trait("Category", "Integration")]
public class TenantServiceProvisionOidcProviderPostgresTests(TenantServiceProvisionOidcProviderPostgresTests.Database database)
    : IClassFixture<TenantServiceProvisionOidcProviderPostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    public sealed class Database() : MigratedDatabase("provision_oidc_provider");

    private static string NewIssuer() => $"https://provision-{Guid.NewGuid():N}.example";

    private NocturneDbContext Context() => TestContexts.Context(database.AppConnectionString);

    private SuppliedContextFactory Contexts() => new(Context);

    private TenantService Provisioner(ConfiguredOidcProviderIds configured) => new(
        Contexts(),
        new TenantRepository(Contexts()),
        new TenantMembershipRepository(Contexts(), AccountLinkRoutes.Off),
        new SubjectRepository(Contexts(), AccountLinkRoutes.Off, time: TimeProvider.System),
        new MemoryCache(new MemoryCacheOptions()),
        Options.Create(new OperatorConfiguration()),
        Mock.Of<IHttpClientFactory>(),
        Mock.Of<ITenantRoleService>(),
        new GrantRevocationService(
            new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())), new MemoryCache(new MemoryCacheOptions())),
        TimeProvider.System,
        NullLogger<TenantService>.Instance,
        AccountLinkRoutes.Off,
        InertTeamStaff.Announcer(),
        configured);

    private Task<ProvisionResult> ProvisionAsync(ConfiguredOidcProviderIds configured, string issuer)
    {
        var name = $"p{Guid.NewGuid():N}"[..20];
        return Provisioner(configured).ProvisionWithOwnerAsync(
            name, "Provisioned", name, $"{name}@example.com", credential: null,
            new ProvisionOidcIdentityData("Keycloak", $"sub-{name}", issuer, $"{name}@example.com", SubjectId: null));
    }

    /// <summary>The startup sync of a process configured with the provider at <paramref name="issuer"/>.</summary>
    private async Task SyncAsync(string issuer, ConfiguredOidcProviderIds ids)
    {
        var options = Options.Create(new OidcOptions
        {
            Providers = [new OidcProviderConfig { Name = "Keycloak", IssuerUrl = issuer, ClientId = "nocturne" }],
        });
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(options)
            .AddSingleton<IOidcProviderRepository>(new OidcProviderRepository(Contexts()))
            .AddSingleton(ids)
            .BuildServiceProvider();
        await OidcProviderService.SyncConfigProvidersAsync(services);
    }

    private async Task<Guid> LinkedProviderAsync(Guid subjectId)
    {
        await using var db = Context();
        return await db.SubjectOidcIdentities.AsNoTracking()
            .Where(i => i.SubjectId == subjectId).Select(i => i.ProviderId).SingleAsync();
    }

    /// <summary>
    /// What this pins is that the provision queues on the sync's lock: the end state alone is also
    /// reached by a provision that commits its row before the held sync reads.
    /// </summary>
    [Fact]
    public async Task A_provision_and_a_first_sync_of_another_process_for_the_same_issuer_at_once_both_succeed_with_one_row()
    {
        var issuer = NewIssuer();
        var synced = new ConfiguredOidcProviderIds();
        Task sync;
        Task<ProvisionResult> provision;
        {
            await using var holder = Context();
            await using var transaction = await holder.Database.BeginTransactionAsync();
            await holder.LockOidcConfigSyncAsync(Ct);

            sync = Task.Run(() => SyncAsync(issuer, synced));
            provision = Task.Run(() => ProvisionAsync(new ConfiguredOidcProviderIds(), issuer));
            await WaitForWaitersOnTheSyncLockAsync(holder, 2, sync, provision);
            await transaction.CommitAsync();
        }

        await sync;
        var provisioned = await provision;

        var id = OidcProviderService.CreateDeterministicGuid(issuer);
        await using var db = Context();
        (await db.OidcProviders.AsNoTracking().Where(p => p.IssuerUrl == issuer).Select(p => p.Id).ToListAsync())
            .Should().Equal(id);
        synced.TryGet(issuer, out var served).Should().BeTrue();
        served.Should().Be(id);
        (await LinkedProviderAsync(provisioned.SubjectId)).Should().Be(id);
    }

    /// <exception cref="TimeoutException">The waiters did not queue and none of <paramref name="running"/> failed.</exception>
    private static async Task WaitForWaitersOnTheSyncLockAsync(NocturneDbContext db, int expected, params Task[] running)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var waiting = await db.Database
                .SqlQuery<long>(
                    $"""
                     SELECT count(*) AS "Value" FROM pg_locks
                     WHERE locktype = 'advisory' AND classid = {OidcConfigSyncLock.Class} AND NOT granted
                       AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                     """)
                .SingleAsync();
            if (waiting >= expected)
                return;
            if (running.FirstOrDefault(task => task.IsFaulted) is { } failed)
                await failed;
            await Task.Delay(50);
        }

        throw new TimeoutException("The provision and the sync did not both queue on the config sync lock.");
    }

    [Fact]
    public async Task With_the_served_row_kept_on_its_old_issuer_and_another_row_holding_the_configured_one_the_owner_links_to_the_served_row()
    {
        var issuer = NewIssuer();
        var oldIssuer = NewIssuer();
        var keptId = OidcProviderService.CreateDeterministicGuid(issuer);
        var providers = new OidcProviderRepository(Contexts());
        await providers.CreateAsync(new NewOidcProvider("Kept", "oidc", oldIssuer, "nocturne", Id: keptId), Ct);
        var holderId = await providers.CreateAsync(new NewOidcProvider("Holder", "oidc", issuer, "nocturne"), Ct);
        var configured = new ConfiguredOidcProviderIds();
        await SyncAsync(issuer, configured);
        (await providers.GetAsync(keptId, Ct))!.IssuerUrl.Should().Be(oldIssuer, "the sync skips the move the holder blocks");
        (await providers.GetAsync(holderId, Ct))!.Should().Match<OidcProviderRecord>(p => p.IssuerUrl == issuer && !p.IsEnabled);

        var provisioned = await ProvisionAsync(configured, issuer + "/");

        (await LinkedProviderAsync(provisioned.SubjectId)).Should().Be(keptId);
    }
}
