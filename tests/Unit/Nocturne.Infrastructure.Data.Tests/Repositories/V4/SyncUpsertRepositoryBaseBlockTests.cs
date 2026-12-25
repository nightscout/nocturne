using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// A sync key whose row was erased or purged is held by a block: a create on it is refused as a
/// user-deleted row's is, and the probe reports it, until a live row holds the key again.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class SyncUpsertRepositoryBaseBlockTests : IDisposable
{
    private const string DataSource = "aaps";
    private const string SyncIdentifier = "sync-1";

    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000007");
    private static readonly DateTime T0 = new(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly BolusRepository _boluses;

    public SyncUpsertRepositoryBaseBlockTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _boluses = new BolusRepository(
            new TestNocturneDbContextFactory(_context), new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(), NullLogger<BolusRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private string BolusesTable => _context.Model.FindEntityType(typeof(BolusEntity))!.GetTableName()!;

    private async Task BlockAsync(string table, string key)
    {
        _context.RecreationBlocks.Add(new RecreationBlockEntity
        {
            TenantId = TenantId,
            RecordTable = table,
            KeyKind = RecreationBlockKind.SyncKey,
            Key = key,
            DeletedAt = T0,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private Task<Bolus> CreateAsync(double insulin) => _boluses.CreateAsync(
        new Bolus { Timestamp = T0, DataSource = DataSource, SyncIdentifier = SyncIdentifier, Insulin = insulin },
        WriteOrigin.Live);

    [Fact]
    public async Task ABlockedKey_RefusesTheCreateAndIsReportedBlocked()
    {
        await BlockAsync(BolusesTable, $"{DataSource}|{SyncIdentifier}");

        await FluentActions.Awaiting(() => CreateAsync(2)).Should().ThrowAsync<RecreationBlockedException>();
        (await _boluses.IsRecreationBlockedAsync(DataSource, SyncIdentifier)).Should().BeTrue();
        _context.Boluses.IncludingDeleted().Should().BeEmpty();
    }

    [Fact]
    public async Task AnErasedDose_DoesNotComeBack_WhenItsSourceSendsItAgainInABatch()
    {
        await BlockAsync(BolusesTable, $"{DataSource}|{SyncIdentifier}");

        var written = await _boluses.BulkCreateAsync(
            [
                new Bolus { Timestamp = T0, DataSource = DataSource, SyncIdentifier = SyncIdentifier, Insulin = 2 },
                new Bolus { Timestamp = T0.AddHours(1), DataSource = DataSource, SyncIdentifier = "sync-2", Insulin = 3 },
            ],
            WriteOrigin.Backfill);

        written.SkippedDeleted.Should().Be(1);
        _context.Boluses.IncludingDeleted().Select(b => b.Insulin).Should().Equal(3);
    }

    [Theory]
    [InlineData("notes", $"{DataSource}|{SyncIdentifier}")]
    [InlineData(null, $"{DataSource}|sync-2")]
    public async Task ABlockOfAnotherTableOrKey_DoesNotBlock(string? table, string key)
    {
        await BlockAsync(table ?? BolusesTable, key);

        (await _boluses.IsRecreationBlockedAsync(DataSource, SyncIdentifier)).Should().BeFalse();
        (await CreateAsync(2)).Insulin.Should().Be(2);
    }

    [Fact]
    public async Task ALiveRowOnABlockedKey_IsUpdatedInPlace()
    {
        var live = await CreateAsync(2);
        await BlockAsync(BolusesTable, $"{DataSource}|{SyncIdentifier}");

        (await _boluses.IsRecreationBlockedAsync(DataSource, SyncIdentifier)).Should().BeFalse();
        var updated = await CreateAsync(5);

        updated.Id.Should().Be(live.Id);
        updated.Insulin.Should().Be(5);
    }
}
