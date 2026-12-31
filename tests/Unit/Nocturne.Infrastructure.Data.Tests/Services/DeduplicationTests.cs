using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Services;

/// <summary>
/// Unit tests for deduplication (the linker and the admin full run), focusing on basal type deduplication.
/// When a Basal and Temp Basal occur at the same time, the deduplication service
/// should group them together and prefer Temp Basal as the merged type.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Deduplication")]
public class DeduplicationTests : IDisposable
{
    private static readonly Guid TestTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private readonly SqliteTestDatabase _db;

    public DeduplicationTests()
    {
        // Create in-memory SQLite database for testing
        _db = TestDbContextFactory.CreateSqliteWithTenant(TestTenantId);
    }

    #region StateSpan Deduplication Tests

    [Fact]
    public async Task AFullRun_ShouldDeduplicateStateSpansAcrossBucketBoundaries()
    {
        // Arrange
        await using var context = _db.CreateContext();
        context.TenantId = TestTenantId;
        var service = new Modules(context.AsFactory());

        // Create timestamps that straddle a 30-second bucket boundary
        // Bucket size is 30,000ms, so bucket boundaries are at multiples of 30,000
        var bucketBoundary = 30000L * 1000; // Timestamp at bucket boundary
        var glookoTimestamp = bucketBoundary - 5000; // 5 seconds before boundary (bucket 999)
        var mylifeTimestamp = bucketBoundary + 5000; // 5 seconds after boundary (bucket 1000)

        // These are only 10 seconds apart but in different buckets!
        // They should still be deduplicated because they're within the 30-second window

        var glookoStateSpan = CreateTestStateSpan(
            category: StateSpanCategory.PumpMode,
            state: "Active",
            startMills: glookoTimestamp,
            source: "glooko-connector"
        );

        var mylifeStateSpan = CreateTestStateSpan(
            category: StateSpanCategory.PumpMode,
            state: "Active",
            startMills: mylifeTimestamp,
            source: "mylife-connector"
        );

        context.StateSpans.AddRange(
            StateSpanMapper.ToEntity(glookoStateSpan),
            StateSpanMapper.ToEntity(mylifeStateSpan)
        );
        await context.SaveChangesAsync();

        // Act
        var result = await service.RunFullAsync();

        // Assert
        result.Success.Should().BeTrue();
        result.StateSpansProcessed.Should().Be(2);

        // Both should be grouped together despite being in different buckets
        var linkedRecords = await context.LinkedRecords
            .Where(lr => lr.RecordType == "statespan")
            .OrderBy(lr => lr.SourceTimestamp)
            .ToListAsync();

        linkedRecords.Should().HaveCount(2, "both state spans should be linked");
        linkedRecords.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(1,
            "both state spans should share the same canonical ID because they are within 30 seconds and have the same category/state");

        // Verify the sources are different
        linkedRecords.Select(lr => lr.DataSource).Should().BeEquivalentTo(
            new[] { "glooko-connector", "mylife-connector" },
            "the two linked records should be from different sources");
    }

    [Fact]
    public async Task AFullRun_ShouldNotDeduplicateStateSpansWithDifferentStates()
    {
        // Arrange
        await using var context = _db.CreateContext();
        context.TenantId = TestTenantId;
        var service = new Modules(context.AsFactory());

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var stateSpan1 = CreateTestStateSpan(
            category: StateSpanCategory.PumpMode,
            state: "Active",
            startMills: timestamp,
            source: "glooko-connector"
        );

        var stateSpan2 = CreateTestStateSpan(
            category: StateSpanCategory.PumpMode,
            state: "Suspended",  // Different state
            startMills: timestamp + 1000,
            source: "mylife-connector"
        );

        context.StateSpans.AddRange(
            StateSpanMapper.ToEntity(stateSpan1),
            StateSpanMapper.ToEntity(stateSpan2)
        );
        await context.SaveChangesAsync();

        // Act
        var result = await service.RunFullAsync();

        // Assert
        result.Success.Should().BeTrue();
        result.StateSpansProcessed.Should().Be(2);

        // They should NOT be grouped because they have different states
        var linkedRecords = await context.LinkedRecords
            .Where(lr => lr.RecordType == "statespan")
            .ToListAsync();

        linkedRecords.Should().HaveCount(2);
        linkedRecords.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(2,
            "state spans with different states should not be grouped together");
    }

    #endregion

    #region TempBasal Deduplication Tests

