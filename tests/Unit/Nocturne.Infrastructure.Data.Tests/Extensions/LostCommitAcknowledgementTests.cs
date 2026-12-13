using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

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

    private void SeedBoluses(int count)
    {
        using var seed = _db.CreateContext();
        seed.Boluses.AddRange(Enumerable.Range(0, count).Select(i => new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            Timestamp = T0.AddMinutes(i),
            DataSource = "synthetic",
            Insulin = 1.0,
        }));
        seed.SaveChanges();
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
    public async Task A_hard_delete_reports_the_rows_the_first_attempt_deleted()
    {
        SeedBoluses(2);

        var count = await _retrying.AuditedExecuteDeleteAsync(_retrying.Boluses, new TestAuditActor());

        _fault.Fired.Should().BeTrue();
        await using var check = _db.CreateContext();
        (await check.Boluses.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        count.Should().Be(2);
    }
}
