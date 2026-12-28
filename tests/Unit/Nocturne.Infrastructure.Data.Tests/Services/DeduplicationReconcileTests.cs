using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.Infrastructure.Data.Tests.Services;

/// <summary>
/// Tests for dedup reconciliation in <see cref="DuplicateReconciler"/>: the reusable
/// per-record criteria + deleted-status loader (<see cref="MatchCriteria"/> plus soft-deleted
/// status keyed by record id), merging duplicate canonical groups (full and candidate-bounded,
/// including transitive chains), the per-tenant reconciliation cursor round-trip, and the
/// cursor-bounded chunked reconcile pass over newly-created links.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Deduplication")]
public class DeduplicationReconcileTests : IDisposable
{
    private static readonly Guid TestTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    // Shared because EF builds an internal service provider per distinct interceptor set, and one per
    // test trips its many-providers guard. Tests within a class run one at a time.
    private static readonly LinkLoadRecorder LoadedLinks = new();
    private static readonly FailingReads FailingReadsInterceptor = new();
    private static readonly ReadCounter Reads = new();
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly DuplicateReconciler _service;

    public DeduplicationReconcileTests()
    {
        // In-memory SQLite database for testing — mirrors CarbIntakeRepositoryTests.
        _db = TestDbContextFactory.CreateSqliteWithTenant(TestTenantId, "test", LoadedLinks, FailingReadsInterceptor, Reads);

        _context = _db.CreateContext();
        _context.TenantId = TestTenantId;

        _service = DeduplicationModules.Reconciler(_context.AsFactory());
    }

    private async Task<ReconcileCursor?> CursorAsync()
    {
        await using var db = await _context.AsFactory().CreateAsync();
        return await DuplicateReconciler.GetCursorAsync(db, CancellationToken.None);
    }

