using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.DevOnly;
using Nocturne.API.Models.DevOnly;
using Nocturne.API.Services.Connectors;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.DevOnly;

/// <summary>
/// The snapshot import removes the members of one tenant after another in one transaction. A context here refuses
/// a lock out of order, so it takes the locks of all of them first.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DevAdminSnapshotLockOrderTests : IDisposable
{
    private readonly SqliteTestDatabase _database = TestDbContextFactory.CreateSqlite();

    public void Dispose() => _database.Dispose();

    [Fact]
    public async Task Importing_a_tenant_whose_member_locks_come_before_the_previous_tenants_replaces_the_members_of_both()
    {
        var descending = Enumerable.Range(0, 2)
            .Select(_ => (Tenant: Guid.CreateVersion7(), Subject: Guid.CreateVersion7()))
            .OrderByDescending(m => AdvisoryLockExtensions.LockKey(m.Tenant, m.Subject))
            .ToList();
        var snapshot = new DevSnapshotDto { Tenants = descending.Select(m => SnapshotOf(m.Tenant, m.Subject)).ToList() };

        await ImportAsync(snapshot);
        await ImportAsync(snapshot);

        foreach (var (tenant, subject) in descending)
        {
            await using var db = _database.CreateContext(tenant);
            (await db.TenantMembers.AsNoTracking().Where(m => m.TenantId == tenant).Select(m => m.SubjectId).ToListAsync())
                .Should().Equal(subject);
        }
    }

    private async Task ImportAsync(DevSnapshotDto snapshot)
    {
        await using var context = _database.CreateContext();
        (await NewController(context).ImportSnapshot(snapshot, CancellationToken.None)).Should().BeOfType<OkObjectResult>();
    }

    private static DevAdminController NewController(NocturneDbContext context) =>
        new(
            context.AsFactory(),
            new TenantMembershipRepository(context.AsFactory(), AccountLinkRoutes.Off),
            new SubjectRepository(context.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            new PasskeyCredentialRepository(context.AsFactory()),
            Mock.Of<ISecretEncryptionService>(),
            Mock.Of<ITenantService>(),
            new MemoryCache(new MemoryCacheOptions()),
            TimeProvider.System,
            [], NullLogger<DevAdminController>.Instance);

    private static TenantSnapshotDto SnapshotOf(Guid tenant, Guid subject) =>
        new()
        {
            Tenant = new TenantEntityDto { Id = tenant, Slug = $"t-{tenant:N}", DisplayName = "Test", IsActive = true },
            Subjects = [new SubjectEntityDto { Id = subject, Name = "Member", IsActive = true, ApprovalStatus = "Approved" }],
            Members = [new TenantMemberEntityDto { Id = Guid.CreateVersion7(), TenantId = tenant, SubjectId = subject }],
        };
}
