// Target project: tests/Integration/Nocturne.Infrastructure.Data.Tests (collection "RLS completeness")
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// A source delete stamps every APS snapshot, then every pump snapshot. A page of the history read after it must not load
/// every status of the source to settle its first ones.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class AuditPerformanceDeviceStatusHistoryTests(RlsCompletenessFixture fx)
{
    private const int Statuses = 3000;
    private const int Limit = 10;

    [Fact]
    public async Task AHistoryPageAfterASourceDelete_LoadsAboutAPageOfSnapshots()
    {
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);
        var loaded = new LoadedSnapshots();
        var repository = new DeviceStatusGroupRepository(
            new Factory(fx.AppConnectionString, tenant, loaded), NullLogger<DeviceStatusGroupRepository>.Instance);

        var page = await repository.GetModifiedSinceAsync(0, Limit);

        page.Should().NotBeEmpty();
        loaded.Count.Should().BeLessThan(Statuses, "a page is {0} statuses, each with one APS snapshot", Limit);
    }

    private async Task SeedAsync(Guid tenant)
    {
        await using var conn = await fx.OpenMigratorConnectionAsync();
        await conn.SeedTenantAsync(tenant, $"dshist-{tenant:N}", "device-status-history-test");
        await conn.PinTenantAsync(tenant);
        await using var cmd = conn.CreateCommand();
        // The stamps a delete in two statements leaves: 10 rows to a millisecond here, the pumps a second after the snapshots.
        cmd.CommandText = """
            WITH s AS MATERIALIZED (
                SELECT gen_random_uuid() AS status, i, now() - interval '1 hour' AS deleted FROM generate_series(1, @statuses) i
            ), aps AS (
                INSERT INTO aps_snapshots (id, tenant_id, correlation_id, timestamp, aps_system, enacted, deleted_at, deleted_by_user, sys_created_at, sys_updated_at)
                SELECT gen_random_uuid(), @tid, status, deleted - make_interval(mins => i), 'OpenAps', false, deleted, true, deleted,
                       deleted + (i / 10) * interval '1 millisecond' FROM s
            )
            INSERT INTO pump_snapshots (id, tenant_id, correlation_id, timestamp, deleted_at, deleted_by_user, sys_created_at, sys_updated_at)
            SELECT gen_random_uuid(), @tid, status, deleted - make_interval(mins => i), deleted, true, deleted,
                   deleted + interval '1 second' + (i / 10) * interval '1 millisecond' FROM s;
            """;
        cmd.Parameters.AddWithValue("tid", tenant);
        cmd.Parameters.AddWithValue("statuses", Statuses);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class LoadedSnapshots : IMaterializationInterceptor
    {
        private int _count;

        public int Count => _count;

        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            if (entity is ApsSnapshotEntity)
                Interlocked.Increment(ref _count);
            return entity;
        }
    }

    private sealed class Factory(string connectionString, Guid tenant, IInterceptor interceptor) : INocturneDbContextFactory
    {
        public ValueTask<NocturneDbContext> CreateAsync(CancellationToken ct = default) =>
            ValueTask.FromResult(TestContexts.Context(connectionString, tenant, [interceptor]));

        public ValueTask<NocturneDbContext> CreateForTenantAsync(Guid tenantId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ValueTask<NocturneDbContext> CreateForSubjectAsync(Guid subjectId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ValueTask<NocturneDbContext> CreatePlatformAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ValueTask<NocturneDbContext> CreateSystemPinnedAsync(Guid tenantId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