    private async Task SetCursorAsync(ReconcileCursor cursor)
    {
        await using var db = await _context.AsFactory().CreateAsync();
        await DuplicateReconciler.SetCursorAsync(db, cursor, CancellationToken.None);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task LoadRecordInfoAsync_CarbIntake_ReturnsCriteriaAndDeletedFlag()
    {
        var live = Guid.CreateVersion7();
        var gone = Guid.CreateVersion7();
        _context.CarbIntakes.Add(new CarbIntakeEntity { Id = live, TenantId = TestTenantId, Carbs = 42, Timestamp = DateTime.UtcNow });
        _context.CarbIntakes.Add(new CarbIntakeEntity { Id = gone, TenantId = TestTenantId, Carbs = 42, Timestamp = DateTime.UtcNow, DeletedAt = DateTime.UtcNow });
        await _context.SaveChangesAsync();

        var info = await LinkedRecordTypes.LoadRecordInfoAsync(_context, RecordType.CarbIntake, new HashSet<Guid> { live, gone }, default);

        info[live].Criteria.Carbs.Should().Be(42);
        info[live].IsDeleted.Should().BeFalse();
        info[gone].IsDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task LoadRecordInfoAsync_StateSpan_ReturnsCriteriaAndDeletedFlag()
    {
        var live = Guid.CreateVersion7();
        var gone = Guid.CreateVersion7();
        var start = new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc);
        _context.StateSpans.Add(new StateSpanEntity
        {
            Id = live, TenantId = TestTenantId, Category = nameof(StateSpanCategory.Exercise),
            State = "Running", StartTimestamp = start
        });
        _context.StateSpans.Add(new StateSpanEntity
        {
            Id = gone, TenantId = TestTenantId, Category = nameof(StateSpanCategory.Exercise),
            State = "Running", StartTimestamp = start, DeletedAt = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();

        var info = await LinkedRecordTypes.LoadRecordInfoAsync(_context, RecordType.StateSpan, new HashSet<Guid> { live, gone }, default);

        info[live].Criteria.Category.Should().Be(StateSpanCategory.Exercise);
        info[live].Criteria.State.Should().Be("Running");
        info[live].IsDeleted.Should().BeFalse();
        info[gone].IsDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task LoadRecordInfoAsync_DoesNotTrackLoadedEntities()
    {
        // Regression guard: the reconcile/match read paths must use AsNoTracking. On large
        // historical backfill batches (thousands of records spanning months), change-tracker
        // snapshots over the loaded entities exhausted the API's memory (OutOfMemoryException).
        var id = Guid.CreateVersion7();
        _context.CarbIntakes.Add(new CarbIntakeEntity { Id = id, TenantId = TestTenantId, Carbs = 42, Timestamp = DateTime.UtcNow });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        await LinkedRecordTypes.LoadRecordInfoAsync(_context, RecordType.CarbIntake, new HashSet<Guid> { id }, default);

        _context.ChangeTracker.Entries<CarbIntakeEntity>().Should().BeEmpty(
            "dedup reads are read-only and must not change-track loaded entities");
    }

    [Fact]
    public async Task LoadRecordInfoAsync_CarbIntake_ExcludesOtherTenants()
    {
        var mine = Guid.CreateVersion7();
        var theirs = Guid.CreateVersion7();
        var otherTenant = Guid.Parse("00000000-0000-0000-0000-000000000002");

        // The cross-tenant row references a real tenant, so seed it (bypassing the
        // query filter) to satisfy the FK constraint without it leaking into _context.
        using (var seedContext = _db.CreateContext())
        {
            seedContext.TenantId = otherTenant;
            seedContext.Tenants.Add(new TenantEntity { Id = otherTenant, Slug = "other" });
            seedContext.SaveChanges();
        }

        // Seed a record for the current tenant and one belonging to a different tenant.
        // IgnoreQueryFilters bypasses the soft-delete filter, so tenant scoping must be
        // re-applied explicitly; otherwise the cross-tenant row leaks into the result.
        _context.CarbIntakes.Add(new CarbIntakeEntity { Id = mine, TenantId = TestTenantId, Carbs = 10, Timestamp = DateTime.UtcNow });
        _context.CarbIntakes.Add(new CarbIntakeEntity { Id = theirs, TenantId = otherTenant, Carbs = 99, Timestamp = DateTime.UtcNow });
        await _context.SaveChangesAsync();

        var info = await LinkedRecordTypes.LoadRecordInfoAsync(_context, RecordType.CarbIntake, new HashSet<Guid> { mine, theirs }, default);

        info.Should().ContainKey(mine);
        info.Should().NotContainKey(theirs);
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_MergesTwoPrimaryGroupsForSameMeal()
    {
        var t = DateTime.UtcNow;
        var mylife = await AddCarb(t, "mylife-connector", 50);
        var glooko = await AddCarb(t.AddSeconds(20), "glooko-connector", 50);
        AddPrimaryLink(RecordType.CarbIntake, mylife, t.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, glooko, t.AddSeconds(20).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();

        var merged = await _service.MergeAllAsync(RecordType.CarbIntake, CancellationToken.None);

        merged.Should().Be(1);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(1);
        links.Count(l => l.IsPrimary).Should().Be(1);
        links.Single(l => l.IsPrimary).RecordId.Should().Be(mylife); // earliest, non-deleted
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("manual")]
    [InlineData("nightscout-connector")]
    public async Task MergeDuplicateGroupsAsync_OneSourceSecondsApart_StaysTwoGroups(string source)
    {
        var t = DateTime.UtcNow;
        var first = await AddCarb(t, source, 20);
        var second = await AddCarb(t.AddSeconds(20), source, 20);
        AddPrimaryLink(RecordType.CarbIntake, first, t.ToMills(), source);
        AddPrimaryLink(RecordType.CarbIntake, second, t.AddSeconds(20).ToMills(), source);
        await _context.SaveChangesAsync();

        var merged = await _service.MergeAllAsync(RecordType.CarbIntake, CancellationToken.None);

        merged.Should().Be(0);
    }

    [Fact]
    public async Task StateSpansFromOneUploader_SecondsApart_StillGroup()
    {
        var t = DateTime.UtcNow;
        var inputs = new[] { t, t.AddSeconds(5) }.Select(start =>
        {
            var span = new StateSpanEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TestTenantId,
                Category = nameof(StateSpanCategory.PumpMode),
                State = "Suspended",
                StartTimestamp = start,
                Source = "openaps://phone",
            };
            _context.StateSpans.Add(span);
            return span;
        }).ToList();
        await _context.SaveChangesAsync();

        foreach (var span in inputs)
        {
            await DeduplicationModules.Linker(_context.AsFactory()).DeduplicateBatchAsync(RecordType.StateSpan,
                [new DeduplicationInput(span.Id, span.StartTimestamp.ToMills(), span.Source!, MatchCriteriaMapper.From(span))]);
        }
        var merged = await _service.MergeAllAsync(RecordType.StateSpan, CancellationToken.None);

        merged.Should().Be(0);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "statespan").ToListAsync();
        links.Should().HaveCount(2);
        links.Select(l => l.CanonicalId).Distinct().Should().ContainSingle();
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_TidepoolTwins_Merge()
    {
        var t = DateTime.UtcNow;
        var first = await AddCarb(t, "tidepool-connector", 20);
        var twin = await AddCarb(t, "tidepool-connector", 20);
        AddPrimaryLink(RecordType.CarbIntake, first, t.ToMills(), "tidepool-connector");
        AddPrimaryLink(RecordType.CarbIntake, twin, t.ToMills(), "tidepool-connector");
        await _context.SaveChangesAsync();

        var merged = await _service.MergeAllAsync(RecordType.CarbIntake, CancellationToken.None);

        merged.Should().Be(1);
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_TidepoolCarbsEachCloseToTheNext_Merge()
    {
        var t = DateTime.UtcNow;
        foreach (var at in new[] { t, t.AddSeconds(25), t.AddSeconds(50) })
            AddPrimaryLink(RecordType.CarbIntake, await AddCarb(at, "tidepool-connector", 20), at.ToMills(), "tidepool-connector");
        await _context.SaveChangesAsync();

        (await _service.MergeAllAsync(RecordType.CarbIntake, CancellationToken.None)).Should().Be(2);
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_ChainThroughAConnectorCopy_KeepsTwoUnknownRecordsApart()
    {
        var t = DateTime.UtcNow;
        var first = await AddCarb(t, "unknown", 20);
        var copy = await AddCarb(t.AddSeconds(10), "tidepool-connector", 20);
        var second = await AddCarb(t.AddSeconds(20), "unknown", 20);
        AddPrimaryLink(RecordType.CarbIntake, first, t.ToMills(), "unknown");
        AddPrimaryLink(RecordType.CarbIntake, copy, t.AddSeconds(10).ToMills(), "tidepool-connector");
        AddPrimaryLink(RecordType.CarbIntake, second, t.AddSeconds(20).ToMills(), "unknown");
        await _context.SaveChangesAsync();

        var merged = await _service.MergeAllAsync(RecordType.CarbIntake, CancellationToken.None);

        merged.Should().Be(1);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Single(l => l.RecordId == first).CanonicalId.Should().NotBe(links.Single(l => l.RecordId == second).CanonicalId);
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_DoesNotMergeDifferentValues()
    {
        var t = DateTime.UtcNow;
        var mylife = await AddCarb(t, "mylife-connector", 50);
        var glooko = await AddCarb(t.AddSeconds(20), "glooko-connector", 80);
        AddPrimaryLink(RecordType.CarbIntake, mylife, t.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, glooko, t.AddSeconds(20).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();

        var merged = await _service.MergeAllAsync(RecordType.CarbIntake, CancellationToken.None);

        merged.Should().Be(0);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(2);
    }

    [Theory]
    [InlineData(120.0, 120.8, 1)]
    [InlineData(120.0, 121.1, 0)]
    [InlineData(120.0, 123.0, 0)]
    public async Task MergeDuplicateGroupsAsync_AppliesTheSameGlucoseToleranceAsTheInsertPath(
        double firstMgdl, double secondMgdl, int expectedMerges)
    {
        // The merge pass reloads criteria from the entities while the insert path takes them from
        // the repository. Both resolve through MatchCriteriaMapper, so a reading pair the insert
        // path keeps apart must not be merged here. Bracketing 0.8 against 1.1 pins the window to
        // 1.0 rather than merely ruling out the 5.0 the merge pass used to apply.
        var t = DateTime.UtcNow;
        var mylife = await AddSensorGlucose(t, "mylife-connector", firstMgdl);
        var glooko = await AddSensorGlucose(t.AddSeconds(20), "glooko-connector", secondMgdl);
        AddPrimaryLink(RecordType.SensorGlucose, mylife, t.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.SensorGlucose, glooko, t.AddSeconds(20).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();

        var merged = await _service.MergeAllAsync(RecordType.SensorGlucose, CancellationToken.None);

        merged.Should().Be(expectedMerges);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters()
            .Where(l => l.RecordType == "sensorglucose").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(expectedMerges == 1 ? 1 : 2);
    }

    [Theory]
    [InlineData(RecordType.Bolus, 1.00, 1.04, 1)]
    [InlineData(RecordType.Bolus, 1.00, 1.08, 0)]
    [InlineData(RecordType.CarbIntake, 20.0, 20.5, 1)]
    [InlineData(RecordType.CarbIntake, 20.0, 21.5, 0)]
    [InlineData(RecordType.TempBasal, 1.00, 1.04, 1)]
    [InlineData(RecordType.TempBasal, 1.00, 1.08, 0)]
    public async Task MergeDuplicateGroupsAsync_AppliesEachDoseTypesTolerance(
        RecordType recordType, double first, double second, int expectedMerges)
    {
        var mylife = await AddDose(recordType, WideBase, "mylife-connector", first);
        var glooko = await AddDose(recordType, WideBase.AddSeconds(10), "glooko-connector", second);
        AddPrimaryLink(recordType, mylife, WideBase.ToMills(), "mylife-connector");
        AddPrimaryLink(recordType, glooko, WideBase.AddSeconds(10).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();

        (await _service.MergeAllAsync(recordType, CancellationToken.None)).Should().Be(expectedMerges);
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_DoesNotMergeOutsideWindow()
    {
        var t = DateTime.UtcNow;
        // 15 minutes apart: past the wide window, so neither pass can reach across.
        var mylife = await AddCarb(t, "mylife-connector", 50);
        var glooko = await AddCarb(t.AddMinutes(15), "glooko-connector", 50);
        AddPrimaryLink(RecordType.CarbIntake, mylife, t.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, glooko, t.AddMinutes(15).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();

        var merged = await _service.MergeAllAsync(RecordType.CarbIntake, CancellationToken.None);

        merged.Should().Be(0);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_PrefersNonDeletedAsPrimary()
    {
        var t = DateTime.UtcNow;
        // Earliest record is soft-deleted; the later non-deleted record must become the surviving primary.
        var deleted = await AddCarb(t, "mylife-connector", 50, deletedAt: DateTime.UtcNow);
        var live = await AddCarb(t.AddSeconds(20), "glooko-connector", 50);
        AddPrimaryLink(RecordType.CarbIntake, deleted, t.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, live, t.AddSeconds(20).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();

        var merged = await _service.MergeAllAsync(RecordType.CarbIntake, CancellationToken.None);

        merged.Should().Be(1);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(1);
        links.Count(l => l.IsPrimary).Should().Be(1);
        links.Single(l => l.IsPrimary).RecordId.Should().Be(live); // earliest non-deleted
    }

    /// <summary>
    /// A pair of record ids whose relative order under <see cref="Comparer{T}.Default"/> is fixed,
    /// so a tie-break assertion does not depend on generated ids.
    /// </summary>
    private static readonly Guid LowerRecordId = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid HigherRecordId = Guid.Parse("00000000-0000-0000-0000-00000000000b");

    [Fact]
    public void PickSurvivor_BreaksATimestampTieOnRecordId()
    {
        // A cross-source pair normally shares the millisecond, so the timestamp decides nothing and
        // the choice must not fall out of whichever row the database returned first.
        var info = Promotable(LowerRecordId, HigherRecordId);

        DuplicateMatching.PickSurvivor(RecordType.CarbIntake, TiedRows(LowerRecordId, HigherRecordId), info)
            .RecordId.Should().Be(LowerRecordId);
        DuplicateMatching.PickSurvivor(RecordType.CarbIntake, TiedRows(HigherRecordId, LowerRecordId), info)
            .RecordId.Should().Be(LowerRecordId);
    }

    [Fact]
    public void PickSurvivor_TreatsAMissingRecordAsUnpromotable()
    {
        // An orphaned link reads exactly as a deleted record, so promoting it would render the
        // whole canonical group as nothing.
        DuplicateMatching.PickSurvivor(
                RecordType.CarbIntake, TiedRows(LowerRecordId, HigherRecordId), Promotable(HigherRecordId))
            .RecordId.Should().Be(HigherRecordId);
    }

    private static readonly Guid InferredId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid VendorId = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid PersonId = Guid.Parse("00000000-0000-0000-0000-000000000003");

    /// <summary>
    /// One reservoir change three ways, earliest first: a CareLink inference, a Glooko upload of the pump's
    /// event ten minutes later, and a person's entry with no data source twenty minutes later.
    /// </summary>
    private static (LinkedRecordEntity[] Rows, Dictionary<Guid, DuplicateMatching.RecordInfo> Info) OneChange(
        params Guid[] members)
    {
        LinkedRecordEntity[] all =
        [
            new() { RecordId = InferredId, SourceTimestamp = 1_700_000_000_000, DataSource = DataSources.CareLinkConnector, IsPrimary = true },
            new() { RecordId = VendorId, SourceTimestamp = 1_700_000_600_000, DataSource = DataSources.GlookoConnector },
            new() { RecordId = PersonId, SourceTimestamp = 1_700_001_200_000, DataSource = DeduplicationInput.UnknownDataSource },
        ];
        var rows = all.Where(r => members.Contains(r.RecordId)).ToArray();
        var info = rows.ToDictionary(
            r => r.RecordId,
            r => new DuplicateMatching.RecordInfo(
                new MatchCriteria { EventType = "ReservoirChange", Inferred = r.RecordId == InferredId }, IsDeleted: false));
        return (rows, info);
    }

    [Fact]
    public void PickSurvivor_OfOneDeviceChange_PrefersThePersonsEntry_ThenTheVendorEvent_ThenTheInference()
    {
        var (all, allInfo) = OneChange(InferredId, VendorId, PersonId);
        DuplicateMatching.PickSurvivor(RecordType.DeviceEvent, all, allInfo).RecordId.Should().Be(PersonId);

        var (recorded, recordedInfo) = OneChange(InferredId, VendorId);
        DuplicateMatching.PickSurvivor(RecordType.DeviceEvent, recorded, recordedInfo).RecordId.Should().Be(VendorId);

        var (entered, enteredInfo) = OneChange(VendorId, PersonId);
        DuplicateMatching.PickSurvivor(RecordType.DeviceEvent, entered, enteredInfo).RecordId.Should().Be(PersonId);
    }

    [Fact]
    public void PickSurvivor_OfOneDeviceChange_PassesOverADeletedEntry()
    {
        var (rows, info) = OneChange(InferredId, PersonId);
        info[PersonId] = info[PersonId] with { IsDeleted = true };

        DuplicateMatching.PickSurvivor(RecordType.DeviceEvent, rows, info).RecordId.Should().Be(InferredId);
    }

    /// <summary>The inference's readings are 40 minutes apart, so its span with two hours each side is -120 to 160.</summary>
    [Theory]
    [InlineData(-120)]
    [InlineData(20)]
    [InlineData(160)]
    public async Task MergeAllAsync_JoinsAnInferredChangeToTheEntryOfItInItsSpan_AndTheEntrySurvives(int minutesAfter)
    {
        var t = DateTime.UtcNow.AddHours(-6);
        var inferred = await AddLinkedDeviceEvent(
            t, DataSources.CareLinkConnector, "ReservoirChange", inferred: true, latestPossible: t.AddMinutes(40));
        var entry = await AddLinkedDeviceEvent(
            t.AddMinutes(minutesAfter), DeduplicationInput.UnknownDataSource, "InsulinChange", inferred: false);

        var merged = await _service.MergeAllAsync(RecordType.DeviceEvent, CancellationToken.None);

        merged.Should().Be(1);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters()
            .Where(l => l.RecordType == "deviceevent").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().ContainSingle();
        links.Single(l => l.IsPrimary).RecordId.Should().Be(entry);
        links.Select(l => l.RecordId).Should().Contain(inferred);
    }

    [Theory]
    [InlineData(-121, "ReservoirChange")]
    [InlineData(161, "ReservoirChange")]
    [InlineData(20, "SiteChange")]
    public async Task MergeAllAsync_LeavesAnEntryOutsideTheInferencesSpan_OrOfAnotherKind_Apart(
        int minutesAfter, string entryType)
    {
        var t = DateTime.UtcNow.AddHours(-6);
        await AddLinkedDeviceEvent(
            t, DataSources.CareLinkConnector, "ReservoirChange", inferred: true, latestPossible: t.AddMinutes(40));
        await AddLinkedDeviceEvent(t.AddMinutes(minutesAfter), DeduplicationInput.UnknownDataSource, entryType, inferred: false);

        (await _service.MergeAllAsync(RecordType.DeviceEvent, CancellationToken.None)).Should().Be(0);
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_CandidatePath_JoinsAnEntryAtTheFarEdgeOfTheInferencesSpan()
    {
        var t = DateTime.UtcNow.AddHours(-6);
        await AddLinkedDeviceEvent(
            t, DataSources.CareLinkConnector, "ReservoirChange", inferred: true, latestPossible: t.AddMinutes(40));
        var entry = await AddLinkedDeviceEvent(
            t.AddMinutes(160), DeduplicationInput.UnknownDataSource, "InsulinChange", inferred: false);
        var entryGroup = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters()
            .Where(l => l.RecordId == entry).Select(l => l.CanonicalId).SingleAsync();

        var merged = await _service.MergeDuplicateGroupsAsync(
            RecordType.DeviceEvent, new HashSet<Guid> { entryGroup }, CancellationToken.None);

        merged.Should().Be(1);
    }

    [Fact]
    public async Task MergeAllAsync_JoinsAnInferredChangeToTheNearestEntryThatIsNotDeleted()
    {
        var t = DateTime.UtcNow.AddHours(-6);
        var inferred = await AddLinkedDeviceEvent(
            t, DataSources.CareLinkConnector, "ReservoirChange", inferred: true, latestPossible: t.AddMinutes(40));
        var further = await AddLinkedDeviceEvent(
            t.AddMinutes(-100), DeduplicationInput.UnknownDataSource, "ReservoirChange", inferred: false);
        var deleted = await AddLinkedDeviceEvent(
            t.AddMinutes(20), DeduplicationInput.UnknownDataSource, "ReservoirChange", inferred: false, deletedAt: t.AddMinutes(25));
        var nearest = await AddLinkedDeviceEvent(
            t.AddMinutes(30), DeduplicationInput.UnknownDataSource, "ReservoirChange", inferred: false);

        await _service.MergeAllAsync(RecordType.DeviceEvent, CancellationToken.None);

        var groupOf = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters()
            .Where(l => l.RecordType == "deviceevent").ToDictionaryAsync(l => l.RecordId, l => l.CanonicalId);
        groupOf[inferred].Should().Be(groupOf[nearest], "the change is shown once, as the entry nearest the inference");
        groupOf[deleted].Should().NotBe(groupOf[inferred], "a deleted entry takes no change");
        groupOf[further].Should().NotBe(groupOf[inferred]);
    }

    /// <summary>A reservoir topped up twice: the entry between the two rises joins one of them, not both.</summary>
    [Fact]
    public async Task MergeAllAsync_JoinsAnEntryToOneOfTwoLevelRisesAroundIt()
    {
        var t = DateTime.UtcNow.AddHours(-6);
        var first = await AddLinkedDeviceEvent(
            t.AddMinutes(-60), DataSources.CareLinkConnector, "ReservoirChange", inferred: true, latestPossible: t.AddMinutes(-20));
        var entry = await AddLinkedDeviceEvent(t, DeduplicationInput.UnknownDataSource, "ReservoirChange", inferred: false);
        var second = await AddLinkedDeviceEvent(
            t.AddMinutes(60), DataSources.CareLinkConnector, "ReservoirChange", inferred: true, latestPossible: t.AddMinutes(100));

        (await _service.MergeAllAsync(RecordType.DeviceEvent, CancellationToken.None)).Should().Be(1);

        var groupOf = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters()
            .Where(l => l.RecordType == "deviceevent").ToDictionaryAsync(l => l.RecordId, l => l.CanonicalId);
        groupOf[first].Should().Be(groupOf[entry]);
        groupOf[second].Should().NotBe(groupOf[entry]);
    }

    [Fact]
    public void PickSurvivor_OfADeviceChangeThePrecedenceDoesNotCover_KeepsTheEarliest()
    {
        var (rows, info) = OneChange(InferredId, VendorId, PersonId);
        foreach (var id in info.Keys.ToList())
            info[id] = info[id] with { Criteria = new MatchCriteria { EventType = "SiteChange", Inferred = id == InferredId } };

        DuplicateMatching.PickSurvivor(RecordType.DeviceEvent, rows, info).RecordId.Should().Be(InferredId);
    }

    [Fact]
    public void PickSurvivor_ReadsADeviceEventsKindWhateverItsCase()
    {
        var (rows, info) = OneChange(InferredId, VendorId);
        foreach (var id in info.Keys.ToList())
            info[id] = info[id] with { Criteria = info[id].Criteria with { EventType = "reservoirchange" } };

        DuplicateMatching.PickSurvivor(RecordType.DeviceEvent, rows, info).RecordId.Should().Be(VendorId);
    }

    [Fact]
    public void PickSurvivor_RanksTheSourcesOfDeviceEventsOnly()
    {
        var (rows, info) = OneChange(InferredId, VendorId, PersonId);

        DuplicateMatching.PickSurvivor(RecordType.CarbIntake, rows, info).RecordId.Should().Be(
            InferredId, "every other record type keeps the earliest");
    }

    [Fact]
    public void PickSurvivor_FallsBackToTheEarliestWhenNothingIsPromotable()
    {
        var deleted = new Dictionary<Guid, DuplicateMatching.RecordInfo>
        {
            [LowerRecordId] = new(new MatchCriteria(), IsDeleted: true),
            [HigherRecordId] = new(new MatchCriteria(), IsDeleted: true)
        };

        DuplicateMatching.PickSurvivor(RecordType.CarbIntake, TiedRows(HigherRecordId, LowerRecordId), deleted)
            .RecordId.Should().Be(LowerRecordId);
    }

    [Fact]
    public void PickSurvivor_PassesOverASpanAMateSuperseded_ButNotOneAnOutsiderDid()
    {
        var outsider = Guid.Parse("00000000-0000-0000-0000-00000000000c");
        LinkedRecordEntity[] rows =
        [
            new() { RecordId = LowerRecordId, SourceTimestamp = 1_700_000_000_000, IsPrimary = true },
            new() { RecordId = HigherRecordId, SourceTimestamp = 1_700_000_010_000 }
        ];
        var info = new Dictionary<Guid, DuplicateMatching.RecordInfo>
        {
            [LowerRecordId] = new(new MatchCriteria(), IsDeleted: false, new(HigherRecordId, Closed)),
            [HigherRecordId] = new(new MatchCriteria(), IsDeleted: false, new(outsider, Closed.AddHours(1)))
        };

        DuplicateMatching.PickSurvivor(RecordType.StateSpan, rows, info).RecordId.Should().Be(HigherRecordId);
    }

    [Fact]
    public void PickSurvivor_PrefersTheMemberStillRunning_AndOtherwiseTheEarliest()
    {
        LinkedRecordEntity[] rows =
        [
            new() { RecordId = LowerRecordId, SourceTimestamp = 1_700_000_000_000, IsPrimary = true },
            new() { RecordId = HigherRecordId, SourceTimestamp = 1_700_000_010_000 }
        ];
        var endedFirst = new Dictionary<Guid, DuplicateMatching.RecordInfo>
        {
            [LowerRecordId] = new(new MatchCriteria(), IsDeleted: false, new(null, Closed)),
            [HigherRecordId] = new(new MatchCriteria(), IsDeleted: false, new(null, Closed.AddHours(1)))
        };
        var stillRunning = new Dictionary<Guid, DuplicateMatching.RecordInfo>(endedFirst)
        {
            [HigherRecordId] = new(new MatchCriteria(), IsDeleted: false, new(null, null))
        };

        DuplicateMatching.PickSurvivor(RecordType.StateSpan, rows, endedFirst).RecordId.Should().Be(
            LowerRecordId, "a later planned end must not displace an earlier observed one");
        DuplicateMatching.PickSurvivor(RecordType.StateSpan, rows, stillRunning).RecordId.Should().Be(HigherRecordId);
    }

    [Fact]
    public void PickSurvivor_DoesNotPassOverASpanWhoseSupersederWasDeleted()
    {
        var middle = Guid.Parse("00000000-0000-0000-0000-00000000000c");
        LinkedRecordEntity[] rows =
        [
            new() { RecordId = LowerRecordId, SourceTimestamp = 1_700_000_000_000, IsPrimary = true },
            new() { RecordId = middle, SourceTimestamp = 1_700_000_005_000 },
            new() { RecordId = HigherRecordId, SourceTimestamp = 1_700_000_010_000 }
        ];
        var info = new Dictionary<Guid, DuplicateMatching.RecordInfo>
        {
            [LowerRecordId] = new(new MatchCriteria(), IsDeleted: false, new(HigherRecordId, Closed)),
            [middle] = new(new MatchCriteria(), IsDeleted: false, new(null, Closed.AddHours(1))),
            [HigherRecordId] = new(new MatchCriteria(), IsDeleted: true)
        };

        DuplicateMatching.PickSurvivor(RecordType.StateSpan, rows, info).RecordId.Should().Be(LowerRecordId);
    }

    private static readonly DateTime Closed = new(2023, 11, 14, 23, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void PickSurvivor_PromotesASpanAMateSuperseded_WhenNoOtherMemberIsLive()
    {
        LinkedRecordEntity[] rows =
        [
            new() { RecordId = LowerRecordId, SourceTimestamp = 1_700_000_000_000 },
            new() { RecordId = HigherRecordId, SourceTimestamp = 1_700_000_010_000, IsPrimary = true }
        ];
        var info = new Dictionary<Guid, DuplicateMatching.RecordInfo>
        {
            [LowerRecordId] = new(new MatchCriteria(), IsDeleted: false, new(HigherRecordId, Closed)),
            [HigherRecordId] = new(new MatchCriteria(), IsDeleted: true)
        };

        DuplicateMatching.PickSurvivor(RecordType.StateSpan, rows, info).RecordId.Should().Be(LowerRecordId);
    }

    public static TheoryData<RecordType, string> RelayCopies()
    {
        var data = new TheoryData<RecordType, string>();
        foreach (var recordType in Enum.GetValues<RecordType>())
            foreach (var relay in DataSources.RelayConnectors)
                data.Add(recordType, relay);
        return data;
    }

    [Theory]
    [MemberData(nameof(RelayCopies))]
    public void PickSurvivor_PrefersTheDevicesOwnRecordToARelaysEarlierCopy(RecordType recordType, string relay)
    {
        LinkedRecordEntity[] rows =
        [
            new() { RecordId = LowerRecordId, SourceTimestamp = 1_700_000_000_000, DataSource = relay, IsPrimary = true },
            new() { RecordId = HigherRecordId, SourceTimestamp = 1_700_000_060_000, DataSource = DataSources.DexcomConnector },
        ];

        DuplicateMatching.PickSurvivor(recordType, rows, Promotable(LowerRecordId, HigherRecordId))
            .RecordId.Should().Be(HigherRecordId);
    }

    [Theory]
    [InlineData(RecordType.Bolus)]
    [InlineData(RecordType.SensorGlucose)]
    public void PickSurvivor_BetweenRecordsNoRelaySent_KeepsTheFirstArrival(RecordType recordType)
    {
        LinkedRecordEntity[] rows =
        [
            new() { RecordId = HigherRecordId, SourceTimestamp = 1_700_000_000_000, DataSource = DataSources.CareLinkConnector, IsPrimary = true },
            new() { RecordId = LowerRecordId, SourceTimestamp = 1_700_000_060_000, DataSource = DataSources.DexcomConnector },
        ];

        DuplicateMatching.PickSurvivor(recordType, rows, Promotable(LowerRecordId, HigherRecordId))
            .RecordId.Should().Be(HigherRecordId);
    }

    [Theory]
    [InlineData(DataSources.DexcomConnector)]
    [InlineData(DataSources.XDrip)]
    public void PickSurvivor_PrefersTheCgmsOwnReadingToTwiistsEarlierCopy(string cgm)
    {
        LinkedRecordEntity[] rows =
        [
            new() { RecordId = LowerRecordId, SourceTimestamp = 1_700_000_000_000, DataSource = DataSources.TwiistConnector, IsPrimary = true },
            new() { RecordId = HigherRecordId, SourceTimestamp = 1_700_000_060_000, DataSource = cgm },
        ];

        DuplicateMatching.PickSurvivor(RecordType.SensorGlucose, rows, Promotable(LowerRecordId, HigherRecordId))
            .RecordId.Should().Be(HigherRecordId);
    }

    [Theory]
    [InlineData(RecordType.Bolus)]
    [InlineData(RecordType.CarbIntake)]
    [InlineData(RecordType.BGCheck)]
    public void PickSurvivor_KeepsTwiistsEarlierRecordOfEveryOtherKindOverARelaysCopy(RecordType recordType)
    {
        LinkedRecordEntity[] rows =
        [
            new() { RecordId = HigherRecordId, SourceTimestamp = 1_700_000_000_000, DataSource = DataSources.TwiistConnector, IsPrimary = true },
            new() { RecordId = LowerRecordId, SourceTimestamp = 1_700_000_060_000, DataSource = DataSources.NightscoutConnector },
        ];

        DuplicateMatching.PickSurvivor(recordType, rows, Promotable(LowerRecordId, HigherRecordId))
            .RecordId.Should().Be(HigherRecordId);
    }

    [Theory]
    [InlineData(RecordType.Bolus)]
    [InlineData(RecordType.CarbIntake)]
    public void PickSurvivor_PrefersTwiistsRecordToARelaysEarlierCopyOfEveryOtherKind(RecordType recordType)
    {
        LinkedRecordEntity[] rows =
        [
            new() { RecordId = LowerRecordId, SourceTimestamp = 1_700_000_000_000, DataSource = DataSources.NightscoutConnector, IsPrimary = true },
            new() { RecordId = HigherRecordId, SourceTimestamp = 1_700_000_060_000, DataSource = DataSources.TwiistConnector },
        ];

        DuplicateMatching.PickSurvivor(recordType, rows, Promotable(LowerRecordId, HigherRecordId))
            .RecordId.Should().Be(HigherRecordId);
    }

    [Fact]
    public void RankOf_PutsAFoodLogsCarbIntakeBehindThePumpsAndOnlyForCarbs()
    {
        DuplicateMatching.RankOf(RecordType.CarbIntake, null, DataSources.GoogleHealthConnector)
            .Should().BeGreaterThan(DuplicateMatching.RankOf(RecordType.CarbIntake, null, DataSources.CareLinkConnector),
                "a loop reads only some food logs, so the pump's carbs lead the group");
        DuplicateMatching.RankOf(RecordType.Bolus, null, DataSources.GoogleHealthConnector)
            .Should().Be(DuplicateMatching.RankOf(RecordType.Bolus, null, DataSources.CareLinkConnector));
    }

    [Fact]
    public void RankOf_PutsAFoodLogsCarbIntakeBehindARelaysCopyOfTheLoopsCarbs()
    {
        DuplicateMatching.RankOf(RecordType.CarbIntake, null, DataSources.GoogleHealthConnector)
            .Should().BeGreaterThan(DuplicateMatching.RankOf(RecordType.CarbIntake, null, DataSources.NightscoutConnector),
                "the loop's carbs lead the group even when a relay brought them");
        DuplicateMatching.RankOf(RecordType.CarbIntake, null, DataSources.NightscoutConnector)
            .Should().BeGreaterThan(DuplicateMatching.RankOf(RecordType.CarbIntake, null, DataSources.CareLinkConnector));
    }

    [Fact]
    public void RankOf_PutsDeviceEventPrecedenceBeforeRelayness()
    {
        var recorded = new MatchCriteria { EventType = "ReservoirChange" };
        var inferred = new MatchCriteria { EventType = "ReservoirChange", Inferred = true };

        DuplicateMatching.RankOf(RecordType.DeviceEvent, recorded, DataSources.GlookoConnector)
            .Should().BeLessThan(DuplicateMatching.RankOf(RecordType.DeviceEvent, inferred, DataSources.CareLinkConnector),
                "a relayed recorded change still outranks an inference");
        DuplicateMatching.RankOf(RecordType.DeviceEvent, recorded, DataSources.CareLinkConnector)
            .Should().BeLessThan(DuplicateMatching.RankOf(RecordType.DeviceEvent, recorded, DataSources.GlookoConnector),
                "within one precedence the device's own record outranks the relay's");
        DuplicateMatching.RankOf(RecordType.DeviceEvent, null, DataSources.GlookoConnector)
            .Should().BeLessThan(DuplicateMatching.RankOf(RecordType.DeviceEvent, recorded, DataSources.CareLinkConnector),
                "a person's entry outranks a recorded change from any source");
    }

    /// <summary>
    /// Two links sharing one source timestamp, in the given order.
    /// </summary>
    private static LinkedRecordEntity[] TiedRows(Guid first, Guid second) =>
    [
        new() { RecordId = first, SourceTimestamp = 1_700_000_000_000, DataSource = "mylife-connector", IsPrimary = true },
        new() { RecordId = second, SourceTimestamp = 1_700_000_000_000, DataSource = "tandem-connector" }
    ];

    /// <summary>
    /// Record info marking every listed id as present and not deleted.
    /// </summary>
    private static Dictionary<Guid, DuplicateMatching.RecordInfo> Promotable(params Guid[] ids) =>
        ids.ToDictionary(id => id, _ => new DuplicateMatching.RecordInfo(new MatchCriteria(), IsDeleted: false));

    [Fact]
    public async Task MergeDuplicateGroupsAsync_MergesTransitiveThreeGroupChain()
    {
        var t = DateTime.UtcNow;
        // Three groups 20s apart: endpoints are 40s apart (> the 30s window) but connect
        // transitively through the middle group, so all three must collapse to one.
        var a = await AddCarb(t, "mylife-connector", 50);
        var b = await AddCarb(t.AddSeconds(20), "glooko-connector", 50);
        var c = await AddCarb(t.AddSeconds(40), "libre-connector", 50);
        AddPrimaryLink(RecordType.CarbIntake, a, t.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, b, t.AddSeconds(20).ToMills(), "glooko-connector");
        AddPrimaryLink(RecordType.CarbIntake, c, t.AddSeconds(40).ToMills(), "libre-connector");
        await _context.SaveChangesAsync();

        var merged = await _service.MergeAllAsync(RecordType.CarbIntake, CancellationToken.None);

        merged.Should().Be(2);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(1);
        links.Count(l => l.IsPrimary).Should().Be(1);
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_CandidatePath_MergesCandidateWithNeighbour()
    {
        var t = DateTime.UtcNow;
        var mylife = await AddCarb(t, "mylife-connector", 50);
        var glooko = await AddCarb(t.AddSeconds(20), "glooko-connector", 50);
        AddPrimaryLink(RecordType.CarbIntake, mylife, t.ToMills(), "mylife-connector");
        var glookoCanonical = AddPrimaryLink(RecordType.CarbIntake, glooko, t.AddSeconds(20).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();

        var merged = await _service.MergeDuplicateGroupsAsync(
            RecordType.CarbIntake,
            new HashSet<Guid> { glookoCanonical },
            CancellationToken.None);

        merged.Should().Be(1);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(1);
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_CandidatePath_LeavesUnrelatedPairAlone()
    {
        var t = DateTime.UtcNow;
        // Candidate group plus its in-window neighbour (these should merge).
        var candA = await AddCarb(t, "mylife-connector", 50);
        var candB = await AddCarb(t.AddSeconds(20), "glooko-connector", 50);
        var candCanonical = AddPrimaryLink(RecordType.CarbIntake, candA, t.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, candB, t.AddSeconds(20).ToMills(), "glooko-connector");

        // A SEPARATE unrelated matching pair far away in time — must NOT be touched.
        var farT = t.AddHours(5);
        var farA = await AddCarb(farT, "mylife-connector", 80);
        var farB = await AddCarb(farT.AddSeconds(20), "glooko-connector", 80);
        AddPrimaryLink(RecordType.CarbIntake, farA, farT.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, farB, farT.AddSeconds(20).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();

        var merged = await _service.MergeDuplicateGroupsAsync(
            RecordType.CarbIntake,
            new HashSet<Guid> { candCanonical },
            CancellationToken.None);

        // Only the candidate region was reconciled: 1 merge, and the far pair is untouched.
        merged.Should().Be(1);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        // candidate pair collapsed to 1 canonical; far pair still 2 distinct canonicals => 3 total.
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(3);
        // The far pair still has its two separate primaries.
        var farLinks = links.Where(l => l.RecordId == farA || l.RecordId == farB).ToList();
        farLinks.Select(l => l.CanonicalId).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_MergesCrossSourceGroups_PastTheTightWindow()
    {
        var t = DateTime.UtcNow;
        // A pair the ingest path missed because the connectors' clocks drifted 64 seconds apart.
        var mylife = await AddCarb(t, "mylife-connector", 50);
        var glooko = await AddCarb(t.AddSeconds(64), "glooko-connector", 50);
        AddPrimaryLink(RecordType.CarbIntake, mylife, t.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, glooko, t.AddSeconds(64).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();

        var merged = await _service.MergeAllAsync(RecordType.CarbIntake, CancellationToken.None);

        merged.Should().Be(1);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(1);
        links.Count(l => l.IsPrimary).Should().Be(1);
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_RefusesWideMerge_WithAThirdCandidateGroup()
    {
        var t = DateTime.UtcNow;
        // Three same-value groups all inside each other's wide window: no group has a single
        // candidate, so none of them merge.
        var mylife = await AddCarb(t, "mylife-connector", 50);
        var glooko = await AddCarb(t.AddSeconds(64), "glooko-connector", 50);
        var libre = await AddCarb(t.AddSeconds(128), "libre-connector", 50);
        AddPrimaryLink(RecordType.CarbIntake, mylife, t.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, glooko, t.AddSeconds(64).ToMills(), "glooko-connector");
        AddPrimaryLink(RecordType.CarbIntake, libre, t.AddSeconds(128).ToMills(), "libre-connector");
        await _context.SaveChangesAsync();

        var merged = await _service.MergeAllAsync(RecordType.CarbIntake, CancellationToken.None);

        merged.Should().Be(0);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(3);
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_RefusesWideMerge_ForSameSourceGroups()
    {
        var t = DateTime.UtcNow;
        // One connector reporting 50g twice inside the wide window is two real meals.
        var first = await AddCarb(t, "mylife-connector", 50);
        var second = await AddCarb(t.AddSeconds(64), "mylife-connector", 50);
        AddPrimaryLink(RecordType.CarbIntake, first, t.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, second, t.AddSeconds(64).ToMills(), "mylife-connector");
        await _context.SaveChangesAsync();

        var merged = await _service.MergeAllAsync(RecordType.CarbIntake, CancellationToken.None);

        merged.Should().Be(0);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(2);
    }

    /// <summary>The guard reads each side of a pair on its own, and which is which goes by canonical id.</summary>
    [Theory]
    [InlineData(DataSources.MongoDbImport, true)]
    [InlineData(DataSources.MongoDbImport, false)]
    [InlineData(DeduplicationInput.UnknownDataSource, true)]
    public async Task MergeDuplicateGroupsAsync_EqualDosesMinutesApart_StayTwo_WhenOneNamesNoSingleUploader(
        string unnamed, bool unnamedHasTheLowerCanonicalId)
    {
        var lower = Guid.Parse("00000000-0000-0000-0000-00000000000a");
        var higher = Guid.Parse("00000000-0000-0000-0000-00000000000b");
        var (unnamedGroup, namedGroup) = unnamedHasTheLowerCanonicalId ? (lower, higher) : (higher, lower);
        var fromUnnamed = await AddBolus(WideBase, unnamed, 5);
        var fromGlooko = await AddBolus(WideBase.AddMinutes(7), "glooko-connector", 5);
        AddLink(RecordType.Bolus, fromUnnamed, WideBase.ToMills(), unnamed, unnamedGroup, isPrimary: true);
        AddLink(RecordType.Bolus, fromGlooko, WideBase.AddMinutes(7).ToMills(), "glooko-connector", namedGroup, isPrimary: true);
        await _context.SaveChangesAsync();

        (await _service.MergeAllAsync(RecordType.Bolus, CancellationToken.None))
            .Should().Be(0, "the two may be two real doses");
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_CandidatePath_DefersAPairWhoseGroupTouchesTheLoadBoundary()
    {
        // The neighbour margin was sized for groups that are single points. A group that has
        // already absorbed a wide join spans a window of its own, so it can sit flush against the
        // end of what was loaded with an ambiguator just beyond. Defer rather than guess — and the
        // same rows must still merge once a pass can see everything.
        var candidate = await AddCarb(WideBase, "mylife-connector", 50);
        var spanningPrimary = await AddCarb(WideBase.AddMinutes(10), "glooko-connector", 50);
        var spanningMember = await AddCarb(WideBase.AddMinutes(20), "libre-connector", 50);

        var candidateCanonical = AddPrimaryLink(
            RecordType.CarbIntake, candidate, WideBase.ToMills(), "mylife-connector");
        var spanningCanonical = AddPrimaryLink(
            RecordType.CarbIntake, spanningPrimary, WideBase.AddMinutes(10).ToMills(), "glooko-connector");
        AddLink(
            RecordType.CarbIntake, spanningMember, WideBase.AddMinutes(20).ToMills(), "libre-connector",
            spanningCanonical, isPrimary: false);
        await _context.SaveChangesAsync();

        var deferred = await _service.MergeDuplicateGroupsAsync(
            RecordType.CarbIntake,
            new HashSet<Guid> { candidateCanonical },
            CancellationToken.None);

        deferred.Should().Be(0, "the spanning group runs up against the end of the neighbour load");
        var afterDeferral = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        afterDeferral.Select(l => l.CanonicalId).Distinct().Should().HaveCount(2);

        var merged = await _service.MergeAllAsync(RecordType.CarbIntake, CancellationToken.None);

        merged.Should().Be(1, "the full job sees the whole picture and the pair is genuinely one event");
        var afterMerge = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        afterMerge.Select(l => l.CanonicalId).Distinct().Should().HaveCount(1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task MergeDuplicateGroupsAsync_RefusesWideMerge_WhenTheAmbiguatorSitsBeyondTheCandidateLoad(int direction)
    {
        // Same shape, but a third same-value group sits past either end of the candidate-bounded load.
        // The candidate pass must not merge on the strength of what it happens to have read; the
        // full job then refuses outright, which is the answer the deferral was protecting.
        var candidate = await AddCarb(WideBase, "mylife-connector", 50);
        var spanningPrimary = await AddCarb(WideBase.AddMinutes(10 * direction), "glooko-connector", 50);
        var spanningMember = await AddCarb(WideBase.AddMinutes(20 * direction), "libre-connector", 50);
        var beyond = await AddCarb(WideBase.AddMinutes(30 * direction), "mylife-connector", 50);

        var candidateCanonical = AddPrimaryLink(
            RecordType.CarbIntake, candidate, WideBase.ToMills(), "mylife-connector");
        var spanningCanonical = AddPrimaryLink(
            RecordType.CarbIntake, spanningPrimary, WideBase.AddMinutes(10 * direction).ToMills(), "glooko-connector");
        AddLink(
            RecordType.CarbIntake, spanningMember, WideBase.AddMinutes(20 * direction).ToMills(), "libre-connector",
            spanningCanonical, isPrimary: false);
        AddPrimaryLink(RecordType.CarbIntake, beyond, WideBase.AddMinutes(30 * direction).ToMills(), "mylife-connector");
        await _context.SaveChangesAsync();

        var deferred = await _service.MergeDuplicateGroupsAsync(
            RecordType.CarbIntake,
            new HashSet<Guid> { candidateCanonical },
            CancellationToken.None);

        deferred.Should().Be(0);

        var merged = await _service.MergeAllAsync(RecordType.CarbIntake, CancellationToken.None);

        merged.Should().Be(0, "the spanning group pairs with both of the others, so nothing is unambiguous");
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(3);
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_CandidatePath_SeesAGroupWhosePrimaryLiesBeyondTheLoad()
    {
        var spanningPrimary = await AddCarb(WideBase.AddMinutes(-21), "mylife-connector", 50);
        var spanningMember = await AddCarb(WideBase.AddMinutes(-12), "glooko-connector", 50);
        var nearestMember = await AddCarb(WideBase.AddMinutes(-9), "libre-connector", 50);
        var candidate = await AddCarb(WideBase, "mylife-connector", 50);
        var later = await AddCarb(WideBase.AddMinutes(5), "glooko-connector", 50);

        var spanningCanonical = AddPrimaryLink(
            RecordType.CarbIntake, spanningPrimary, WideBase.AddMinutes(-21).ToMills(), "mylife-connector");
        AddLink(
            RecordType.CarbIntake, spanningMember, WideBase.AddMinutes(-12).ToMills(), "glooko-connector",
            spanningCanonical, isPrimary: false);
        AddLink(
            RecordType.CarbIntake, nearestMember, WideBase.AddMinutes(-9).ToMills(), "libre-connector",
            spanningCanonical, isPrimary: false);
        var candidateCanonical = AddPrimaryLink(
            RecordType.CarbIntake, candidate, WideBase.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, later, WideBase.AddMinutes(5).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();

        var merged = await _service.MergeDuplicateGroupsAsync(
            RecordType.CarbIntake,
            new HashSet<Guid> { candidateCanonical },
            CancellationToken.None);

        merged.Should().Be(0, "a record of the group before the candidate makes its match with the later record ambiguous");
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_CountsAmbiguityAgainstEveryCanonicalBeneathARoot()
    {
        // The tight pass collapses two canonicals whose values differ inside its tolerance, so the
        // resulting root carries two slightly different values. Comparing on one representative
        // would hide the root from the pair below and let that pair merge.
        var tightA = await AddCarb(WideBase, "mylife-connector", 50);
        var tightB = await AddCarb(WideBase.AddSeconds(10), "glooko-connector", 50.5);
        var pairA = await AddCarb(WideBase.AddMinutes(2), "libre-connector", 50.5);
        var pairB = await AddCarb(WideBase.AddMinutes(3), "dexcom-connector", 50.5);

        AddPrimaryLink(RecordType.CarbIntake, tightA, WideBase.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, tightB, WideBase.AddSeconds(10).ToMills(), "glooko-connector");
        AddPrimaryLink(RecordType.CarbIntake, pairA, WideBase.AddMinutes(2).ToMills(), "libre-connector");
        AddPrimaryLink(RecordType.CarbIntake, pairB, WideBase.AddMinutes(3).ToMills(), "dexcom-connector");
        await _context.SaveChangesAsync();

        await _service.MergeAllAsync(RecordType.CarbIntake, CancellationToken.None);

        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(3,
            "the tight pair collapses to one group; the other two stay apart because that group's second value makes them ambiguous");
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_MatchesAgainstEveryCanonicalBeneathARoot()
    {
        // The merge-direction companion: the root's second value is the one that matches, so
        // comparing against a single representative would refuse a pair the insert path — which
        // compares an incoming record against every link it can see — would have joined.
        var tightA = await AddCarb(WideBase, "mylife-connector", 50);
        var tightB = await AddCarb(WideBase.AddSeconds(10), "glooko-connector", 50.5);
        var partner = await AddCarb(WideBase.AddMinutes(2), "libre-connector", 50.5);

        AddPrimaryLink(RecordType.CarbIntake, tightA, WideBase.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, tightB, WideBase.AddSeconds(10).ToMills(), "glooko-connector");
        AddPrimaryLink(RecordType.CarbIntake, partner, WideBase.AddMinutes(2).ToMills(), "libre-connector");
        await _context.SaveChangesAsync();

        var merged = await _service.MergeAllAsync(RecordType.CarbIntake, CancellationToken.None);

        merged.Should().Be(2, "the tight pair collapses, then the wide pass folds the partner in");
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(1);
        links.Count(l => l.IsPrimary).Should().Be(1);
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_NeverPromotesAnOrphanedLinkToPrimary()
    {
        // An orphaned link points at a record that no longer exists. Reads hide it exactly as they
        // hide a soft-deleted one, so promoting it would leave the merged group showing nothing.
        var live = await AddCarb(WideBase.AddSeconds(30), "mylife-connector", 50);
        var other = await AddCarb(WideBase.AddSeconds(50), "glooko-connector", 50);

        var liveCanonical = AddPrimaryLink(
            RecordType.CarbIntake, live, WideBase.AddSeconds(30).ToMills(), "mylife-connector");
        AddLink(
            RecordType.CarbIntake, Guid.CreateVersion7(), WideBase.ToMills(), "libre-connector",
            liveCanonical, isPrimary: false);
        AddPrimaryLink(RecordType.CarbIntake, other, WideBase.AddSeconds(50).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();

        var merged = await _service.MergeAllAsync(RecordType.CarbIntake, CancellationToken.None);

        merged.Should().Be(1);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(1);
        links.Count(l => l.IsPrimary).Should().Be(1);
        links.Single(l => l.IsPrimary).RecordId.Should().Be(live,
            "the earliest record a read can actually show survives as primary");
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_RefusesWideMerge_WhenAGroupMemberIsTheAmbiguityEvidence()
    {
        // An already-wide-joined group spans nineteen minutes, so its primary is a poor stand-in
        // for where its records actually are. Its later member sits six minutes from the first of
        // a would-be pair, which makes that pair ambiguous — the insert path scans every link and
        // would refuse, so reconcile must refuse too.
        var spanningPrimary = await AddCarb(WideBase, "mylife-connector", 50);
        var spanningMember = await AddCarb(WideBase.AddMinutes(19), "glooko-connector", 50);
        var pairA = await AddCarb(WideBase.AddMinutes(25), "mylife-connector", 50);
        var pairB = await AddCarb(WideBase.AddMinutes(30), "glooko-connector", 50);

        var spanningCanonical = AddPrimaryLink(
            RecordType.CarbIntake, spanningPrimary, WideBase.ToMills(), "mylife-connector");
        AddLink(
            RecordType.CarbIntake, spanningMember, WideBase.AddMinutes(19).ToMills(), "glooko-connector",
            spanningCanonical, isPrimary: false);
        AddPrimaryLink(RecordType.CarbIntake, pairA, WideBase.AddMinutes(25).ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, pairB, WideBase.AddMinutes(30).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();

        var merged = await _service.MergeAllAsync(RecordType.CarbIntake, CancellationToken.None);

        merged.Should().Be(0);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(3);
    }

    [Theory]
    [InlineData(600_000, 1)]
    [InlineData(600_001, 2)]
    public async Task MergeDuplicateGroupsAsync_PinsWideWindowEdge(int offsetMillis, int expectedGroups)
    {
        var mylife = await AddCarb(WideBase, "mylife-connector", 50);
        var glooko = await AddCarb(WideBase.AddMilliseconds(offsetMillis), "glooko-connector", 50);
        AddPrimaryLink(RecordType.CarbIntake, mylife, WideBase.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, glooko, WideBase.AddMilliseconds(offsetMillis).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();

        await _service.MergeAllAsync(RecordType.CarbIntake, CancellationToken.None);

        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(expectedGroups);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task MergeDuplicateGroupsAsync_RefusesWideMerge_WithAThirdGroupBeyondTheCandidateBounds(int candidateIndex)
    {
        // Three same-value groups nine minutes apart. The outer two are more than a wide window
        // apart, so only the middle group pairs with both — which makes every pair ambiguous. The
        // deciding evidence sits up to a full window beyond the candidate's own window, so the
        // verdict must not depend on which of the three the reconcile pass was handed.
        var first = await AddCarb(WideBase, "mylife-connector", 50);
        var second = await AddCarb(WideBase.AddMinutes(9), "glooko-connector", 50);
        var third = await AddCarb(WideBase.AddMinutes(18), "mylife-connector", 50);
        var canonicals = new[]
        {
            AddPrimaryLink(RecordType.CarbIntake, first, WideBase.ToMills(), "mylife-connector"),
            AddPrimaryLink(RecordType.CarbIntake, second, WideBase.AddMinutes(9).ToMills(), "glooko-connector"),
            AddPrimaryLink(RecordType.CarbIntake, third, WideBase.AddMinutes(18).ToMills(), "mylife-connector"),
        };
        await _context.SaveChangesAsync();

        var merged = await _service.MergeDuplicateGroupsAsync(
            RecordType.CarbIntake,
            new HashSet<Guid> { canonicals[candidateIndex] },
            CancellationToken.None);

        merged.Should().Be(0);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(3);
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_CandidatePath_LeavesNonCandidatePairToALaterPass()
    {
        // A clean pair that is nobody's candidate sits near the edge of the neighbour load, so its
        // own evidence horizon is cut short. This pass must leave it alone — and the pass that does
        // own it must still merge it, so nothing is lost.
        var candidate = await AddCarb(WideBase, "mylife-connector", 99);
        var pairA = await AddCarb(WideBase.AddMinutes(15), "mylife-connector", 50);
        var pairB = await AddCarb(WideBase.AddMinutes(16), "glooko-connector", 50);
        var candidateCanonical = AddPrimaryLink(RecordType.CarbIntake, candidate, WideBase.ToMills(), "mylife-connector");
        var pairACanonical = AddPrimaryLink(RecordType.CarbIntake, pairA, WideBase.AddMinutes(15).ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, pairB, WideBase.AddMinutes(16).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();

        var deferred = await _service.MergeDuplicateGroupsAsync(
            RecordType.CarbIntake,
            new HashSet<Guid> { candidateCanonical },
            CancellationToken.None);

        deferred.Should().Be(0, "the pair belongs to a later pass, not this one");
        var afterDeferral = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        afterDeferral.Select(l => l.CanonicalId).Distinct().Should().HaveCount(3);

        var merged = await _service.MergeDuplicateGroupsAsync(
            RecordType.CarbIntake,
            new HashSet<Guid> { pairACanonical },
            CancellationToken.None);

        merged.Should().Be(1, "the pass that owns the pair merges it");
        var afterMerge = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        afterMerge.Select(l => l.CanonicalId).Distinct().Should().HaveCount(2);
    }

    [Theory]
    [InlineData(RecordType.CarbIntake)]
    [InlineData(RecordType.SensorGlucose)]
    public async Task MergeDuplicateGroupsAsync_CandidatesYearsApart_LoadOnlyThePrimariesNearEachCandidate(RecordType recordType)
    {
        // Links are paged in creation order, so one batch can carry candidates years apart in event
        // time. The primary between them is nobody's neighbour and must never be read.
        var early = WideBase;
        var between = WideBase.AddYears(1);
        var late = WideBase.AddYears(3);
        var earlyA = await AddReading(recordType, early, "mylife-connector");
        var earlyB = await AddReading(recordType, early.AddSeconds(20), "glooko-connector");
        var betweenId = await AddReading(recordType, between, "mylife-connector");
        var lateA = await AddReading(recordType, late, "mylife-connector");
        var lateB = await AddReading(recordType, late.AddSeconds(20), "glooko-connector");
        var earlyCanonical = AddPrimaryLink(recordType, earlyA, early.ToMills(), "mylife-connector");
        AddPrimaryLink(recordType, earlyB, early.AddSeconds(20).ToMills(), "glooko-connector");
        AddPrimaryLink(recordType, betweenId, between.ToMills(), "mylife-connector");
        var lateCanonical = AddPrimaryLink(recordType, lateA, late.ToMills(), "mylife-connector");
        AddPrimaryLink(recordType, lateB, late.AddSeconds(20).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();
        LoadedLinks.Clear();

        var merged = await _service.MergeDuplicateGroupsAsync(
            recordType,
            new HashSet<Guid> { earlyCanonical, lateCanonical },
            CancellationToken.None);

        merged.Should().Be(2, "each candidate still merges with the neighbour beside it");
        LoadedLinks.RecordIds.Should().Contain([earlyB, lateB]);
        LoadedLinks.RecordIds.Should().NotContain(betweenId,
            "the neighbour load is bounded around each candidate, not across the span between them");
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_CandidatePath_FiveMinuteGlucose_LinksEachCopyToItsReading()
    {
        var readings = await AddGlucoseWithCopies(WideBase, TimeSpan.FromMinutes(5), 72);

        var merged = await _service.MergeDuplicateGroupsAsync(
            RecordType.SensorGlucose, await AllCanonicals(RecordType.SensorGlucose), CancellationToken.None);

        merged.Should().Be(readings.Count(r => r.Copy is not null));
        await AssertEachCopyJoinsOnlyItsReading(readings);
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_CandidatePath_ADayOfFiveMinuteGlucose_LoadsNeighboursPerHourNotPerReading()
    {
        await AddGlucoseWithCopies(WideBase, TimeSpan.FromMinutes(5), 288, copyEvery: 0, lateCopyEvery: 0);
        var candidates = await AllCanonicals(RecordType.SensorGlucose);
        Reads.Clear();

        var merged = await _service.MergeDuplicateGroupsAsync(RecordType.SensorGlucose, candidates, CancellationToken.None);

        merged.Should().Be(0);
        Reads.Count.Should().Be(47,
            "one query learns the candidates' timestamps and each hour of runs, 13 readings, shares one "
            + "neighbour load of two reads: the stored primaries and the records whose singleton link was pruned");
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_CandidatePath_ANonCandidatePairInTheSliceButOutsideEveryRun_IsLeftAlone()
    {
        // The second candidate stretches the slice's load over the pair, which sits outside both
        // candidates' own ranges and so belongs to neither run.
        var t = WideBase;
        var early = await AddSensorGlucose(t, "dexcom-connector", 100);
        var pairA = await AddSensorGlucose(t.AddMinutes(20), "dexcom-connector", 150);
        var pairB = await AddSensorGlucose(t.AddMinutes(20).AddSeconds(10), "glooko-connector", 150);
        var late = await AddSensorGlucose(t.AddMinutes(40), "dexcom-connector", 200);
        var earlyCanonical = AddPrimaryLink(RecordType.SensorGlucose, early, t.ToMills(), "dexcom-connector");
        var pairACanonical = AddPrimaryLink(RecordType.SensorGlucose, pairA, t.AddMinutes(20).ToMills(), "dexcom-connector");
        var pairBCanonical = AddPrimaryLink(
            RecordType.SensorGlucose, pairB, (t.AddMinutes(20).AddSeconds(10)).ToMills(), "glooko-connector");
        var lateCanonical = AddPrimaryLink(RecordType.SensorGlucose, late, t.AddMinutes(40).ToMills(), "dexcom-connector");
        await _context.SaveChangesAsync();

        var merged = await _service.MergeDuplicateGroupsAsync(
            RecordType.SensorGlucose,
            new HashSet<Guid> { earlyCanonical, lateCanonical },
            CancellationToken.None);

        merged.Should().Be(0);
        _context.ChangeTracker.Clear();
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters()
            .Where(l => l.RecordType == "sensorglucose").ToListAsync();
        links.Single(l => l.RecordId == pairA).CanonicalId.Should().Be(pairACanonical);
        links.Single(l => l.RecordId == pairB).CanonicalId.Should().Be(pairBCanonical,
            "a pair no candidate reaches is left to the pass that owns it");
    }

    [Fact]
    public async Task MergeDuplicateGroupsAsync_CandidatePath_ARunLongerThanTheSlice_StillSeesItsWholeRange()
    {
        // 50 seconds apart keeps every reading in one run, since runs only split past twice the
        // 30 second window, and outside each other's window, so only the copies can pair.
        var readings = await AddGlucoseWithCopies(WideBase, TimeSpan.FromSeconds(50), 216, copyEvery: 53, lateCopyEvery: 71);

        var merged = await _service.MergeDuplicateGroupsAsync(
            RecordType.SensorGlucose, await AllCanonicals(RecordType.SensorGlucose), CancellationToken.None);

        merged.Should().Be(readings.Count(r => r.Copy is not null));
        readings[^1].Copy.Should().NotBeNull("the last copy sits past the slice width from the run's start");
        await AssertEachCopyJoinsOnlyItsReading(readings);
    }

    [Fact]
    public async Task ReconcileNewLinksAsync_AFailedMerge_LogsTheStuckCursorAndLeavesItInPlace()
    {
        var now = DateTime.UtcNow;
        var cursor = new ReconcileCursor(now.AddHours(-1), Guid.CreateVersion7());
        await SetCursorAsync(cursor);

        var t = now.AddMinutes(-5);
        var mylife = await AddCarb(t, "mylife-connector", 50);
        var glooko = await AddCarb(t.AddSeconds(20), "glooko-connector", 50);
        AddPrimaryLink(RecordType.CarbIntake, mylife, t.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, glooko, t.AddSeconds(20).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();
        await SetAllLinkSysCreatedAt(now.AddMinutes(-5));

        var logger = new Mock<ILogger<DuplicateReconciler>>();
        var service = DeduplicationModules.Reconciler(_context.AsFactory(), logger.Object);
        FailingReadsInterceptor.FailWhen = sql => sql.Contains("carb_intakes");
        try
        {
            var act = () => service.ReconcileNewLinksAsync(5000, 10, skipBatchAfterFailures: null, CancellationToken.None);

            await act.Should().ThrowAsync<InvalidOperationException>();
        }
        finally
        {
            FailingReadsInterceptor.FailWhen = null;
        }

        (await CursorAsync())!.Value.Id.Should().Be(cursor.Id);
        logger.Verify(l => l.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, _) =>
                    LoggedState.Text(v).Contains(TestTenantId.ToString())
                    && LoggedState.Text(v).Contains(nameof(RecordType.CarbIntake))
                    && LoggedState.Text(v).Contains(cursor.Id.ToString())),
                It.IsAny<InvalidOperationException>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task ReconcileNewLinksAsync_ABatchThatKeepsFailing_IsSkippedOnlyOnItsThresholdFailure()
    {
        var now = DateTime.UtcNow;
        var cursor = new ReconcileCursor(now.AddHours(-1), Guid.CreateVersion7());
        await SetCursorAsync(cursor);
        await AddOnePairCreatedAt(now.AddMinutes(-5));
        var lastLink = (await _context.LinkedRecords.AsNoTracking().ToListAsync())
            .OrderBy(l => l.SysCreatedAt).ThenBy(l => l.Id).Last();

        var logger = new Mock<ILogger<DuplicateReconciler>>();
        var service = DeduplicationModules.Reconciler(_context.AsFactory(), logger.Object);
        FailingReadsInterceptor.FailWhen = sql => sql.Contains("carb_intakes");
        ReconcileResult skipped;
        try
        {
            for (var pass = 1; pass < 3; pass++)
            {
                var failing = () => service.ReconcileNewLinksAsync(5000, 10, skipBatchAfterFailures: 3, CancellationToken.None);
                await failing.Should().ThrowAsync<InvalidOperationException>("pass {0} is below the threshold", pass);
                (await CursorAsync()).Should().Be(cursor);
                (await FailedBatchAsync()).Should().Be((cursor.CreatedAt, cursor.Id, pass));
            }

            skipped = await service.ReconcileNewLinksAsync(5000, 10, skipBatchAfterFailures: 3, CancellationToken.None);
        }
        finally
        {
            FailingReadsInterceptor.FailWhen = null;
        }

        skipped.Should().Be(new ReconcileResult(0, true));
        (await CursorAsync()).Should().Be(new ReconcileCursor(lastLink.SysCreatedAt, lastLink.Id));
        (await FailedBatchAsync()).Should().Be(((DateTime?)null, (Guid?)null, 0), "moving the cursor clears the failure record");
        VerifySkipLogged(logger, Times.Once(), lastLink.Id);

        var later = await service.ReconcileNewLinksAsync(5000, 10, skipBatchAfterFailures: 3, CancellationToken.None);

        later.GroupsMerged.Should().Be(0, "the skipped batch is left to a full deduplication run");
        (await AllCanonicals(RecordType.CarbIntake)).Should().HaveCount(2);
    }

    [Fact]
    public async Task ReconcileNewLinksAsync_SkippingAtTheFirstFailure_StillMergesAHealthyBatch()
    {
        var now = DateTime.UtcNow;
        await SetCursorAsync(new ReconcileCursor(now.AddHours(-1), Guid.CreateVersion7()));
        await AddOnePairCreatedAt(now.AddMinutes(-5));
        var logger = new Mock<ILogger<DuplicateReconciler>>();
        var service = DeduplicationModules.Reconciler(_context.AsFactory(), logger.Object);

        var result = await service.ReconcileNewLinksAsync(5000, 10, skipBatchAfterFailures: 1, CancellationToken.None);

        result.Should().Be(new ReconcileResult(1, true));
        (await AllCanonicals(RecordType.CarbIntake)).Should().HaveCount(1);
        VerifySkipLogged(logger, Times.Never());
    }

    [Fact]
    public async Task ReconcileNewLinksAsync_ALaterBatchFailingOnce_IsRetriedByTheNextPassNotSkipped()
    {
        var created = new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc);
        await AddThreePairsCreatedAt(created.AddHours(-6), created);
        var logger = new Mock<ILogger<DuplicateReconciler>>();
        var service = DeduplicationModules.Reconciler(_context.AsFactory(), logger.Object);
        var middle = await MiddlePairIdsAsync();
        var failures = 0;
        FailingReadsInterceptor.FailCommandWhen = command =>
            ReadsAny(command, "carb_intakes", middle) && failures++ == 0;
        ReconcileResult retried;
        try
        {
            var first = () => service.ReconcileNewLinksAsync(batchSize: 2, maxBatches: 10, skipBatchAfterFailures: 2, CancellationToken.None);
            await first.Should().ThrowAsync<InvalidOperationException>();
            (await AllCanonicals(RecordType.CarbIntake)).Should().HaveCount(5, "the batch before the failing one merged");

            retried = await service.ReconcileNewLinksAsync(batchSize: 2, maxBatches: 10, skipBatchAfterFailures: 2, CancellationToken.None);
        }
        finally
        {
            FailingReadsInterceptor.FailCommandWhen = null;
        }

        retried.Should().Be(new ReconcileResult(2, true));
        (await AllCanonicals(RecordType.CarbIntake)).Should().HaveCount(3);
        VerifySkipLogged(logger, Times.Never());
    }

    [Fact]
    public async Task ReconcileNewLinksAsync_ALaterBatchThatKeepsFailing_IsSkippedAndTheBatchAfterItMerges()
    {
        var created = new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc);
        await AddThreePairsCreatedAt(created.AddHours(-6), created);
        var logger = new Mock<ILogger<DuplicateReconciler>>();
        var service = DeduplicationModules.Reconciler(_context.AsFactory(), logger.Object);
        var middle = await MiddlePairIdsAsync();
        FailingReadsInterceptor.FailCommandWhen = command => ReadsAny(command, "carb_intakes", middle);
        ReconcileResult skipping;
        try
        {
            var first = () => service.ReconcileNewLinksAsync(batchSize: 2, maxBatches: 10, skipBatchAfterFailures: 2, CancellationToken.None);
            await first.Should().ThrowAsync<InvalidOperationException>();

            skipping = await service.ReconcileNewLinksAsync(batchSize: 2, maxBatches: 10, skipBatchAfterFailures: 2, CancellationToken.None);
        }
        finally
        {
            FailingReadsInterceptor.FailCommandWhen = null;
        }

        skipping.Should().Be(new ReconcileResult(1, true));
        var carbs = await _context.CarbIntakes.AsNoTracking().ToListAsync();
        var canonicalOf = (await _context.LinkedRecords.AsNoTracking().Where(l => l.RecordType == "carbintake").ToListAsync())
            .ToDictionary(l => l.RecordId, l => l.CanonicalId);
        foreach (var pair in carbs.GroupBy(c => c.Carbs))
        {
            pair.Select(c => canonicalOf[c.Id]).Distinct().Should().HaveCount(
                pair.Key == 60 ? 2 : 1, "only the skipped pair stays apart");
        }
        VerifySkipLogged(logger, Times.Once());
    }

    [Fact]
    public async Task ReconcileNewLinksAsync_CancelledDuringAFailingBatch_ThrowsAndNeitherSkipsNorCounts()
    {
        var now = DateTime.UtcNow;
        var cursor = new ReconcileCursor(now.AddHours(-1), Guid.CreateVersion7());
        await SetCursorAsync(cursor);
        await AddOnePairCreatedAt(now.AddMinutes(-5));
        var logger = new Mock<ILogger<DuplicateReconciler>>();
        var service = DeduplicationModules.Reconciler(_context.AsFactory(), logger.Object);
        using var cts = new CancellationTokenSource();
        FailingReadsInterceptor.FailCommandWhen = command =>
        {
            if (!command.CommandText.Contains("carb_intakes"))
                return false;
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        };
        try
        {
            var act = () => service.ReconcileNewLinksAsync(5000, 10, skipBatchAfterFailures: 1, cts.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            FailingReadsInterceptor.FailCommandWhen = null;
        }

        (await CursorAsync()).Should().Be(cursor);
        (await FailedBatchAsync()).Should().Be(((DateTime?)null, (Guid?)null, 0));
        VerifySkipLogged(logger, Times.Never());
    }

    [Fact]
    public async Task ReconcileNewLinksAsync_FailedPrunes_DoNotCountTowardsTheSkip()
    {
        var now = DateTime.UtcNow;
        var cursor = new ReconcileCursor(now.AddHours(-1), Guid.CreateVersion7());
        await SetCursorAsync(cursor);
        await AddOnePairCreatedAt(now.AddMinutes(-5));
        var logger = new Mock<ILogger<DuplicateReconciler>>();
        var service = DeduplicationModules.Reconciler(_context.AsFactory(), logger.Object);

        FailingReadsInterceptor.FailWhen = sql => sql.Contains("dedup_reconcile_state");
        try
        {
            for (var pass = 0; pass < 3; pass++)
            {
                var prune = () => service.PruneSingletonLinksAsync(100, 10, CancellationToken.None);
                await prune.Should().ThrowAsync<InvalidOperationException>();
            }
        }
        finally
        {
            FailingReadsInterceptor.FailWhen = null;
        }

        FailingReadsInterceptor.FailWhen = sql => sql.Contains("carb_intakes");
        try
        {
            var act = () => service.ReconcileNewLinksAsync(5000, 10, skipBatchAfterFailures: 2, CancellationToken.None);

            await act.Should().ThrowAsync<InvalidOperationException>("the batch has failed once, below the threshold");
        }
        finally
        {
            FailingReadsInterceptor.FailWhen = null;
        }

        (await CursorAsync()).Should().Be(cursor);
        (await FailedBatchAsync()).Should().Be(((DateTime?)cursor.CreatedAt, (Guid?)cursor.Id, 1));
        VerifySkipLogged(logger, Times.Never());
    }

    private async Task AddOnePairCreatedAt(DateTime at)
    {
        var mylife = await AddCarb(at, "mylife-connector", 50);
        var glooko = await AddCarb(at.AddSeconds(20), "glooko-connector", 50);
        AddPrimaryLink(RecordType.CarbIntake, mylife, at.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, glooko, at.AddSeconds(20).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();
        await SetAllLinkSysCreatedAt(at);
    }

    private async Task<string[]> MiddlePairIdsAsync() =>
        (await _context.CarbIntakes.AsNoTracking().Where(c => c.Carbs == 60).Select(c => c.Id).ToListAsync())
        .Select(id => id.ToString())
        .ToArray();

    private static bool ReadsAny(DbCommand command, string table, string[] ids) =>
        command.CommandText.Contains(table)
        && command.Parameters.Cast<DbParameter>().Any(p => ids.Any(id =>
            (p.Value?.ToString() ?? "").Contains(id, StringComparison.OrdinalIgnoreCase)));

    private async Task<(DateTime? CreatedAt, Guid? Id, int Attempts)> FailedBatchAsync()
    {
        var state = await _context.DedupReconcileState.AsNoTracking().SingleAsync();
        return (state.FailedBatchCursorCreatedAt, state.FailedBatchCursorId, state.FailedBatchAttempts);
    }

    private static void VerifySkipLogged(Mock<ILogger<DuplicateReconciler>> logger, Times times, Guid? lastLinkId = null) =>
        logger.Verify(l => l.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, _) =>
                    LoggedState.Text(v).Contains("skipped")
                    && LoggedState.Text(v).Contains("carbintake")
                    && (lastLinkId == null || LoggedState.Text(v).Contains(lastLinkId.Value.ToString()))),
                It.IsAny<InvalidOperationException>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            times);

    [Fact]
    public async Task ReconcileNewLinksAsync_MergesGroupsWithRecentLinks()
    {
        var now = DateTime.UtcNow;
        await SetCursorAsync(new ReconcileCursor(now.AddHours(-1), Guid.Empty));

        var t = now.AddMinutes(-5);
        var mylife = await AddCarb(t, "mylife-connector", 50);
        var glooko = await AddCarb(t.AddSeconds(20), "glooko-connector", 50);
        AddPrimaryLink(RecordType.CarbIntake, mylife, t.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, glooko, t.AddSeconds(20).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();
        var created = now.AddMinutes(-5);
        await SetAllLinkSysCreatedAt(created);

        var result = await _service.ReconcileNewLinksAsync(5000, 10, skipBatchAfterFailures: null, CancellationToken.None);

        result.GroupsMerged.Should().Be(1);
        result.CaughtUp.Should().BeTrue();
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(1);

        var cursor = await CursorAsync();
        cursor.Should().NotBeNull();
        cursor!.Value.CreatedAt.Should().BeCloseTo(created, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task ReconcileNewLinksAsync_ASplitTidepoolDoseRestampedPastTheCursor_JoinsTheOtherSourcesCopy()
    {
        // G1 = {NS1, TP1}, G2 = {NS2}, TP2 alone and past the cursor.
        var now = DateTime.UtcNow;
        var t = now.AddHours(-2);
        var ns1 = await AddBolus(t, "nightscout", 2);
        var ns2 = await AddBolus(t.AddSeconds(20), "nightscout", 2);
        var tp1 = await AddBolus(t, "tidepool-connector", 2);
        var tp2 = await AddBolus(t.AddSeconds(20), "tidepool-connector", 2);
        var first = AddPrimaryLink(RecordType.Bolus, ns1, t.ToMills(), "nightscout");
        AddPrimaryLink(RecordType.Bolus, ns2, t.AddSeconds(20).ToMills(), "nightscout");
        AddLink(RecordType.Bolus, tp1, t.ToMills(), "tidepool-connector", first, isPrimary: false);
        AddPrimaryLink(RecordType.Bolus, tp2, t.AddSeconds(20).ToMills(), "tidepool-connector");
        await _context.SaveChangesAsync();
        await RestampOnePastTheCursor(tp2, now);

        var result = await _service.ReconcileNewLinksAsync(5000, 10, skipBatchAfterFailures: null, CancellationToken.None);

        result.GroupsMerged.Should().Be(1);
        var links = await _context.LinkedRecords.AsNoTracking().Where(l => l.RecordType == "bolus").ToListAsync();
        Guid GroupOf(Guid recordId) => links.Single(l => l.RecordId == recordId).CanonicalId;
        GroupOf(tp2).Should().Be(GroupOf(ns2), "a group already holding Tidepool refuses a second Tidepool dose");
        GroupOf(tp1).Should().Be(GroupOf(ns1));
        links.Count(l => l.IsPrimary).Should().Be(2, "two doses were given, each recorded by both sources");
    }

    [Fact]
    public async Task ReconcileNewLinksAsync_ASplitTidepoolDoseRestampedPastTheCursor_JoinsItsCopy()
    {
        var now = DateTime.UtcNow;
        var t = now.AddHours(-2);
        var tp1 = await AddBolus(t, "tidepool-connector", 2);
        var tp2 = await AddBolus(t, "tidepool-connector", 2);
        AddPrimaryLink(RecordType.Bolus, tp1, t.ToMills(), "tidepool-connector");
        AddPrimaryLink(RecordType.Bolus, tp2, t.ToMills(), "tidepool-connector");
        await _context.SaveChangesAsync();
        await RestampOnePastTheCursor(tp2, now);

        var result = await _service.ReconcileNewLinksAsync(5000, 10, skipBatchAfterFailures: null, CancellationToken.None);

        result.GroupsMerged.Should().Be(1);
        (await _context.LinkedRecords.SingleAsync(l => l.RecordType == "bolus" && l.IsPrimary)).RecordId.Should().Be(
            tp1.CompareTo(tp2) < 0 ? tp1 : tp2);
    }

    [Fact]
    public async Task ReconcileNewLinksAsync_IgnoresLinksBeforeCursor()
    {
        var now = DateTime.UtcNow;
        await SetCursorAsync(new ReconcileCursor(now, Guid.Empty));

        // Links created an hour ago — before the cursor, so already reconciled.
        var t = now.AddHours(-1);
        var mylife = await AddCarb(t, "mylife-connector", 50);
        var glooko = await AddCarb(t.AddSeconds(20), "glooko-connector", 50);
        AddPrimaryLink(RecordType.CarbIntake, mylife, t.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, glooko, t.AddSeconds(20).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();
        await SetAllLinkSysCreatedAt(now.AddHours(-1));

        var result = await _service.ReconcileNewLinksAsync(5000, 10, skipBatchAfterFailures: null, CancellationToken.None);

        result.GroupsMerged.Should().Be(0);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task ReconcileNewLinksAsync_SkipsUnknownRecordType()
    {
        var now = DateTime.UtcNow;
        await SetCursorAsync(new ReconcileCursor(now.AddHours(-1), Guid.Empty));

        // A valid mergeable pair that should still collapse despite a bogus row in the batch.
        var t = now.AddMinutes(-5);
        var mylife = await AddCarb(t, "mylife-connector", 50);
        var glooko = await AddCarb(t.AddSeconds(20), "glooko-connector", 50);
        AddPrimaryLink(RecordType.CarbIntake, mylife, t.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, glooko, t.AddSeconds(20).ToMills(), "glooko-connector");

        // A linked_records row whose free-form RecordType is not a member of the RecordType enum.
        // Enum.Parse on this string would throw and take down the whole reconcile batch loop.
        _context.LinkedRecords.Add(new LinkedRecordEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestTenantId,
            CanonicalId = Guid.CreateVersion7(),
            RecordType = "bogustype",
            RecordId = Guid.CreateVersion7(),
            SourceTimestamp = t.ToMills(),
            DataSource = "mylife-connector",
            IsPrimary = true,
            SysCreatedAt = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();
        await SetAllLinkSysCreatedAt(now.AddMinutes(-5));

        var act = async () => await _service.ReconcileNewLinksAsync(5000, 10, skipBatchAfterFailures: null, CancellationToken.None);

        var result = await act.Should().NotThrowAsync();
        // The valid pair still merges, and the call returns normally.
        result.Subject.GroupsMerged.Should().Be(1);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(1);
    }

    [Fact]
    public async Task ReconcileNewLinksAsync_FreshTenant_NoCursor_ReconcilesFromTheStart()
    {
        (await CursorAsync()).Should().BeNull();

        var now = DateTime.UtcNow;
        var t = now.AddMinutes(-5);
        var mylife = await AddCarb(t, "mylife-connector", 50);
        var glooko = await AddCarb(t.AddSeconds(20), "glooko-connector", 50);
        AddPrimaryLink(RecordType.CarbIntake, mylife, t.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, glooko, t.AddSeconds(20).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();
        var created = now.AddMinutes(-5);
        await SetAllLinkSysCreatedAt(created);

        var result = await _service.ReconcileNewLinksAsync(5000, 10, skipBatchAfterFailures: null, CancellationToken.None);

        result.GroupsMerged.Should().Be(1);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(1);

        var cursor = await CursorAsync();
        cursor.Should().NotBeNull();
        cursor!.Value.CreatedAt.Should().BeCloseTo(created, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task ReconcileNewLinksAsync_PagesThroughLinksSharingOneCreationInstant()
    {
        // One bulk insert stamps every link with the same sys_created_at. Three mergeable pairs,
        // an hour apart with distinct values so no pair can match another, all created in one
        // instant; a batch of three cuts through the instant twice. Every pair must still merge,
        // and the pass must report itself caught up.
        var now = DateTime.UtcNow;
        var created = now.AddMinutes(-5);
        await AddThreePairsCreatedAt(now.AddHours(-6), created);

        var result = await _service.ReconcileNewLinksAsync(batchSize: 3, maxBatches: 10, skipBatchAfterFailures: null, CancellationToken.None);

        result.GroupsMerged.Should().Be(3);
        result.CaughtUp.Should().BeTrue();
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(3);

        var cursor = await CursorAsync();
        cursor.Should().NotBeNull();
        cursor!.Value.CreatedAt.Should().BeCloseTo(created, TimeSpan.FromSeconds(1));
        cursor.Value.Id.Should().Be(links.Select(l => l.Id).Max(), "the cursor rests on the last link in (sys_created_at, id) order");
    }

    [Fact]
    public async Task ReconcileNewLinksAsync_ResumesInsideAnInstantAcrossPasses()
    {
        // The persisted cursor carries the id, so a pass that ends part-way through a run of links
        // sharing one sys_created_at is continued by the next pass rather than restarted. With a
        // timestamp-only cursor the second pass would re-read the first batch and never move on.
        var now = DateTime.UtcNow;
        await AddThreePairsCreatedAt(now.AddHours(-6), now.AddMinutes(-5));

        var merged = 0;
        var passes = 0;
        ReconcileResult result;
        do
        {
            result = await _service.ReconcileNewLinksAsync(batchSize: 2, maxBatches: 1, skipBatchAfterFailures: null, CancellationToken.None);
            merged += result.GroupsMerged;
            passes++;
        } while (!result.CaughtUp && passes < 10);

        result.CaughtUp.Should().BeTrue("six links in batches of two need three full passes and one empty one");
        passes.Should().Be(4);
        merged.Should().Be(3);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().Where(l => l.RecordType == "carbintake").ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(3);
    }

    [Fact]
    public async Task ReconcileNewLinksAsync_LeavesLinksYoungerThanTheLagForALaterPass()
    {
        // A link's sys_created_at is its ingest transaction's start; a sibling from the same
        // transaction may not have committed yet. Links created just now stay for a later pass.
        var now = DateTime.UtcNow;
        var t = now.AddHours(-1);
        var mylife = await AddCarb(t, "mylife-connector", 50);
        var glooko = await AddCarb(t.AddSeconds(20), "glooko-connector", 50);
        AddPrimaryLink(RecordType.CarbIntake, mylife, t.ToMills(), "mylife-connector");
        AddPrimaryLink(RecordType.CarbIntake, glooko, t.AddSeconds(20).ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();
        await SetAllLinkSysCreatedAt(now);

        var young = await _service.ReconcileNewLinksAsync(5000, 10, skipBatchAfterFailures: null, CancellationToken.None);

        young.GroupsMerged.Should().Be(0);
        young.CaughtUp.Should().BeTrue();
        (await CursorAsync()).Should().BeNull();

        await SetAllLinkSysCreatedAt(now.AddMinutes(-3));

        var aged = await _service.ReconcileNewLinksAsync(5000, 10, skipBatchAfterFailures: null, CancellationToken.None);

        aged.GroupsMerged.Should().Be(1);
    }

    [Fact]
    public void LinksAfter_OnPostgres_RangesOnTheCreationIndexAndPagesByKeyset()
    {
        // The page query must range the (tenant_id, sys_created_at) index and break ties on id,
        // so a run of links sharing one instant is paged rather than re-read. The SQL is checked
        // against the Npgsql provider because the SQLite tests above cannot see the shape.
        using var context = OfflineDbContext.Create();
        var cursor = new ReconcileCursor(new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc), Guid.CreateVersion7());

        var sql = DuplicateReconciler.LinksAfter(context, cursor, cursor.CreatedAt.AddHours(1)).Take(5000).ToQueryString();

        sql.Should().MatchRegex(@"l\.sys_created_at >= @\w+ AND \(l\.sys_created_at > @\w+ OR l\.id > @\w+\)",
            "the lower bound ranges the creation index and the keyset continues inside an instant");
        sql.Should().MatchRegex(@"l\.sys_created_at < @\w+", "the horizon is the upper bound");
        sql.Should().MatchRegex(@"ORDER BY l\.sys_created_at, l\.id\s+LIMIT", "the order matches the cursor");
    }

    [Fact]
    public void PrimariesOf_OnPostgres_BindsTheCandidateSetAsOneArray()
    {
        using var context = OfflineDbContext.Create();
        IReadOnlySet<Guid> candidates = new HashSet<Guid> { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };

        var sql = DuplicateReconciler.PrimariesOf(context, "carbintake", candidates).ToQueryString();

        sql.Should().MatchRegex(@"l\.canonical_id = ANY \(@\w+\)",
            "one uuid[] parameter keeps one statement for every candidate count");
        sql.Should().NotContain("IN (");
    }

    [Fact]
    public async Task Cursor_RoundTrips_DefaultsToNull()
    {
        (await CursorAsync()).Should().BeNull();

        var cursor = new ReconcileCursor(new DateTime(2026, 5, 30, 12, 0, 0, DateTimeKind.Utc), Guid.CreateVersion7());
        await SetCursorAsync(cursor);

        (await CursorAsync()).Should().Be(cursor);
    }

    [Fact]
    public async Task Cursor_WrittenBeforeTheIdColumn_ResumesAtTheStartOfItsInstant()
    {
        var t = new DateTime(2026, 5, 30, 12, 0, 0, DateTimeKind.Utc);
        _context.DedupReconcileState.Add(new DedupReconcileStateEntity
        {
            TenantId = TestTenantId,
            LastReconciledLinkCreatedAt = t,
            LastReconciledLinkId = null
        });
        await _context.SaveChangesAsync();

        (await CursorAsync()).Should().Be(new ReconcileCursor(t, Guid.Empty));
    }

    private const long CursorUtcTicks = 639_186_483_060_000_000;

    public static TheoryData<DateTime> TheCursorInstant =>
    [
        new DateTime(CursorUtcTicks, DateTimeKind.Utc),
        new DateTime(CursorUtcTicks, DateTimeKind.Utc).ToLocalTime(),
        new DateTime(CursorUtcTicks, DateTimeKind.Unspecified),
    ];

    [Theory]
    [MemberData(nameof(TheCursorInstant))]
    public async Task Cursor_OfAnyKind_IsStoredAtItsUtcInstant(DateTime at)
    {
        await SetCursorAsync(new ReconcileCursor(at, Guid.Empty));

        (await CursorAsync())!.Value.CreatedAt.Ticks.Should().Be(CursorUtcTicks);
    }

    [Fact]
    public async Task Cursor_SetTwice_Updates()
    {
        var first = new ReconcileCursor(new DateTime(2026, 5, 30, 12, 0, 0, DateTimeKind.Utc), Guid.CreateVersion7());
        var second = new ReconcileCursor(new DateTime(2026, 5, 31, 9, 30, 0, DateTimeKind.Utc), Guid.CreateVersion7());

        await SetCursorAsync(first);
        await SetCursorAsync(second);

        (await CursorAsync()).Should().Be(second);

        // Upsert must update the single row, not create a duplicate.
        var rows = await _context.DedupReconcileState.AsNoTracking().IgnoreQueryFilters()
            .Where(s => s.TenantId == TestTenantId).CountAsync();
        rows.Should().Be(1);
    }

    /// <summary>
    /// Three cross-source carb pairs an hour apart with distinct values, so each pair merges with
    /// itself and nothing else, all six links stamped with the same <paramref name="createdAt"/>.
    /// </summary>
    private async Task AddThreePairsCreatedAt(DateTime firstEvent, DateTime createdAt)
    {
        for (var i = 0; i < 3; i++)
        {
            var t = firstEvent.AddHours(i);
            var carbs = 50 + i * 10;
            var mylife = await AddCarb(t, "mylife-connector", carbs);
            var glooko = await AddCarb(t.AddSeconds(20), "glooko-connector", carbs);
            AddPrimaryLink(RecordType.CarbIntake, mylife, t.ToMills(), "mylife-connector", LinkIdInOrder(createdAt, 2 * i));
            AddPrimaryLink(RecordType.CarbIntake, glooko, t.AddSeconds(20).ToMills(), "glooko-connector", LinkIdInOrder(createdAt, 2 * i + 1));
        }
        await _context.SaveChangesAsync();
        await SetAllLinkSysCreatedAt(createdAt);
    }

    /// <summary>
    /// A link id that sorts after every lower <paramref name="position"/>. Ids minted in one
    /// millisecond sort at random, and the ids break the tie between links sharing one
    /// <c>sys_created_at</c>, so without this a batch boundary would fall between different pairs
    /// from run to run.
    /// </summary>
    private static Guid LinkIdInOrder(DateTime createdAt, int position) =>
        Guid.CreateVersion7(new DateTimeOffset(DateTime.SpecifyKind(createdAt, DateTimeKind.Utc)).AddMilliseconds(position));

    [Fact]
    public async Task AFullRun_PagesPastTheBatchSizeWithoutSkippingOrRereadingARow()
    {
        // 503 readings in 251 groups, spaced far enough apart that only same-timestamp readings
        // match. The 250th group holds three, so the 500-row page boundary lands inside it and the
        // page has to drain the rest of that timestamp before the cursor can move past it.
        const int groupsBeforeBoundary = 249;
        var readings = new List<SensorGlucoseEntity>();
        for (var group = 0; group <= groupsBeforeBoundary + 1; group++)
        {
            var atGroup = group == groupsBeforeBoundary ? 3 : 2;
            for (var i = 0; i < atGroup; i++)
            {
                readings.Add(new SensorGlucoseEntity
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = TestTenantId,
                    Mgdl = 120,
                    Timestamp = WideBase.AddMinutes(15 * group),
                    DataSource = $"connector-{i}"
                });
            }
        }

        _context.SensorGlucose.AddRange(readings);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var result = await DeduplicationModules.Admin(_context.AsFactory(), TestTenantId).RunFullAsync();

        result.Success.Should().BeTrue();
        result.SensorGlucoseProcessed.Should().Be(readings.Count);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().ToListAsync();
        links.Should().HaveCount(readings.Count);
        links.Select(l => l.CanonicalId).Distinct().Should().HaveCount(groupsBeforeBoundary + 2);
        links.Count(l => l.IsPrimary).Should().Be(groupsBeforeBoundary + 2);
    }

    [Theory]
    [MemberData(nameof(DeduplicatedRecordTypes))]
    public async Task DeleteOrphanedLinksAsync_SweepsAnOrphanOfEveryDeduplicatedType(RecordType recordType)
    {
        AddLink(recordType, Guid.CreateVersion7(), WideBase.ToMills(), "glooko-connector",
            Guid.CreateVersion7(), isPrimary: true);
        await _context.SaveChangesAsync();

        var deleted = await LinkedRecordTypes.DeleteOrphanedLinksAsync(_context);

        deleted.Should().Be(1);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().ToListAsync();
        links.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(DeduplicatedRecordTypes))]
    public void OrphanedLinksOf_OnPostgres_AntiJoinsTheRecordTable(RecordType recordType)
    {
        using var context = OfflineDbContext.Create();

        var sql = LinkedRecordTypes.OrphanedLinksOf(context, recordType).ToQueryString();

        sql.Should().MatchRegex(
            @"NOT EXISTS \(\s*SELECT 1\s*FROM \w+ AS (\w+)\s*WHERE \1\.tenant_id = @ef_filter__TenantId AND \1\.id = l\.record_id\)",
            "the record table is anti-joined per link and still scoped to the tenant");
        sql.Should().NotContain("IN (");
        sql.Should().NotContain("deleted_at", "a soft-deleted record still vouches for its link");
    }

    /// <summary>
    /// Every type the dedup registry covers, so a type added there without a case in
    /// <see cref="AddRecord"/> fails these theories rather than going untested.
    /// </summary>
    public static TheoryData<RecordType> DeduplicatedRecordTypes =>
        [.. LinkedRecordTypes.DeduplicatedRecordTypes];

    [Theory]
    [MemberData(nameof(DeduplicatedRecordTypes))]
    public async Task DeleteOrphanedLinksAsync_KeepsALinkToALiveRecordOfEveryDeduplicatedType(
        RecordType recordType)
    {
        // A type the sweep does not recognise has every one of its links swept, live record or not,
        // so this is what separates the nine from an unknown key.
        var recordId = AddRecord(recordType);
        AddPrimaryLink(recordType, recordId, WideBase.ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();

        await LinkedRecordTypes.DeleteOrphanedLinksAsync(_context);

        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().ToListAsync();
        links.Should().ContainSingle().Which.RecordId.Should().Be(recordId);
    }

    /// <summary>
    /// Adds one live record of <paramref name="recordType"/> for the test tenant and returns its id.
    /// </summary>
    private Guid AddRecord(RecordType recordType)
    {
        var id = Guid.CreateVersion7();
        object entity = recordType switch
        {
            RecordType.SensorGlucose => new SensorGlucoseEntity { Id = id, Mgdl = 120, Timestamp = WideBase },
            RecordType.Bolus => new BolusEntity { Id = id, Insulin = 2, Timestamp = WideBase },
            RecordType.CarbIntake => new CarbIntakeEntity { Id = id, Carbs = 30, Timestamp = WideBase },
            RecordType.BGCheck => new BGCheckEntity { Id = id, Glucose = 120, Timestamp = WideBase },
            RecordType.DeviceEvent => new DeviceEventEntity { Id = id, EventType = "SiteChange", Timestamp = WideBase },
            RecordType.Note => new NoteEntity { Id = id, Text = "note", Timestamp = WideBase },
            RecordType.BolusCalculation => new BolusCalculationEntity { Id = id, CarbInput = 30, Timestamp = WideBase },
            RecordType.TempBasal => new TempBasalEntity
            {
                Id = id, Rate = 0.5, Timestamp = WideBase, Origin = "Manual"
            },
            RecordType.StateSpan => new StateSpanEntity
            {
                Id = id, Category = nameof(StateSpanCategory.Exercise), State = "Running", StartTimestamp = WideBase
            },
            _ => throw new ArgumentOutOfRangeException(nameof(recordType), recordType, "No table backs this type")
        };

        ((ITenantScoped)entity).TenantId = TestTenantId;
        _context.Add(entity);
        return id;
    }

    [Theory]
    [InlineData("entry")]
    [InlineData("treatment")]
    [InlineData("meterglucose")]
    [InlineData("sleepstage")]
    public async Task DeleteOrphanedLinksAsync_SweepsALinkNoRecordTypeMemberNames(string recordType)
    {
        // Keys earlier builds wrote. No RecordType member names any of them, so
        // GetLinkedRecordsAsync drops the row and nothing can read it back.
        AddRawLink(recordType, TestTenantId);
        await _context.SaveChangesAsync();

        var deleted = await LinkedRecordTypes.DeleteOrphanedLinksAsync(_context);

        deleted.Should().Be(1);
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().ToListAsync();
        links.Should().BeEmpty();
    }

    /// <summary>
    /// Adds a primary link carrying <paramref name="recordType"/> verbatim, for the keys the
    /// <see cref="RecordType"/> enum cannot express. Returns the link's id.
    /// </summary>
    private Guid AddRawLink(string recordType, Guid tenantId)
    {
        var id = Guid.CreateVersion7();
        _context.LinkedRecords.Add(new LinkedRecordEntity
        {
            Id = id,
            TenantId = tenantId,
            CanonicalId = Guid.CreateVersion7(),
            RecordType = recordType,
            RecordId = Guid.CreateVersion7(),
            SourceTimestamp = WideBase.ToMills(),
            DataSource = "glooko-connector",
            IsPrimary = true
        });
        return id;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteOrphanedLinksAsync_KeepsALinkToAnExistingRecord(bool softDeleted)
    {
        // A soft-deleted record is not an orphan: PickSurvivor still reads it, and the group falls
        // back to it when every member is deleted.
        var recordId = await AddCarb(WideBase, "glooko-connector", 50,
            deletedAt: softDeleted ? WideBase.AddHours(1) : null);
        AddPrimaryLink(RecordType.CarbIntake, recordId, WideBase.ToMills(), "glooko-connector");
        await _context.SaveChangesAsync();

        await LinkedRecordTypes.DeleteOrphanedLinksAsync(_context);

        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().ToListAsync();
        links.Should().ContainSingle().Which.RecordId.Should().Be(recordId);
    }

    [Fact]
    public async Task DeleteOrphanedLinksAsync_LeavesAnotherTenantsOrphanAlone()
    {
        var otherTenant = Guid.Parse("00000000-0000-0000-0000-000000000002");
        using (var seedContext = _db.CreateContext())
        {
            seedContext.TenantId = otherTenant;
            seedContext.Tenants.Add(new TenantEntity { Id = otherTenant, Slug = "other" });
            seedContext.LinkedRecords.Add(new LinkedRecordEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = otherTenant,
                CanonicalId = Guid.CreateVersion7(),
                RecordType = "carbintake",
                RecordId = Guid.CreateVersion7(),
                SourceTimestamp = WideBase.ToMills(),
                DataSource = "glooko-connector",
                IsPrimary = true
            });
            await seedContext.SaveChangesAsync();
        }

        await LinkedRecordTypes.DeleteOrphanedLinksAsync(_context);

        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().ToListAsync();
        links.Should().ContainSingle().Which.TenantId.Should().Be(otherTenant);
    }

    [Fact]
    public async Task DeleteOrphanedLinksAsync_SweepsALinkWhoseRecordBelongsToAnotherTenant()
    {
        // Ignoring the query filters to reach soft-deleted records also drops tenant scoping, so
        // the record-id set has to re-apply it: another tenant's record must not vouch for a link
        // in this one, and this one's sweep must not reach that tenant's own link.
        var otherTenant = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var theirRecordId = Guid.CreateVersion7();
        var theirLinkId = Guid.CreateVersion7();

        using (var seedContext = _db.CreateContext())
        {
            seedContext.TenantId = otherTenant;
            seedContext.Tenants.Add(new TenantEntity { Id = otherTenant, Slug = "other" });
            seedContext.CarbIntakes.Add(new CarbIntakeEntity
            {
                Id = theirRecordId, TenantId = otherTenant, Carbs = 30, Timestamp = WideBase
            });
            seedContext.LinkedRecords.Add(new LinkedRecordEntity
            {
                Id = theirLinkId,
                TenantId = otherTenant,
                CanonicalId = Guid.CreateVersion7(),
                RecordType = "carbintake",
                RecordId = theirRecordId,
                SourceTimestamp = WideBase.ToMills(),
                DataSource = "glooko-connector",
                IsPrimary = true
            });
            await seedContext.SaveChangesAsync();
        }

        // The test tenant's link points at the other tenant's record, so it is an orphan here.
        AddPrimaryLink(RecordType.CarbIntake, theirRecordId, WideBase.ToMills(), "mylife-connector");
        await _context.SaveChangesAsync();

        await LinkedRecordTypes.DeleteOrphanedLinksAsync(_context);

        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters().ToListAsync();
        links.Should().ContainSingle().Which.Id.Should().Be(theirLinkId);
    }

    /// <summary>
    /// Fixed event time the wide-window reconcile tests are anchored on, so millisecond offsets
    /// are exact.
    /// </summary>
    private static readonly DateTime WideBase = new(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

    private sealed record GlucoseWithCopies(Guid Reading, Guid? Copy, Guid? LateCopy);

    /// <summary>
    /// Adds <paramref name="count"/> single-source readings <paramref name="step"/> apart, each 5 mg/dL
    /// above the one before and wrapping back to 60 every 60 readings, so neighbours never match. Every <paramref name="copyEvery"/>th reading
    /// (and the last) gets a second source's copy 10 seconds later, inside the matching window;
    /// every <paramref name="lateCopyEvery"/>th gets a third source's copy 45 seconds later, outside
    /// it. Zero adds none.
    /// </summary>
    private async Task<List<GlucoseWithCopies>> AddGlucoseWithCopies(
        DateTime first, TimeSpan step, int count, int copyEvery = 4, int lateCopyEvery = 7)
    {
        var readings = new List<GlucoseWithCopies>();
        for (var i = 0; i < count; i++)
        {
            var at = first + step * i;
            var mgdl = 60 + 5 * i % 300;
            var reading = await AddSensorGlucose(at, "dexcom-connector", mgdl);
            AddPrimaryLink(RecordType.SensorGlucose, reading, at.ToMills(), "dexcom-connector");

            Guid? copy = null;
            if (copyEvery > 0 && (i % copyEvery == 0 || i == count - 1))
            {
                copy = await AddSensorGlucose(at.AddSeconds(10), "glooko-connector", mgdl);
                AddPrimaryLink(RecordType.SensorGlucose, copy.Value, at.AddSeconds(10).ToMills(), "glooko-connector");
            }

            Guid? lateCopy = null;
            if (lateCopyEvery > 0 && i % lateCopyEvery == 0)
            {
                lateCopy = await AddSensorGlucose(at.AddSeconds(45), "libre-connector", mgdl);
                AddPrimaryLink(RecordType.SensorGlucose, lateCopy.Value, at.AddSeconds(45).ToMills(), "libre-connector");
            }

            readings.Add(new GlucoseWithCopies(reading, copy, lateCopy));
        }

        await _context.SaveChangesAsync();
        return readings;
    }

    private async Task<HashSet<Guid>> AllCanonicals(RecordType recordType)
    {
        var key = recordType.ToString().ToLowerInvariant();
        return (await _context.LinkedRecords.IgnoreQueryFilters()
                .Where(l => l.RecordType == key).Select(l => l.CanonicalId).ToListAsync())
            .ToHashSet();
    }

    private async Task AssertEachCopyJoinsOnlyItsReading(IReadOnlyList<GlucoseWithCopies> readings)
    {
        _context.ChangeTracker.Clear();
        var links = await _context.LinkedRecords.AsNoTracking().IgnoreQueryFilters()
            .Where(l => l.RecordType == "sensorglucose").ToListAsync();
        var groupOf = links.ToDictionary(l => l.RecordId, l => l.CanonicalId);

        foreach (var r in readings)
        {
            if (r.Copy is { } copy)
                groupOf[copy].Should().Be(groupOf[r.Reading], "a copy inside the window is the same reading");
            if (r.LateCopy is { } late)
                groupOf[late].Should().NotBe(groupOf[r.Reading], "a copy outside the window stays apart");
        }

        readings.Select(r => groupOf[r.Reading]).Distinct().Should().HaveCount(readings.Count,
            "readings minutes apart are never one another's duplicates");
        links.GroupBy(l => l.CanonicalId).Should().OnlyContain(g => g.Count(l => l.IsPrimary) == 1);
        links.Where(l => l.IsPrimary).Select(l => l.RecordId).Should().NotIntersectWith(
            readings.Select(r => r.Copy).OfType<Guid>(), "the earlier reading survives as primary");
    }

    /// <summary>
    /// Inserts a <see cref="SensorGlucoseEntity"/> for the test tenant and returns its id.
    /// </summary>
    private async Task<Guid> AddSensorGlucose(DateTime timestamp, string dataSource, double mgdl)
    {
        var id = Guid.CreateVersion7();
        _context.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = id,
            TenantId = TestTenantId,
            Mgdl = mgdl,
            Timestamp = timestamp,
            DataSource = dataSource
        });
        await _context.SaveChangesAsync();
        return id;
    }

    private Task<Guid> AddReading(RecordType recordType, DateTime timestamp, string dataSource) =>
        recordType switch
        {
            RecordType.CarbIntake => AddCarb(timestamp, dataSource, 50),
            RecordType.SensorGlucose => AddSensorGlucose(timestamp, dataSource, 120),
            _ => throw new ArgumentOutOfRangeException(nameof(recordType), recordType, null)
        };

    private Task<Guid> AddDose(RecordType recordType, DateTime timestamp, string dataSource, double amount) =>
        recordType switch
        {
            RecordType.Bolus => AddBolus(timestamp, dataSource, amount),
            RecordType.CarbIntake => AddCarb(timestamp, dataSource, amount),
            RecordType.TempBasal => AddTempBasal(timestamp, dataSource, amount),
            _ => throw new ArgumentOutOfRangeException(nameof(recordType), recordType, null)
        };

    /// <summary>
    /// Inserts a half-hour <see cref="TempBasalEntity"/> for the test tenant and returns its id.
    /// </summary>
    private async Task<Guid> AddTempBasal(DateTime timestamp, string dataSource, double rate)
    {
        var id = Guid.CreateVersion7();
        _context.TempBasals.Add(new TempBasalEntity
        {
            Id = id,
            TenantId = TestTenantId,
            Rate = rate,
            Origin = "Algorithm",
            Timestamp = timestamp,
            EndTimestamp = timestamp.AddMinutes(30),
            DataSource = dataSource
        });
        await _context.SaveChangesAsync();
        return id;
    }

    /// <summary>
    /// Inserts a <see cref="BolusEntity"/> for the test tenant and returns its id.
    /// </summary>
    private async Task<Guid> AddBolus(DateTime timestamp, string dataSource, double insulin)
    {
        var id = Guid.CreateVersion7();
        _context.Boluses.Add(new BolusEntity
        {
            Id = id,
            TenantId = TestTenantId,
            Insulin = insulin,
            Timestamp = timestamp,
            DataSource = dataSource
        });
        await _context.SaveChangesAsync();
        return id;
    }

    /// <summary>
    /// Inserts a <see cref="CarbIntakeEntity"/> for the test tenant and returns its id.
    /// </summary>
    private async Task<Guid> AddCarb(DateTime timestamp, string dataSource, double carbs, DateTime? deletedAt = null)
    {
        var id = Guid.CreateVersion7();
        _context.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = id,
            TenantId = TestTenantId,
            Carbs = carbs,
            Timestamp = timestamp,
            DataSource = dataSource,
            DeletedAt = deletedAt
        });
        await _context.SaveChangesAsync();
        return id;
    }

    /// <summary>
    /// Inserts a <see cref="DeviceEventEntity"/> for the test tenant, links it as a group of its own and
    /// returns its id.
    /// </summary>
    private async Task<Guid> AddLinkedDeviceEvent(
        DateTime timestamp, string dataSource, string eventType, bool inferred, DateTime? latestPossible = null,
        DateTime? deletedAt = null)
    {
        var id = Guid.CreateVersion7();
        _context.DeviceEvents.Add(new DeviceEventEntity
        {
            Id = id,
            TenantId = TestTenantId,
            EventType = eventType,
            Timestamp = timestamp,
            DataSource = dataSource,
            IsInferred = inferred,
            LatestPossibleMills = latestPossible?.ToMills(),
            DeletedAt = deletedAt,
        });
        AddPrimaryLink(RecordType.DeviceEvent, id, timestamp.ToMills(), dataSource);
        await _context.SaveChangesAsync();
        return id;
    }

    /// <summary>
    /// Adds a primary <see cref="LinkedRecordEntity"/> with a fresh canonical id for the test tenant
    /// and returns that canonical id (handy for candidate-bounded reconcile tests).
    /// </summary>
    private Guid AddPrimaryLink(RecordType recordType, Guid recordId, long mills, string source, Guid? linkId = null)
    {
        var canonicalId = Guid.CreateVersion7();
        AddLink(recordType, recordId, mills, source, canonicalId, isPrimary: true, linkId);
        return canonicalId;
    }

    /// <summary>
    /// Adds a link to an existing canonical group, standing in for a group an earlier pass already
    /// collapsed — the case where a group spans far more than its primary's timestamp suggests.
    /// </summary>
    private void AddLink(
        RecordType recordType, Guid recordId, long mills, string source, Guid canonicalId, bool isPrimary,
        Guid? linkId = null) =>
        _context.LinkedRecords.Add(new LinkedRecordEntity
        {
            Id = linkId ?? Guid.CreateVersion7(),
            TenantId = TestTenantId,
            CanonicalId = canonicalId,
            RecordType = recordType.ToString().ToLowerInvariant(),
            RecordId = recordId,
            SourceTimestamp = mills,
            DataSource = source,
            IsPrimary = isPrimary,
            SysCreatedAt = DateTime.UtcNow
        });

    /// <summary>
    /// Puts every link behind the reconcile cursor except <paramref name="recordId"/>'s, which is
    /// stamped past it and old enough for the commit lag.
    /// </summary>
    private async Task RestampOnePastTheCursor(Guid recordId, DateTime now)
    {
        await SetAllLinkSysCreatedAt(now.AddHours(-1));
        await SetCursorAsync(new ReconcileCursor(now.AddMinutes(-30), Guid.Empty));

        var restamped = await _context.LinkedRecords.SingleAsync(l => l.RecordId == recordId);
        restamped.SysCreatedAt = now.AddMinutes(-3);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    /// <summary>
    /// Overrides <see cref="LinkedRecordEntity.SysCreatedAt"/> on all of the tenant's links.
    /// The SaveChanges interceptor stamps SysCreatedAt = now only on <c>Added</c> rows, so the
    /// initializer value is ignored on insert; updating already-persisted rows lets tests pin a
    /// deterministic ingestion time for the cursor-bounded reconcile pass.
    /// </summary>
    private async Task SetAllLinkSysCreatedAt(DateTime sysCreatedAt)
    {
        var utc = DateTime.SpecifyKind(sysCreatedAt, DateTimeKind.Utc);
        var links = await _context.LinkedRecords.IgnoreQueryFilters().ToListAsync();
        foreach (var link in links)
        {
            link.SysCreatedAt = utc;
        }
        await _context.SaveChangesAsync();
    }

    private sealed class LinkLoadRecorder : IMaterializationInterceptor
    {
        private readonly List<Guid> _recordIds = [];

        public IReadOnlyList<Guid> RecordIds => _recordIds;

        public void Clear() => _recordIds.Clear();

        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            if (entity is LinkedRecordEntity link)
                _recordIds.Add(link.RecordId);
            return entity;
        }
    }

    private sealed class FailingReads : DbCommandInterceptor
    {
        public Func<string, bool>? FailWhen { get; set; }

        public Func<DbCommand, bool>? FailCommandWhen { get; set; }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            ThrowIfArmed(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ThrowIfArmed(command);
            return ValueTask.FromResult(result);
        }

        private void ThrowIfArmed(DbCommand command)
        {
            if (FailWhen?.Invoke(command.CommandText) == true || FailCommandWhen?.Invoke(command) == true)
                throw new InvalidOperationException("Simulated read failure");
        }
    }

    private sealed class ReadCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public void Clear() => Count = 0;

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Count++;
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }
}
