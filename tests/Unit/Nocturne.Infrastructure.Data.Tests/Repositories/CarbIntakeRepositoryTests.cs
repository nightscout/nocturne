using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
[Trait("Category", "CarbIntake")]
public class CarbIntakeRepositoryTests : IDisposable
{
    private static readonly Guid TestTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly Mock<IDuplicateLinker> _linker;
    private readonly CarbIntakeRepository _repo;

    public CarbIntakeRepositoryTests()
    {
        // Create in-memory SQLite database for testing — mirrors the pattern in
        // TreatmentRepositoryTests so partial unique indexes (e.g. on
        // (tenant_id, data_source, sync_identifier)) are enforced end-to-end.
        _db = TestDbContextFactory.CreateSqliteWithTenant(TestTenantId);

        _context = _db.CreateContext();
        _context.TenantId = TestTenantId;

        _linker = new Mock<IDuplicateLinker>();

        _repo = new CarbIntakeRepository(
            new TestNocturneDbContextFactory(_context),
            _linker.Object,
            new TestAuditActor(),
            NullLogger<CarbIntakeRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task CreateAsync_WithExistingSyncIdentifier_UpdatesInPlace()
    {
        var timestamp = DateTime.UtcNow;
        var first = await _repo.CreateAsync(new CarbIntake
        {
            Timestamp = timestamp,
            DataSource = "aaps",
            SyncIdentifier = "sync-1",
            Carbs = 30.0,
        }, WriteOrigin.Live);

        var second = await _repo.CreateAsync(new CarbIntake
        {
            Timestamp = timestamp,
            DataSource = "aaps",
            SyncIdentifier = "sync-1",
            Carbs = 42.0,
        }, WriteOrigin.Live);

        second.Id.Should().Be(first.Id);
        second.Carbs.Should().Be(42.0);
        var count = await _context.CarbIntakes.CountAsync();
        count.Should().Be(1);
    }

    [Fact]
    public async Task CreateAsync_WithoutSyncIdentifier_DoesNotDedupe()
    {
        var timestamp = DateTime.UtcNow;
        await _repo.CreateAsync(new CarbIntake { Timestamp = timestamp, Carbs = 30.0 }, WriteOrigin.Live);
        await _repo.CreateAsync(new CarbIntake { Timestamp = timestamp, Carbs = 30.0 }, WriteOrigin.Live);

        var count = await _context.CarbIntakes.CountAsync();
        count.Should().Be(2);
    }

    [Fact]
    public async Task CreateAsync_WithoutDataSource_DoesNotDedupe()
    {
        var timestamp = DateTime.UtcNow;
        await _repo.CreateAsync(new CarbIntake { Timestamp = timestamp, SyncIdentifier = "sync-1", Carbs = 30.0 }, WriteOrigin.Live);
        await _repo.CreateAsync(new CarbIntake { Timestamp = timestamp, SyncIdentifier = "sync-1", Carbs = 30.0 }, WriteOrigin.Live);

        var count = await _context.CarbIntakes.CountAsync();
        count.Should().Be(2);
    }

    [Fact]
    public async Task CreateAsync_WithSameSyncIdentifierDifferentDataSource_InsertsBoth()
    {
        var timestamp = DateTime.UtcNow;
        await _repo.CreateAsync(new CarbIntake
        {
            Timestamp = timestamp,
            DataSource = "aaps",
            SyncIdentifier = "sync-1",
            Carbs = 30.0,
        }, WriteOrigin.Live);
        await _repo.CreateAsync(new CarbIntake
        {
            Timestamp = timestamp,
            DataSource = "loop",
            SyncIdentifier = "sync-1",
            Carbs = 30.0,
        }, WriteOrigin.Live);

        var count = await _context.CarbIntakes.CountAsync();
        count.Should().Be(2);
    }

    [Fact]
    public async Task BulkCreateAsync_WithDuplicateSyncIdentifierInBatch_DeduplicatesByUpsert()
    {
        var timestamp = DateTime.UtcNow;
        var existing = await _repo.CreateAsync(new CarbIntake
        {
            Timestamp = timestamp,
            DataSource = "aaps",
            SyncIdentifier = "sync-1",
            Carbs = 30.0,
        }, WriteOrigin.Live);

        var results = (await _repo.BulkCreateAsync(new[]
        {
            new CarbIntake { Timestamp = timestamp, DataSource = "aaps", SyncIdentifier = "sync-1", Carbs = 42.0 },
            new CarbIntake { Timestamp = timestamp, DataSource = "aaps", SyncIdentifier = "sync-2", Carbs = 15.0 },
        }, WriteOrigin.Live)).ToList();

        results.Should().HaveCount(2);
        var dbCount = await _context.CarbIntakes.CountAsync();
        dbCount.Should().Be(2);

        var updated = await _context.CarbIntakes.FindAsync(existing.Id);
        updated!.Carbs.Should().Be(42.0);

        // The returned enumerable contains the updated row with the new payload
        results.Should().ContainSingle(r => r.Id == existing.Id && r.Carbs == 42.0);
        // And the new insert
        results.Should().ContainSingle(r => r.SyncIdentifier == "sync-2" && r.Carbs == 15.0);

        // The updated-in-place row is not handed to deduplication; only the insert is
        _linker.Verify(
            d => d.DeduplicateBatchAsync(
                RecordType.CarbIntake,
                It.Is<IReadOnlyList<DeduplicationInput>>(inputs =>
                    inputs.All(i => i.RecordId != existing.Id)),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private Task<CarbIntake> FoodLogAsync(DateTime at, string syncIdentifier) => _repo.CreateAsync(new CarbIntake
    {
        Timestamp = at,
        DataSource = DataSources.GoogleHealthConnector,
        SyncIdentifier = syncIdentifier,
        Carbs = 20.0,
    }, WriteOrigin.Live);

    [Fact]
    public async Task GetServedToLoopsAsync_LeavesOutAFoodLogsHeldIntakeAndStillFillsThePage()
    {
        var at = DateTime.UtcNow;
        var pump = await _repo.CreateAsync(new CarbIntake { Timestamp = at, DataSource = "pump", Carbs = 50.0 }, WriteOrigin.Live);
        var live = await FoodLogAsync(at.AddMinutes(-1), FoodLogCarbs.Live(Guid.CreateVersion7()));
        await FoodLogAsync(at.AddMinutes(1), FoodLogCarbs.Held(Guid.CreateVersion7()));
        await FoodLogAsync(at.AddMinutes(2), FoodLogCarbs.Held(Guid.CreateVersion7()));

        var served = await _repo.GetServedToLoopsAsync(null, null, limit: 2, descending: true, includeDeleted: false);

        served.Select(row => row.Record.Id).Should().Equal(pump.Id, live.Id);
    }

    [Fact]
    public async Task GetServedToLoopsAsync_WithDeleted_ServesADeletedLiveIntakeAsDeleted()
    {
        var live = await FoodLogAsync(DateTime.UtcNow, FoodLogCarbs.Live(Guid.CreateVersion7()));
        await _repo.DeleteWrittenAsync(DataSources.GoogleHealthConnector, [live.Id], WriteOrigin.Live);

        (await _repo.GetServedToLoopsAsync(null, null, 10, true, includeDeleted: false)).Should().BeEmpty();
        (await _repo.GetServedToLoopsAsync(null, null, 10, true, includeDeleted: true))
            .Should().ContainSingle().Which.Should().Match<HistoryRecord<CarbIntake>>(row => row.Deleted && row.Record.Id == live.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoreAsync_OfAFoodLogWhoseOtherFormIsLive_IsRefused(bool restoresTheServed)
    {
        var log = Guid.CreateVersion7();
        var deleted = await FoodLogAsync(DateTime.UtcNow, restoresTheServed ? FoodLogCarbs.Live(log) : FoodLogCarbs.Held(log));
        await _repo.DeleteAsync(deleted.Id, WriteOrigin.Live);
        var live = await FoodLogAsync(DateTime.UtcNow, restoresTheServed ? FoodLogCarbs.Held(log) : FoodLogCarbs.Live(log));

        var restore = () => _repo.RestoreAsync(deleted.Id, WriteOrigin.Live);

        await restore.Should().ThrowAsync<RecreationBlockedException>();
        (await _repo.BulkRestoreAsync([deleted.Id], WriteOrigin.Live)).Conflicts.Should().Equal(deleted.Id);
        (await _repo.GetAsync(null, null, null, null)).Select(c => c.Id).Should().Equal(live.Id);
    }

    [Fact]
    public async Task RestoreAsync_OfAFoodLogBesideTheOtherFormOfAnotherLogOrSource_RestoresIt()
    {
        var log = Guid.CreateVersion7();
        var deleted = await FoodLogAsync(DateTime.UtcNow, FoodLogCarbs.Live(log));
        await _repo.DeleteAsync(deleted.Id, WriteOrigin.Live);
        await FoodLogAsync(DateTime.UtcNow, FoodLogCarbs.Held(Guid.CreateVersion7()));
        await _repo.CreateAsync(
            new CarbIntake { Timestamp = DateTime.UtcNow, DataSource = "another", SyncIdentifier = FoodLogCarbs.Held(log), Carbs = 5 },
            WriteOrigin.Live);

        (await _repo.RestoreAsync(deleted.Id, WriteOrigin.Live)).Id.Should().Be(deleted.Id);
    }

    [Fact]
    public async Task BulkRestoreAsync_OfBothFormsOfAFoodLog_RestoresTheOneDeletedLast()
    {
        var log = Guid.CreateVersion7();
        var first = await FoodLogAsync(DateTime.UtcNow, FoodLogCarbs.Live(log));
        await _repo.DeleteAsync(first.Id, WriteOrigin.Live);
        var last = await FoodLogAsync(DateTime.UtcNow, FoodLogCarbs.Held(log));
        await _repo.DeleteAsync(last.Id, WriteOrigin.Live);
        await _context.CarbIntakes.IgnoreQueryFilters().Where(c => c.Id == first.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.DeletedAt, DateTime.UtcNow.AddMinutes(-5)));
        _context.ChangeTracker.Clear();

        var result = await _repo.BulkRestoreAsync([first.Id, last.Id], WriteOrigin.Live);

        result.Restored.Select(c => c.Id).Should().Equal(last.Id);
        result.Conflicts.Should().Equal(first.Id);
    }

    private static CarbIntake HeldForm(CarbIntake served, Guid log, double carbs) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = served.Timestamp,
        DataSource = served.DataSource,
        SyncIdentifier = FoodLogCarbs.Held(log),
        Carbs = carbs,
    };

    /// <summary>What the caller read of the served row is old, so nothing of the log is written from it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HoldFoodLogAsync_OfAServedIntakeDeletedMeanwhile_WritesNothing(bool byAPerson)
    {
        var log = Guid.CreateVersion7();
        var served = await FoodLogAsync(DateTime.UtcNow, FoodLogCarbs.Live(log));
        await _repo.DeleteAsync(served.Id, WriteOrigin.Live);
        await MarkDeletedByUserAsync(served.Id, byAPerson);

        (await _repo.HoldFoodLogAsync(served.Id, HeldForm(served, log, 45), WriteOrigin.Live)).Should().BeNull();

        (await _repo.GetAsync(null, null, null, null)).Should().BeEmpty();
    }

    [Fact]
    public async Task HoldFoodLogAsync_OfAServedIntakeAnotherEditHeld_KeepsThatEdit()
    {
        var log = Guid.CreateVersion7();
        var served = await FoodLogAsync(DateTime.UtcNow, FoodLogCarbs.Live(log));
        var edited = await _repo.HoldFoodLogAsync(served.Id, HeldForm(served, log, 45), WriteOrigin.Live);
        _context.ChangeTracker.Clear();

        (await _repo.HoldFoodLogAsync(served.Id, HeldForm(served, log, 20), WriteOrigin.Live)).Should().BeNull();

        (await _repo.GetAsync(null, null, null, null)).Select(c => (c.Id, c.Carbs)).Should().Equal((edited!.Id, 45d));
    }

    [Fact]
    public async Task CreateAsync_OfAFoodLogWhoseOtherFormIsLive_IsRefused()
    {
        var log = Guid.CreateVersion7();
        var live = await FoodLogAsync(DateTime.UtcNow, FoodLogCarbs.Live(log));

        var create = () => FoodLogAsync(DateTime.UtcNow, FoodLogCarbs.Held(log));

        await create.Should().ThrowAsync<RecreationBlockedException>();
        _context.ChangeTracker.Clear();
        (await _repo.GetAsync(null, null, null, null)).Select(c => c.Id).Should().Equal(live.Id);
    }

    /// <summary>A log restored before a restore released the other form has the user's mark on its held row still.</summary>
    [Fact]
    public async Task HoldFoodLogAsync_BesideAHeldIntakeAPersonDeleted_StoresTheEdit()
    {
        var log = Guid.CreateVersion7();
        var held = await FoodLogAsync(DateTime.UtcNow, FoodLogCarbs.Held(log));
        await _repo.DeleteAsync(held.Id, WriteOrigin.Live);
        var served = await FoodLogAsync(DateTime.UtcNow, FoodLogCarbs.Live(log));
        await MarkDeletedByUserAsync(held.Id, true);

        (await _repo.HoldFoodLogAsync(served.Id, HeldForm(served, log, 45), WriteOrigin.Live))!.Carbs.Should().Be(45);

        (await _repo.GetAsync(null, null, null, null)).Select(c => (c.SyncIdentifier, c.Carbs))
            .Should().Equal((FoodLogCarbs.Held(log), 45d));
        (await _repo.IsRecreationBlockedAsync(DataSources.GoogleHealthConnector, FoodLogCarbs.Held(log))).Should().BeFalse();
    }

    /// <summary>The restore takes the user's mark off the held row, so only the live form refuses it.</summary>
    [Fact]
    public async Task BulkCreateAsync_OfAFoodLogRestoredInItsOtherForm_IsRefused()
    {
        var log = Guid.CreateVersion7();
        var served = await FoodLogAsync(DateTime.UtcNow, FoodLogCarbs.Live(log));
        var held = await _repo.HoldFoodLogAsync(served.Id, HeldForm(served, log, 45), WriteOrigin.Live);
        _context.ChangeTracker.Clear();
        await _repo.DeleteAsync(held!.Id, WriteOrigin.Live);
        await MarkDeletedByUserAsync(held.Id, true);
        await _repo.RestoreAsync(served.Id, WriteOrigin.Live);
        _context.ChangeTracker.Clear();

        (await _repo.BulkCreateAsync([HeldForm(served, log, 45)], WriteOrigin.Live)).SkippedDeleted.Should().Be(1);

        (await _repo.GetAsync(null, null, null, null)).Select(c => c.Id).Should().Equal(served.Id);
    }

    [Fact]
    public async Task BulkCreateAsync_OfAFoodLogInBothForms_StoresTheLast()
    {
        var log = Guid.CreateVersion7();
        var held = new CarbIntake { Timestamp = DateTime.UtcNow, DataSource = "a", SyncIdentifier = FoodLogCarbs.Held(log), Carbs = 45 };
        var served = new CarbIntake { Timestamp = DateTime.UtcNow, DataSource = "a", SyncIdentifier = FoodLogCarbs.Live(log), Carbs = 40 };

        await _repo.BulkCreateAsync([served, held], WriteOrigin.Live);
        await _repo.BulkCreateAsync([held, served], WriteOrigin.Live);

        (await _repo.GetAsync(null, null, null, null)).Select(c => (c.SyncIdentifier, c.Carbs))
            .Should().Equal((FoodLogCarbs.Held(log), 45d));
    }

    private async Task MarkDeletedByUserAsync(Guid id, bool byUser)
    {
        await _context.CarbIntakes.IgnoreQueryFilters().Where(c => c.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => EF.Property<bool>(c, NocturneDbContext.DeletedByUserProperty), byUser));
        _context.ChangeTracker.Clear();
    }

    [Fact]
    public async Task DeleteWrittenAsync_DeletesOnlyTheRowsOfItsSource()
    {
        var pump = await _repo.CreateAsync(new CarbIntake { Timestamp = DateTime.UtcNow, DataSource = "pump", Carbs = 50.0 }, WriteOrigin.Live);
        var log = await FoodLogAsync(DateTime.UtcNow, FoodLogCarbs.Held(Guid.CreateVersion7()));

        var deleted = await _repo.DeleteWrittenAsync(DataSources.GoogleHealthConnector, [pump.Id, log.Id], WriteOrigin.Live);

        deleted.Should().Be(1);
        (await _repo.GetByIdAsync(pump.Id)).Should().NotBeNull();
        (await _repo.GetByIdAsync(log.Id)).Should().BeNull();
    }

    [Fact]
    public async Task DeleteWrittenAsync_OfAGroupsPrimaryFoodLogCopy_LeavesThePumpsCopyServed()
    {
        var at = DateTime.UtcNow;
        var log = await FoodLogAsync(at, FoodLogCarbs.Held(Guid.CreateVersion7()));
        var pump = await _repo.CreateAsync(new CarbIntake { Timestamp = at, DataSource = "pump", Carbs = 20.0 }, WriteOrigin.Live);
        await DuplicateGroups.LinkAsync(_context, RecordType.CarbIntake, log.Id, pump.Id);
        (await _repo.GetAsync(null, null, null, null)).Select(c => c.Id).Should().Equal(log.Id);

        await _repo.DeleteWrittenAsync(DataSources.GoogleHealthConnector, [log.Id], WriteOrigin.Live);

        (await _repo.GetAsync(null, null, null, null)).Select(c => c.Id).Should().Equal(pump.Id);
    }

    [Fact]
    public async Task GetMealCandidatesAsync_NeverOffersAFoodLogsIntake()
    {
        var at = DateTime.UtcNow;
        var pump = await _repo.CreateAsync(new CarbIntake { Timestamp = at, DataSource = "pump", Carbs = 50.0 }, WriteOrigin.Live);
        await FoodLogAsync(at, FoodLogCarbs.Live(Guid.CreateVersion7()));
        await FoodLogAsync(at, FoodLogCarbs.Held(Guid.CreateVersion7()));

        var candidates = await _repo.GetMealCandidatesAsync(at.AddHours(-1), at.AddHours(1), demo: false);

        candidates.Select(c => c.Id).Should().Equal(pump.Id);
    }

    [Fact]
    public async Task CountAsync_ExcludesNonPrimaryDuplicates()
    {
        var timestamp = DateTime.UtcNow;

        // The same meal imported by two connectors (e.g. MyLife pump data that
        // also flows through Glooko) — two distinct rows.
        var primary = await _repo.CreateAsync(new CarbIntake
        {
            Timestamp = timestamp,
            DataSource = "mylife-connector",
            LegacyId = "mylife-1",
            Carbs = 50.0,
        }, WriteOrigin.Live);
        var duplicate = await _repo.CreateAsync(new CarbIntake
        {
            Timestamp = timestamp,
            DataSource = "glooko-connector",
            LegacyId = "glooko-1",
            Carbs = 50.0,
        }, WriteOrigin.Live);

        // Dedup links them into one canonical group; the Glooko row is non-primary.
        await DuplicateGroups.LinkAsync(_context, RecordType.CarbIntake, primary.Id, duplicate.Id);

        // GetAsync already drops the non-primary duplicate; CountAsync must agree
        // so pagination totals match the returned rows.
        var fetched = (await _repo.GetAsync(
            from: null, to: null, device: null, source: null)).ToList();
        var count = await _repo.CountAsync(from: null, to: null, device: null, source: null);

        fetched.Should().HaveCount(1);
        count.Should().Be(1);
    }

    [Fact]
    public async Task BulkCreateAsync_WithIntraBatchSyncIdentifierCollision_DeduplicatesToLatest()
    {
        var timestamp = DateTime.UtcNow;
        var results = await _repo.BulkCreateAsync(new[]
        {
            new CarbIntake { Timestamp = timestamp, DataSource = "aaps", SyncIdentifier = "sync-1", Carbs = 30.0 },
            new CarbIntake { Timestamp = timestamp, DataSource = "aaps", SyncIdentifier = "sync-1", Carbs = 42.0 },
        }, WriteOrigin.Live);

        var dbCount = await _context.CarbIntakes.CountAsync();
        dbCount.Should().Be(1);
        var only = await _context.CarbIntakes.FirstAsync();
        only.Carbs.Should().Be(42.0);
    }
}
