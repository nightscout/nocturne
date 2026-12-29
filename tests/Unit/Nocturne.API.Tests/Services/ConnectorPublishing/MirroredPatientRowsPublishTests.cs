using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// Two tenants of one server mirror the same instance, on PostgreSQL under the runtime role and Row Level Security,
/// where neither sees the other's rows and a device's and an insulin's key is still shared; and what the publish of
/// the devices does beside storing them.
/// </summary>
[Trait("Category", "Integration")]
public sealed class MirroredPatientRowsPublishTests(MirroredPatientRowsPublishTests.Database database)
    : IClassFixture<MirroredPatientRowsPublishTests.Database>
{
    public sealed class Database() : MigratedDatabase("mirrored_patient_rows");

    private static readonly DateTimeOffset Now = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly Mock<IDeviceService> _deviceService = new();
    private readonly Mock<IDeviceReattributionService> _reattribution = new();
    private readonly Mock<ISensorSessionInferenceRunner> _inference = new();
    private readonly Mock<IPrimaryCgm> _primaryCgm = new();

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"mirror-{tenant:N}", "mirrored-patient-rows-test");
        return tenant;
    }

    private PatientDeviceRepository Devices(Guid tenant) =>
        new(new SuppliedContextFactory(() => Context(tenant)), NullLogger<PatientDeviceRepository>.Instance, TimeProvider.System);

    private DevicePublisher Publisher(Guid tenant)
    {
        var accessor = new SettableTenantAccessor(new Core.Contracts.Multitenancy.TenantContext(tenant, "m", "M", true, IsDemo: false));
        return new DevicePublisher(
            Mock.Of<IDeviceStatusService>(), Mock.Of<IDeviceEventRepository>(), Mock.Of<IPatientDeviceStamper>(),
            new PatientDeviceHistory(
                _deviceService.Object, _reattribution.Object, _inference.Object, accessor, NullLogger<PatientDeviceHistory>.Instance),
            _primaryCgm.Object,
            new AuditContext(), Mock.Of<IApsSnapshotRepository>(),
            Devices(tenant),
            Mock.Of<IPumpSnapshotRepository>(), Mock.Of<IUploaderSnapshotRepository>(), Mock.Of<ITreatmentService>(),
            Mock.Of<IDecomposedDeviceStatusKeys>(), new FakeTimeProvider(Now), new InMemoryConnectorStateStore(), new PublishSkipTally(), accessor,
            Mock.Of<IDocumentProcessingService>(), NullLogger<DevicePublisher>.Instance);
    }

    private static Task<MirroredRows?> MirrorAsync(DevicePublisher publisher, IReadOnlyCollection<Guid> before, params PatientDevice[] devices) =>
        publisher.MirrorPatientDevicesAsync(devices, before, [], DataSources.NocturneRemoteConnector);

    private static PatientDevice Device(
        Guid id, DeviceCategory category = DeviceCategory.InsulinPump, string? serial = null, DateOnly? end = null) => new()
        {
            Id = id,
            DeviceCategory = category,
            Manufacturer = "Tandem",
            Model = "Mobi",
            SerialNumber = serial,
            StartDate = new DateOnly(2026, 1, 1),
            EndDate = end,
            IsCurrent = end is null,
        };

    private async Task<List<PatientDeviceEntity>> StoredAsync(Guid tenant)
    {
        await using var db = Context(tenant);
        return await db.PatientDevices.AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task EachTenantHoldsItsOwnCopyOfOneDeviceAndOneInsulin()
    {
        var (first, second) = (await SeedTenantAsync(), await SeedTenantAsync());
        var (device, insulin) = (Guid.CreateVersion7(), Guid.CreateVersion7());

        foreach (var tenant in new[] { first, second, first, second })
        {
            (await MirrorAsync(Publisher(tenant), [], Device(device)))!.Follows.Should().BeTrue();
            var insulins = new PatientInsulinRepository(
                new SuppliedContextFactory(() => Context(tenant)), NullLogger<PatientInsulinRepository>.Instance, TimeProvider.System);
            await insulins.MirrorAsync([new PatientInsulin { Id = insulin, Name = "Humalog", IsCurrent = true }], []);
            (await insulins.GetAllAsync()).Should().ContainSingle();
        }

        var ids = new[] { (await StoredAsync(first)).Single().Id, (await StoredAsync(second)).Single().Id };
        ids[0].Should().NotBe(ids[1]);
    }

    [Fact]
    public async Task ANewCopyIsGivenTheRecordsItExplainsOnceEveryCopyIsStored()
    {
        var tenant = await SeedTenantAsync();
        var storedAtReattribution = new List<int>();
        _reattribution
            .Setup(r => r.ReattributeForDeviceAsync(It.IsAny<PatientDevice>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                storedAtReattribution.Add((await StoredAsync(tenant)).Count);
                return 0;
            });

        await MirrorAsync(Publisher(tenant), [], Device(Guid.CreateVersion7()), Device(Guid.CreateVersion7(), DeviceCategory.CGM));

        storedAtReattribution.Should().Equal(2, 2);
        _inference.Verify(r => r.RunAsync(
            It.IsAny<Core.Contracts.Multitenancy.TenantContext>(),
            It.IsAny<Func<ISensorSessionInferenceService, CancellationToken, Task>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ALaterSyncRedoesTheHistoryOnlyOfADeviceWhoseDatesChangedOrThatDidNotFinishBefore()
    {
        var tenant = await SeedTenantAsync();
        var (kept, ended, unfinished) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        (await Publisher(tenant).HasPatientDevicesAsync()).Should().BeFalse();
        await MirrorAsync(Publisher(tenant), [], Device(kept), Device(ended), Device(unfinished));
        (await Publisher(tenant).HasPatientDevicesAsync()).Should().BeTrue();
        _reattribution.Invocations.Clear();

        var rows = await MirrorAsync(
            Publisher(tenant), [kept, ended], Device(kept), Device(ended, end: new DateOnly(2026, 3, 31)), Device(unfinished));

        _reattribution.Invocations.Select(i => ((PatientDevice)i.Arguments[0]!).Id).Should()
            .BeEquivalentTo([rows!.HeldCopyOf(ended), rows.HeldCopyOf(unfinished)]);
    }

    [Fact]
    public async Task AnEditWhoseReattributionFailedIsGoneThroughAgainWhenItIsNamedAsUnfinished()
    {
        var tenant = await SeedTenantAsync();
        var id = Guid.CreateVersion7();
        PatientDevice Edited() => Device(id, end: new DateOnly(2026, 3, 31));
        await MirrorAsync(Publisher(tenant), [], Device(id));
        _reattribution
            .SetupSequence(r => r.ReattributeForDeviceAsync(It.IsAny<PatientDevice>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("down", new TimeoutException()))
            .ReturnsAsync(1);
        _reattribution.Invocations.Clear();

        (await MirrorAsync(Publisher(tenant), [id], Edited())).Should().BeNull();
        (await Publisher(tenant).MirrorPatientDevicesAsync([Edited()], [id], [id], DataSources.NocturneRemoteConnector))
            .Should().NotBeNull();

        _reattribution.Invocations.Should().HaveCount(2);
    }

    [Fact]
    public async Task TheCgmAPersonNamedThePrimaryHereStaysBeforeEveryOtherCopy()
    {
        var tenant = await SeedTenantAsync();
        var (named, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        PatientDevice Cgm(Guid id, int rank)
        {
            var device = Device(id, DeviceCategory.CGM, serial: $"SN-{id}");
            device.Rank = rank;
            return device;
        }
        var copy = (await MirrorAsync(Publisher(tenant), [], Cgm(named, 1), Cgm(other, 0)))!.HeldCopyOf(named)!.Value;
        await Devices(tenant).NamePrimaryAsync(copy, WriteOrigin.Live);
        var seen = Guid.CreateVersion7();
        await using (var db = Context(tenant))
        {
            db.Devices.Add(new DeviceEntity { Id = seen, TenantId = tenant, Category = "CGM", Type = "Tandem Mobi", Serial = "SN-1" });
            await db.SaveChangesAsync();
        }
        _deviceService
            .Setup(d => d.ResolveAsync(It.IsAny<DeviceCategory>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(seen);
        _primaryCgm
            .Setup(p => p.KeepFirstAsync(It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Returns((WriteOrigin origin, CancellationToken ct) => Devices(tenant).MoveFirstAsync(copy, origin, ct));

        await MirrorAsync(Publisher(tenant), [named, other], Cgm(named, 1), Cgm(other, -5));

        (await StoredAsync(tenant)).OrderBy(d => d.Rank).Select(d => d.Id).First().Should().Be(copy);
    }

    [Fact]
    public async Task AFailedReattributionFailsThePublish()
    {
        var tenant = await SeedTenantAsync();
        _reattribution
            .Setup(r => r.ReattributeForDeviceAsync(It.IsAny<PatientDevice>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("down", new TimeoutException()));

        (await MirrorAsync(Publisher(tenant), [], Device(Guid.CreateVersion7()))).Should().BeNull();
    }

    [Fact]
    public async Task ACopyWithASerialNumberIsTiedToTheDeviceSeenWhileItWasInUseAndAskedForOnce()
    {
        var tenant = await SeedTenantAsync();
        var seen = Guid.CreateVersion7();
        await using (var db = Context(tenant))
        {
            db.Devices.Add(new DeviceEntity { Id = seen, TenantId = tenant, Category = "InsulinPump", Type = "Tandem Mobi", Serial = "SN-1" });
            await db.SaveChangesAsync();
        }
        _deviceService
            .Setup(d => d.ResolveAsync(It.IsAny<DeviceCategory>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(seen);
        var (ended, current) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        PatientDevice[] Sent() => [Device(ended, serial: "SN-1", end: new DateOnly(2026, 3, 31)), Device(current, serial: "SN-1")];

        await MirrorAsync(Publisher(tenant), [], Sent());
        await MirrorAsync(Publisher(tenant), [ended, current], Sent());

        (await StoredAsync(tenant)).Should().OnlyContain(d => d.DeviceId == seen);
        _deviceService.Invocations.Select(i => (long)i.Arguments[3]!).Should().BeEquivalentTo(
            [new DateTimeOffset(2026, 3, 31, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), Now.ToUnixTimeMilliseconds()]);
    }
}
