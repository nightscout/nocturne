using Nocturne.API.Services;
using Nocturne.API.Tests.TestDoubles;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Demo;
using Nocturne.API.Services.Profiles;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Services;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// Covers <see cref="DataSourceService.GetActiveDataSourcesAsync"/>: which tables a discovered
/// entry's totals span, what an entry surfaced only from APS snapshots classifies as, and the
/// exclusivity of the non-glucose merge — a bucket of counts belongs to exactly one entry, or the
/// list a consumer sums over reports the same rows twice.
/// </summary>
[Trait("Category", "Unit")]
public class DataSourceServiceDiscoveryTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private const string Connector = "nightscout-connector";
    private const string RigA = "openaps://rig-a";
    private const string RigB = "openaps://rig-b";

    private readonly SqliteTestDatabase _db;

    private readonly Mock<ISensorGlucoseRepository> _sensorGlucose = new();
    private readonly Mock<IMeterGlucoseRepository> _meterGlucose = new();
    private readonly Mock<ICalibrationRepository> _calibrations = new();
    private readonly Mock<IConnectorConfigurationService> _connectorConfig = new();

    public DataSourceServiceDiscoveryTests()
    {
        _ = typeof(GlookoConnectorConfiguration);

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

    private NocturneDbContext NewContext() => _db.CreateContext(TenantId);

    private DataSourceService CreateService(NocturneDbContext context) => new(
        new SourceOwnedDataRepository(context.AsFactory(), new AuditContext(), Mock.Of<IStatusOverrideKeeper>()),
        new SourceOwnedDataRepository(context.AsFactory(), new AuditContext(), Mock.Of<IStatusOverrideKeeper>()),
        new DemoDataPurgeRepository(context.AsFactory(), TimeProvider.System, Mock.Of<IServiceScopeFactory>(), Mock.Of<IStatusOverrideKeeper>()),
        PurgingTreatments.Service,
        new ConnectorConfigurationRepository(context.AsFactory(), time: TimeProvider.System),
        _sensorGlucose.Object,
        _meterGlucose.Object,
        _calibrations.Object,
        Mock.Of<ITherapySettingsRepository>(),
        Mock.Of<IRemoteControlRegistrationPurge>(),
        new AuditContext(),
        _connectorConfig.Object,
        Nocturne.API.Tests.Infrastructure.ProfileActivationTestDeps.Writer(context),
        [],
        [],
        new TenantRunGuard(),
        SettableTenantAccessor.Resolved(),
        TimeProvider.System,
        NullLogger<DataSourceService>.Instance);

    private async Task<List<DataSourceInfo>> DiscoverAsync()
    {
        await using var ctx = NewContext();
        return await CreateService(ctx).GetActiveDataSourcesAsync();
    }

    private void Seed(Action<NocturneDbContext> seed)
    {
        using var db = NewContext();
        seed(db);
        db.SaveChanges();
    }

    private void SeedSnapshot(string? dataSource, string? device, DateTime timestamp, string aidAlgorithm = "Loop") =>
        Seed(db => db.ApsSnapshots.Add(new ApsSnapshotEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId,
            DataSource = dataSource, Device = device, Timestamp = timestamp, AidAlgorithm = aidAlgorithm,
        }));

    private void SeedSensorGlucose(string? dataSource, string? device, DateTime timestamp) =>
        Seed(db => db.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId,
            DataSource = dataSource, Device = device, Timestamp = timestamp, Mgdl = 120,
        }));

    private void SeedStateSpan(string source, DateTime startTimestamp) =>
        Seed(db => db.StateSpans.Add(new StateSpanEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId, Source = source,
            Category = "PumpMode", State = "Automatic", StartTimestamp = startTimestamp,
        }));

    private void SeedBolus(string? dataSource, string? device, DateTime timestamp) =>
        Seed(db => db.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId,
            DataSource = dataSource, Device = device, Timestamp = timestamp, Insulin = 1.5,
        }));

    private Guid SeedToken(string? label, string grantType = OAuthGrantTypes.Direct)
    {
        var id = Guid.CreateVersion7();
        Seed(db =>
        {
            var subject = new SubjectEntity { Id = Guid.CreateVersion7(), Name = "Person" };
            db.Subjects.Add(subject);
            db.OAuthGrants.Add(new OAuthGrantEntity
            {
                Id = id, TenantId = TenantId, SubjectId = subject.Id, GrantType = grantType,
                Label = label, Scopes = [Scope.GlucoseReadWrite], TokenHash = id.ToString("N"),
            });
        });
        return id;
    }

    private void SeedSent(string device, Guid? token, DateTime timestamp, string? dataSource = null) =>
        Seed(db => db.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId, WriterGrantId = token,
            DataSource = dataSource, Device = device, Timestamp = timestamp, Mgdl = 120,
        }));

    [Theory]
    [InlineData("DXCM1A", "Zukka", "zukka")]
    [InlineData("ABBOTT3MH000AAAAA", "xDrip4iOS", "xdrip4ios")]
    [InlineData("E07A-000AAAAAAAA", "Juggluco", "juggluco")]
    [InlineData("DXCM1A", "spike", "spike")]
    [InlineData("DEXCOM4W", "Zukka", "zukka")]
    [InlineData("Libre 2/2+ Gen 2", "xDrip4iOS", "xdrip4ios")]
    public async Task Discovery_NamesATransmitterByTheAppItsTokenIsFor(string device, string label, string sourceType)
    {
        SeedSent(device, SeedToken(label), DateTime.UtcNow);

        var source = (await DiscoverAsync()).Should().ContainSingle().Which;

        source.SourceType.Should().Be(sourceType);
        source.Icon.Should().Be(sourceType);
        source.Name.Should().BeEquivalentTo(label);
        source.Description.Should().Be(device);
        source.DeviceId.Should().Be(device);
    }

    [Theory]
    [InlineData("Sam's phone")]
    [InlineData("My Zukka")]
    [InlineData(null)]
    public async Task Discovery_TakesNoAppFromAnotherLabel(string? label)
    {
        SeedSent("DXCM1A", SeedToken(label), DateTime.UtcNow);

        (await DiscoverAsync()).Should().ContainSingle().Which.SourceType.Should().Be("unknown");
    }

    [Fact]
    public async Task Discovery_NamesATransmitterByTheLastTokenThatSentIt()
    {
        SeedSent("DXCM1A", SeedToken("Zukka"), DateTime.UtcNow.AddHours(-2));
        SeedSent("DXCM1A", SeedToken("Spike"), DateTime.UtcNow);
        SeedSent("DXCM1A", null, DateTime.UtcNow.AddMinutes(1));

        (await DiscoverAsync()).Should().ContainSingle().Which.SourceType.Should().Be("spike");
    }

    [Fact]
    public async Task Discovery_KeepsTheNameThatADeviceOrItsDataSourceGives()
    {
        var token = SeedToken("Zukka");
        SeedSent("xDrip-DexcomG5", token, DateTime.UtcNow);
        SeedSent("DXCM1A", token, DateTime.UtcNow, Connector);
        SeedSent("DEXCOM4W", token, DateTime.UtcNow, Connector);

        var types = (await DiscoverAsync()).Select(s => s.SourceType);

        types.Should().NotContain("zukka").And.Contain("xdrip");
    }

    [Fact]
    public async Task Discovery_ReportsTheWindowItsCountsCover()
    {
        SeedSensorGlucose(null, RigA, DateTime.UtcNow);
        SeedSnapshot(null, RigB, DateTime.UtcNow);
        SeedStateSpan("pump-only", DateTime.UtcNow);

        var sources = await DiscoverAsync();

        sources.Should().HaveCount(3);
        sources.Should().OnlyContain(s => s.TotalEntriesWindowDays == DataSourceService.DiscoveryWindowDays);
    }

    [Fact]
    public async Task Discovery_CountsNothingOlderThanTheWindowItReports()
    {
        var edge = DateTime.UtcNow.AddDays(-DataSourceService.DiscoveryWindowDays);
        SeedSensorGlucose(null, RigA, edge.AddHours(-1));
        SeedSensorGlucose(null, RigB, edge.AddHours(1));

        var sources = await DiscoverAsync();

        sources.Should().ContainSingle().Which.DeviceId.Should().Be(RigB);
    }

    [Fact]
    public async Task Discovery_CountsASnapshotOnlySource()
    {
        // A rig that only ever uploaded device status: no glucose row, no treatment row.
        SeedSnapshot(null, RigA, DateTime.UtcNow);

        var sources = await DiscoverAsync();

        sources.Should().ContainSingle(s => s.DeviceId == RigA)
            .Which.TotalEntries.Should().Be(1);
    }

    [Fact]
    public async Task Discovery_CountsATempBasalOnlySource()
    {
        Seed(db => db.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId,
            DataSource = RigA, Timestamp = DateTime.UtcNow, Rate = 0.5, Origin = "pump",
        }));

        var sources = await DiscoverAsync();

        sources.Should().ContainSingle(s => s.DeviceId == RigA)
            .Which.TotalEntries.Should().Be(1);
    }

    [Fact]
    public async Task Discovery_CountsABolusCalculationOnlySource()
    {
        Seed(db => db.BolusCalculations.Add(new BolusCalculationEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId,
            DataSource = RigA, Timestamp = DateTime.UtcNow,
        }));

        var sources = await DiscoverAsync();

        sources.Should().ContainSingle(s => s.DeviceId == RigA)
            .Which.TotalEntries.Should().Be(1);
    }

    [Fact]
    public async Task Discovery_ClassifiesASnapshotOnlyEntryFromItsDataSource()
    {
        // A device string no uploader heuristic recognises: the row's DataSource is the only handle
        // that can classify it, and device-status discovery projected none.
        SeedSnapshot(DataSources.DemoService, "pump-42", DateTime.UtcNow);

        var sources = await DiscoverAsync();

        var info = sources.Should().ContainSingle(s => s.DeviceId == "pump-42").Subject;
        info.Category.Should().Be("demo");
        info.SourceType.Should().Be("demo");
    }

    [Theory]
    [InlineData("OpenAps", "AndroidAps", "AndroidAPS", "aaps")]
    [InlineData("AndroidAps", "OpenAps", "OpenAPS", "openaps")]
    public async Task Discovery_NamesASnapshotOnlyRigByItsNewestSnapshotsAlgorithm(
        string older, string newer, string name, string sourceType)
    {
        SeedSnapshot(null, RigA, DateTime.UtcNow.AddMinutes(-10), older);
        SeedSnapshot(null, RigA, DateTime.UtcNow, newer);

        var info = (await DiscoverAsync()).Should().ContainSingle(d => d.DeviceId == RigA).Subject;

        info.Name.Should().Be(name);
        info.SourceType.Should().Be(sourceType);
        info.Category.Should().Be("aid-system");
    }

    [Theory]
    [InlineData("rockit-phone")]
    [InlineData("rockit-watch")]
    public async Task Discovery_NamesARockitDeviceAsRockit(string device)
    {
        SeedSnapshot(DataSources.Rockit, device, DateTime.UtcNow, "Rockit");

        var info = (await DiscoverAsync()).Should().ContainSingle(d => d.DeviceId == device).Subject;

        info.Name.Should().Be("Rockit");
        info.SourceType.Should().Be("rockit");
        info.Category.Should().Be("aid-system");
        info.Icon.Should().Be("device");
    }

    [Fact]
    public async Task Discovery_NamesTheHandleTheEntryWasFoundUnder()
    {
        // RigA is discovered from the glucose rows' Device field; the connector entry exists only
        // because a treatment bucket carries its DataSource.
        SeedSensorGlucose(null, RigA, DateTime.UtcNow);
        SeedBolus(Connector, null, DateTime.UtcNow);
        SeedBolus(null, RigB, DateTime.UtcNow);

        var sources = await DiscoverAsync();

        sources.Should().ContainSingle(s => s.DeviceId == RigA)
            .Which.DeviceIdHandle.Should().Be(SourceHandle.Device);
        sources.Should().ContainSingle(s => s.DeviceId == Connector)
            .Which.DeviceIdHandle.Should().Be(SourceHandle.DataSource);
        sources.Should().ContainSingle(s => s.DeviceId == RigB)
            .Which.DeviceIdHandle.Should().Be(SourceHandle.Device);
    }

    [Fact]
    public async Task Discovery_DoesNotLetAStateSpanPromoteABucketsHandle()
    {
        // DeviceStatusDecomposer populates StateSpan.Source from the reported device string, so a
        // span alongside a device-attributed treatment says nothing about which handle the key is.
        Seed(db => db.DeviceEvents.Add(new DeviceEventEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId,
            Device = RigA, Timestamp = DateTime.UtcNow, EventType = "SiteChange",
        }));
        SeedStateSpan(RigA, DateTime.UtcNow);

        var sources = await DiscoverAsync();

        sources.Should().ContainSingle(s => s.DeviceId == RigA)
            .Which.DeviceIdHandle.Should().Be(SourceHandle.Device);
    }

    [Fact]
    public async Task Discovery_LetsARealDataSourceColumnOutrankEarlierDeviceEvidence()
    {
        // MeterGlucose merges before Boluses, so Device evidence arrives first; the bucket's
        // handle must still resolve to the DataSource a later table proves.
        Seed(db => db.MeterGlucose.Add(new MeterGlucoseEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId,
            Device = RigA, Timestamp = DateTime.UtcNow, Mgdl = 100,
        }));
        Seed(db => db.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId,
            DataSource = RigA, Timestamp = DateTime.UtcNow, Insulin = 1.0,
        }));

        var sources = await DiscoverAsync();

        sources.Should().ContainSingle(s => s.DeviceId == RigA)
            .Which.DeviceIdHandle.Should().Be(SourceHandle.DataSource);
    }

    [Fact]
    public async Task Discovery_CountsTheSpansOfALongDeviceNameUnderThatDevice()
    {
        var device = RigA.PadRight(80, 'x');
        SeedSnapshot(null, device, DateTime.UtcNow);
        SeedStateSpan(device[..50], DateTime.UtcNow);

        var sources = await DiscoverAsync();

        sources.Should().ContainSingle().Which.DeviceId.Should().Be(device);
    }

    [Fact]
    public async Task Discovery_CountsTheSpansOfALongDataSourceUnderIt()
    {
        var source = RigA.PadRight(80, 'x');
        SeedBolus(source, null, DateTime.UtcNow);
        SeedStateSpan(source[..50], DateTime.UtcNow);

        var sources = await DiscoverAsync();

        sources.Should().ContainSingle().Which.DeviceId.Should().Be(source);
    }

    [Fact]
    public async Task Discovery_LeavesSpansToTheDeviceTheyNameWhole()
    {
        var device = RigA.PadRight(80, 'x');
        SeedSnapshot(null, device, DateTime.UtcNow);
        SeedSnapshot(null, device[..50], DateTime.UtcNow);
        SeedBolus(null, device, DateTime.UtcNow);
        SeedStateSpan(device[..50], DateTime.UtcNow);
        SeedStateSpan(device[..50], DateTime.UtcNow.AddMinutes(-5));

        var sources = await DiscoverAsync();

        // Each snapshot is a bucket row of its own device.
        sources.Should().HaveCount(2);
        sources.Single(s => s.DeviceId == device[..50]).TotalEntries.Should().Be(3);
        sources.Single(s => s.DeviceId == device).TotalEntries.Should().Be(2);
    }

    [Fact]
    public async Task Discovery_CallsAStateSpanOnlySourcesHandleUnknown()
    {
        // Nothing but a span: its Source may be either handle and no other table can break the tie.
        SeedStateSpan(RigA, DateTime.UtcNow);

        var sources = await DiscoverAsync();

        var info = sources.Should().ContainSingle(s => s.DeviceId == RigA).Subject;
        info.DeviceIdHandle.Should().Be(SourceHandle.Unknown);
        info.TotalEntries.Should().Be(1);
    }

    [Fact]
    public async Task Discovery_AttributesASharedBucketToTheSameSiblingEveryTime()
    {
        // Two rigs importing under one connector contend for its single bucket; the winner must not
        // depend on the order the grouping returned.
        SeedSensorGlucose(Connector, RigA, DateTime.UtcNow);
        SeedSensorGlucose(Connector, RigB, DateTime.UtcNow);
        SeedBolus(Connector, null, DateTime.UtcNow);

        var first = await DiscoverAsync();
        var again = await DiscoverAsync();

        first.Should().ContainSingle(s => s.DeviceId == RigA).Which.TotalEntries.Should().Be(2);
        again.Select(s => (s.DeviceId, s.TotalEntries))
            .Should().BeEquivalentTo(first.Select(s => (s.DeviceId, s.TotalEntries)));
    }

    [Fact]
    public async Task Discovery_DoesNotGiveASharedBucketToADeviceThatWentQuiet()
    {
        // RigA sorts first but stopped writing a week ago, a retired sensor still inside the window;
        // RigB is live. The connector's treatment bucket belongs on the live card.
        SeedSensorGlucose(Connector, RigA, DateTime.UtcNow.AddDays(-7));
        SeedSensorGlucose(Connector, RigB, DateTime.UtcNow);
        SeedBolus(Connector, null, DateTime.UtcNow);

        var sources = await DiscoverAsync();

        sources.Should().ContainSingle(s => s.DeviceId == RigA).Which.TotalEntries.Should().Be(1);
        sources.Should().ContainSingle(s => s.DeviceId == RigB).Which.TotalEntries.Should().Be(2);
        sources.Should().ContainSingle(s => s.DeviceId == RigB).Which.EntriesLast24Hours.Should().Be(2);
    }

    [Fact]
    public async Task Discovery_CountsASharedBucketOnceAcrossTheList()
    {
        // Two rigs whose rows were imported by the same connector: both entries resolve their merge
        // key to the connector's single non-glucose bucket.
        SeedSensorGlucose(Connector, RigA, DateTime.UtcNow);
        SeedSensorGlucose(Connector, RigB, DateTime.UtcNow);
        SeedBolus(Connector, null, DateTime.UtcNow);
        SeedBolus(Connector, null, DateTime.UtcNow);

        var sources = await DiscoverAsync();

        sources.Sum(s => s.TotalEntries).Should().Be(4);
        sources.Sum(s => s.EntriesLast24Hours).Should().Be(4);
    }

    [Fact]
    public async Task Discovery_GivesABucketToTheEntryItsOwnKeyNames()
    {
        // The bucket key "openaps://rig-a" is one entry's own merge key and another entry's Device
        // field. It belongs to the former — the entry the leftover-surfacing loop would build for it.
        SeedSensorGlucose(Connector, RigA, DateTime.UtcNow);
        SeedSensorGlucose(RigA, RigB, DateTime.UtcNow);
        SeedBolus(RigA, null, DateTime.UtcNow);

        var sources = await DiscoverAsync();

        sources.Sum(s => s.TotalEntries).Should().Be(3);
        sources.Should().ContainSingle(s => s.DeviceId == RigA).Which.TotalEntries.Should().Be(1);
        sources.Should().ContainSingle(s => s.DeviceId == RigB).Which.TotalEntries.Should().Be(2);
    }

    [Fact]
    public async Task Discovery_CountsABucketOnceWhenADeviceStatusEntryRepeatsIt()
    {
        // The connector's bucket is claimed by the rig entry it imported for; the device-status
        // entry the connector's own snapshot creates must not add the same bucket again.
        SeedSensorGlucose(Connector, RigA, DateTime.UtcNow);
        SeedBolus(Connector, null, DateTime.UtcNow);
        SeedSnapshot(null, Connector, DateTime.UtcNow);

        var sources = await DiscoverAsync();

        sources.Sum(s => s.TotalEntries).Should().Be(3);
    }

    [Fact]
    public async Task Discovery_ResolvesADeviceStatusOnlyEntrysConnectorFromItsDataSource()
    {
        // Glooko's 180-minute active window is what separates its thresholds from the 15/60 default
        // a lookup by the unrecognised device string falls back to.
        SeedSnapshot(DataSources.GlookoConnector, "pump-42", DateTime.UtcNow.AddMinutes(-90));

        var sources = await DiscoverAsync();

        var info = sources.Should().ContainSingle(s => s.DeviceId == "pump-42").Subject;
        info.ConnectorId.Should().Be("glooko");
        info.Status.Should().Be("active");
    }
}