    [Fact]
    public async Task AFullRun_ShouldGroupTempBasals_FromDifferentConnectors()
    {
        // Arrange
        await using var context = _db.CreateContext();
        context.TenantId = TestTenantId;
        var service = new Modules(context.AsFactory());

        var timestamp = new DateTime(2025, 6, 15, 10, 0, 0, DateTimeKind.Utc);

        // Simulate Glooko and MyLife writing the same basal event
        var glookoTempBasal = CreateTestTempBasalEntity(
            startTimestamp: timestamp,
            rate: 1.2,
            origin: "Scheduled",
            dataSource: "glooko-connector",
            legacyId: "glooko_scheduledbasal_123"
        );
        var mylifeTempBasal = CreateTestTempBasalEntity(
            startTimestamp: timestamp.AddSeconds(2), // 2 seconds later
            rate: 1.2,
            origin: "Scheduled",
            dataSource: "mylife-connector",
            legacyId: "mylife_basal_456"
        );

        context.TempBasals.AddRange(glookoTempBasal, mylifeTempBasal);
        await context.SaveChangesAsync();

        // Act
        var result = await service.RunFullAsync();

        // Assert
        result.Success.Should().BeTrue();
        result.TempBasalsProcessed.Should().Be(2);

        var linkedRecords = await context.LinkedRecords
            .Where(lr => lr.RecordType == "tempbasal")
            .ToListAsync();
        linkedRecords.Should().HaveCount(2);
        linkedRecords.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(1,
            "both temp basals should share the same canonical ID");
        linkedRecords.Select(lr => lr.DataSource).Should().BeEquivalentTo(
            new[] { "glooko-connector", "mylife-connector" });

        result.DuplicateGroupsFound.Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task AFullRun_ShouldNotGroupTempBasals_WithDifferentRates()
    {
        // Arrange
        await using var context = _db.CreateContext();
        context.TenantId = TestTenantId;
        var service = new Modules(context.AsFactory());

        var timestamp = new DateTime(2025, 6, 15, 10, 0, 0, DateTimeKind.Utc);

        var tempBasal1 = CreateTestTempBasalEntity(
            startTimestamp: timestamp,
            rate: 1.2,
            origin: "Scheduled",
            dataSource: "glooko-connector"
        );
        var tempBasal2 = CreateTestTempBasalEntity(
            startTimestamp: timestamp.AddSeconds(5),
            rate: 0.8, // Different rate
            origin: "Scheduled",
            dataSource: "mylife-connector"
        );

        context.TempBasals.AddRange(tempBasal1, tempBasal2);
        await context.SaveChangesAsync();

        // Act
        var result = await service.RunFullAsync();

        // Assert
        result.Success.Should().BeTrue();
        result.TempBasalsProcessed.Should().Be(2);

        var linkedRecords = await context.LinkedRecords
            .Where(lr => lr.RecordType == "tempbasal")
            .ToListAsync();
        linkedRecords.Should().HaveCount(2);
        linkedRecords.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(2,
            "temp basals with different rates should not be grouped");
    }

    [Fact]
    public async Task AFullRun_ShouldGroupTempBasals_WithDifferentOrigins()
    {
        // Arrange — origin should NOT prevent cross-connector deduplication
        await using var context = _db.CreateContext();
        context.TenantId = TestTenantId;
        var service = new Modules(context.AsFactory());

        var timestamp = new DateTime(2025, 6, 15, 10, 0, 0, DateTimeKind.Utc);

        var scheduledBasal = CreateTestTempBasalEntity(
            startTimestamp: timestamp,
            rate: 1.2,
            origin: "Scheduled",
            dataSource: "glooko-connector"
        );
        var algorithmBasal = CreateTestTempBasalEntity(
            startTimestamp: timestamp.AddSeconds(5),
            rate: 1.2, // Same rate
            origin: "Algorithm", // Different origin — should still group
            dataSource: "mylife-connector"
        );

        context.TempBasals.AddRange(scheduledBasal, algorithmBasal);
        await context.SaveChangesAsync();

        // Act
        var result = await service.RunFullAsync();

        // Assert
        result.Success.Should().BeTrue();

        var linkedRecords = await context.LinkedRecords
            .Where(lr => lr.RecordType == "tempbasal")
            .ToListAsync();
        linkedRecords.Should().HaveCount(2);
        linkedRecords.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(1,
            "temp basals with different origins but same rate should be grouped for cross-connector dedup");
    }

    [Fact]
    public async Task AFullRun_ShouldNotGroupTempBasals_OutsideTimeWindow()
    {
        // Arrange
        await using var context = _db.CreateContext();
        context.TenantId = TestTenantId;
        var service = new Modules(context.AsFactory());

        var timestamp = new DateTime(2025, 6, 15, 10, 0, 0, DateTimeKind.Utc);

        var tempBasal1 = CreateTestTempBasalEntity(
            startTimestamp: timestamp,
            rate: 1.2,
            origin: "Scheduled",
            dataSource: "glooko-connector"
        );
        var tempBasal2 = CreateTestTempBasalEntity(
            startTimestamp: timestamp.AddMinutes(15), // well outside the 10-minute wide window
            rate: 1.2,
            origin: "Scheduled",
            dataSource: "mylife-connector"
        );

        context.TempBasals.AddRange(tempBasal1, tempBasal2);
        await context.SaveChangesAsync();

        // Act
        var result = await service.RunFullAsync();

        // Assert
        result.Success.Should().BeTrue();

        var linkedRecords = await context.LinkedRecords
            .Where(lr => lr.RecordType == "tempbasal")
            .ToListAsync();
        linkedRecords.Should().HaveCount(2);
        linkedRecords.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(2,
            "temp basals outside the time window should not be grouped");
    }

    [Fact]
    public async Task AFullRun_ShouldHandleSingleTempBasalEntity_WithoutError()
    {
        // Arrange
        await using var context = _db.CreateContext();
        context.TenantId = TestTenantId;
        var service = new Modules(context.AsFactory());

        var tempBasal = CreateTestTempBasalEntity(
            startTimestamp: new DateTime(2025, 6, 15, 10, 0, 0, DateTimeKind.Utc),
            rate: 1.2,
            origin: "Scheduled",
            dataSource: "glooko-connector"
        );

        context.TempBasals.Add(tempBasal);
        await context.SaveChangesAsync();

        // Act
        var result = await service.RunFullAsync();

        // Assert
        result.Success.Should().BeTrue();
        result.TempBasalsProcessed.Should().Be(1);
        // Single record should not be a duplicate group
        var linkedRecords = await context.LinkedRecords
            .Where(lr => lr.RecordType == "tempbasal")
            .ToListAsync();
        linkedRecords.Should().HaveCount(1);
    }

    #endregion

    #region Batch Deduplication Tests

    [Fact]
    public async Task DeduplicateBatchAsync_LinksAllRecordsWithDistinctTimestamps()
    {
        // Arrange
        await using var context = _db.CreateContext();
        context.TenantId = TestTenantId;
        var service = new Modules(context.AsFactory());

        var baseTime = new DateTime(2025, 6, 15, 10, 0, 0, DateTimeKind.Utc);

        var tb1 = CreateTestTempBasalEntity(startTimestamp: baseTime, rate: 1.0, origin: "Scheduled", dataSource: "test-connector");
        var tb2 = CreateTestTempBasalEntity(startTimestamp: baseTime.AddMinutes(2), rate: 1.5, origin: "Scheduled", dataSource: "test-connector");
        var tb3 = CreateTestTempBasalEntity(startTimestamp: baseTime.AddMinutes(4), rate: 2.0, origin: "Scheduled", dataSource: "test-connector");

        context.TempBasals.AddRange(tb1, tb2, tb3);
        await context.SaveChangesAsync();

        var inputs = new List<DeduplicationInput>
        {
            ToDeduplicationInput(tb1),
            ToDeduplicationInput(tb2),
            ToDeduplicationInput(tb3)
        };

        // Act
        var result = await service.DeduplicateBatchAsync(RecordType.TempBasal, inputs);

        // Assert
        result.Processed.Should().Be(3);
        result.GroupsCreated.Should().Be(3);
        result.RecordsLinked.Should().Be(3);

        var linkedRecords = await context.LinkedRecords.ToListAsync();
        linkedRecords.Should().HaveCount(3);
        linkedRecords.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(3);
    }

    [Fact]
    public async Task DeduplicateBatchAsync_GroupsDuplicatesWithinTimeWindow()
    {
        // Arrange
        await using var context = _db.CreateContext();
        context.TenantId = TestTenantId;
        var service = new Modules(context.AsFactory());

        var baseTime = new DateTime(2025, 6, 15, 10, 0, 0, DateTimeKind.Utc);

        var tb1 = CreateTestTempBasalEntity(startTimestamp: baseTime, rate: 1.5, origin: "Scheduled", dataSource: "glooko-connector");
        var tb2 = CreateTestTempBasalEntity(startTimestamp: baseTime.AddSeconds(5), rate: 1.5, origin: "Scheduled", dataSource: "mylife-connector");

        context.TempBasals.AddRange(tb1, tb2);
        await context.SaveChangesAsync();

        var inputs = new List<DeduplicationInput>
        {
            ToDeduplicationInput(tb1),
            ToDeduplicationInput(tb2)
        };

        // Act
        var result = await service.DeduplicateBatchAsync(RecordType.TempBasal, inputs);

        // Assert
        result.DuplicateGroups.Should().BeGreaterThanOrEqualTo(1);

        var linkedRecords = await context.LinkedRecords.ToListAsync();
        linkedRecords.Should().HaveCount(2);
        linkedRecords.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(1,
            "both temp basals should share the same canonical ID");
    }

    [Fact]
    public async Task DeduplicateBatchAsync_ChunksLargeBatch_AndMergesAcrossChunkBoundary()
    {
        // A connector backfill can hand the dedup pass thousands of records spanning a wide
        // time window. DeduplicateBatchAsync sorts by event time and slices into DedupChunkSize
        // (500) chunks so each matching-window query stays narrow. This guards two things:
        // (1) the whole batch is processed across chunks, and (2) a duplicate pair that lands on
        // opposite sides of a chunk boundary still merges — the later chunk's window query
        // re-reads the earlier chunk's freshly-written link.
        await using var context = _db.CreateContext();
        context.TenantId = TestTenantId;
        var service = new Modules(context.AsFactory());

        var baseTime = new DateTime(2025, 6, 15, 10, 0, 0, DateTimeKind.Utc);

        // 500 distinct records, 1 minute apart (well outside the 30s window), distinct rates.
        // After sorting these occupy the first chunk (indices 0..499); the last of them is the
        // partner for the boundary-straddling duplicate below.
        var entities = new List<TempBasalEntity>();
        for (var i = 0; i < 500; i++)
        {
            entities.Add(CreateTestTempBasalEntity(
                startTimestamp: baseTime.AddMinutes(i),
                rate: 1.0 + i, // 1.0 spacing >> 0.05 tolerance, so no accidental matches
                origin: "Scheduled",
                dataSource: "glooko-connector"));
        }

        // Duplicate of the 500th record (same rate, 5s later) from another connector. Sorted by
        // time it lands at index 500 — the first record of the second chunk — so the matching
        // partner sits in the previous chunk.
        var partner = entities[499];
        var boundaryDuplicate = CreateTestTempBasalEntity(
            startTimestamp: partner.Timestamp.AddSeconds(5),
            rate: partner.Rate!.Value,
            origin: "Scheduled",
            dataSource: "mylife-connector");
        entities.Add(boundaryDuplicate);

        context.TempBasals.AddRange(entities);
        await context.SaveChangesAsync();

        // Feed inputs with the boundary duplicate out of time order to prove the sort, not the
        // input order, is what places records into chunks.
        var inputs = entities.Select(ToDeduplicationInput).ToList();

        // Act
        var result = await service.DeduplicateBatchAsync(RecordType.TempBasal, inputs);

        // Assert
        result.Processed.Should().Be(501);
        result.RecordsLinked.Should().Be(501, "every record links even when the batch spans multiple chunks");
        result.Joined.Should().BeEmpty("the batch started every group, also the one a later chunk added to");

        var linkedRecords = await context.LinkedRecords.ToListAsync();
        linkedRecords.Should().HaveCount(501);
        linkedRecords.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(500,
            "the cross-chunk duplicate pair collapses into a single canonical group");

        var partnerCanonical = linkedRecords.Single(lr => lr.RecordId == partner.Id).CanonicalId;
        var duplicateCanonical = linkedRecords.Single(lr => lr.RecordId == boundaryDuplicate.Id).CanonicalId;
        duplicateCanonical.Should().Be(partnerCanonical,
            "a duplicate straddling a chunk boundary must still share its partner's canonical ID");
    }

    [Fact]
    public async Task DeduplicateBatchAsync_SkipsAlreadyLinkedRecords()
    {
        // Arrange
        await using var context = _db.CreateContext();
        context.TenantId = TestTenantId;
        var service = new Modules(context.AsFactory());

        var baseTime = new DateTime(2025, 6, 15, 10, 0, 0, DateTimeKind.Utc);
        var tb = CreateTestTempBasalEntity(startTimestamp: baseTime, rate: 1.2, origin: "Scheduled", dataSource: "test-connector");

        context.TempBasals.Add(tb);
        await context.SaveChangesAsync();

        // Manually add a linked record for it
        context.LinkedRecords.Add(new LinkedRecordEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestTenantId,
            CanonicalId = Guid.CreateVersion7(),
            RecordType = "tempbasal",
            RecordId = tb.Id,
            SourceTimestamp = new DateTimeOffset(tb.Timestamp, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            DataSource = tb.DataSource ?? DeduplicationInput.UnknownDataSource,
            IsPrimary = true,
            SysCreatedAt = DateTime.UtcNow
        });
        await context.SaveChangesAsync();

        var inputs = new List<DeduplicationInput> { ToDeduplicationInput(tb) };

        // Act
        var result = await service.DeduplicateBatchAsync(RecordType.TempBasal, inputs);

        // Assert
        result.RecordsLinked.Should().Be(0, "no new links should be created for already-linked records");

        var linkedRecords = await context.LinkedRecords.ToListAsync();
        linkedRecords.Should().HaveCount(1, "still only the original linked record");
    }

    [Fact]
    public async Task DeduplicateBatchAsync_HandlesIntraBatchDedup()
    {
        // Arrange
        await using var context = _db.CreateContext();
        context.TenantId = TestTenantId;
        var service = new Modules(context.AsFactory());

        var baseTime = new DateTime(2025, 6, 15, 10, 0, 0, DateTimeKind.Utc);

        // Same timestamp and same rate — duplicates within the batch
        var tb1 = CreateTestTempBasalEntity(startTimestamp: baseTime, rate: 1.5, origin: "Scheduled", dataSource: "glooko-connector");
        var tb2 = CreateTestTempBasalEntity(startTimestamp: baseTime, rate: 1.5, origin: "Scheduled", dataSource: "mylife-connector");

        context.TempBasals.AddRange(tb1, tb2);
        await context.SaveChangesAsync();

        var inputs = new List<DeduplicationInput>
        {
            ToDeduplicationInput(tb1),
            ToDeduplicationInput(tb2)
        };

        // Act
        var result = await service.DeduplicateBatchAsync(RecordType.TempBasal, inputs);

        // Assert
        var linkedRecords = await context.LinkedRecords.ToListAsync();
        linkedRecords.Should().HaveCount(2);
        linkedRecords.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(1,
            "both records should share the same canonical ID");
        linkedRecords.Count(lr => lr.IsPrimary).Should().Be(1,
            "exactly one record should be marked as primary");
    }

    [Fact]
    public async Task DeduplicateBatchAsync_MatchesExistingCanonicalGroups()
    {
        // Arrange
        await using var context = _db.CreateContext();
        context.TenantId = TestTenantId;
        var service = new Modules(context.AsFactory());

        var baseTime = new DateTime(2025, 6, 15, 10, 0, 0, DateTimeKind.Utc);

        // First record — creates a canonical group
        var tbA = CreateTestTempBasalEntity(startTimestamp: baseTime, rate: 1.5, origin: "Scheduled", dataSource: "glooko-connector");
        context.TempBasals.Add(tbA);
        await context.SaveChangesAsync();

        var inputsA = new List<DeduplicationInput> { ToDeduplicationInput(tbA) };
        (await service.DeduplicateBatchAsync(RecordType.TempBasal, inputsA)).Joined.Should().BeEmpty();

        // Second record — within 30s of A, same rate, should match A's canonical group
        var tbB = CreateTestTempBasalEntity(startTimestamp: baseTime.AddSeconds(10), rate: 1.5, origin: "Scheduled", dataSource: "mylife-connector");
        context.TempBasals.Add(tbB);
        await context.SaveChangesAsync();

        var inputsB = new List<DeduplicationInput> { ToDeduplicationInput(tbB) };

        // Act
        var result = await service.DeduplicateBatchAsync(RecordType.TempBasal, inputsB);

        // Assert
        result.Joined.Should().Equal(tbB.Id);
        var linkedRecords = await context.LinkedRecords.ToListAsync();
        linkedRecords.Should().HaveCount(2);
        linkedRecords.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(1,
            "B should be linked to A's existing canonical group");
    }

    [Fact]
    public async Task DeduplicateBatchAsync_DoesNotPromoteToPrimary_WhenCanonicalAlreadyExists()
    {
        await using var context = _db.CreateContext();
        context.TenantId = TestTenantId;
        var service = new Modules(context.AsFactory());

        var baseTime = new DateTime(2025, 6, 15, 10, 0, 0, DateTimeKind.Utc);

        var tbA = CreateTestTempBasalEntity(startTimestamp: baseTime, rate: 1.5, origin: "Scheduled", dataSource: "carelink-connector");
        context.TempBasals.Add(tbA);
        await context.SaveChangesAsync();
        await service.DeduplicateBatchAsync(RecordType.TempBasal, new List<DeduplicationInput> { ToDeduplicationInput(tbA) });

        var tbB = CreateTestTempBasalEntity(startTimestamp: baseTime.AddSeconds(10), rate: 1.5, origin: "Scheduled", dataSource: "mylife-connector");
        context.TempBasals.Add(tbB);
        await context.SaveChangesAsync();
        await service.DeduplicateBatchAsync(RecordType.TempBasal, new List<DeduplicationInput> { ToDeduplicationInput(tbB) });

        var linked = await context.LinkedRecords.OrderBy(lr => lr.SourceTimestamp).ToListAsync();
        linked.Should().HaveCount(2);
        linked[0].RecordId.Should().Be(tbA.Id);
        linked[0].IsPrimary.Should().BeTrue("A is the only member when first inserted");
        linked[1].RecordId.Should().Be(tbB.Id);
        linked[1].IsPrimary.Should().BeFalse("B joining A's group does not take it from a record of its own rank");
    }

    [Fact]
    public async Task DeduplicateBatchAsync_HandlesMixedBatch_NewExistingAndIntraBatch()
    {
        await using var context = _db.CreateContext();
        context.TenantId = TestTenantId;
        var service = new Modules(context.AsFactory());

        var baseTime = new DateTime(2025, 6, 15, 10, 0, 0, DateTimeKind.Utc);

        // Seed: pre-existing canonical group via prior batch
        var existing = CreateTestTempBasalEntity(startTimestamp: baseTime, rate: 1.5, origin: "Scheduled", dataSource: "carelink-connector");
        context.TempBasals.Add(existing);
        await context.SaveChangesAsync();
        await service.DeduplicateBatchAsync(RecordType.TempBasal, new List<DeduplicationInput> { ToDeduplicationInput(existing) });

        // New batch:
        //   tbMatchExisting: matches existing canonical → joins it, IsPrimary=false
        //   tbNew1 + tbNew2: same time + rate → intra-batch dedup → one canonical, one primary
        //   tbStandalone: distinct time + rate → new canonical, IsPrimary=true
        var tbMatchExisting = CreateTestTempBasalEntity(startTimestamp: baseTime.AddSeconds(5), rate: 1.5, origin: "Scheduled", dataSource: "mylife-connector");
        var tbNew1 = CreateTestTempBasalEntity(startTimestamp: baseTime.AddMinutes(10), rate: 2.0, origin: "Scheduled", dataSource: "carelink-connector");
        var tbNew2 = CreateTestTempBasalEntity(startTimestamp: baseTime.AddMinutes(10).AddSeconds(2), rate: 2.0, origin: "Scheduled", dataSource: "mylife-connector");
        var tbStandalone = CreateTestTempBasalEntity(startTimestamp: baseTime.AddMinutes(20), rate: 0.5, origin: "Scheduled", dataSource: "carelink-connector");

        context.TempBasals.AddRange(tbMatchExisting, tbNew1, tbNew2, tbStandalone);
        await context.SaveChangesAsync();

        var inputs = new List<DeduplicationInput>
        {
            ToDeduplicationInput(tbMatchExisting),
            ToDeduplicationInput(tbNew1),
            ToDeduplicationInput(tbNew2),
            ToDeduplicationInput(tbStandalone),
        };

        var result = await service.DeduplicateBatchAsync(RecordType.TempBasal, inputs);

        result.Processed.Should().Be(4);
        result.RecordsLinked.Should().Be(4);
        result.GroupsCreated.Should().Be(2, "tbNew1+tbNew2 share one new canonical; tbStandalone is another new canonical");

        var linked = await context.LinkedRecords.ToListAsync();
        linked.Should().HaveCount(5, "1 seed + 4 new");

        var canonicalCounts = linked.GroupBy(lr => lr.CanonicalId).ToDictionary(g => g.Key, g => g.ToList());
        canonicalCounts.Should().HaveCount(3, "existing + intra-batch group + standalone");

        foreach (var (canonicalId, members) in canonicalCounts)
        {
            members.Count(m => m.IsPrimary).Should().Be(1, $"canonical {canonicalId} should have exactly one primary");
        }

        var matchExistingLink = linked.Single(lr => lr.RecordId == tbMatchExisting.Id);
        matchExistingLink.IsPrimary.Should().BeFalse("joining a group does not take it from a record of the same rank");
    }

    [Fact]
    public async Task DeduplicateBatchAsync_ReturnsEmptyResultForEmptyBatch()
    {
        // Arrange
        await using var context = _db.CreateContext();
        context.TenantId = TestTenantId;
        var service = new Modules(context.AsFactory());

        // Act
        var result = await service.DeduplicateBatchAsync(RecordType.TempBasal, new List<DeduplicationInput>());

        // Assert
        result.Processed.Should().Be(0);
        result.GroupsCreated.Should().Be(0);
        result.RecordsLinked.Should().Be(0);
        result.DuplicateGroups.Should().Be(0);
    }

    #endregion

    #region Wide Matching Window Tests

    [Fact]
    public async Task DeduplicateBatchAsync_MatchesCrossSourceBolus_PastTheTightWindow()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        // Two connectors reporting the same pump whose clocks have drifted 64 seconds apart.
        var mylife = CreateBolus(WideBase, 2.0, "mylife-connector");
        var glooko = CreateBolus(WideBase + 64_000, 2.0, "glooko-connector");
        context.Boluses.AddRange(mylife, glooko);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(mylife)]);
        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(glooko)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Should().HaveCount(2);
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(1,
            "the same dose reported by two connectors is one event even after the clocks drift apart");
        links.Count(lr => lr.IsPrimary).Should().Be(1, "exactly one record in the group is primary");
    }

    [Fact]
    public async Task DeduplicateBatchAsync_MatchesCrossSourceDeviceEvent_PastTheTightWindow()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        var mylife = CreateDeviceEvent(WideBase, "SiteChange", "mylife-connector");
        var glooko = CreateDeviceEvent(WideBase + 64_000, "SiteChange", "glooko-connector");
        context.DeviceEvents.AddRange(mylife, glooko);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.DeviceEvent, [ToInput(mylife)]);
        await service.DeduplicateBatchAsync(RecordType.DeviceEvent, [ToInput(glooko)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Should().HaveCount(2);
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(1);
        links.Count(lr => lr.IsPrimary).Should().Be(1);
    }

    [Fact]
    public async Task DeduplicateBatchAsync_MatchesCrossSourceCarbIntake_PastTheTightWindow()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        var mylife = CreateCarbIntake(WideBase, 45, "mylife-connector");
        var glooko = CreateCarbIntake(WideBase + 64_000, 45, "glooko-connector");
        context.CarbIntakes.AddRange(mylife, glooko);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.CarbIntake, [ToInput(mylife)]);
        await service.DeduplicateBatchAsync(RecordType.CarbIntake, [ToInput(glooko)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Should().HaveCount(2);
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(1);
        links.Count(lr => lr.IsPrimary).Should().Be(1);
    }

    /// <summary>No client holds a held food log, so the first carbs beside it start the group clients hold.</summary>
    [Fact]
    public async Task DeduplicateBatchAsync_CarbsBesideAHeldFoodLog_JoinNoGroupClientsHold()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        var log = CreateCarbIntake(WideBase, 45, DataSources.GoogleHealthConnector);
        log.SyncIdentifier = FoodLogCarbs.Held(Guid.CreateVersion7());
        var pump = CreateCarbIntake(WideBase, 45, DataSources.MyLifeConnector);
        var second = CreateCarbIntake(WideBase, 45, DataSources.GlookoConnector);
        context.CarbIntakes.AddRange(log, pump, second);
        await context.SaveChangesAsync();
        await service.DeduplicateBatchAsync(RecordType.CarbIntake, [ToInput(log)]);

        (await service.DeduplicateBatchAsync(RecordType.CarbIntake, [ToInput(pump)])).Joined.Should().BeEmpty();
        (await service.DeduplicateBatchAsync(RecordType.CarbIntake, [ToInput(second)])).Joined.Should().Equal(second.Id);

        (await context.LinkedRecords.AsNoTracking().Select(lr => lr.CanonicalId).Distinct().CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(30_000, false, 1)]
    [InlineData(30_001, false, 2)]
    [InlineData(30_000, true, 1)]
    [InlineData(30_001, true, 2)]
    public async Task DeduplicateBatchAsync_PinsTightWindowEdge(long offsetMillis, bool laterFirst, int expectedGroups)
    {
        // Both records carry the same source, so the wide window can never rescue the just-past
        // case: only the tight window's inclusive bound decides the outcome. That pair is Tidepool
        // carbs because their same-source pairs tight-merge anywhere in the window
        // (DuplicateMatching.RepeatReachMillis). Separate batches so the
        // second record matches through the persisted link rather than intra-batch state.
        // laterFirst flips which end of the window the second record has to reach across.
        await using var context = NewContext();
        var service = CreateService(context);

        var earlier = CreateCarbIntake(WideBase, 45, "tidepool-connector");
        var later = CreateCarbIntake(WideBase + offsetMillis, 45, "tidepool-connector");
        context.CarbIntakes.AddRange(earlier, later);
        await context.SaveChangesAsync();

        var (first, second) = laterFirst ? (later, earlier) : (earlier, later);
        await service.DeduplicateBatchAsync(RecordType.CarbIntake, [ToInput(first)]);
        await service.DeduplicateBatchAsync(RecordType.CarbIntake, [ToInput(second)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(expectedGroups);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeduplicateBatchAsync_ImportedDoseAndTheSameDoseUploadedDirectly_ShareOneGroup(bool importedFirst)
    {
        await using var context = NewContext();
        var service = CreateService(context);

        var imported = CreateBolus(WideBase, 2.0, DataSources.NightscoutApiImport);
        var direct = CreateBolus(WideBase + 5_000, 2.0, null);
        context.Boluses.AddRange(imported, direct);
        await context.SaveChangesAsync();

        var (first, second) = importedFirst ? (imported, direct) : (direct, imported);
        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(first)]);
        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(second)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Should().HaveCount(2);
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(1);
    }

    [Theory]
    [InlineData(new string[0], false)]
    [InlineData(new[] { DataSources.GlookoConnector }, true)]
    [InlineData(new[] { DataSources.GlookoConnector, DataSources.TidepoolConnector }, true)]
    [InlineData(new[] { DataSources.GlookoConnector, DataSources.MongoDbImport }, false)]
    [InlineData(new[] { DataSources.NightscoutApiImport }, false)]
    [InlineData(new[] { DeduplicationInput.UnknownDataSource }, false)]
    public void ACanonicalGroupEstablishesCrossSourceProvenanceOnlyWhenEverySourceCan(string[] sources, bool expected) =>
        DuplicateMatching.CanEstablishCrossSource(sources.ToHashSet()).Should().Be(expected);

    [Theory]
    [InlineData(DataSources.NightscoutApiImport, 5_000, 1)]
    [InlineData(DataSources.MongoDbImport, 5_000, 1)]
    [InlineData(DataSources.NightscoutApiImport, 300_000, 2)]
    [InlineData(DataSources.MongoDbImport, 300_000, 2)]
    public async Task DeduplicateBatchAsync_ImportedDoseAndAConnectorDose_MergeOnlyInTheTightWindow(string import, long offsetMillis, int expectedGroups)
    {
        await using var context = NewContext();
        var service = CreateService(context);

        var imported = CreateBolus(WideBase, 2.0, import);
        var connector = CreateBolus(WideBase + offsetMillis, 2.0, DataSources.GlookoConnector);
        context.Boluses.AddRange(imported, connector);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(imported)]);
        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(connector)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(expectedGroups);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeduplicateBatchAsync_TwoImportedDosesTwentySecondsApart_StayTwoGroups(bool oneBatch)
    {
        await using var context = NewContext();
        var service = CreateService(context);

        var first = CreateBolus(WideBase, 2.0, DataSources.NightscoutApiImport);
        var second = CreateBolus(WideBase + 20_000, 2.0, DataSources.NightscoutApiImport);
        context.Boluses.AddRange(first, second);
        await context.SaveChangesAsync();

        if (oneBatch)
        {
            await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(first), ToInput(second)]);
        }
        else
        {
            await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(first)]);
            await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(second)]);
        }

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(2);
    }

    private const string Tidepool = "tidepool-connector";

    /// <summary>Stores and links <paramref name="batches"/> one after the other, and returns the group and the primary of each record.</summary>
    private async Task<Dictionary<Guid, (Guid Group, bool Primary)>> LinkAsync(NocturneDbContext context, params BolusEntity[][] batches)
    {
        var service = CreateService(context);
        foreach (var batch in batches)
        {
            context.Boluses.AddRange(batch.Where(b => context.Entry(b).State == EntityState.Detached));
            await context.SaveChangesAsync();
            await service.DeduplicateBatchAsync(RecordType.Bolus, [.. batch.Select(b => ToInput(b))]);
        }

        return await context.LinkedRecords.AsNoTracking().ToDictionaryAsync(l => l.RecordId, l => (l.CanonicalId, l.IsPrimary));
    }

    /// <summary>What the audit log holds of an act before the copies that a test links after it were stored.</summary>
    private static MutationAuditLogEntity PersonsAct(Guid record, string action, string? changes = null, string type = "Bolus") => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = TestTenantId,
        EntityType = type,
        EntityId = record,
        Action = action,
        ChangesJson = changes,
        ActorSubjectId = Guid.CreateVersion7(),
        AuthType = "SessionCookie",
        CreatedAt = DateTime.UtcNow.AddDays(-1),
    };

    /// <summary>Another source's copy shows the group, and either copy of Tidepool's is the one corrected.</summary>
    [Theory]
    [InlineData(0, 0.5, 0)]
    [InlineData(1, 0.5, 0)]
    [InlineData(0, 2.0, 3600)]
    [InlineData(1, 2.0, 3600)]
    public async Task ACorrectedCopyLeavesTheGroup_AndTheOneThatStillIsTheDoseShownStays(int corrected, double insulin, int secondsLater)
    {
        await using var context = NewContext();
        var other = CreateBolus(WideBase - 1_000, 2.0, "mylife-connector");
        // By id, which decides last: ids made in one millisecond have no order.
        BolusEntity[] copies = [.. new[] { CreateBolus(WideBase, 2.0, Tidepool), CreateBolus(WideBase, 2.0, Tidepool) }.OrderBy(b => b.Id)];
        await LinkAsync(context, [other], copies);

        copies[corrected].Insulin = insulin;
        copies[corrected].Timestamp = copies[corrected].Timestamp.AddSeconds(secondsLater);
        await context.SaveChangesAsync();
        await DeduplicationModules.Linker(context.AsFactory()).RelinkAsync(RecordType.Bolus, [.. copies.Select(c => ToInput(c))]);

        var links = await context.LinkedRecords.AsNoTracking().ToDictionaryAsync(l => l.RecordId);
        links[copies[corrected].Id].IsPrimary.Should().BeTrue();
        links[copies[1 - corrected].Id].CanonicalId.Should().Be(links[other.Id].CanonicalId);
        links.Values.Count(l => l.IsPrimary).Should().Be(2);
    }

    [Theory]
    [InlineData(0, 2.0)]
    [InlineData(10_000, 2.0)]
    [InlineData(10_000, 2.05)]
    [InlineData(300_000, 2.0)]
    public async Task CopiesOfATidepoolDose_ShareTheGroupOfAnotherSourcesCopy_WhicheverComesFirst(long offsetMillis, double insulin)
    {
        foreach (var order in new[] { 0, 1, 2, 3 })
        {
            await using var context = NewContext();
            var other = CreateBolus(WideBase + offsetMillis + order * 86_400_000L, insulin, "mylife-connector");
            var copies = Enumerable.Range(0, 3).Select(_ => CreateBolus(WideBase + order * 86_400_000L, 2.0, Tidepool)).ToArray();

            var links = await LinkAsync(context, order switch
            {
                0 => [[other], copies],
                1 => [copies, [other]],
                2 => [[copies[0], other, copies[1]], [copies[2]]],
                _ => [[copies[0]], [other], [copies[1]], [copies[2]]],
            });

            Guid[] ids = [other.Id, .. copies.Select(c => c.Id)];
            ids.Select(id => links[id].Group).Distinct().Should().ContainSingle($"order {order}");
            ids.Count(id => links[id].Primary).Should().Be(1);
        }
    }

    /// <summary>
    /// Carbs keep the wider rule: copies seconds apart are one entry too. The other source's clock is up to minutes away,
    /// and only the first copy reaches its record.
    /// </summary>
    [Theory]
    [InlineData(0, 0, 2)]
    [InlineData(-10_000, 0, 3)]
    [InlineData(-300_000, 0, 2)]
    [InlineData(-300_000, 0, 3)]
    [InlineData(-300_000, 20_000, 3)]
    [InlineData(300_000, 0, 3)]
    public async Task CopiesOfATidepoolCarbEntry_ShareTheGroupOfAnotherSourcesCopy_WhicheverComesFirst(
        long offsetMillis, long apartMillis, int count)
    {
        foreach (var order in new[] { 0, 1, 2 })
        {
            await using var context = NewContext();
            var at = WideBase + order * 86_400_000L;
            var other = CreateCarbIntake(at + offsetMillis, 45, "mylife-connector");
            var copies = Enumerable.Range(0, count).Select(i => CreateCarbIntake(at + (i == 0 ? 0 : apartMillis), 45, Tidepool)).ToArray();
            CarbIntakeEntity[][] batches = order switch
            {
                0 => [[other], copies],
                1 => [copies, [other]],
                _ => [[other], [copies[0]], copies[1..]],
            };
            foreach (var batch in batches)
            {
                context.CarbIntakes.AddRange(batch);
                await context.SaveChangesAsync();
                await CreateService(context).DeduplicateBatchAsync(RecordType.CarbIntake, [.. batch.Select(c => ToInput(c))]);
            }

            Guid[] ids = [other.Id, .. copies.Select(c => c.Id)];
            var links = await context.LinkedRecords.AsNoTracking().Where(l => ids.Contains(l.RecordId)).ToListAsync();
            links.Select(l => l.CanonicalId).Distinct().Should().ContainSingle($"order {order}");
            links.Count(l => l.IsPrimary).Should().Be(1);
        }
    }

    /// <summary>The later copy is seconds away, so the act is found beside it and not only at its time.</summary>
    [Theory]
    [InlineData("update", """{"Carbs":{"old":45,"new":20}}""", nameof(CarbIntakeEntity.Carbs))]
    [InlineData("update", """{"Timestamp":{"old":"2023-11-14T22:13:20Z","new":"2023-11-14T21:13:20Z"}}""", nameof(CarbIntakeEntity.Timestamp))]
    [InlineData("update", """{"AbsorptionTime":{"old":null,"new":180}}""", nameof(CarbIntakeEntity.AbsorptionTime))]
    [InlineData("restore", null, null)]
    public async Task ALateCopyOfCarbsAPersonChangedOrRestored_StaysHidden(string action, string? changes, string? edited)
    {
        await using var context = NewContext();
        var at = new DateTimeOffset(2023, 11, 14, 22, 13, 20, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var held = CreateCarbIntake(at, 45, Tidepool);
        context.CarbIntakes.Add(held);
        await context.SaveChangesAsync();
        await CreateService(context).DeduplicateBatchAsync(RecordType.CarbIntake, [ToInput(held)]);
        if (edited == nameof(CarbIntakeEntity.Carbs))
            held.Carbs = 20;
        if (edited == nameof(CarbIntakeEntity.Timestamp))
            held.Timestamp = held.Timestamp.AddHours(-1);
        held.EditedFields = edited is null ? null : [edited];
        context.MutationAuditLog.Add(PersonsAct(held.Id, action, changes, "CarbIntake"));
        var late = CreateCarbIntake(at + 10_000, 45, Tidepool);
        context.CarbIntakes.Add(late);
        await context.SaveChangesAsync();

        await CreateService(context).DeduplicateBatchAsync(RecordType.CarbIntake, [ToInput(late)]);

        (await context.LinkedRecords.AsNoTracking().SingleAsync(l => l.IsPrimary)).RecordId.Should().Be(held.Id);
    }

    /// <summary>Quick entries one after another are not one because each is close to the next.</summary>
    [Theory]
    [InlineData(25_000, 0)]
    [InlineData(0, 0.8)]
    public async Task ARowOfTidepoolCarbs_IsNotJoinedFromEndToEnd(long apartMillis, double apartGrams)
    {
        await using var context = NewContext();
        var row = Enumerable.Range(0, 3).Select(i => CreateCarbIntake(WideBase + i * apartMillis, 4 + i * apartGrams, Tidepool)).ToArray();
        context.CarbIntakes.AddRange(row);
        await context.SaveChangesAsync();

        await CreateService(context).DeduplicateBatchAsync(RecordType.CarbIntake, [.. row.Select(c => ToInput(c))]);

        (await context.LinkedRecords.CountAsync(l => l.IsPrimary)).Should().Be(2);
    }

    [Fact]
    public async Task TidepoolCarbsThatOnlyAnotherSourcesEntryLiesBetween_JoinIt()
    {
        await using var context = NewContext();
        foreach (var entry in new[]
        {
            CreateCarbIntake(WideBase, 45, "mylife-connector"), CreateCarbIntake(WideBase, 44.2, Tidepool), CreateCarbIntake(WideBase, 45.8, Tidepool),
        })
        {
            context.CarbIntakes.Add(entry);
            await context.SaveChangesAsync();
            await CreateService(context).DeduplicateBatchAsync(RecordType.CarbIntake, [ToInput(entry)]);
        }

        (await context.LinkedRecords.CountAsync(l => l.IsPrimary)).Should().Be(1);
    }

    /// <summary>
    /// Entries that joined one by one, the last through the second or through another source's entry. Judging one again
    /// takes none out, also when a person changed something else of it: an entry that left would count or be linked anew
    /// at each sync.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task JudgingARowOfCarbsAgain_LeavesItAsItJoined(bool throughAnotherSource, bool edited)
    {
        await using var context = NewContext();
        CarbIntakeEntity[] row = throughAnotherSource
            ? [CreateCarbIntake(WideBase, 45, "mylife-connector"), CreateCarbIntake(WideBase, 44.2, Tidepool), CreateCarbIntake(WideBase, 45.8, Tidepool)]
            : [.. Enumerable.Range(0, 3).Select(i => CreateCarbIntake(WideBase + i * 25_000, 4, Tidepool))];
        foreach (var entry in row)
        {
            context.CarbIntakes.Add(entry);
            await context.SaveChangesAsync();
            await CreateService(context).DeduplicateBatchAsync(RecordType.CarbIntake, [ToInput(entry)]);
        }

        if (edited)
        {
            row[0].EditedFields = [nameof(CarbIntakeEntity.AbsorptionTime)];
            await context.SaveChangesAsync();
        }

        async Task<List<(Guid, Guid, Guid, bool)>> LinksAsync() =>
            [.. (await context.LinkedRecords.AsNoTracking().OrderBy(l => l.RecordId).ToListAsync()).Select(l => (l.Id, l.RecordId, l.CanonicalId, l.IsPrimary))];
        var before = await LinksAsync();
        before.Where(l => l.Item4).Should().ContainSingle();

        await DeduplicationModules.Linker(context.AsFactory())
            .RelinkAsync(RecordType.CarbIntake, [.. row.Where(c => c.DataSource == Tidepool).Select(c => ToInput(c))]);

        (await LinksAsync()).Should().Equal(before);
    }

    /// <summary>The twin was stored before the restore, so the person saw it; the later one is a copy.</summary>
    [Fact]
    public async Task CarbsAPersonRestoredBesideATwin_StayApart()
    {
        await using var context = NewContext();
        CarbIntakeEntity[] entries = [CreateCarbIntake(WideBase, 45, Tidepool), CreateCarbIntake(WideBase + 10_000, 45, Tidepool)];
        context.CarbIntakes.AddRange(entries);
        await context.SaveChangesAsync();
        var before = DateTime.UtcNow.AddDays(-2);
        await context.CarbIntakes.ExecuteUpdateAsync(s => s.SetProperty(c => c.SysCreatedAt, before));
        context.MutationAuditLog.Add(PersonsAct(entries[0].Id, "restore", type: "CarbIntake"));
        await context.SaveChangesAsync();

        await CreateService(context).DeduplicateBatchAsync(RecordType.CarbIntake, [.. entries.Select(c => ToInput(c))]);

        (await context.LinkedRecords.CountAsync(l => l.IsPrimary)).Should().Be(2);
    }

    [Theory]
    [InlineData(40_000, 45)]
    [InlineData(0, 47)]
    public async Task TidepoolCarbsFurtherApartOrOfAnotherAmount_StayTwoEntries(long apartMillis, double carbs)
    {
        await using var context = NewContext();
        CarbIntakeEntity[] entries = [CreateCarbIntake(WideBase, 45, Tidepool), CreateCarbIntake(WideBase + apartMillis, carbs, Tidepool)];
        context.CarbIntakes.AddRange(entries);
        await context.SaveChangesAsync();

        await CreateService(context).DeduplicateBatchAsync(RecordType.CarbIntake, [.. entries.Select(c => ToInput(c))]);

        (await context.LinkedRecords.CountAsync(l => l.IsPrimary)).Should().Be(2);
    }

    [Fact]
    public async Task ACopyOfATidepoolDose_GoesToItsOwnGroup_NotToTheNeighboursCopy()
    {
        await using var context = NewContext();
        var first = CreateBolus(WideBase, 2.0, Tidepool);
        var second = CreateBolus(WideBase + 5_000, 2.0, Tidepool);
        var ofFirst = CreateBolus(WideBase - 5_000, 2.0, "mylife-connector");
        var ofSecond = CreateBolus(WideBase - 4_000, 2.0, "mylife-connector");
        var copy = CreateBolus(WideBase + 5_000, 2.0, Tidepool);

        var links = await LinkAsync(context, [ofFirst], [first], [second], [ofSecond], [copy]);

        links[copy.Id].Should().Be((links[second.Id].Group, false));
        links[first.Id].Group.Should().NotBe(links[second.Id].Group);
        links.Values.Count(l => l.Primary).Should().Be(2);
    }

    [Theory]
    [InlineData(nameof(BolusEntity.Insulin))]
    [InlineData(nameof(BolusEntity.Timestamp))]
    public async Task ADoseAPersonChanged_IsNoCopyOfADoseThatIsNowEqual(string edited)
    {
        await using var context = NewContext();
        var changed = CreateBolus(WideBase, 2.0, Tidepool);
        changed.EditedFields = [edited];
        var dose = CreateBolus(WideBase, 2.0, Tidepool);

        var links = await LinkAsync(context, [changed], [dose]);

        links.Values.Count(l => l.Primary).Should().Be(2);
    }

    [Fact]
    public async Task ALateCopyOfADoseAPersonChanged_StaysHiddenWithItsOtherCopies()
    {
        await using var context = NewContext();
        var changed = CreateBolus(WideBase, 2.0, Tidepool);
        var copy = CreateBolus(WideBase, 2.0, Tidepool);
        await LinkAsync(context, [changed, copy]);
        changed.Insulin = 1;
        changed.EditedFields = [nameof(BolusEntity.Insulin)];
        context.MutationAuditLog.Add(PersonsAct(changed.Id, "update", """{"Insulin":{"old":2,"new":1}}"""));
        await context.SaveChangesAsync();

        var links = await LinkAsync(context, [CreateBolus(WideBase, 2.0, Tidepool)]);

        links.Should().HaveCount(3);
        links.Where(l => l.Value.Primary).Should().ContainSingle().Which.Key.Should().Be(changed.Id);
    }

    [Fact]
    public async Task ACopyFromAnotherSourceThatComesLater_LeavesTheCopyThatCounts()
    {
        foreach (var kept in new[] { 0, 1 })
        {
            await using var context = NewContext();
            var at = WideBase + kept * 86_400_000L;
            var copies = new[] { CreateBolus(at, 2.0, Tidepool), CreateBolus(at, 2.0, Tidepool) };
            await LinkAsync(context, [copies[kept], copies[1 - kept]]);

            var links = await LinkAsync(context, [CreateBolus(at + 300_000, 2.0, "nightscout-connector")]);

            links[copies[kept].Id].Primary.Should().BeTrue();
            links.Values.Where(l => l.Group == links[copies[kept].Id].Group).Should().HaveCount(3);
        }
    }

    /// <summary>The other source's record matches the hidden copy only, and is earlier than both.</summary>
    [Theory]
    [InlineData(-300_000)]
    [InlineData(-10_000)]
    public async Task ACopyFromAnotherSourceThatComesLater_DoesNotHideAPersonsCorrection(long offsetMillis)
    {
        await using var context = NewContext();
        var changed = CreateBolus(WideBase, 2.0, Tidepool);
        await LinkAsync(context, [changed, CreateBolus(WideBase, 2.0, Tidepool)]);
        changed.Insulin = 1;
        changed.EditedFields = [nameof(BolusEntity.Insulin)];
        context.MutationAuditLog.Add(PersonsAct(changed.Id, "update", """{"Insulin":{"old":2,"new":1}}"""));
        await context.SaveChangesAsync();

        var links = await LinkAsync(context, [CreateBolus(WideBase + offsetMillis, 2.0, "mylife-connector")]);

        links.Values.Select(l => l.Group).Distinct().Should().ContainSingle();
        links.Single(l => l.Value.Primary).Key.Should().Be(changed.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoCopiesOfWhichAPersonRestoredOne_StayApart_AndALaterCopyJoins(bool restoredFirst)
    {
        await using var context = NewContext();
        var restored = CreateBolus(WideBase, 2.0, Tidepool);
        var beside = CreateBolus(WideBase, 2.0, Tidepool);
        context.Boluses.AddRange(restored, beside);
        await context.SaveChangesAsync();
        var before = DateTime.UtcNow.AddDays(-2);
        await context.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.SysCreatedAt, before));
        context.MutationAuditLog.Add(PersonsAct(restored.Id, "restore"));
        await context.SaveChangesAsync();

        var links = await LinkAsync(context, restoredFirst ? [[restored, beside]] : [[beside, restored]]);
        links.Values.Count(l => l.Primary).Should().Be(2);

        var later = CreateBolus(WideBase, 2.0, Tidepool);
        (await LinkAsync(context, [later]))[later.Id].Primary.Should().BeFalse();
    }

    private static BolusEntity LoopBolus(long millisLater, double insulin, string? dataSource = null, string? device = "loop://iPhone") =>
        new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestTenantId,
            Timestamp = ToUtc(WideBase + millisLater),
            Insulin = insulin,
            DataSource = dataSource,
            Device = device,
        };

    /// <summary>
    /// Every way two doses are linked: in one batch, one after the other in both orders, by the reconcile and by a full
    /// run, the last two from groups of their own.
    /// </summary>
    private async Task ShouldCountAsync(int doses, Func<BolusEntity[]> stored)
    {
        foreach (var way in new[] { "one batch", "in order", "in reverse", "reconcile", "full run" })
        {
            await using var context = NewContext();
            await context.Boluses.IgnoreQueryFilters().ExecuteDeleteAsync();
            await context.LinkedRecords.ExecuteDeleteAsync();
            var boluses = stored();
            if (way is "reconcile" or "full run")
            {
                context.Boluses.AddRange(boluses);
                context.LinkedRecords.AddRange(boluses.Select(b => new LinkedRecordEntity
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = TestTenantId,
                    CanonicalId = Guid.CreateVersion7(),
                    RecordType = RecordTypeKeys.Key(RecordType.Bolus),
                    RecordId = b.Id,
                    SourceTimestamp = b.Timestamp.ToMills(),
                    DataSource = b.DataSource ?? DeduplicationInput.UnknownDataSource,
                    IsPrimary = true,
                }));
                await context.SaveChangesAsync();
                await context.LinkedRecords.ExecuteUpdateAsync(s => s.SetProperty(l => l.SysCreatedAt, DateTime.UtcNow.AddHours(-1)));
                if (way == "reconcile")
                    await DeduplicationModules.Reconciler(context.AsFactory()).ReconcileNewLinksAsync(500, 10, null);
                else
                    await CreateService(context).RunFullAsync();
            }
            else
            {
                await LinkAsync(context, way switch
                {
                    "one batch" => [boluses],
                    "in order" => [.. boluses.Select(b => new[] { b })],
                    _ => [.. boluses.Reverse().Select(b => new[] { b })],
                });
            }

            (await context.LinkedRecords.CountAsync(l => l.IsPrimary)).Should().Be(doses, way);
            (await context.Boluses.CountAsync(b => !b.IsDuplicate)).Should().Be(doses, way);
        }
    }

    /// <summary>The fastest pump gives 0.555 U in a second, so 5 U take it 9.01 s, and 0.1 U 0.18 s.</summary>
    [Theory]
    [InlineData(5.0, 0)]
    [InlineData(5.0, 3_000)]
    [InlineData(5.0, 9_009)]
    [InlineData(1.0, 1_801)]
    [InlineData(0.1, 180)]
    [InlineData(25.0, 30_000)]
    public Task ALoopDoseUploadedAgainBeforeAPumpCouldHaveGivenIt_CountsOnce(double insulin, long millisLater) =>
        ShouldCountAsync(1, () => [LoopBolus(0, insulin), LoopBolus(millisLater, insulin)]);

    [Theory]
    [InlineData(5.0, 9_010)]
    [InlineData(1.0, 1_802)]
    [InlineData(0.1, 181)]
    [InlineData(0.1, 20_000)]
    [InlineData(25.0, 30_001)]
    public Task ALoopDoseAPumpCouldHaveGivenAfterAnEqualOne_CountsToo(double insulin, long millisLater) =>
        ShouldCountAsync(2, () => [LoopBolus(0, insulin), LoopBolus(millisLater, insulin)]);

    [Theory]
    [InlineData(DataSources.Loop, "phone")]
    [InlineData(DataSources.NightscoutApiImport, "loop://iPhone")]
    [InlineData(DataSources.MongoDbImport, "loop://iPhone")]
    [InlineData(DataSources.NightscoutConnector, "Loop://iPhone")]
    public Task ACopyOfALoopDose_CountsOnce_WhateverItCameThrough(string source, string device) =>
        ShouldCountAsync(1, () => [LoopBolus(0, 5, source, device), LoopBolus(3_000, 5, source, device)]);

    /// <summary>Nothing says that a pump gave these, and two pen injections of one size can be entered together.</summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData(null, "Careportal")]
    [InlineData(DataSources.ManualEntry, null)]
    [InlineData(null, "openaps://AndroidAPS")]
    [InlineData(null, "xDrip-DexcomG6")]
    [InlineData(null, "My loop://iPhone")]
    [InlineData(DataSources.NightscoutApiImport, "Careportal")]
    [InlineData(DataSources.GlookoConnector, DataSources.GlookoConnector)]
    public Task TwoEqualDosesNotKnownToComeFromAPump_AreTwo(string? source, string? device) =>
        ShouldCountAsync(2, () => [LoopBolus(0, 5, source, device), LoopBolus(3_000, 5, source, device)]);

    [Fact]
    public Task ALoopDoseAndAPersonsEntryOfTheSameSize_AreTwo() =>
        ShouldCountAsync(2, () => [LoopBolus(0, 5), LoopBolus(3_000, 5, device: "Careportal")]);

    [Theory]
    [InlineData(0)]
    [InlineData(3_000)]
    public async Task LoopDosesWithIdsOfTheirOwn_AreTwo(long millisLater)
    {
        await ShouldCountAsync(2, () => Two((b, id) => b.SyncIdentifier = id, "a", "b"));
        await ShouldCountAsync(2, () => Two((b, id) => b.PumpRecordId = id, "a", "b"));
        await ShouldCountAsync(1, () => Two((b, id) => b.PumpRecordId = id, "a", "a"));
        await ShouldCountAsync(1, () => Two((b, id) => b.SyncIdentifier = id, "a", null));

        BolusEntity[] Two(Action<BolusEntity, string?> set, string? first, string? second)
        {
            BolusEntity[] doses = [LoopBolus(0, 5), LoopBolus(millisLater, 5)];
            set(doses[0], first);
            set(doses[1], second);
            return doses;
        }
    }

    [Fact]
    public Task LoopDosesOneStepApart_AreTwo() =>
        ShouldCountAsync(2, () => [LoopBolus(0, 5), LoopBolus(3_000, 5.05)]);

    /// <summary>A pump gives a bolus beside an extended one, so the second can start at once.</summary>
    [Theory]
    [InlineData(nameof(Nocturne.Core.Models.V4.BolusType.Square), null)]
    [InlineData(nameof(Nocturne.Core.Models.V4.BolusType.Dual), nameof(Nocturne.Core.Models.V4.BolusType.Dual))]
    [InlineData(nameof(Nocturne.Core.Models.V4.BolusType.Normal), nameof(Nocturne.Core.Models.V4.BolusType.Square))]
    public Task AnExtendedLoopDoseBesideAnEqualOne_IsADoseOfItsOwn(string first, string? second) =>
        ShouldCountAsync(2, () =>
        {
            BolusEntity[] doses = [LoopBolus(0, 5), LoopBolus(3_000, 5)];
            (doses[0].BolusType, doses[1].BolusType) = (first, second);
            return doses;
        });

    /// <summary>The third is a copy of the second and not of the first, and 12 s are enough for a second dose.</summary>
    [Fact]
    public Task ARowOfLoopDosesEachCloseToTheNext_IsNotJoinedFromEndToEnd() =>
        ShouldCountAsync(2, () => [LoopBolus(0, 5), LoopBolus(6_000, 5), LoopBolus(12_000, 5)]);

    [Fact]
    public Task ALoopDoseAndItsCopy_ShareTheGroupOfAnotherSourcesCopy() =>
        ShouldCountAsync(1, () => [LoopBolus(0, 5), LoopBolus(1_000, 5, DataSources.MyLifeConnector, null), LoopBolus(3_000, 5)]);

    [Fact]
    public Task TwoLoopDosesThatAnotherSourceReportsToo_StayTwo() =>
        ShouldCountAsync(2, () =>
        [
            LoopBolus(0, 1), LoopBolus(20_000, 1),
            LoopBolus(0, 1, DataSources.MyLifeConnector, null), LoopBolus(20_000, 1, DataSources.MyLifeConnector, null),
        ]);

    /// <summary>A small dose lies between them, whose own copies would have to be closer.</summary>
    [Fact]
    public async Task ALoopDoseAPersonRestoredBesideItsCopy_StaysADoseOfItsOwn()
    {
        await using var context = NewContext();
        var (restored, between, beside) = (LoopBolus(0, 5), LoopBolus(1_000, 0.1), LoopBolus(3_000, 5));
        context.Boluses.AddRange(restored, between, beside);
        await context.SaveChangesAsync();
        var before = DateTime.UtcNow.AddDays(-2);
        await context.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.SysCreatedAt, before));
        context.MutationAuditLog.Add(PersonsAct(beside.Id, "restore"));
        await context.SaveChangesAsync();

        var links = await LinkAsync(context, [restored, between, beside]);

        links.Values.Count(l => l.Primary).Should().Be(3);
    }

    [Theory]
    [InlineData(60_000, 5, 2)]
    [InlineData(3_000, 4, 2)]
    [InlineData(4_000, 5, 1)]
    public async Task AHiddenLoopCopyItsSourceCorrects_CountsOnlyOnceItIsAnotherDose(long millisLater, double insulin, int doses)
    {
        await using var context = NewContext();
        var copy = LoopBolus(3_000, 5);
        await LinkAsync(context, [LoopBolus(0, 5)], [LoopBolus(0, 5, DataSources.MyLifeConnector, null)], [copy]);
        (copy.Timestamp, copy.Insulin) = (ToUtc(WideBase + millisLater), insulin);
        await context.SaveChangesAsync();

        await DeduplicationModules.Linker(context.AsFactory()).RelinkAsync(RecordType.Bolus, [ToInput(copy)]);

        (await context.LinkedRecords.CountAsync(l => l.IsPrimary)).Should().Be(doses);
    }

    /// <summary>The pump's dose is gone from its source, and the copy Loop wrote again is the only one left.</summary>
    [Fact]
    public async Task ADeletedLoopDose_HidesNoCopyOfIt()
    {
        await using var context = NewContext();
        var deleted = LoopBolus(0, 5);
        await LinkAsync(context, [deleted]);
        deleted.DeletedAt = DateTime.UtcNow;
        await context.SaveChangesAsync();

        await LinkAsync(context, [LoopBolus(3_000, 5)]);
        await CreateService(context).RunFullAsync();

        (await context.Boluses.CountAsync(b => !b.IsDuplicate)).Should().Be(1);
    }

    [Fact]
    public async Task ACopyOfTheSecondOfTwoDosesAnOldGroupHolds_StaysADoseOfItsOwn()
    {
        await using var context = NewContext();
        var shown = CreateBolus(WideBase, 2.0, Tidepool);
        var hidden = CreateBolus(WideBase + 5_000, 2.0, Tidepool);
        await LinkAsync(context, [shown], [hidden]);
        var group = (await context.LinkedRecords.AsNoTracking().SingleAsync(l => l.RecordId == shown.Id)).CanonicalId;
        await context.LinkedRecords.Where(l => l.RecordId == hidden.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.CanonicalId, group).SetProperty(l => l.IsPrimary, false));

        var links = await LinkAsync(context, [CreateBolus(WideBase + 5_000, 2.0, Tidepool)]);

        links.Values.Count(l => l.Primary).Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeduplicateBatchAsync_TidepoolCarbTwinsAtOneSecond_Merge(bool oneBatch)
    {
        await using var context = NewContext();
        var service = CreateService(context);

        var first = CreateCarbIntake(WideBase, 45, "tidepool-connector");
        var twin = CreateCarbIntake(WideBase, 45, "tidepool-connector");
        context.CarbIntakes.AddRange(first, twin);
        await context.SaveChangesAsync();

        if (oneBatch)
        {
            await service.DeduplicateBatchAsync(RecordType.CarbIntake, [ToInput(first), ToInput(twin)]);
        }
        else
        {
            await service.DeduplicateBatchAsync(RecordType.CarbIntake, [ToInput(first)]);
            await service.DeduplicateBatchAsync(RecordType.CarbIntake, [ToInput(twin)]);
        }

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Should().HaveCount(2);
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(1);
    }

    [Theory]
    [InlineData(600_000, false, 1)]
    [InlineData(600_001, false, 2)]
    [InlineData(600_000, true, 1)]
    [InlineData(600_001, true, 2)]
    public async Task DeduplicateBatchAsync_PinsWideWindowEdge_AcrossBatches(long offsetMillis, bool laterFirst, int expectedGroups)
    {
        await using var context = NewContext();
        var service = CreateService(context);

        var earlier = CreateBolus(WideBase, 2.0, "mylife-connector");
        var later = CreateBolus(WideBase + offsetMillis, 2.0, "glooko-connector");
        context.Boluses.AddRange(earlier, later);
        await context.SaveChangesAsync();

        var (first, second) = laterFirst ? (later, earlier) : (earlier, later);
        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(first)]);
        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(second)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(expectedGroups);
    }

    [Theory]
    [InlineData(600_000, 1)]
    [InlineData(600_001, 2)]
    public async Task DeduplicateBatchAsync_PinsWideWindowEdge_WithinOneBatch(long offsetMillis, int expectedGroups)
    {
        // The intra-batch arm of the wide path: the second record matches a canonical minted
        // earlier in the same batch rather than a persisted link.
        await using var context = NewContext();
        var service = CreateService(context);

        var mylife = CreateBolus(WideBase, 2.0, "mylife-connector");
        var glooko = CreateBolus(WideBase + offsetMillis, 2.0, "glooko-connector");
        context.Boluses.AddRange(mylife, glooko);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(mylife), ToInput(glooko)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(expectedGroups);
    }

    [Fact]
    public async Task DeduplicateBatchAsync_RefusesWideMatch_WhenTwoGroupsShareTheValue()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        // Two same-source doses of 2.0U four minutes apart stay separate groups, and both sit
        // inside the incoming record's wide window.
        var first = CreateBolus(WideBase, 2.0, "mylife-connector");
        var second = CreateBolus(WideBase + 240_000, 2.0, "mylife-connector");
        var incoming = CreateBolus(WideBase + 120_000, 2.0, "glooko-connector");
        context.Boluses.AddRange(first, second, incoming);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(first), ToInput(second)]);
        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(incoming)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Should().HaveCount(3);
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(3,
            "two candidate groups mean the dose cannot be attributed to one of them, so it stays separate");
        var incomingCanonical = links.Single(lr => lr.RecordId == incoming.Id).CanonicalId;
        incomingCanonical.Should().NotBe(links.Single(lr => lr.RecordId == first.Id).CanonicalId);
        incomingCanonical.Should().NotBe(links.Single(lr => lr.RecordId == second.Id).CanonicalId);
    }

    [Fact]
    public async Task DeduplicateBatchAsync_RefusesWideMatch_ForSameSourcePair()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        // One connector reporting 2.0U twice, 64 seconds apart, is two real doses.
        var first = CreateBolus(WideBase, 2.0, "mylife-connector");
        var second = CreateBolus(WideBase + 64_000, 2.0, "mylife-connector");
        context.Boluses.AddRange(first, second);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(first)]);
        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(second)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task DeduplicateBatchAsync_RefusesWideMatch_WhenInsulinDiffersWithinTheTightTolerance()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        // 0.04U apart is inside the tight path's +/-0.05U tolerance; the wide path is exact.
        var mylife = CreateBolus(WideBase, 2.00, "mylife-connector");
        var glooko = CreateBolus(WideBase + 64_000, 2.04, "glooko-connector");
        context.Boluses.AddRange(mylife, glooko);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(mylife)]);
        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(glooko)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task DeduplicateBatchAsync_RefusesWideMatch_ForSensorGlucose()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        // Sensor glucose repeats the same value all day, so it is excluded from the wide window.
        var mylife = CreateSensorGlucose(WideBase, 120, "mylife-connector");
        var glooko = CreateSensorGlucose(WideBase + 64_000, 120, "glooko-connector");
        context.SensorGlucose.AddRange(mylife, glooko);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.SensorGlucose, [ToInput(mylife)]);
        await service.DeduplicateBatchAsync(RecordType.SensorGlucose, [ToInput(glooko)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(2);
    }

    [Theory]
    [InlineData(DeduplicationInput.UnknownDataSource)]
    [InlineData("")]
    public async Task DeduplicateBatchAsync_RefusesWideMatch_WhenTheIncomingDataSourceIsUnknown(string dataSource)
    {
        await using var context = NewContext();
        var service = CreateService(context);

        // Every repository substitutes the unknown sentinel for a record with no source — a
        // manually entered dose, typically. It names no connector, so it cannot show that this is
        // a second connector's copy rather than a second real dose.
        var known = CreateBolus(WideBase, 2.0, "mylife-connector");
        var sourceless = CreateBolus(WideBase + 64_000, 2.0, "glooko-connector");
        context.Boluses.AddRange(known, sourceless);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(known)]);
        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(sourceless, dataSource: dataSource)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task DeduplicateBatchAsync_RefusesWideMatch_WhenTheCandidateGroupHasNoKnownSource()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        // The sentinel is equally uninformative on the group's side of the comparison: it is not
        // "a different connector", so it cannot be treated as disjoint from a named one.
        var sourceless = CreateBolus(WideBase, 2.0, DeduplicationInput.UnknownDataSource);
        var glooko = CreateBolus(WideBase + 64_000, 2.0, "glooko-connector");
        context.Boluses.AddRange(sourceless, glooko);
        AddPrimaryLink(context, RecordType.Bolus, sourceless.Id, WideBase, DeduplicationInput.UnknownDataSource);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(glooko)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task DeduplicateBatchAsync_RefusesWideMatch_WhenTheOnlyCandidateIsSoftDeleted()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        // A soft-deleted record is hidden from reads, so joining its group would hide the incoming
        // record behind it.
        var deleted = CreateBolus(WideBase, 2.0, "mylife-connector");
        deleted.DeletedAt = DateTime.UtcNow;
        var glooko = CreateBolus(WideBase + 64_000, 2.0, "glooko-connector");
        context.Boluses.AddRange(deleted, glooko);
        AddPrimaryLink(context, RecordType.Bolus, deleted.Id, WideBase, "mylife-connector");
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(glooko)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeduplicateBatchAsync_ADeletedDoseOutsideTheWindow_HoldsItsSourceAgainstAnotherDoseOnly(bool writtenAgain)
    {
        await using var context = NewContext();
        var service = CreateService(context);
        var deleted = CreateBolus(WideBase + 660_000, 2.0, "glooko-connector");
        deleted.DeletedAt = DateTime.UtcNow;
        deleted.SyncIdentifier = "dose";
        var copy = CreateBolus(WideBase + 60_000, 2.0, "mylife-connector");
        var incoming = CreateBolus(WideBase, 2.0, "glooko-connector");
        incoming.SyncIdentifier = writtenAgain ? "dose" : "another dose";
        context.Boluses.AddRange(deleted, copy, incoming);
        AddPrimaryLink(context, RecordType.Bolus, copy.Id, WideBase + 60_000, "mylife-connector");
        await context.SaveChangesAsync();
        var group = (await context.LinkedRecords.SingleAsync()).CanonicalId;
        AddPrimaryLink(context, RecordType.Bolus, deleted.Id, WideBase + 660_000, "glooko-connector");
        await context.SaveChangesAsync();
        var outside = await context.LinkedRecords.SingleAsync(l => l.RecordId == deleted.Id);
        (outside.CanonicalId, outside.IsPrimary) = (group, false);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(incoming)]);

        var link = await context.LinkedRecords.AsNoTracking().SingleAsync(l => l.RecordId == incoming.Id);
        (link.CanonicalId == group).Should().Be(writtenAgain);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeduplicateBatchAsync_WideCandidateCount_IsIndependentOfBatching(bool singleBatch)
    {
        await using var context = NewContext();
        var service = CreateService(context);

        // Two existing groups 20 minutes apart, and two incoming records between them. The first
        // incoming record can only see the earlier group and joins it; the second sees the later
        // group AND the group the first record just joined, which makes it ambiguous. That must
        // hold whether the two arrive together or in sequence — the ambiguity guard counts
        // candidates in the data, not in the batch.
        var glookoSeed = CreateBolus(WideBase, 2.0, "glooko-connector");
        var mylifeSeed = CreateBolus(WideBase + 1_200_000, 2.0, "mylife-connector");
        var mylifeIncoming = CreateBolus(WideBase + 540_000, 2.0, "mylife-connector");
        var glookoIncoming = CreateBolus(WideBase + 1_080_000, 2.0, "glooko-connector");
        context.Boluses.AddRange(glookoSeed, mylifeSeed, mylifeIncoming, glookoIncoming);
        AddPrimaryLink(context, RecordType.Bolus, glookoSeed.Id, WideBase, "glooko-connector");
        AddPrimaryLink(context, RecordType.Bolus, mylifeSeed.Id, WideBase + 1_200_000, "mylife-connector");
        await context.SaveChangesAsync();

        if (singleBatch)
        {
            await service.DeduplicateBatchAsync(
                RecordType.Bolus, [ToInput(mylifeIncoming), ToInput(glookoIncoming)]);
        }
        else
        {
            await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(mylifeIncoming)]);
            await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(glookoIncoming)]);
        }

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Should().HaveCount(4);

        var glookoSeedCanonical = links.Single(lr => lr.RecordId == glookoSeed.Id).CanonicalId;
        var mylifeSeedCanonical = links.Single(lr => lr.RecordId == mylifeSeed.Id).CanonicalId;
        links.Single(lr => lr.RecordId == mylifeIncoming.Id).CanonicalId.Should().Be(glookoSeedCanonical,
            "the first incoming record has exactly one candidate group");

        var ambiguous = links.Single(lr => lr.RecordId == glookoIncoming.Id).CanonicalId;
        ambiguous.Should().NotBe(glookoSeedCanonical);
        ambiguous.Should().NotBe(mylifeSeedCanonical);
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(3);
    }

    [Fact]
    public async Task DeduplicateBatchAsync_WideJoin_PromotesAnEarlierRecordToPrimary()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        // The wide window reaches backwards as well as forwards, so a joining record can predate
        // the group's primary. The group's event time must not depend on which connector synced
        // first.
        var glooko = CreateBolus(WideBase + 120_000, 2.0, "glooko-connector");
        var mylife = CreateBolus(WideBase, 2.0, "mylife-connector");
        context.Boluses.AddRange(glooko, mylife);
        AddPrimaryLink(context, RecordType.Bolus, glooko.Id, WideBase + 120_000, "glooko-connector");
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(mylife)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(1);
        links.Count(lr => lr.IsPrimary).Should().Be(1, "exactly one record in the group is primary");
        links.Single(lr => lr.IsPrimary).RecordId.Should().Be(mylife.Id,
            "the earlier record is the group's event time");
    }

    [Fact]
    public async Task DeduplicateBatchAsync_WideJoin_LeavesPrimaryAloneWhenTheJoinerIsLater()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        var carelink = CreateBolus(WideBase, 2.0, "carelink-connector");
        var mylife = CreateBolus(WideBase + 120_000, 2.0, "mylife-connector");
        context.Boluses.AddRange(carelink, mylife);
        AddPrimaryLink(context, RecordType.Bolus, carelink.Id, WideBase, "carelink-connector");
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(mylife)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(1);
        links.Count(lr => lr.IsPrimary).Should().Be(1);
        links.Single(lr => lr.IsPrimary).RecordId.Should().Be(carelink.Id);
    }

    [Fact]
    public async Task DeduplicateBatchAsync_WideJoin_TakesTheGroupFromARelaysEarlierCopy()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        var glooko = CreateBolus(WideBase, 2.0, DataSources.GlookoConnector);
        var mylife = CreateBolus(WideBase + 120_000, 2.0, "mylife-connector");
        context.Boluses.AddRange(glooko, mylife);
        AddPrimaryLink(context, RecordType.Bolus, glooko.Id, WideBase, DataSources.GlookoConnector);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(mylife)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(1);
        links.Single(lr => lr.IsPrimary).RecordId.Should().Be(mylife.Id);
    }

    [Fact]
    public async Task DeduplicateBatchAsync_WideJoin_KeepsALiveRecordPrimaryOverASoftDeletedEarlierOne()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        // Reads hide soft-deleted records and non-primary links alike, so promoting the deleted
        // record would leave the group rendering nothing at all — a real dose invisible for good.
        var deleted = CreateBolus(WideBase, 2.0, "mylife-connector");
        deleted.DeletedAt = DateTime.UtcNow;
        var live = CreateBolus(WideBase + 60_000, 2.0, "carelink-connector");
        var joiner = CreateBolus(WideBase + 120_000, 2.0, "libre-connector");
        context.Boluses.AddRange(deleted, live, joiner);

        var canonicalId = AddPrimaryLink(context, RecordType.Bolus, live.Id, WideBase + 60_000, "carelink-connector");
        AddLink(context, RecordType.Bolus, deleted.Id, WideBase, "mylife-connector", canonicalId, isPrimary: false);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(joiner)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Should().HaveCount(3);
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(1);
        links.Count(lr => lr.IsPrimary).Should().Be(1);
        links.Single(lr => lr.IsPrimary).RecordId.Should().Be(live.Id,
            "the earliest record that reads can actually show stays primary");
    }

    [Fact]
    public async Task DeduplicateBatchAsync_WideJoin_KeepsALiveRecordPrimaryOverAnOrphanedEarlierLink()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        // An orphaned link points at a record that no longer exists, so promoting it would hide
        // the group for the same reason a deleted record would.
        var live = CreateBolus(WideBase + 60_000, 2.0, "carelink-connector");
        var joiner = CreateBolus(WideBase + 120_000, 2.0, "libre-connector");
        context.Boluses.AddRange(live, joiner);

        var canonicalId = AddPrimaryLink(context, RecordType.Bolus, live.Id, WideBase + 60_000, "carelink-connector");
        AddLink(context, RecordType.Bolus, Guid.CreateVersion7(), WideBase, "mylife-connector", canonicalId, isPrimary: false);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(joiner)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Count(lr => lr.IsPrimary).Should().Be(1);
        links.Single(lr => lr.IsPrimary).RecordId.Should().Be(live.Id);
    }

    [Fact]
    public async Task DeduplicateBatchAsync_WideJoin_PromotesTheEarlierRecordOfAChunkMintedGroup()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        // A batch of 500 or fewer records is not sorted, so a bulk upload carrying two sources can
        // mint the group on its later record and join the earlier one to it.
        var glooko = CreateBolus(WideBase + 1_080_000, 2.0, "glooko-connector");
        var mylife = CreateBolus(WideBase + 540_000, 2.0, "mylife-connector");
        context.Boluses.AddRange(glooko, mylife);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(glooko), ToInput(mylife)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(1);
        links.Count(lr => lr.IsPrimary).Should().Be(1);
        links.Single(lr => lr.IsPrimary).RecordId.Should().Be(mylife.Id,
            "the group's event time does not depend on the order records arrived in the batch");
    }

    [Fact]
    public async Task DeduplicateBatchAsync_MatchesCrossSourceTempBasal_WithEqualDurations()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        var start = ToUtc(WideBase);
        var glooko = CreateTestTempBasalEntity(
            startTimestamp: start, rate: 1.2, origin: "Scheduled", dataSource: "glooko-connector",
            duration: TimeSpan.FromMinutes(30));
        var mylife = CreateTestTempBasalEntity(
            startTimestamp: start.AddSeconds(64), rate: 1.2, origin: "Scheduled", dataSource: "mylife-connector",
            duration: TimeSpan.FromMinutes(30));
        context.TempBasals.AddRange(glooko, mylife);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.TempBasal, [ToDeduplicationInput(glooko)]);
        await service.DeduplicateBatchAsync(RecordType.TempBasal, [ToDeduplicationInput(mylife)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(1);
        links.Count(lr => lr.IsPrimary).Should().Be(1);
    }

    [Fact]
    public async Task DeduplicateBatchAsync_RefusesWideMatch_ForOpenEndedTempBasals()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        // A running temp basal has no end yet, so rate alone would be the whole comparison.
        var start = ToUtc(WideBase);
        var glooko = CreateTestTempBasalEntity(
            startTimestamp: start, rate: 1.2, origin: "Scheduled", dataSource: "glooko-connector");
        var mylife = CreateTestTempBasalEntity(
            startTimestamp: start.AddSeconds(64), rate: 1.2, origin: "Scheduled", dataSource: "mylife-connector");
        context.TempBasals.AddRange(glooko, mylife);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.TempBasal, [ToDeduplicationInput(glooko)]);
        await service.DeduplicateBatchAsync(RecordType.TempBasal, [ToDeduplicationInput(mylife)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task DeduplicateBatchAsync_RefusesWideMatch_WhenTempBasalDurationsDiffer()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        var start = ToUtc(WideBase);
        var glooko = CreateTestTempBasalEntity(
            startTimestamp: start, rate: 1.2, origin: "Scheduled", dataSource: "glooko-connector",
            duration: TimeSpan.FromMinutes(30));
        var mylife = CreateTestTempBasalEntity(
            startTimestamp: start.AddSeconds(64), rate: 1.2, origin: "Scheduled", dataSource: "mylife-connector",
            duration: TimeSpan.FromMinutes(45));
        context.TempBasals.AddRange(glooko, mylife);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.TempBasal, [ToDeduplicationInput(glooko)]);
        await service.DeduplicateBatchAsync(RecordType.TempBasal, [ToDeduplicationInput(mylife)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task DeduplicateBatchAsync_RefusesWideMatch_ForCorrectionOnlyBolusCalculations()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        // A correction-only calculation carries no carb input, which the criteria report as 0.
        // Every such calculation would otherwise look exactly equal to every other.
        var glooko = CreateBolusCalculation(WideBase, carbInput: null, "glooko-connector");
        var mylife = CreateBolusCalculation(WideBase + 64_000, carbInput: null, "mylife-connector");
        context.BolusCalculations.AddRange(glooko, mylife);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.BolusCalculation, [ToInput(glooko)]);
        await service.DeduplicateBatchAsync(RecordType.BolusCalculation, [ToInput(mylife)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task DeduplicateBatchAsync_MatchesCrossSourceBolusCalculation_WhenCarbsArePresent()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        var glooko = CreateBolusCalculation(WideBase, carbInput: 45, "glooko-connector");
        var mylife = CreateBolusCalculation(WideBase + 64_000, carbInput: 45, "mylife-connector");
        context.BolusCalculations.AddRange(glooko, mylife);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.BolusCalculation, [ToInput(glooko)]);
        await service.DeduplicateBatchAsync(RecordType.BolusCalculation, [ToInput(mylife)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(1);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void CriteriaMatch_ExactMode_RejectsTypesOutsideTheWideWindow(bool exact, bool expected)
    {
        // Every production caller checks WideMatchableTypes before reaching exact mode, so this
        // guard is unreachable through the batch and reconcile paths and can only be pinned here.
        var a = new MatchCriteria { GlucoseValue = 120, GlucoseTolerance = 1.0 };
        var b = new MatchCriteria { GlucoseValue = 120, GlucoseTolerance = 1.0 };

        DuplicateMatching.CriteriaMatch(RecordType.SensorGlucose, a, b, exact).Should().Be(expected);
    }

    [Fact]
    public async Task DeduplicateBatchAsync_Note_DoesNotMatchASoftDeletedNote()
    {
        // Same text inside the window, so only the deleted check can keep them apart.
        await using var context = NewContext();
        var service = CreateService(context);

        var timestamp = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var deleted = new NoteEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestTenantId,
            Timestamp = timestamp,
            Text = "same note",
            DataSource = "mylife-connector",
            DeletedAt = DateTime.UtcNow
        };
        var fresh = new NoteEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestTenantId,
            Timestamp = timestamp.AddSeconds(10),
            Text = "same note",
            DataSource = "glooko-connector"
        };
        context.Notes.AddRange(deleted, fresh);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.Note, [ToInput(deleted)]);
        await service.DeduplicateBatchAsync(RecordType.Note, [ToInput(fresh)]);

        var links = await context.LinkedRecords.AsNoTracking().IgnoreQueryFilters()
            .Where(lr => lr.RecordType == "note").ToListAsync();
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(
            2, "a soft-deleted note is not a candidate for a live one to join");
    }

    /// <summary>
    /// A duration is a measurement each source rounds for itself, not a value both report the same
    /// way: mylife quantises the pump clock to ten seconds while Glooko reports to the second, so
    /// the same delivery arrives as 650s and 654s. Demanding equality refused nearly every
    /// cross-source temp basal on a two-connector tenant.
    /// </summary>
    [Theory]
    [InlineData(650, 654, true)]
    [InlineData(650, 660, true)]
    [InlineData(650, 650, true)]
    [InlineData(650, 661, false)]
    [InlineData(650, 710, false)]
    [InlineData(1, 650, false)]
    public void CriteriaMatch_TempBasal_ExactMode_AllowsDurationsToDisagreeByUpToTenSeconds(
        int aSeconds, int bSeconds, bool expected)
    {
        var a = TempBasalCriteria(TimeSpan.FromSeconds(aSeconds));
        var b = TempBasalCriteria(TimeSpan.FromSeconds(bSeconds));

        DuplicateMatching.CriteriaMatch(RecordType.TempBasal, a, b, exact: true).Should().Be(expected);
    }

    /// <summary>
    /// An open-ended temp basal carries no duration. Admitting one would reduce the wide comparison
    /// to rate alone, and a stream that holds the same rate all day makes that no evidence at all.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void CriteriaMatch_TempBasal_ExactMode_RefusesAnOpenEndedDuration(bool aKnown, bool bKnown)
    {
        var a = TempBasalCriteria(aKnown ? TimeSpan.FromSeconds(650) : null);
        var b = TempBasalCriteria(bKnown ? TimeSpan.FromSeconds(650) : null);

        DuplicateMatching.CriteriaMatch(RecordType.TempBasal, a, b, exact: true).Should().BeFalse();
    }

    /// <summary>
    /// The tolerance is the wide path's alone. The tight path never compared duration, and reaching
    /// only thirty seconds it does not need to.
    /// </summary>
    [Fact]
    public void CriteriaMatch_TempBasal_ExactMode_StillRefusesADifferentRate()
    {
        var a = TempBasalCriteria(TimeSpan.FromSeconds(650), rate: 0.8);
        var b = TempBasalCriteria(TimeSpan.FromSeconds(654), rate: 1.2);

        DuplicateMatching.CriteriaMatch(RecordType.TempBasal, a, b, exact: true).Should().BeFalse();
    }

    private static MatchCriteria TempBasalCriteria(TimeSpan? duration, double rate = 0.8) =>
        new() { Rate = rate, Duration = duration };

    [Fact]
    public void CriteriaMatch_DeviceEvent_RefusesWhenTheEventTypeIsAbsent()
    {
        // The event type is the whole value, so two events that carry none compare equal on nothing.
        var blank = new MatchCriteria { EventType = "" };

        DuplicateMatching.CriteriaMatch(RecordType.DeviceEvent, blank, blank).Should().BeFalse();
        DuplicateMatching.CriteriaMatch(
            RecordType.DeviceEvent,
            new MatchCriteria { EventType = "Site Change" },
            new MatchCriteria { EventType = "site change" }).Should().BeTrue();
    }

    [Theory]
    [InlineData("", "Automatic", false)]
    [InlineData("Automatic", "", false)]
    [InlineData("", "", true)]
    [InlineData("Automatic", "automatic", true)]
    public void CriteriaMatch_StateSpan_RequiresTheStatesToAgree(string storedState, string incomingState, bool expected)
    {
        // A span posted without a state is stored as "", so treating an absent state as a wildcard
        // would let one join every other span of its category — and would answer differently
        // depending on which side it was passed as.
        var stored = new MatchCriteria { Category = StateSpanCategory.PumpMode, State = storedState };
        var incoming = new MatchCriteria { Category = StateSpanCategory.PumpMode, State = incomingState };

        DuplicateMatching.CriteriaMatch(RecordType.StateSpan, stored, incoming).Should().Be(expected);
        DuplicateMatching.CriteriaMatch(RecordType.StateSpan, incoming, stored).Should().Be(
            expected, "the merge pass compares stored spans in both orders");
    }

    [Theory]
    [InlineData("Exercise", true)]
    [InlineData("exercise", false)]
    [InlineData("NotACategory", false)]
    [InlineData("3", false)]
    [InlineData("", false)]
    public void MatchCriteriaMapper_StateSpan_ReadsOnlyADeclaredCategoryName(string stored, bool parsed)
    {
        // Enum.TryParse accepts the numeric form, so "3" would otherwise become a real category.
        var criteria = MatchCriteriaMapper.From(new StateSpanEntity { Category = stored, State = "active" });

        criteria.Category.HasValue.Should().Be(parsed);
    }

    [Fact]
    public void CriteriaMatch_StateSpan_RefusesWhenTheCategoryIsUnparseable()
    {
        // A category the mapper could not read becomes null; without a presence check every such
        // span in the window would compare equal to every other and collapse into one group.
        var unreadable = new MatchCriteria { Category = null, State = "active" };

        DuplicateMatching.CriteriaMatch(RecordType.StateSpan, unreadable, unreadable).Should().BeFalse();
        DuplicateMatching.CriteriaMatch(
            RecordType.StateSpan,
            new MatchCriteria { Category = StateSpanCategory.Exercise, State = "active" },
            new MatchCriteria { Category = StateSpanCategory.Exercise, State = "active" }).Should().BeTrue();
    }

    [Fact]
    public async Task DeduplicateBatchAsync_WideMatch_AdmitsOnlyTheFirstSameSourceRecordOfABatch()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        // An existing glooko group at 12:02 and a mylife batch holding 12:00 and 12:04. The first
        // mylife record joins; the second must see mylife already in the group and refuse.
        var glooko = CreateBolus(WideBase + 120_000, 2.0, "glooko-connector");
        var mylifeEarly = CreateBolus(WideBase, 2.0, "mylife-connector");
        var mylifeLate = CreateBolus(WideBase + 240_000, 2.0, "mylife-connector");
        context.Boluses.AddRange(glooko, mylifeEarly, mylifeLate);
        await context.SaveChangesAsync();

        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(glooko)]);
        await service.DeduplicateBatchAsync(RecordType.Bolus, [ToInput(mylifeEarly), ToInput(mylifeLate)]);

        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Should().HaveCount(3);
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(2);

        var glookoCanonical = links.Single(lr => lr.RecordId == glooko.Id).CanonicalId;
        links.Single(lr => lr.RecordId == mylifeEarly.Id).CanonicalId.Should().Be(glookoCanonical,
            "the first mylife record joins the glooko group");
        links.Single(lr => lr.RecordId == mylifeLate.Id).CanonicalId.Should().NotBe(glookoCanonical,
            "the group already holds a mylife record, so the second one stays separate");
    }

    /// <summary>One event of each type that two connectors' clocks can split, as one of them writes it.</summary>
    private static readonly Dictionary<RecordType, Func<long, string, IDuplicateFlagged>> SplitByDrift = new()
    {
        [RecordType.Bolus] = (at, source) => CreateBolus(at, 2.0, source),
        [RecordType.CarbIntake] = (at, source) => CreateCarbIntake(at, 45, source),
        [RecordType.DeviceEvent] = (at, source) => CreateDeviceEvent(at, "SiteChange", source),
        [RecordType.BGCheck] = (at, source) => new BGCheckEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TestTenantId, Timestamp = ToUtc(at), Glucose = 104, DataSource = source,
        },
        [RecordType.TempBasal] = (at, source) =>
            CreateTestTempBasalEntity(ToUtc(at), 1.2, "Algorithm", source, duration: TimeSpan.FromMinutes(30)),
        [RecordType.BolusCalculation] = (at, source) => CreateBolusCalculation(at, 45, source),
    };

    public static TheoryData<RecordType> TypesSplitByDrift => [.. SplitByDrift.Keys];

    [Fact]
    public void EveryWideMatchableType_IsOneAFullRunIsShownToHeal() =>
        DuplicateMatching.WideMatchableTypes.Should().BeEquivalentTo(SplitByDrift.Keys);

    [Theory]
    [MemberData(nameof(TypesSplitByDrift))]
    public async Task AFullRun_HealsPreExistingCrossSourceGroups(RecordType recordType)
    {
        await using var context = NewContext();
        var service = CreateService(context);

        // History ingested while the connectors' clocks were drifting: the same event landed in two
        // canonical groups. Both records are already linked, so a re-run creates no links at all
        // and only the job's merge pass can collapse them.
        var mylife = SplitByDrift[recordType](WideBase, "mylife-connector");
        var glooko = SplitByDrift[recordType](WideBase + 64_000, "glooko-connector");
        context.AddRange(mylife, glooko);
        AddPrimaryLink(context, recordType, mylife.Id, WideBase, "mylife-connector");
        AddPrimaryLink(context, recordType, glooko.Id, WideBase + 64_000, "glooko-connector");
        await context.SaveChangesAsync();

        var result = await service.RunFullAsync();

        result.Success.Should().BeTrue();
        var links = await context.LinkedRecords.AsNoTracking().ToListAsync();
        links.Should().HaveCount(2, "the full run links nothing new");
        links.Select(lr => lr.CanonicalId).Distinct().Should().HaveCount(1,
            "a full re-dedup run heals groups split by clock drift");
        links.Count(lr => lr.IsPrimary).Should().Be(1);
    }

    #endregion

    #region Linked Record Reads

    [Fact]
    public async Task GetLinkedRecordsAsync_SkipsARowWhoseRecordTypeIsOutsideTheEnum()
    {
        await using var context = NewContext();
        var service = CreateService(context);

        // A database upgraded from before the legacy tables were dropped still holds rows whose
        // record_type names a type the enum no longer has.
        var canonicalId = Guid.CreateVersion7();
        var liveId = Guid.CreateVersion7();
        AddLink(context, RecordType.Bolus, liveId, WideBase, "mylife-connector", canonicalId, isPrimary: true);
        context.LinkedRecords.Add(new LinkedRecordEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestTenantId,
            CanonicalId = canonicalId,
            RecordType = "entry",
            RecordId = Guid.CreateVersion7(),
            SourceTimestamp = WideBase + 1_000,
            DataSource = "glooko-connector",
            IsPrimary = false,
            SysCreatedAt = DateTime.UtcNow
        });
        await context.SaveChangesAsync();

        var linked = await service.GetLinkedRecordsAsync(canonicalId);

        linked.Should().ContainSingle().Which.RecordId.Should().Be(liveId);
    }

    #endregion

    #region Test Helper Methods

    /// <summary>
    /// Event time the wide-window tests are anchored on, in Unix milliseconds.
    /// </summary>
    private static readonly long WideBase =
        new DateTimeOffset(new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc), TimeSpan.Zero)
            .ToUnixTimeMilliseconds();

    private NocturneDbContext NewContext()
    {
        var context = _db.CreateContext();
        return context;
    }

    private static Modules CreateService(NocturneDbContext context) => new(context.AsFactory());

    /// <summary>The linker and the admin full run over one context.</summary>
    private sealed class Modules(INocturneDbContextFactory contexts)
    {
        private readonly DuplicateLinker _linker = DeduplicationModules.Linker(contexts);
        private readonly DeduplicationAdmin _admin = DeduplicationModules.Admin(contexts, TestTenantId);

        public Task<DeduplicationBatchResult> DeduplicateBatchAsync(
            RecordType recordType, IReadOnlyList<DeduplicationInput> records) =>
            _linker.DeduplicateBatchAsync(recordType, records);

        public Task<DeduplicationResult> RunFullAsync() => _admin.RunFullAsync();

        public Task<IEnumerable<LinkedRecord>> GetLinkedRecordsAsync(Guid canonicalId) =>
            _admin.GetLinkedRecordsAsync(canonicalId);
    }

    private static DateTime ToUtc(long mills) =>
        DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime;

    private static BolusEntity CreateBolus(long mills, double insulin, string? dataSource) =>
        new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestTenantId,
            Timestamp = ToUtc(mills),
            Insulin = insulin,
            DataSource = dataSource
        };

    private static CarbIntakeEntity CreateCarbIntake(long mills, double carbs, string dataSource) =>
        new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestTenantId,
            Timestamp = ToUtc(mills),
            Carbs = carbs,
            DataSource = dataSource
        };

    private static DeviceEventEntity CreateDeviceEvent(long mills, string eventType, string dataSource) =>
        new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestTenantId,
            Timestamp = ToUtc(mills),
            EventType = eventType,
            DataSource = dataSource
        };

    /// <summary>
    /// Seeds a primary link in its own canonical group, standing in for history linked by an
    /// earlier ingest run, and returns that canonical id.
    /// </summary>
    private static Guid AddPrimaryLink(
        NocturneDbContext context, RecordType recordType, Guid recordId, long mills, string dataSource)
    {
        var canonicalId = Guid.CreateVersion7();
        AddLink(context, recordType, recordId, mills, dataSource, canonicalId, isPrimary: true);
        return canonicalId;
    }

    /// <summary>
    /// Seeds a link into an existing canonical group, standing in for a group an earlier run
    /// already collapsed.
    /// </summary>
    private static void AddLink(
        NocturneDbContext context,
        RecordType recordType,
        Guid recordId,
        long mills,
        string dataSource,
        Guid canonicalId,
        bool isPrimary) =>
        context.LinkedRecords.Add(new LinkedRecordEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestTenantId,
            CanonicalId = canonicalId,
            RecordType = recordType.ToString().ToLowerInvariant(),
            RecordId = recordId,
            SourceTimestamp = mills,
            DataSource = dataSource,
            IsPrimary = isPrimary,
            SysCreatedAt = DateTime.UtcNow
        });

    private static BolusCalculationEntity CreateBolusCalculation(long mills, double? carbInput, string dataSource) =>
        new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestTenantId,
            Timestamp = ToUtc(mills),
            CarbInput = carbInput,
            DataSource = dataSource
        };

    private static SensorGlucoseEntity CreateSensorGlucose(long mills, double mgdl, string dataSource) =>
        new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestTenantId,
            Timestamp = ToUtc(mills),
            Mgdl = mgdl,
            DataSource = dataSource
        };

    // Criteria come from MatchCriteriaMapper, the same source the repositories feed the service
    // from, so a change to a tolerance cannot pass here while breaking production.
    private static DeduplicationInput ToInput(BolusEntity e, string? dataSource = null) =>
        new(e.Id, e.Timestamp.ToMills(), dataSource ?? e.DataSource ?? DeduplicationInput.UnknownDataSource,
            MatchCriteriaMapper.From(e));

    private static DeduplicationInput ToInput(CarbIntakeEntity e, string? dataSource = null) =>
        new(e.Id, e.Timestamp.ToMills(), dataSource ?? e.DataSource ?? DeduplicationInput.UnknownDataSource,
            MatchCriteriaMapper.From(e));

    private static DeduplicationInput ToInput(DeviceEventEntity e, string? dataSource = null) =>
        new(e.Id, e.Timestamp.ToMills(), dataSource ?? e.DataSource ?? DeduplicationInput.UnknownDataSource,
            MatchCriteriaMapper.From(e));

    private static DeduplicationInput ToInput(SensorGlucoseEntity e, string? dataSource = null) =>
        new(e.Id, e.Timestamp.ToMills(), dataSource ?? e.DataSource ?? DeduplicationInput.UnknownDataSource,
            MatchCriteriaMapper.From(e));

    private static DeduplicationInput ToInput(BolusCalculationEntity e, string? dataSource = null) =>
        new(e.Id, e.Timestamp.ToMills(), dataSource ?? e.DataSource ?? DeduplicationInput.UnknownDataSource,
            MatchCriteriaMapper.From(e));

    private static DeduplicationInput ToInput(NoteEntity e, string? dataSource = null) =>
        new(e.Id, e.Timestamp.ToMills(), dataSource ?? e.DataSource ?? DeduplicationInput.UnknownDataSource,
            MatchCriteriaMapper.From(e));

    private static StateSpan CreateTestStateSpan(
        StateSpanCategory category,
        string state,
        long startMills,
        string source,
        long? endMills = null
    )
    {
        return new StateSpan
        {
            Id = Guid.NewGuid().ToString(),
            Category = category,
            State = state,
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(startMills).UtcDateTime,
            EndTimestamp = endMills.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(endMills.Value).UtcDateTime : null,
            Source = source,
            OriginalId = $"{source}_{startMills}",
            Metadata = new Dictionary<string, object>
            {
                { "rate", 1.0 },
                { "origin", "Manual" }
            }
        };
    }

    private static DeduplicationInput ToDeduplicationInput(TempBasalEntity entity) =>
        new(
            RecordId: entity.Id,
            Mills: new DateTimeOffset(entity.Timestamp, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            DataSource: entity.DataSource ?? DeduplicationInput.UnknownDataSource,
            Criteria: MatchCriteriaMapper.From(entity));

    private static TempBasalEntity CreateTestTempBasalEntity(
        DateTime startTimestamp,
        double rate,
        string origin,
        string dataSource,
        string? legacyId = null,
        TimeSpan? duration = null
    )
    {
        return new TempBasalEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestTenantId,
            Timestamp = startTimestamp,
            EndTimestamp = duration.HasValue ? startTimestamp + duration.Value : null,
            Rate = rate,
            Origin = origin,
            DataSource = dataSource,
            LegacyId = legacyId ?? $"{dataSource}_{startTimestamp.Ticks}_{Guid.NewGuid():N}",
            SysCreatedAt = DateTime.UtcNow,
            SysUpdatedAt = DateTime.UtcNow
        };
    }

    #endregion

    public void Dispose()
    {
        _db?.Dispose();
    }
}
