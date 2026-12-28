using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// A bulk write whose commit reported failure, on PostgreSQL under the runtime role. One that landed
/// is reported once although a later upsert of the same row lands between the commit and its check;
/// one that never landed is written by the replay.
/// </summary>
[Trait("Category", "Integration")]
public class BulkUpdateLostCommitPostgresTests(BulkUpdateLostCommitPostgresTests.Database database)
    : IClassFixture<BulkUpdateLostCommitPostgresTests.Database>
{
    private static readonly DateTime Reading = new(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);

    public sealed class Database() : MigratedDatabase("bulk_update_lost_commit");

    private NocturneDbContext Context(Guid tenant, params IInterceptor[] interceptors) =>
        TestContexts.Context(
            database.AppConnectionString, tenant, interceptors, o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)));

    private SensorGlucoseRepository Repository(
        Guid tenant, IRecordChangePublisher? changes, IDataEventSink<Entry>? entrySink, params IInterceptor[] interceptors) =>
        new(
            new SuppliedContextFactory(() => Context(tenant, interceptors)),
            new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(),
            NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System,
            changes,
            entrySink);

    private static SensorGlucose Upload(double mgdl) =>
        new() { Timestamp = Reading, DataSource = "uploader", LegacyId = "legacy-0", Mgdl = mgdl };

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"bulk-{tenant:N}", "bulk-update-lost-commit-test");
        return tenant;
    }

    private async Task<(Guid Tenant, Guid Seeded)> SeedReadingAsync()
    {
        var tenant = await SeedTenantAsync();
        var seededId = Guid.CreateVersion7();
        await using var seed = Context(tenant);
        seed.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = seededId,
            TenantId = tenant,
            Timestamp = Reading,
            DataSource = "uploader",
            LegacyId = "legacy-0",
            Mgdl = 100,
        });
        await seed.SaveChangesAsync();
        return (tenant, seededId);
    }

    private async Task<List<SensorGlucoseEntity>> StoredAsync(Guid tenant)
    {
        await using var check = Context(tenant);
        return await check.SensorGlucose.AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task An_update_whose_commit_never_landed_is_written()
    {
        var (tenant, seededId) = await SeedReadingAsync();
        var fault = new FirstTransactionFault(TransactionFault.BeforeCommit);

        var written = await Repository(tenant, changes: null, entrySink: null, fault)
            .BulkUpsertAsync([Upload(120)], WriteOrigin.Live);

        fault.Fired.Should().BeTrue();
        written.Updated.Should().ContainSingle().Which.Id.Should().Be(seededId);
        (await StoredAsync(tenant)).Should().ContainSingle().Which.Mgdl.Should().Be(120);
    }

    [Fact]
    public async Task An_insert_whose_commit_never_landed_is_written()
    {
        var tenant = await SeedTenantAsync();
        var fault = new FirstTransactionFault(TransactionFault.BeforeCommit);

        var written = await Repository(tenant, changes: null, entrySink: null, fault)
            .BulkUpsertAsync([Upload(120)], WriteOrigin.Live);

        fault.Fired.Should().BeTrue();
        written.Should().ContainSingle();
        (await StoredAsync(tenant)).Should().ContainSingle().Which.Mgdl.Should().Be(120);
    }

    [Fact]
    public async Task A_committed_update_is_reported_and_announced_once_and_not_written_over_a_later_upsert()
    {
        var (tenant, seededId) = await SeedReadingAsync();

        var fault = new FirstTransactionFault(TransactionFault.AfterCommit, () =>
            Repository(tenant, changes: null, entrySink: null).BulkUpsertAsync([Upload(140)], WriteOrigin.Live));
        var broadcaster = new RecordingV4RecordBroadcaster<SensorGlucose>();
        var invalidated = new List<Entry>();
        var sink = new Mock<IDataEventSink<Entry>>();
        sink.Setup(s => s.OnWrittenAsync(It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<Entry>, CancellationToken>((entries, _) => invalidated.AddRange(entries))
            .Returns(Task.CompletedTask);

        var written = await Repository(tenant, broadcaster, sink.Object, fault).BulkUpsertAsync([Upload(120)], WriteOrigin.Live);

        fault.Fired.Should().BeTrue();
        written.Updated.Should().ContainSingle().Which.Should().Match<SensorGlucose>(r => r.Id == seededId && r.Mgdl == 120);
        written.Unchanged.Should().BeEmpty();
        broadcaster.Updated.Should().ContainSingle().Which.Mgdl.Should().Be(120);
        broadcaster.Created.Should().BeEmpty();
        invalidated.Should().ContainSingle().Which.Sgv.Should().Be(120);
        (await StoredAsync(tenant)).Should().ContainSingle()
            .Which.Mgdl.Should().Be(140, "the later upsert landed after the batch committed");
    }
}
