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
/// Which tables each surface of <see cref="SourceOwnedDataRepository"/> reads or writes, and in what
/// order, with one row of the source in every V4 record table. The order is observable: the counts,
/// the purge's deleted counts and the stats reach responses as ordered maps.
/// </summary>
[Trait("Category", "Unit")]
public class SourceOwnedDataTableListTests : IDisposable
{
    private const string Source = "loop-connector";

    private static readonly DateTime Now = DateTime.UtcNow;

    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;
    private readonly List<IReadOnlyCollection<Type>> _reports = [];
    private readonly Mock<IRecordChangePublisher> _changes = new();

    public SourceOwnedDataTableListTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenant);
        _changes
            .Setup(r => r.PublishAsync(It.IsAny<RecordsChanged>(), It.IsAny<CancellationToken>()))
            .Callback((RecordsChanged batch, CancellationToken _) =>
                _reports.Add([.. batch.Changes.Select(c => c.RecordType)]))
            .Returns(Task.CompletedTask);
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public void TheSeedHasARowForEveryRecordTableButPlacements() =>
        Rows().Keys.Should().BeEquivalentTo(V4RecordTables.All.Where(V4RecordTables.IsTallied).Select(t => t.Entity));

    private SourceOwnedDataRepository Repository() =>
        new(new TestNocturneDbContextFactory(_db.CreateContext(_tenant)), User(), Mock.Of<IStatusOverrideKeeper>(), _changes.Object);

    private NocturneDbContext Context() => _db.CreateContext(_tenant);

    /// <summary>One row of <see cref="Source"/> at <c>at</c> for every V4 record table, by entity.</summary>
    private Dictionary<Type, Func<DateTime, object>> Rows() => new()
    {
        [typeof(SensorGlucoseEntity)] = at => new SensorGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at, Mgdl = 100 },
        [typeof(MeterGlucoseEntity)] = at => new MeterGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at, Mgdl = 100 },
        [typeof(CalibrationEntity)] = at => new CalibrationEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at },
        [typeof(BolusEntity)] = at => new BolusEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at, Insulin = 1 },
        [typeof(CarbIntakeEntity)] = at => new CarbIntakeEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at, Carbs = 10 },
        [typeof(BolusCalculationEntity)] = at => new BolusCalculationEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at },
        [typeof(DeviceEventEntity)] = at => new DeviceEventEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at, EventType = "SiteChange" },
        [typeof(BGCheckEntity)] = at => new BGCheckEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at, Glucose = 100 },
        [typeof(NoteEntity)] = at => new NoteEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at, Text = "note" },
        [typeof(ApsSnapshotEntity)] = at => new ApsSnapshotEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at, AidAlgorithm = "Loop" },
        [typeof(PumpSnapshotEntity)] = at => new PumpSnapshotEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at },
        [typeof(UploaderSnapshotEntity)] = at => new UploaderSnapshotEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at },
        [typeof(TempBasalEntity)] = at => new TempBasalEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at, Rate = 0.5, Origin = "pump" },
        [typeof(BasalInjectionEntity)] = at => new BasalInjectionEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at, Units = 10 },
        [typeof(StateSpanEntity)] = at => new StateSpanEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, Source = Source, StartTimestamp = at, Category = "PumpMode", State = "Automatic" },
        [typeof(ProfileActivationEntity)] = at => new ProfileActivationEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at, Phase = "Requested", Origin = "Uploader", BaseProfileName = Store(at) },
        [typeof(SensorStateReportEntity)] = at => new SensorStateReportEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at, ReportedField = "state", ReportedValue = "6" },
        [typeof(FluidIntakeEntity)] = at => new FluidIntakeEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at },
        [typeof(HeartRateEntity)] = at => new HeartRateEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at, Bpm = 60 },
        [typeof(StepCountEntity)] = at => new StepCountEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at, Metric = 10 },
        [typeof(BodyWeightEntity)] = at => new BodyWeightEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Mills = new DateTimeOffset(at).ToUnixTimeMilliseconds(), WeightKg = 70 },
        [typeof(SystemEventEntity)] = at => new SystemEventEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, Source = Source, Mills = new DateTimeOffset(at).ToUnixTimeMilliseconds(), EventType = "Alarm", Category = "Pump" },
        [typeof(TherapySettingsEntity)] = at => new TherapySettingsEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at, ProfileName = Store(at) },
        [typeof(BasalScheduleEntity)] = at => new BasalScheduleEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at, ProfileName = Store(at) },
        [typeof(CarbRatioScheduleEntity)] = at => new CarbRatioScheduleEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at, ProfileName = Store(at) },
        [typeof(SensitivityScheduleEntity)] = at => new SensitivityScheduleEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at, ProfileName = Store(at) },
        [typeof(TargetRangeScheduleEntity)] = at => new TargetRangeScheduleEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, DataSource = Source, Timestamp = at, ProfileName = Store(at) },
    };

    /// <summary>A profile record is its rows of one store name, so each time is a record of its own.</summary>
    private static string Store(DateTime at) => $"Day-{at.Ticks}";

    private static readonly Type[] TreatmentTables =
    [
        typeof(BolusEntity), typeof(CarbIntakeEntity), typeof(BGCheckEntity), typeof(NoteEntity),
        typeof(DeviceEventEntity), typeof(TempBasalEntity), typeof(BolusCalculationEntity), typeof(BasalInjectionEntity),
    ];

    public static TheoryData<Type> Treatments => [.. TreatmentTables];

    public static TheoryData<Type> NonTreatments =>
    [
        typeof(SensorGlucoseEntity), typeof(MeterGlucoseEntity), typeof(CalibrationEntity),
        typeof(ApsSnapshotEntity), typeof(PumpSnapshotEntity), typeof(UploaderSnapshotEntity),
        typeof(StateSpanEntity), typeof(ProfileActivationEntity),
        typeof(HeartRateEntity), typeof(StepCountEntity), typeof(TherapySettingsEntity),
        typeof(BasalScheduleEntity), typeof(SystemEventEntity),
    ];

    private void Seed(DateTime at, bool tombstone = false, params Type[] tables)
    {
        using var db = Context();
        var rows = Rows();
        foreach (var table in tables.Length == 0 ? [.. rows.Keys] : tables)
        {
            var row = rows[table](at);
            if (tombstone)
                ((ISoftDeletable)row).DeletedAt = at;
            db.Add(row);
            if (tombstone)
                db.Entry(row).Property("DeletedByUser").CurrentValue = true;
        }

        db.SaveChanges();
    }

    [Fact]
    public async Task CountsNameEveryOwnedTableInTheirOrder()
    {
        Seed(Now);

        var counts = await Repository().CountsBySourceAsync(Source, CancellationToken.None);

        counts.Select(c => (c.Key, c.Value)).Should().Equal(
            (SourceDataTypes.Glucose, 1L),
            (SourceDataTypes.ManualBG, 1L),
            (SourceDataTypes.Calibrations, 1L),
            (SourceDataTypes.Boluses, 1L),
            (SourceDataTypes.CarbIntake, 1L),
            (SourceDataTypes.BolusCalculations, 1L),
            (SourceDataTypes.DeviceEvents, 1L),
            (SourceDataTypes.BGChecks, 1L),
            (SourceDataTypes.Notes, 1L),
            (SourceDataTypes.DeviceStatus, 4L),
            (SourceDataTypes.TempBasals, 1L),
            (SourceDataTypes.BasalInjections, 1L),
            (SourceDataTypes.StateSpans, 2L),
            (SourceDataTypes.HeartRate, 1L),
            (SourceDataTypes.Steps, 1L),
            (SourceDataTypes.Hydration, 1L),
            (SourceDataTypes.BodyWeight, 1L),
            (SourceDataTypes.DeviceAlarms, 1L),
            (SourceDataTypes.Profiles, 1L));
    }

    [Fact]
    public async Task BucketsListMeterGlucoseAndTheDiscoveredTablesInTheirOrder()
    {
        Seed(Now.AddHours(-1));

        var buckets = await Repository().BucketsAsync(Now.AddDays(-30), Now.AddHours(-24), CancellationToken.None);

        buckets.Select(b => b.DataType).Should().Equal(
            SourceDataTypes.ManualBG,
            SourceDataTypes.Boluses,
            SourceDataTypes.CarbIntake,
            SourceDataTypes.BolusCalculations,
            SourceDataTypes.DeviceEvents,
            SourceDataTypes.BGChecks,
            SourceDataTypes.Notes,
            SourceDataTypes.DeviceStatus,
            SourceDataTypes.TempBasals,
            SourceDataTypes.BasalInjections,
            SourceDataTypes.StateSpans,
            SourceDataTypes.HeartRate,
            SourceDataTypes.Steps,
            SourceDataTypes.Hydration,
            SourceDataTypes.BodyWeight,
            SourceDataTypes.DeviceAlarms);
        buckets.Should().OnlyContain(b => b.Key == Source && b.Count == 1);
        buckets.Single(b => b.DataType == SourceDataTypes.StateSpans).Handle.Should().BeNull();
        buckets.Where(b => b.DataType != SourceDataTypes.StateSpans)
            .Should().OnlyContain(b => b.Handle == SourceHandle.DataSource);
    }

    [Fact]
    public async Task StatsCountEveryTypeTheCountsNameAndFoodWithItsPartOfTheLast24HoursAndItsLatestTime()
    {
        DateTime recent = Now.AddHours(-1), older = Now.AddDays(-3);
        Seed(recent);
        Seed(older);
        SeedFood(recent, older);

        var repository = Repository();
        var counts = await repository.CountsBySourceAsync(Source, CancellationToken.None);
        var stats = await repository.StatsBySourceAsync(Source, Now.AddHours(-24), CancellationToken.None);

        stats.Select(s => (s.DataType, s.Count)).Should().Equal(
            [.. counts.Select(c => (c.Key, c.Value)), (SourceDataTypes.Food, 2L)]);
        counts.Values.Should().OnlyContain(count => count % 2 == 0, "each table holds one recent and one older record");
        stats.Should().OnlyContain(s => s.CountLast24Hours * 2 == s.Count);
        stats.Should().OnlyContain(s => s.Latest != null && (s.Latest.Value - recent).Duration() < TimeSpan.FromMilliseconds(2));
        stats.Where(s => s.Oldest != null).Select(s => s.DataType)
            .Should().Equal(SourceDataTypes.Glucose, SourceDataTypes.StateSpans, SourceDataTypes.Food);
        stats.Where(s => s.Oldest != null)
            .Should().OnlyContain(s => (s.Oldest!.Value - older).Duration() < TimeSpan.FromMilliseconds(2));
    }

    [Fact]
    public async Task StatsListEveryTypeAlsoOfASourceThatHoldsNothing()
    {
        Seed(Now);

        var held = await Repository().StatsBySourceAsync(Source, Now.AddHours(-24), CancellationToken.None);
        var nobody = await Repository().StatsBySourceAsync("nobody", Now.AddHours(-24), CancellationToken.None);

        nobody.Should().Equal(held.Select(s => new SourceTypeStats(s.DataType, 0, 0)));
    }

    private void SeedFood(params DateTime[] consumed)
    {
        using var db = Context();
        foreach (var at in consumed)
            db.ConnectorFoodEntries.Add(new ConnectorFoodEntryEntity
            {
                Id = Guid.CreateVersion7(), TenantId = _tenant, ConnectorSource = Source,
                ExternalEntryId = Guid.NewGuid().ToString(), ConsumedAt = at,
            });
        db.SaveChanges();
    }

    [Theory]
    [MemberData(nameof(Treatments))]
    public async Task EveryTreatmentTableSetsTheTreatmentEdges(Type table)
    {
        Seed(Now.AddHours(-3), tables: table);

        var repository = Repository();

        (await repository.LatestTreatmentTimestampAsync(Source, CancellationToken.None))
            .Should().BeCloseTo(Now.AddHours(-3), TimeSpan.FromMilliseconds(1));
        (await repository.OldestTreatmentTimestampAsync(Source, CancellationToken.None))
            .Should().BeCloseTo(Now.AddHours(-3), TimeSpan.FromMilliseconds(1));
    }

    [Theory]
    [MemberData(nameof(NonTreatments))]
    public async Task NoOtherTableSetsTheTreatmentEdges(Type table)
    {
        Seed(Now.AddHours(-3), tables: table);

        (await Repository().LatestTreatmentTimestampAsync(Source, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task ThePurgeDeletesEveryOwnedTableButGlucoseInTheirOrder()
    {
        Seed(Now);

        var result = await Repository().SoftDeleteAsync(RecordSelector.ForSource(Source), CancellationToken.None);

        result.DeletedCounts.Select(c => (c.Key, c.Value)).Should().Equal(
            (SourceDataTypes.Boluses, 1L),
            (SourceDataTypes.CarbIntake, 1L),
            (SourceDataTypes.BolusCalculations, 1L),
            (SourceDataTypes.DeviceEvents, 1L),
            (SourceDataTypes.BGChecks, 1L),
            (SourceDataTypes.Notes, 1L),
            (SourceDataTypes.DeviceStatus, 4L),
            (SourceDataTypes.TempBasals, 1L),
            (SourceDataTypes.BasalInjections, 1L),
            (SourceDataTypes.StateSpans, 2L),
            (SourceDataTypes.HeartRate, 1L),
            (SourceDataTypes.Steps, 1L),
            (SourceDataTypes.Hydration, 1L),
            (SourceDataTypes.BodyWeight, 1L),
            (SourceDataTypes.DeviceAlarms, 1L),
            (SourceDataTypes.Profiles, 1L));
        _reports.Should().ContainSingle().Which.Should().BeEquivalentTo([
            typeof(Bolus), typeof(CarbIntake), typeof(BolusCalculation), typeof(DeviceEvent), typeof(BGCheck),
            typeof(Note), typeof(ApsSnapshot), typeof(PumpSnapshot), typeof(UploaderSnapshot), typeof(SensorStateReport), typeof(TempBasal),
            typeof(BasalInjection), typeof(StateSpan), typeof(ProfileActivation), typeof(HeartRate), typeof(StepCount), typeof(FluidIntake), typeof(BodyWeight), typeof(SystemEvent), typeof(TherapySettings),
            typeof(BasalSchedule), typeof(CarbRatioSchedule), typeof(SensitivitySchedule),
            typeof(TargetRangeSchedule),
        ]);

        await using var db = Context();
        (await db.SensorGlucose.CountAsync()).Should().Be(1);
        (await db.MeterGlucose.CountAsync()).Should().Be(1);
        (await db.Calibrations.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task TheReleaseCoversEveryOwnedTableGlucoseIncluded()
    {
        Seed(Now, tombstone: true);

        await Repository().AllowReimportAsync(RecordSelector.ForSource(Source), CancellationToken.None);

        _reports.Should().ContainSingle().Which.Should().BeEquivalentTo([
            typeof(SensorGlucose), typeof(MeterGlucose), typeof(Calibration),
            typeof(Bolus), typeof(CarbIntake), typeof(BolusCalculation), typeof(DeviceEvent), typeof(BGCheck),
            typeof(Note), typeof(ApsSnapshot), typeof(PumpSnapshot), typeof(UploaderSnapshot), typeof(SensorStateReport), typeof(TempBasal),
            typeof(BasalInjection), typeof(StateSpan), typeof(ProfileActivation), typeof(HeartRate), typeof(StepCount), typeof(FluidIntake), typeof(BodyWeight), typeof(SystemEvent), typeof(TherapySettings),
            typeof(BasalSchedule), typeof(CarbRatioSchedule), typeof(SensitivitySchedule),
            typeof(TargetRangeSchedule),
        ]);
    }

    private static TestAuditActor User() => new() { SubjectName = "tester" };
}
