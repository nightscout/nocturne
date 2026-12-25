using Nocturne.API.Tests.TestDoubles;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Demo;
using Nocturne.API.Services.Profiles;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.GoogleHealth.Configurations;
using Nocturne.Connectors.GoogleHealth.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// A source that writes only heart rate, steps, body weight or sleep is still a source: discovery
/// lists it and the connector summary counts what a purge would delete.
/// </summary>
[Trait("Category", "Unit")]
public class DataSourceServiceHealthRecordsTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly SqliteTestDatabase _db;

    public DataSourceServiceHealthRecordsTests()
    {
        _ = typeof(GlookoConnectorConfiguration);
        _ = typeof(GoogleHealthConnectorConfiguration);

        _db = TestDbContextFactory.CreateSqlite();
        using var db = NewContext();
        db.Tenants.Add(new TenantEntity { Id = TenantId, Slug = "test" });
        db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private static string GoogleHealthDataSourceId =>
        ConnectorMetadataService.GetByConnectorId(GoogleHealthConnectorService.ConnectorName)!.DataSourceId;

    private static string GlookoDataSourceId => ConnectorMetadataService.GetByConnectorId("Glooko")!.DataSourceId;

    private NocturneDbContext NewContext() => _db.CreateContext(TenantId);

    private DataSourceService CreateService(NocturneDbContext context, params IConnectorDataPurge[] dataPurges) =>
        CreateService(
            context,
            new SourceOwnedDataRepository(context.AsFactory(), new TestAuditActor(), Mock.Of<IStatusOverrideKeeper>()),
            dataPurges);

    private DataSourceService CreateService(
        NocturneDbContext context, ISourceOwnedDataReader reader, params IConnectorDataPurge[] dataPurges) => new(
        reader,
        new SourceOwnedDataRepository(context.AsFactory(), new TestAuditActor(), Mock.Of<IStatusOverrideKeeper>()),
        new DemoDataPurgeRepository(context.AsFactory(), TimeProvider.System, Mock.Of<IServiceScopeFactory>(), Mock.Of<IStatusOverrideKeeper>()),
        PurgingTreatments.Service,
        new ConnectorConfigurationRepository(context.AsFactory(), time: TimeProvider.System),
        Mock.Of<ISensorGlucoseRepository>(),
        Mock.Of<IMeterGlucoseRepository>(),
        Mock.Of<ICalibrationRepository>(),
        Mock.Of<IRemoteControlRegistrationPurge>(),
        new TestAuditActor(),
        Mock.Of<IConnectorConfigurationService>(),
        Nocturne.API.Tests.Infrastructure.ProfileActivationTestDeps.Writer(context),
        [],
        dataPurges,
        TimeProvider.System,
        NullLogger<DataSourceService>.Instance);

    private void SeedHeartRate(string dataSource, DateTime at)
    {
        using var db = NewContext();
        db.HeartRates.Add(new HeartRateEntity
        {
            Id = Guid.NewGuid(),
            TenantId = TenantId,
            Timestamp = at,
            Bpm = 60,
            DataSource = dataSource,
            SyncIdentifier = Guid.NewGuid().ToString(),
        });
        db.SaveChanges();
    }

    private void SeedSteps(string dataSource, DateTime at)
    {
        using var db = NewContext();
        db.StepCounts.Add(new StepCountEntity
        {
            Id = Guid.NewGuid(),
            TenantId = TenantId,
            Timestamp = at,
            Metric = 42,
            DataSource = dataSource,
            SyncIdentifier = Guid.NewGuid().ToString(),
        });
        db.SaveChanges();
    }

    private void SeedWeight(string dataSource, DateTime at)
    {
        using var db = NewContext();
        db.BodyWeights.Add(new BodyWeightEntity
        {
            Id = Guid.NewGuid(),
            TenantId = TenantId,
            Mills = new DateTimeOffset(at).ToUnixTimeMilliseconds(),
            WeightKg = 70,
            DataSource = dataSource,
            SyncIdentifier = Guid.NewGuid().ToString(),
        });
        db.SaveChanges();
    }

    private static readonly (string Type, Action<DataSourceServiceHealthRecordsTests, string, DateTime> Seed)[] Health =
    [
        ("HeartRate", (t, source, at) => t.SeedHeartRate(source, at)),
        ("Steps", (t, source, at) => t.SeedSteps(source, at)),
        ("BodyWeight", (t, source, at) => t.SeedWeight(source, at)),
    ];

    public static TheoryData<string> HealthTypes() => new(Health.Select(h => h.Type));

    private Action<DataSourceServiceHealthRecordsTests, string, DateTime> SeedFor(string type) =>
        Health.Single(h => h.Type == type).Seed;

    private static Mock<IConnectorDataPurge> GoogleHealthSleep(DateTime start)
    {
        var purge = new Mock<IConnectorDataPurge>();
        purge.SetupGet(p => p.ConnectorName).Returns(GoogleHealthConnectorService.ConnectorName);
        purge.Setup(p => p.DescribeAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ConnectorRecordStats("Sleep", 3, 1, start, start.AddDays(-2))]);
        return purge;
    }

    [Theory]
    [MemberData(nameof(HealthTypes))]
    public async Task Discovery_ListsASourceWhoseOnlyDataIsAHealthReading(string type)
    {
        var at = DateTime.UtcNow.AddHours(-2);
        SeedFor(type)(this, GoogleHealthDataSourceId, at);
        SeedFor(type)(this, GoogleHealthDataSourceId, at.AddHours(-30));

        await using var ctx = NewContext();
        var sources = await CreateService(ctx).GetActiveDataSourcesAsync();

        var source = sources.Should().ContainSingle(s => s.DeviceId == GoogleHealthDataSourceId).Subject;
        source.TotalEntries.Should().Be(2);
        source.EntriesLast24Hours.Should().Be(1);
        source.LastSeen.Should().BeCloseTo(new DateTimeOffset(at, TimeSpan.Zero), TimeSpan.FromSeconds(1));
        source.FirstSeen.Should().BeCloseTo(new DateTimeOffset(at.AddHours(-30), TimeSpan.Zero), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Discovery_LeavesOutAHealthReadingOlderThanItsWindow()
    {
        SeedHeartRate(GoogleHealthDataSourceId, DateTime.UtcNow.AddDays(-(DataSourceService.DiscoveryWindowDays + 1)));

        await using var ctx = NewContext();
        var sources = await CreateService(ctx).GetActiveDataSourcesAsync();

        sources.Should().NotContain(s => s.DeviceId == GoogleHealthDataSourceId);
    }

    [Fact]
    public async Task Discovery_ListsASourceWhoseOnlyDataIsSleepItsConnectorOwns()
    {
        var latest = DateTime.UtcNow.AddHours(-3);

        await using var ctx = NewContext();
        var sleep = GoogleHealthSleep(latest);
        var sources = await CreateService(ctx, sleep.Object).GetActiveDataSourcesAsync();

        var source = sources.Should().ContainSingle(s => s.DeviceId == GoogleHealthDataSourceId).Subject;
        source.TotalEntries.Should().Be(3);
        source.EntriesLast24Hours.Should().Be(1);
        source.LastSeen.Should().BeCloseTo(new DateTimeOffset(latest, TimeSpan.Zero), TimeSpan.FromSeconds(1));
        var expectedSince = DateTime.UtcNow.AddDays(-DataSourceService.DiscoveryWindowDays);
        sleep.Verify(
            p => p.DescribeAsync(
                It.Is<DateTime?>(since => since.HasValue && (since.Value - expectedSince).Duration() < TimeSpan.FromMinutes(1)),
                It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Discovery_MergesSleepIntoTheSourceThatAlsoHasHealthReadings()
    {
        SeedHeartRate(GoogleHealthDataSourceId, DateTime.UtcNow.AddHours(-5));

        await using var ctx = NewContext();
        var sources = await CreateService(ctx, GoogleHealthSleep(DateTime.UtcNow.AddHours(-3)).Object)
            .GetActiveDataSourcesAsync();

        sources.Should().ContainSingle(s => s.DeviceId == GoogleHealthDataSourceId).Which.TotalEntries.Should().Be(4);
    }

    [Fact]
    public async Task Summary_CountsAGlookoSourcesHeartRateStepsAndWeightAndNoOthers()
    {
        var at = DateTime.UtcNow.AddDays(-90);
        SeedHeartRate(GlookoDataSourceId, at);
        SeedHeartRate(GlookoDataSourceId, at);
        SeedSteps(GlookoDataSourceId, at);
        SeedWeight(GlookoDataSourceId, at);
        SeedHeartRate("manual", at);

        await using var ctx = NewContext();
        var summary = await CreateService(ctx).GetConnectorDataSummaryAsync("Glooko");

        summary.RecordCounts.Should().BeEquivalentTo(new Dictionary<string, long>
        {
            ["HeartRate"] = 2,
            ["Steps"] = 1,
            ["BodyWeight"] = 1,
        });
    }

    [Fact]
    public async Task Summary_AddsTheSleepItsConnectorOwnsAcrossAllTime()
    {
        SeedHeartRate(GoogleHealthDataSourceId, DateTime.UtcNow.AddDays(-90));
        var sleep = GoogleHealthSleep(DateTime.UtcNow);

        await using var ctx = NewContext();
        var summary = await CreateService(ctx, sleep.Object)
            .GetConnectorDataSummaryAsync(GoogleHealthConnectorService.ConnectorName);

        summary.RecordCounts.Should().BeEquivalentTo(new Dictionary<string, long> { ["HeartRate"] = 1, ["Sleep"] = 3 });
        sleep.Verify(
            p => p.DescribeAsync(null, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Summary_CountsTheTempBasalsAPurgeDeletes()
    {
        await using (var db = NewContext())
        {
            db.TempBasals.Add(new Nocturne.Infrastructure.Data.Entities.V4.TempBasalEntity
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                Timestamp = DateTime.UtcNow,
                Rate = 1.2,
                Origin = "Pump",
                DataSource = GlookoDataSourceId,
            });
            await db.SaveChangesAsync();
        }

        await using var ctx = NewContext();
        var summary = await CreateService(ctx).GetConnectorDataSummaryAsync("Glooko");

        summary.RecordCounts.Should().BeEquivalentTo(new Dictionary<string, long> { ["TempBasals"] = 1 });
    }

    private void SeedFood(string dataSource, params DateTime[] consumed)
    {
        using var db = NewContext();
        foreach (var at in consumed)
            db.ConnectorFoodEntries.Add(new ConnectorFoodEntryEntity
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                ConnectorSource = dataSource,
                ExternalEntryId = Guid.NewGuid().ToString(),
                ConsumedAt = at,
            });
        db.SaveChanges();
    }

    [Fact]
    public async Task Stats_CountAConnectorThatStoresOnlyFoodEntries()
    {
        var latest = DateTime.UtcNow.AddHours(-2);
        SeedFood(DataSources.MyFitnessPalConnector, latest, latest.AddDays(-3));

        await using var ctx = NewContext();
        var stats = await CreateService(ctx).GetDataSourceStatsAsync(DataSources.MyFitnessPalConnector);

        stats.TypeBreakdown.Should().BeEquivalentTo(new Dictionary<string, long> { ["Food"] = 2 });
        stats.TypeBreakdownLast24Hours.Should().BeEquivalentTo(new Dictionary<string, int> { ["Food"] = 1 });
        (stats.TotalItems, stats.ItemsLast24Hours).Should().Be((2, 1));
        stats.LastItemTime.Should().BeCloseTo(latest, TimeSpan.FromMilliseconds(1));
        stats.HasGlucoseOrTreatment.Should().BeFalse();
    }

    [Fact]
    public async Task Stats_LeaveAMealPlannedForLaterOutOfTheLast24HoursAndTheLatestTime()
    {
        var eaten = DateTime.UtcNow.AddHours(-2);
        SeedFood(DataSources.MyFitnessPalConnector, eaten, DateTime.UtcNow.AddHours(5));

        await using var ctx = NewContext();
        var stats = await CreateService(ctx).GetDataSourceStatsAsync(DataSources.MyFitnessPalConnector);

        (stats.TotalItems, stats.ItemsLast24Hours).Should().Be((2, 1));
        stats.LastItemTime.Should().BeCloseTo(eaten, TimeSpan.FromMilliseconds(1));
    }

    [Theory]
    [MemberData(nameof(HealthTypes))]
    public async Task Stats_CountAConnectorThatStoresOnlyOneHealthReading(string type)
    {
        var latest = DateTime.UtcNow.AddHours(-2);
        SeedFor(type)(this, GlookoDataSourceId, latest);
        SeedFor(type)(this, GlookoDataSourceId, latest.AddDays(-3));

        await using var ctx = NewContext();
        var stats = await CreateService(ctx).GetDataSourceStatsAsync(GlookoDataSourceId);

        stats.TypeBreakdown.Should().BeEquivalentTo(new Dictionary<string, long> { [type] = 2 });
        stats.TypeBreakdownLast24Hours.Should().BeEquivalentTo(new Dictionary<string, int> { [type] = 1 });
        stats.LastItemTime.Should().BeCloseTo(latest, TimeSpan.FromMilliseconds(1));
        stats.HasGlucoseOrTreatment.Should().BeFalse();
    }

    [Fact]
    public async Task Stats_CountTheSleepOfAConnectorWithNoRowOfItsOwnSource()
    {
        var latest = DateTime.UtcNow.AddHours(-3);
        await using var ctx = NewContext();
        var reader = new Mock<ISourceOwnedDataReader>();
        reader.Setup(r => r.SourcesWithStatsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>());

        var all = await CreateService(ctx, reader.Object, GoogleHealthSleep(latest).Object)
            .GetDataSourceStatsAsync([GoogleHealthDataSourceId, GlookoDataSourceId]);

        var stats = all[GoogleHealthDataSourceId];
        stats.TypeBreakdown.Should().BeEquivalentTo(new Dictionary<string, long> { ["Sleep"] = 3 });
        stats.TypeBreakdownLast24Hours.Should().BeEquivalentTo(new Dictionary<string, int> { ["Sleep"] = 1 });
        stats.LastItemTime.Should().Be(latest);
        all[GlookoDataSourceId].TotalItems.Should().Be(0);
    }

    [Fact]
    public async Task Stats_CountTheFoodOfAConnectorThatDescribesItTooOnlyOnce()
    {
        var at = DateTime.UtcNow.AddHours(-2);
        SeedFood(GoogleHealthDataSourceId, at, at.AddDays(-3));
        var purge = GoogleHealthSleep(at.AddHours(1));
        purge.Setup(p => p.DescribeAsync(null, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ConnectorRecordStats("Sleep", 3, 1, at.AddHours(1), at.AddDays(-2)),
                new ConnectorRecordStats("Food", 2, 1, at, at.AddDays(-3)),
            ]);

        await using var ctx = NewContext();
        var stats = await CreateService(ctx, purge.Object).GetDataSourceStatsAsync(GoogleHealthDataSourceId);

        stats.TypeBreakdown.Should().BeEquivalentTo(new Dictionary<string, long> { ["Food"] = 2, ["Sleep"] = 3 });
        stats.ItemsLast24Hours.Should().Be(2);
        stats.LastItemTime.Should().Be(at.AddHours(1));
    }

    /// <summary><c>SourcesSinceTests</c> covers what the reader finds on PostgreSQL.</summary>
    [Fact]
    public async Task AConnectorHasARecentRecord_WhenATableOrItsOwnReaderHoldsOne()
    {
        var since = DateTime.UtcNow.AddHours(-24);
        var reader = new Mock<ISourceOwnedDataReader>();
        reader.Setup(r => r.SourcesSinceAsync(since, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string> { GlookoDataSourceId, "openaps://rig" });

        await using var ctx = NewContext();
        var withSleep = await CreateService(ctx, reader.Object, GoogleHealthSleep(since.AddHours(16)).Object)
            .ConnectorsWithRecordsSinceAsync(since);
        var withoutSleep = await CreateService(ctx, reader.Object).ConnectorsWithRecordsSinceAsync(since);

        withSleep.Should().BeEquivalentTo([GlookoDataSourceId, GoogleHealthDataSourceId]);
        withoutSleep.Should().BeEquivalentTo([GlookoDataSourceId]);
    }
}
