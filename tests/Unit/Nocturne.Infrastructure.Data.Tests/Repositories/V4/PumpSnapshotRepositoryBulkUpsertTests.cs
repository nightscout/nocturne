using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class PumpSnapshotRepositoryBulkUpsertTests : IDisposable
{
    private static readonly Guid TenantA = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly NocturneDbContext _context;
    private readonly PumpSnapshotRepository _repository;

    public PumpSnapshotRepositoryBulkUpsertTests()
    {
        var dbName = $"pump_snapshot_upsert_tests_{Guid.NewGuid()}";
        _context = TestDbContextFactory.CreateInMemoryContext(dbName);
        _context.TenantId = TenantA;
        _repository = new PumpSnapshotRepository(new TestNocturneDbContextFactory(_context), new SystemAuditContext(), NullLogger<PumpSnapshotRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    private static PumpSnapshot CreateSnapshot(string? syncIdentifier = null, double? reservoir = null)
    {
        return new PumpSnapshot
        {
            Timestamp = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc),
            UtcOffset = 0,
            DataSource = "trio",
            SyncIdentifier = syncIdentifier,
            Reservoir = reservoir,
        };
    }

    [Fact]
    public async Task BulkCreateAsync_UpdatesExistingRecordInPlace()
    {
        await _repository.BulkCreateAsync([CreateSnapshot("sync-1", reservoir: 100)], WriteOrigin.Live);

        var result = (await _repository.BulkCreateAsync([CreateSnapshot("sync-1", reservoir: 80)], WriteOrigin.Live)).ToList();

        result.Should().HaveCount(1);
        _context.PumpSnapshots.Count().Should().Be(1);
        _context.PumpSnapshots.Single().Reservoir.Should().Be(80);
    }

    [Fact]
    public async Task BulkCreateAsync_InsertsWhenNoKeyMatch()
    {
        await _repository.BulkCreateAsync([CreateSnapshot("sync-1")], WriteOrigin.Live);

        var result = (await _repository.BulkCreateAsync([CreateSnapshot("sync-2")], WriteOrigin.Live)).ToList();

        result.Should().HaveCount(1);
        _context.PumpSnapshots.Count().Should().Be(2);
    }

    [Fact]
    public async Task GetLatestFromPumpAsync_PassesOverAReservoirAPersonTyped()
    {
        var unsourced = CreateSnapshot(reservoir: 12);
        unsourced.DataSource = null;
        var older = CreateSnapshot(reservoir: 30);
        older.Timestamp = unsourced.Timestamp.AddHours(-1);
        var typed = CreateSnapshot(reservoir: 60);
        typed.Timestamp = unsourced.Timestamp.AddHours(1);
        typed.DataSource = DataSources.ManualEntry;
        await _repository.BulkCreateAsync([older, unsourced, typed], WriteOrigin.Live);

        (await _repository.GetLatestAsync(null))!.Reservoir.Should().Be(60);
        (await _repository.GetLatestFromPumpAsync(null))!.Reservoir.Should().Be(12);
        (await _repository.GetLatestFromPumpAsync(older.Timestamp))!.Reservoir.Should().Be(30);
    }
}
