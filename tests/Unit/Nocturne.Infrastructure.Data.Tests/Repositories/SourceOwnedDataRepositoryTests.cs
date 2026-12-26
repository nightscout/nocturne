using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="SourceOwnedDataRepository"/> over SQLite, across a time series (boluses), state spans
/// and the profile tables: the discovery buckets, the counts by source, the treatment edges, and the
/// purge's per-type counts, profile names and re-import release. The tenant pin is the Postgres
/// tests' concern.
/// </summary>
[Trait("Category", "Unit")]
public class SourceOwnedDataRepositoryTests : IDisposable
{
    private const string Source = "loop-connector";
    private const string Other = "xdrip";

    private static readonly DateTime Now = DateTime.UtcNow;

    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;
    private readonly List<IReadOnlyCollection<Type>> _reports = [];
    private readonly Mock<IRecordChangePublisher> _changes = new();

    public SourceOwnedDataRepositoryTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenant);
        _changes
            .Setup(r => r.PublishAsync(It.IsAny<RecordsChanged>(), It.IsAny<CancellationToken>()))
            .Callback((RecordsChanged batch, CancellationToken _) =>
                _reports.Add([.. batch.Changes.Select(c => c.RecordType)]))
            .Returns(Task.CompletedTask);
    }

    public void Dispose() => _db.Dispose();

    private SourceOwnedDataRepository Repository() =>
        new(new TestNocturneDbContextFactory(_db.CreateContext(_tenant)), User(), Mock.Of<IStatusOverrideKeeper>(), _changes.Object);

    private NocturneDbContext Context() => _db.CreateContext(_tenant);

    private void SeedBolus(string? dataSource, string? device, DateTime at, string legacyId)
    {
        using var db = Context();
        db.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            LegacyId = legacyId,
            DataSource = dataSource,
            Device = device,
            Timestamp = at,
            Insulin = 1,
        });
        db.SaveChanges();
    }

    private void SeedGlucoseTombstones(string source)
    {
        using var db = Context();
        var sensor = new SensorGlucoseEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            DataSource = source,
            Timestamp = Now,
            Mgdl = 100,
            DeletedAt = Now,
        };
        var meter = new MeterGlucoseEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            DataSource = source,
            Timestamp = Now,
            Mgdl = 100,
            DeletedAt = Now,
        };
        var calibration = new CalibrationEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            DataSource = source,
            Timestamp = Now,
            DeletedAt = Now,
        };
        db.SensorGlucose.Add(sensor);
        db.MeterGlucose.Add(meter);
        db.Calibrations.Add(calibration);
        foreach (var tombstone in new object[] { sensor, meter, calibration })
            db.Entry(tombstone).Property("DeletedByUser").CurrentValue = true;
        db.SaveChanges();
    }

    private void SeedSpan(string source, DateTime at)
    {
        using var db = Context();
        db.StateSpans.Add(new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            Source = source,
            Category = "PumpMode",
            State = "Automatic",
            StartTimestamp = at,
        });
        db.SaveChanges();
    }

    private void SeedProfile(string source, string profileName)
    {
        using var db = Context();
        db.TherapySettings.Add(new TherapySettingsEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            DataSource = source,
            Timestamp = Now,
            ProfileName = profileName,
        });
        db.BasalSchedules.Add(new BasalScheduleEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            DataSource = source,
            Timestamp = Now,
            ProfileName = profileName,
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task BucketsGroupEachTableInsideTheWindowByItsSourceKey()
    {
        SeedBolus(Source, "rig", Now.AddHours(-1), "recent");
        SeedBolus(Source, "rig", Now.AddDays(-3), "older");
        SeedBolus(null, Other, Now.AddHours(-2), "device-only");
        SeedBolus(Source, "rig", Now.AddDays(-40), "outside");
        SeedSpan(Source, Now.AddHours(-1));

        var buckets = await Repository().BucketsAsync(Now.AddDays(-30), Now.AddHours(-24), CancellationToken.None);

        var bolus = buckets.Single(b => b.DataType == SourceDataTypes.Boluses && b.Key == Source);
        bolus.Count.Should().Be(2);
        bolus.CountLast24Hours.Should().Be(1);
        bolus.Latest.Should().BeCloseTo(Now.AddHours(-1), TimeSpan.FromMilliseconds(1));
        bolus.Oldest.Should().BeCloseTo(Now.AddDays(-3), TimeSpan.FromMilliseconds(1));
        bolus.Handle.Should().Be(SourceHandle.DataSource);
        buckets.Single(b => b.DataType == SourceDataTypes.Boluses && b.Key == Other).Handle
            .Should().Be(SourceHandle.Device);
        var span = buckets.Single(b => b.DataType == SourceDataTypes.StateSpans);
        span.Key.Should().Be(Source);
        span.Handle.Should().BeNull("a state span's Source names neither handle in particular");
    }

    private void SeedDeviceStatus(string source, Guid? correlation, params Type[] parts)
    {
        using var db = Context();
        foreach (var part in parts)
        {
            if (part == typeof(ApsSnapshotEntity))
                db.ApsSnapshots.Add(new ApsSnapshotEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = source, Timestamp = Now, CorrelationId = correlation, AidAlgorithm = "Loop" });
            else if (part == typeof(PumpSnapshotEntity))
                db.PumpSnapshots.Add(new PumpSnapshotEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = source, Timestamp = Now, CorrelationId = correlation });
            else if (part == typeof(UploaderSnapshotEntity))
                db.UploaderSnapshots.Add(new UploaderSnapshotEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = source, Timestamp = Now, CorrelationId = correlation });
            else
                db.SensorStateReports.Add(new SensorStateReportEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = source, Timestamp = Now, CorrelationId = correlation, ReportedField = "sensorState", ReportedValue = "stopped" });
        }

        db.SaveChanges();
    }

    private void SeedStore(string source, string name, string? legacyId, Guid? correlation, bool settings = true)
    {
        using var db = Context();
        T Row<T>() where T : V4TimeSeriesEntityBase, new() => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            DataSource = source,
            Timestamp = Now,
            LegacyId = legacyId,
            CorrelationId = correlation,
        };

        if (settings)
        {
            var therapy = Row<TherapySettingsEntity>(); therapy.ProfileName = name;
            db.TherapySettings.Add(therapy);
        }

        var basal = Row<BasalScheduleEntity>(); basal.ProfileName = name;
        var carbRatio = Row<CarbRatioScheduleEntity>(); carbRatio.ProfileName = name;
        var sensitivity = Row<SensitivityScheduleEntity>(); sensitivity.ProfileName = name;
        var targetRange = Row<TargetRangeScheduleEntity>(); targetRange.ProfileName = name;
        db.BasalSchedules.Add(basal);
        db.CarbRatioSchedules.Add(carbRatio);
        db.SensitivitySchedules.Add(sensitivity);
        db.TargetRangeSchedules.Add(targetRange);
        db.SaveChanges();
    }

    private async Task<long> ProfilesAsync(string source) =>
        (await Repository().CountsBySourceAsync(source, CancellationToken.None)).GetValueOrDefault(SourceDataTypes.Profiles);

    [Fact]
    public async Task ADecomposedStoreCountsOnceByItsSharedLegacyId()
    {
        SeedStore(Source, "Day", "doc1:Day", Guid.CreateVersion7());
        (await ProfilesAsync(Source)).Should().Be(1);

        SeedStore(Source, "Night", "doc1:Night", Guid.CreateVersion7());
        SeedStore(Other, "Day", "doc2:Day", null);

        (await ProfilesAsync(Source)).Should().Be(2);
    }

    [Fact]
    public async Task ANativeStoreCountsOnceByItsCorrelationAndName()
    {
        var correlation = Guid.CreateVersion7();
        SeedStore(Source, "Day", null, correlation);
        (await ProfilesAsync(Source)).Should().Be(1);

        SeedStore(Source, "Night", null, correlation);

        (await ProfilesAsync(Source)).Should().Be(2);
    }

    [Fact]
    public async Task DecomposedStoresOfOneNameCountSeparatelyByLegacyId()
    {
        SeedStore(Source, "Day", "doc1:Day", null);
        SeedStore(Source, "Day", "doc2:Day", null);

        (await ProfilesAsync(Source)).Should().Be(2);
    }

    [Fact]
    public async Task NativeStoresOfOneNameUnderDifferentCorrelationsCountSeparately()
    {
        SeedStore(Source, "Day", null, Guid.CreateVersion7());
        SeedStore(Source, "Day", null, Guid.CreateVersion7());
        SeedStore(Source, "Day", null, null);
        SeedStore(Source, "Day", null, null);
        SeedStore(Source, "Night", null, null);

        (await ProfilesAsync(Source)).Should().Be(4);
    }

    [Fact]
    public async Task AScheduleWhoseSettingsRowIsGoneStillCountsAndIsFound()
    {
        SeedStore(Source, "Day", null, null);
        using (var db = Context())
            db.TherapySettings.ExecuteUpdate(s => s.SetProperty(e => e.DeletedAt, Now));

        var repository = Repository();

        (await ProfilesAsync(Source)).Should().Be(1);
        (await repository.HoldsRowsAsync(Source, CancellationToken.None)).Should().BeTrue();
        (await repository.HoldsRowsAsync(Other, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task HoldsRowsReadsEitherHandle()
    {
        SeedBolus(null, Source, Now, "device-only");

        (await Repository().HoldsRowsAsync(Source, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task DeletingReportsAProfileStoreOnceAndADeviceStatusByItsRows()
    {
        SeedStore(Source, "Day", "doc1:Day", Guid.CreateVersion7());
        SeedDeviceStatus(Source, Guid.CreateVersion7(), AllStatusParts);

        var result = await Repository().SoftDeleteAsync(RecordSelector.ForSource(Source), CancellationToken.None);

        result.DeletedCounts.Should().BeEquivalentTo(new Dictionary<string, long>
        {
            [SourceDataTypes.DeviceStatus] = 4,
            [SourceDataTypes.Profiles] = 1,
        });
        (await Repository().HoldsRowsAsync(Source, CancellationToken.None)).Should().BeFalse("every table's rows went");
    }

    private static readonly Type[] AllStatusParts =
        [typeof(ApsSnapshotEntity), typeof(PumpSnapshotEntity), typeof(UploaderSnapshotEntity), typeof(SensorStateReportEntity)];

    [Fact]
    public async Task ADeviceStatusIsOneBucketWhateverNumberOfSnapshotsItBecame()
    {
        SeedDeviceStatus(Source, Guid.CreateVersion7(), AllStatusParts);

        var buckets = await Repository().BucketsAsync(Now.AddDays(-30), Now.AddHours(-24), CancellationToken.None);

        buckets.Single(b => b.DataType == SourceDataTypes.DeviceStatus).Count.Should().Be(1);
    }

    [Fact]
    public async Task OneProfileStoreCountsOnceAndAStoreEachForTwo()
    {
        SeedProfile(Source, "Day");
        var counts = await Repository().CountsBySourceAsync(Source, CancellationToken.None);
        counts[SourceDataTypes.Profiles].Should().Be(1);

        SeedProfile(Source, "Night");
        SeedProfile(Other, "Other");

        counts = await Repository().CountsBySourceAsync(Source, CancellationToken.None);
        counts[SourceDataTypes.Profiles].Should().Be(2);
    }

    [Fact]
    public async Task CountsBySourceSumEveryTableOfAType()
    {
        SeedBolus(Source, null, Now, "a");
        SeedBolus(null, Source, Now, "b");
        SeedBolus(Other, null, Now, "c");
        SeedSpan(Source, Now);
        SeedProfile(Source, "Day");

        var counts = await Repository().CountsBySourceAsync(Source, CancellationToken.None);

        counts.Should().BeEquivalentTo(new Dictionary<string, long>
        {
            [SourceDataTypes.Boluses] = 2,
            [SourceDataTypes.StateSpans] = 1,
            [SourceDataTypes.Profiles] = 1,
        });
    }

    [Fact]
    public async Task TheTreatmentEdgesAreTheSourcesLatestAndOldestRows()
    {
        SeedBolus(Source, null, Now.AddDays(-5), "old");
        SeedBolus(Source, null, Now.AddHours(-1), "new");
        SeedBolus(Other, null, Now, "other");

        var repository = Repository();

        (await repository.LatestTreatmentTimestampAsync(Source, CancellationToken.None))
            .Should().BeCloseTo(Now.AddHours(-1), TimeSpan.FromMilliseconds(1));
        (await repository.OldestTreatmentTimestampAsync(Source, CancellationToken.None))
            .Should().BeCloseTo(Now.AddDays(-5), TimeSpan.FromMilliseconds(1));
        (await repository.LatestTreatmentTimestampAsync("nobody", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task StatsBreakDownTheSourceByTypeWithGlucoseAndSpanEdges()
    {
        SeedBolus(Source, null, Now.AddHours(-1), "recent");
        SeedBolus(Source, null, Now.AddDays(-2), "older");
        SeedSpan(Source, Now.AddDays(-2));

        var stats = await Repository().StatsBySourceAsync(Source, Now.AddHours(-24), CancellationToken.None);

        var boluses = stats.Single(s => s.DataType == SourceDataTypes.Boluses);
        (boluses.Count, boluses.CountLast24Hours).Should().Be((2, 1));
        boluses.Latest.Should().BeCloseTo(Now.AddHours(-1), TimeSpan.FromMilliseconds(1));
        var spans = stats.Single(s => s.DataType == SourceDataTypes.StateSpans);
        spans.Count.Should().Be(1);
        spans.CountLast24Hours.Should().Be(0);
        spans.Latest.Should().BeCloseTo(Now.AddDays(-2), TimeSpan.FromMilliseconds(1));
        stats.Single(s => s.DataType == SourceDataTypes.Glucose).Count.Should().Be(0);
    }

    [Fact]
    public async Task ThePurgeSoftDeletesTheSourcesRowsAndCountsThemByType()
    {
        SeedBolus(Source, null, Now, "mine");
        SeedBolus(Other, null, Now, "theirs");
        SeedSpan(Source, Now);
        SeedProfile(Source, "Day");
        SeedProfile(Other, "Night");

        var result = await Repository().SoftDeleteAsync(RecordSelector.ForSource(Source), CancellationToken.None);

        result.DeletedCounts.Should().BeEquivalentTo(new Dictionary<string, long>
        {
            [SourceDataTypes.Boluses] = 1,
            [SourceDataTypes.StateSpans] = 1,
            [SourceDataTypes.Profiles] = 1,
        });

        await using var db = Context();
        var mine = await db.Boluses.IgnoreQueryFilters().Where(b => b.LegacyId == "mine")
            .Select(b => new { b.DeletedAt, ByUser = EF.Property<bool>(b, "DeletedByUser") })
            .SingleAsync();
        mine.DeletedAt.Should().NotBeNull();
        mine.ByUser.Should().BeTrue();
        (await db.Boluses.SingleAsync()).LegacyId.Should().Be("theirs");
        (await db.TherapySettings.SingleAsync()).ProfileName.Should().Be("Night");
        (await db.MutationAuditLog.Where(a => a.Action == "bulk_delete").Select(a => a.EntityType).ToListAsync())
            .Should().Contain(["Bolus", "StateSpan"]);
    }

    [Fact]
    public async Task TheReleaseClearsTheSourcesTombstonesAndLeavesTheRowsDeleted()
    {
        SeedBolus(Source, null, Now, "mine");
        SeedBolus(Other, null, Now, "theirs");
        var repository = Repository();
        await repository.SoftDeleteAsync(RecordSelector.ForSource(Source), CancellationToken.None);
        await repository.SoftDeleteAsync(RecordSelector.ForSource(Other), CancellationToken.None);

        await repository.AllowReimportAsync(RecordSelector.ForSource(Source), CancellationToken.None);

        await using var db = Context();
        var rows = await db.Boluses.IgnoreQueryFilters()
            .Select(b => new { b.LegacyId, b.DeletedAt, ByUser = EF.Property<bool>(b, "DeletedByUser") })
            .ToListAsync();
        rows.Should().OnlyContain(r => r.DeletedAt != null);
        rows.Single(r => r.LegacyId == "mine").ByUser.Should().BeFalse();
        rows.Single(r => r.LegacyId == "theirs").ByUser.Should().BeTrue();
        (await db.MutationAuditLog.CountAsync(a => a.Action == "allow_reimport")).Should().Be(1);
    }

    [Fact]
    public async Task ALongNameCountsPurgesAndReleasesTheSpansStoredUnderItsCut()
    {
        var device = "loop://".PadRight(80, 'x');
        SeedSpan(device[..50], Now);
        SeedSpan(Other, Now);
        await using (var seed = Context())
        {
            seed.RecreationBlocks.Add(new RecreationBlockEntity
            {
                TenantId = _tenant,
                RecordTable = seed.Model.FindEntityType(typeof(StateSpanEntity))!.GetTableName()!,
                KeyKind = RecreationBlockKind.LegacyId,
                Key = "erased",
                DataSource = device[..50],
                DeletedAt = Now,
            });
            await seed.SaveChangesAsync();
        }

        var counts = await Repository().CountsBySourceAsync(device, CancellationToken.None);
        await Repository().SoftDeleteAsync(RecordSelector.ForSource(device), CancellationToken.None);
        await Repository().AllowReimportAsync(RecordSelector.ForSource(device), CancellationToken.None);

        counts[SourceDataTypes.StateSpans].Should().Be(1);
        await using var db = Context();
        (await db.StateSpans.Select(s => s.Source).ToListAsync()).Should().Equal(Other);
        (await db.RecreationBlocks.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task TheReleaseClearsTheSourcesBlocksOfErasedRows()
    {
        await using (var seed = Context())
        {
            var boluses = seed.Model.FindEntityType(typeof(BolusEntity))!.GetTableName()!;
            seed.RecreationBlocks.AddRange(
                new RecreationBlockEntity
                {
                    TenantId = _tenant,
                    RecordTable = boluses,
                    KeyKind = RecreationBlockKind.LegacyId,
                    Key = "mine",
                    DataSource = Source,
                    DeletedAt = Now,
                },
                new RecreationBlockEntity
                {
                    TenantId = _tenant,
                    RecordTable = boluses,
                    KeyKind = RecreationBlockKind.LegacyId,
                    Key = "theirs",
                    DataSource = Other,
                    DeletedAt = Now,
                });
            await seed.SaveChangesAsync();
        }

        await Repository().AllowReimportAsync(RecordSelector.ForSource(Source), CancellationToken.None);

        await using var db = Context();
        (await db.RecreationBlocks.Select(b => b.Key).ToListAsync()).Should().Equal("theirs");
    }

    [Fact]
    public async Task TheReleaseLetsTheSourceSendItsDeletedFoodsAgain()
    {
        await using (var seed = Context())
        {
            foreach (var (name, source) in new[] { ("mine", Source), ("theirs", Other) })
            {
                var food = new FoodEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, Name = name, ExternalSource = source, DeletedAt = Now };
                seed.Foods.Add(food);
                seed.Entry(food).Property(NocturneDbContext.DeletedByUserProperty).CurrentValue = true;
                seed.RecreationBlocks.Add(new RecreationBlockEntity
                {
                    TenantId = _tenant,
                    RecordTable = "foods",
                    KeyKind = RecreationBlockKind.OriginalId,
                    Key = name,
                    DataSource = source,
                    DeletedAt = Now,
                });
            }

            await seed.SaveChangesAsync();
        }

        await Repository().AllowReimportAsync(RecordSelector.ForSource(Source), CancellationToken.None);

        await using var db = Context();
        var foods = await db.Foods.IgnoreQueryFilters()
            .Select(f => new { f.Name, f.DeletedAt, ByUser = EF.Property<bool>(f, NocturneDbContext.DeletedByUserProperty) })
            .ToListAsync();
        foods.Should().HaveCount(2).And.OnlyContain(f => f.DeletedAt != null && f.ByUser == (f.Name == "theirs"));
        (await db.RecreationBlocks.Select(b => b.Key).ToListAsync()).Should().Equal("theirs");
        _reports.Should().ContainSingle().Which.Should().BeEquivalentTo([typeof(Food)]);
    }

    [Fact]
    public async Task ThePurgeReportsTheModelOfEveryTableItDeletedFromInOneCall()
    {
        SeedBolus(Source, null, Now, "mine");
        SeedSpan(Source, Now);
        SeedProfile(Source, "Day");
        SeedBolus(Other, null, Now, "theirs");

        await Repository().SoftDeleteAsync(RecordSelector.ForSource(Source), CancellationToken.None);

        _reports.Should().ContainSingle().Which.Should()
            .BeEquivalentTo([typeof(Bolus), typeof(StateSpan), typeof(TherapySettings), typeof(BasalSchedule)]);
    }

    [Fact]
    public async Task ThePurgeOfASourceThatOwnsNothingReportsNothing()
    {
        SeedBolus(Other, null, Now, "theirs");

        await Repository().SoftDeleteAsync(RecordSelector.ForSource(Source), CancellationToken.None);

        _reports.Should().BeEmpty();
    }

    [Fact]
    public async Task TheReleaseReportsTheModelOfEveryTableItReleasedInOneCall()
    {
        SeedBolus(Source, null, Now, "mine");
        SeedSpan(Source, Now);
        var repository = Repository();
        await repository.SoftDeleteAsync(RecordSelector.ForSource(Source), CancellationToken.None);
        _reports.Clear();

        await repository.AllowReimportAsync(RecordSelector.ForSource(Source), CancellationToken.None);

        _reports.Should().ContainSingle().Which.Should().BeEquivalentTo([typeof(Bolus), typeof(StateSpan)]);
    }

    [Fact]
    public async Task TheReleaseReportsTheGlucoseTablesItReleased()
    {
        SeedGlucoseTombstones(Source);

        await Repository().AllowReimportAsync(RecordSelector.ForSource(Source), CancellationToken.None);

        _reports.Should().ContainSingle().Which.Should()
            .BeEquivalentTo([typeof(SensorGlucose), typeof(MeterGlucose), typeof(Calibration)]);
    }

    [Fact]
    public async Task TheReleaseOfASourceWithNoTombstonesReportsNothing()
    {
        SeedBolus(Source, null, Now, "mine");

        await Repository().AllowReimportAsync(RecordSelector.ForSource(Source), CancellationToken.None);

        _reports.Should().BeEmpty();
    }

    private static TestAuditActor User() => new() { SubjectName = "tester" };
}
