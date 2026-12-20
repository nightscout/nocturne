using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// A history-clamped member re-sends, by its sync key, a glucose reading the clamp hides, and the commit
/// reports failure, on PostgreSQL under the runtime role. The reading sits just before the clamp's edge and
/// the reading its write promotes just after it, in the same bucket, so the member is told of the promotion.
/// </summary>
[Trait("Category", "Integration")]
public class ClampedSyncUpsertLostCommitPostgresTests(ClampedSyncUpsertLostCommitPostgresTests.Database database)
    : IClassFixture<ClampedSyncUpsertLostCommitPostgresTests.Database>
{
    private static readonly TimeSpan Window = TimeSpan.FromHours(24);
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TestLength = TimeSpan.FromSeconds(20);

    public sealed class Database() : MigratedDatabase("clamped_sync_upsert_lost_commit");

    [Fact]
    public async Task A_resend_whose_commit_acknowledgement_is_lost_announces_the_reading_it_promoted_and_stays_hidden()
    {
        var (tenant, device, hidden, promoted) = await SeedEdgeAsync();
        var writeLanded = false;
        var fault = new FirstTransactionFault(
            TransactionFault.AfterCommit,
            async () => writeLanded = await StoredMgdlAsync(tenant, hidden.Id) == 0,
            passing: 1);
        var changes = new RecordingRecordChanges();
        var member = Repository(new SuppliedContextFactory(() => Context(tenant, clamped: true, fault)), changes);

        var upsert = await member.UpsertAsync(Reading(hidden.Timestamp, "a-cgm", device, mgdl: 0), WriteOrigin.Live);

        fault.Fired.Should().BeTrue();
        writeLanded.Should().BeTrue("the acknowledgement lost is the write's own, not that of the read before it");
        upsert.Created.Should().BeFalse();
        upsert.Record.Id.Should().Be(hidden.Id);
        Announced(changes).Should().Equal([promoted.Id], "the write handed its bucket to the other stream");
        (await ShownToMemberAsync(tenant)).Should().Equal([promoted.Id], "the clamp still hides the reading written");
    }

    [Fact]
    public async Task A_resend_whose_commit_never_landed_is_written_by_the_replay_and_announces_the_reading_it_promoted()
    {
        var (tenant, device, hidden, promoted) = await SeedEdgeAsync();
        var fault = new FirstTransactionFault(TransactionFault.BeforeCommit, passing: 1);
        var changes = new RecordingRecordChanges();
        var member = Repository(new SuppliedContextFactory(() => Context(tenant, clamped: true, fault)), changes);

        await member.UpsertAsync(Reading(hidden.Timestamp, "a-cgm", device, mgdl: 0), WriteOrigin.Live);

        fault.Fired.Should().BeTrue();
        (await StoredMgdlAsync(tenant, hidden.Id)).Should().Be(0);
        Announced(changes).Should().Equal([promoted.Id]);
        (await ShownToMemberAsync(tenant)).Should().Equal([promoted.Id]);
    }

    private NocturneDbContext Context(Guid tenant, bool clamped, params IInterceptor[] interceptors)
    {
        var reader = new CategoryReadContext();
        if (clamped)
            reader.ClampMemberHistory();
        return TestContexts.Context(
                database.AppConnectionString, tenant, interceptors, o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)))
            .ReadingFrom(reader: reader);
    }

    private static SensorGlucoseRepository Repository(INocturneDbContextFactory contexts, IRecordChangePublisher? changes) =>
        new(contexts, new Mock<IDuplicateLinker>().Object, new TestAuditActor(), NullLogger<SensorGlucoseRepository>.Instance, changes);

    /// <summary>
    /// A reading on the first stream just before the clamp's edge and one on the second just after it, in the
    /// bucket the edge falls in.
    /// </summary>
    private async Task<(Guid Tenant, Guid Device, SensorGlucose Hidden, SensorGlucose Promoted)> SeedEdgeAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"clamped-{tenant:N}", "clamped-sync-upsert-lost-commit-test");
        }

        var edge = await ClampEdgeAsync();
        var owner = new SuppliedContextFactory(() => Context(tenant, clamped: false));
        var devices = new PatientDeviceRepository(owner, NullLogger<PatientDeviceRepository>.Instance, TimeProvider.System);
        var first = await devices.CreateAsync(Cgm(1), WriteOrigin.Live);
        var second = await devices.CreateAsync(Cgm(2), WriteOrigin.Live);
        var seeder = Repository(owner, changes: null);
        var hidden = await seeder.CreateAsync(Reading(edge - Margin, "a-cgm", first.Id, mgdl: 120), WriteOrigin.Live);
        var promoted = await seeder.CreateAsync(Reading(edge + TestLength, "b-cgm", second.Id, mgdl: 120), WriteOrigin.Live);
        return (tenant, first.Id, hidden, promoted);
    }

    /// <summary>
    /// The clamp's edge, the database's now less its window, once it falls far enough inside its bucket that a
    /// reading stays on each side of it for <see cref="TestLength"/>.
    /// </summary>
    private async Task<DateTime> ClampEdgeAsync()
    {
        var bucket = CanonicalGlucoseStream.BucketSize;
        var edge = await DatabaseNowAsync() - Window;
        var into = TimeSpan.FromTicks(edge.Ticks % bucket.Ticks);
        var wait = into < Margin ? Margin - into
            : bucket - into <= TestLength + Margin ? bucket - into + Margin
            : TimeSpan.Zero;
        if (wait == TimeSpan.Zero)
            return edge;
        await Task.Delay(wait);
        return await DatabaseNowAsync() - Window;
    }

    private async Task<DateTime> DatabaseNowAsync()
    {
        await using var conn = new NpgsqlConnection(database.AppConnectionString);
        await conn.OpenAsync();
        return await conn.ScalarAsync<DateTime>("SELECT now()");
    }

    private async Task<double> StoredMgdlAsync(Guid tenant, Guid id)
    {
        await using var owner = Context(tenant, clamped: false);
        return (await owner.SensorGlucose.AsNoTracking().SingleAsync(e => e.Id == id)).Mgdl;
    }

    private async Task<List<Guid>> ShownToMemberAsync(Guid tenant)
    {
        await using var member = Context(tenant, clamped: true);
        return await member.SensorGlucose.AsNoTracking().Select(e => e.Id).ToListAsync();
    }

    private static IEnumerable<Guid> Announced(RecordingRecordChanges changes) =>
        changes.Changes
            .Where(c => c.RecordType == typeof(SensorGlucose))
            .SelectMany(c => c.Created.Cast<SensorGlucose>().Select(r => r.Id));

    private static PatientDevice Cgm(int rank) => new()
    {
        DeviceCategory = DeviceCategory.CGM,
        Manufacturer = "Test",
        Model = $"CGM {rank}",
        Rank = rank,
    };

    private static SensorGlucose Reading(DateTime at, string source, Guid deviceId, double mgdl) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = at,
        Mgdl = mgdl,
        DataSource = source,
        SyncIdentifier = $"{source}-1",
        Device = "sensor",
        PatientDeviceId = deviceId,
    };
}
