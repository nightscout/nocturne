using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>A revoke against a write of its grant's rows at the same time, on PostgreSQL under the runtime role.</summary>
[Trait("Category", "Integration")]
public class GrantRevocationPostgresTests(GrantRevocationPostgresTests.Database database)
    : IClassFixture<GrantRevocationPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("grant_revocation");

    [Fact]
    public async Task A_grant_whose_device_its_app_removes_at_the_same_time_is_revoked()
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(
            database.MigratorConnectionString, tenant, $"revoke-{tenant:N}", "grant-revocation");
        var contexts = new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, tenant));
        var subject = Guid.CreateVersion7();
        var grant = Guid.CreateVersion7();
        var device = Guid.CreateVersion7();
        await using (var seed = await contexts.CreateAsync())
        {
            seed.Subjects.Add(new SubjectEntity { Id = subject, Name = "Owner" });
            seed.OAuthGrants.Add(new OAuthGrantEntity
            {
                Id = grant,
                TenantId = tenant,
                SubjectId = subject,
                GrantType = OAuthGrantTypes.App,
                Scopes = [Scope.GlucoseRead],
                Label = "app",
            });
            seed.ClientDevices.Add(new ClientDeviceEntity
            {
                Id = device,
                TenantId = tenant,
                SubjectId = subject,
                GrantId = grant,
                InstallId = Guid.NewGuid().ToString("N"),
                Kind = DeviceKinds.Prelude,
            });
            await seed.SaveChangesAsync();
        }

        var grants = new OAuthGrantService(
            contexts, new OAuthGrantRepository(contexts), Mock.Of<IOAuthClientService>(),
            new GrantRevocationService(
                new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())), new MemoryCache(new MemoryCacheOptions())),
            new GrantConsentService(NullLogger<GrantConsentService>.Instance), TimeProvider.System,
            NullLogger<OAuthGrantService>.Instance);
        await using var app = await contexts.CreateAsync();
        await using var held = await app.Database.BeginTransactionAsync();
        await app.ClientDevices.Where(d => d.Id == device).ExecuteDeleteAsync();

        var revoking = grants.RevokeGrantAsync(grant);
        await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, revoking);
        await held.CommitAsync();
        await revoking.WaitAsync(Eventually.DefaultPatience);

        await using var read = await contexts.CreateAsync();
        (await read.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == grant)).RevokedAt.Should().NotBeNull();
    }
}
