using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

/// <summary>
/// A write whose commit landed but reported failure is replayed by the execution strategy, and the
/// replay finds the work already done. The caller must still be told what the first attempt wrote.
/// </summary>
[Trait("Category", "Unit")]
public sealed class LostCommitAcknowledgementTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-1651-000000000001");
    private static readonly DateTime T0 = new(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly FirstTransactionFault _fault = new(TransactionFault.AfterCommit);
    private readonly NocturneDbContext _retrying;

    public LostCommitAcknowledgementTests()
    {
        _retrying = new NocturneDbContext(TransactionFaultOptions.RetryingSqlite(_db.Connection, _fault))
        {
            TenantId = TenantId,
        };
    }

    public void Dispose()
    {
        _retrying.Dispose();
        _db.Dispose();
    }

    private List<Guid> SeedBoluses(int count, string? syncIdentifier = null, double insulin = 1.0)
    {
        using var seed = _db.CreateContext();
        var rows = Enumerable.Range(0, count).Select(i => new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            Timestamp = T0.AddMinutes(i),
            DataSource = "synthetic",
            SyncIdentifier = syncIdentifier is null ? null : $"{syncIdentifier}-{i}",
            Insulin = insulin,
        }).ToList();
        seed.Boluses.AddRange(rows);
        seed.SaveChanges();
        return rows.Select(r => r.Id).ToList();
    }

    [Fact]
    public async Task Device_status_extras_bulk_create_reports_the_rows_the_first_attempt_inserted()
    {
        var repository = new DeviceStatusExtrasRepository(
            new TestNocturneDbContextFactory(_retrying), new SystemAuditContext(),
            NullLogger<DeviceStatusExtrasRepository>.Instance);

        var written = await repository.BulkCreateAsync(
            [
                new DeviceStatusExtras { Timestamp = T0, CorrelationId = Guid.NewGuid() },
                new DeviceStatusExtras { Timestamp = T0.AddMinutes(5), CorrelationId = Guid.NewGuid() },
            ],
            WriteOrigin.Live);

        _fault.Fired.Should().BeTrue();
        await using var check = _db.CreateContext();
        var stored = await check.DeviceStatusExtras.AsNoTracking().Select(e => e.CorrelationId).ToListAsync();
        written.Select(w => w.CorrelationId).Should().BeEquivalentTo(stored).And.HaveCount(2);
    }

    [Fact]
    public async Task An_update_only_bulk_create_reports_and_broadcasts_the_update_that_landed()
    {
        var seededId = SeedBoluses(1, syncIdentifier: "sync", insulin: 5.0).Single();
        var broadcaster = new RecordingV4RecordBroadcaster<Bolus>();
        var repository = new BolusRepository(
            new TestNocturneDbContextFactory(_retrying),
            new Mock<IDuplicateLinker>().Object,
            new Mock<IAuditContext>().Object,
            NullLogger<BolusRepository>.Instance,
            broadcaster);

        var written = await repository.BulkCreateAsync(
            [new Bolus { Timestamp = T0, DataSource = "synthetic", SyncIdentifier = "sync-0", Insulin = 9.0 }],
            WriteOrigin.Live);

        _fault.Fired.Should().BeTrue();
        await using var check = _db.CreateContext();
        var stored = await check.Boluses.AsNoTracking().SingleAsync();
        stored.Insulin.Should().Be(9.0);
        written.Should().ContainSingle().Which.Id.Should().Be(seededId);
        broadcaster.Updated.Should().ContainSingle().Which.Insulin.Should().Be(stored.Insulin);
        broadcaster.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task An_update_only_bulk_upsert_by_legacy_id_reports_and_broadcasts_the_update_that_landed()
    {
        Guid seededId;
        using (var seed = _db.CreateContext())
        {
            var row = new BolusEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantId,
                Timestamp = T0,
                DataSource = "synthetic",
                LegacyId = "legacy-0",
                Insulin = 5.0,
            };
            seed.Boluses.Add(row);
            seed.SaveChanges();
            seededId = row.Id;
        }
        var broadcaster = new RecordingV4RecordBroadcaster<Bolus>();
        var repository = new BolusRepository(
            new TestNocturneDbContextFactory(_retrying),
            new Mock<IDuplicateLinker>().Object,
            new Mock<IAuditContext>().Object,
            NullLogger<BolusRepository>.Instance,
            broadcaster);

        var written = await repository.BulkUpsertAsync(
            [new Bolus { Timestamp = T0, DataSource = "synthetic", LegacyId = "legacy-0", Insulin = 9.0 }],
            WriteOrigin.Live);

        _fault.Fired.Should().BeTrue();
        await using var check = _db.CreateContext();
        var stored = await check.Boluses.AsNoTracking().SingleAsync();
        stored.Insulin.Should().Be(9.0);
        written.Updated.Should().ContainSingle().Which.Id.Should().Be(seededId);
        written.Should().ContainSingle();
        // A replay would find the row already at 9.0 and broadcast nothing.
        broadcaster.Updated.Should().ContainSingle().Which.Insulin.Should().Be(stored.Insulin);
        broadcaster.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task A_hard_delete_reports_the_rows_the_first_attempt_deleted()
    {
        SeedBoluses(2);

        var count = await _retrying.AuditedExecuteDeleteAsync(_retrying.Boluses, new Mock<IAuditContext>().Object);

        _fault.Fired.Should().BeTrue();
        await using var check = _db.CreateContext();
        (await check.Boluses.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        count.Should().Be(2);
    }

    private Guid SeedSubject()
    {
        var subject = Guid.CreateVersion7();
        using var seed = _db.CreateContext();
        seed.Subjects.Add(new SubjectEntity { Id = subject, Name = "maker" });
        seed.SaveChanges();
        return subject;
    }

    private static NewOAuthGrant Made(Guid maker) =>
        new(null, maker, OAuthGrantTypes.Direct, [Scope.GlucoseRead], "made", "made-hash", null, T0.AddDays(1), false,
            CreatedBySubjectId: maker);

    private async Task<List<Guid>> StoredGrantsAsync()
    {
        await using var check = _db.CreateContext();
        return await check.OAuthGrants.AsNoTracking().Select(g => g.Id).ToListAsync();
    }

    [Fact]
    public async Task A_grant_a_member_made_is_stored_once_and_its_id_returned()
    {
        var maker = SeedSubject();

        var id = await new OAuthGrantRepository(new TestNocturneDbContextFactory(_retrying))
            .CreateMadeAsync(Made(maker), CancellationToken.None);

        _fault.Fired.Should().BeTrue();
        (await StoredGrantsAsync()).Should().Equal(id);
    }

    [Fact]
    public async Task A_grant_inserted_on_a_unit_judged_by_whether_it_landed_is_stored_once()
    {
        var maker = SeedSubject();
        await using var unit = DbUnitOfWork.Own(_retrying);
        var grants = new OAuthGrantRepository(unit);

        var id = await unit.CommitAsync(async token =>
        {
            var created = await grants.CreateMadeAsync(Made(maker), token);
            await unit.Context.SaveChangesAsync(token);
            return created;
        }, grants.LandedAsync);

        _fault.Fired.Should().BeTrue();
        (await StoredGrantsAsync()).Should().Equal(id);
    }
}
