using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Glucose;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// Two tenants of one instance connect the same Glooko account, on PostgreSQL under the runtime role and
/// Row Level Security, where neither sees the other's row and the device key is still shared.
/// </summary>
[Trait("Category", "Integration")]
public sealed class GlookoPatientDeviceTenantsPostgresTests(GlookoPatientDeviceTenantsPostgresTests.Database database)
    : IClassFixture<GlookoPatientDeviceTenantsPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("glooko_patient_devices");

    private readonly string _guid = Guid.NewGuid().ToString();

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"glooko-{tenant:N}", "glooko-patient-devices-test");
        return tenant;
    }

    private PatientDevice Sent() =>
        new GlookoDeviceMapper(
                DataSources.GlookoConnector, OneZoneGlookoTime.Unzoned(new GlookoConnectorConfiguration()),
                NullLogger.Instance, TimeProvider.System)
            .TransformPumpsToPatientDevices(
                [new GlookoSsv2Device { Guid = _guid, SerialNumber = "sn-1", Brand = "Insulet", Model = "Omnipod 5", ActivelyUploaded = true }])
            .Single();

    private PatientDeviceRepository Devices(Guid tenant) =>
        new(Context(tenant).AsFactory(), NullLogger<PatientDeviceRepository>.Instance, TimeProvider.System);

    private async Task SyncAsync(Guid tenant, IPatientDeviceHistory? history = null, params PatientDevice[] sent)
    {
        var publisher = new DevicePublisher(
            Mock.Of<IDeviceStatusService>(),
            Mock.Of<IDeviceEventRepository>(),
            Mock.Of<IPatientDeviceStamper>(), history ?? Mock.Of<IPatientDeviceHistory>(h => h.ExplainAsync(It.IsAny<PatientDevice?>(), It.IsAny<PatientDevice>(), It.IsAny<CancellationToken>()) == Task.FromResult(true)), Mock.Of<IPrimaryCgm>(),
            new AuditContext(),
            Mock.Of<IApsSnapshotRepository>(),
            Devices(tenant),
            Mock.Of<IPumpSnapshotRepository>(),
            Mock.Of<IUploaderSnapshotRepository>(),
            Mock.Of<ITreatmentService>(),
            Mock.Of<IDecomposedDeviceStatusKeys>(), TimeProvider.System,
            new InMemoryConnectorStateStore(), new PublishSkipTally(),
            new SettableTenantAccessor(),
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<DevicePublisher>.Instance);
        (await publisher.PublishPatientDevicesAsync(sent is [] ? [Sent()] : sent, DataSources.GlookoConnector, WriteOrigin.Live)).Should().BeTrue();
    }

    private async Task<List<Guid>> StoredIdsAsync(Guid tenant)
    {
        await using var db = Context(tenant);
        return await db.PatientDevices.IncludingDeleted().Select(d => d.Id).ToListAsync();
    }

    [Fact]
    public async Task Each_tenant_stores_the_device_once()
    {
        var first = await SeedTenantAsync();
        var second = await SeedTenantAsync();

        foreach (var tenant in new[] { first, second, first, second })
            await SyncAsync(tenant);

        var ids = new[] { await StoredIdsAsync(first), await StoredIdsAsync(second) };
        ids.Should().AllSatisfy(stored => stored.Should().ContainSingle());
        ids[0].Should().NotEqual(ids[1]);
    }

    [Fact]
    public async Task A_device_stored_under_the_connectors_own_id_keeps_its_row_and_another_tenant_stores_its_own()
    {
        var first = await SeedTenantAsync();
        var second = await SeedTenantAsync();
        await Devices(first).CreateAsync(Sent(), WriteOrigin.Live);

        await SyncAsync(first);
        await SyncAsync(second);

        (await StoredIdsAsync(first)).Should().Equal(Sent().Id);
        (await StoredIdsAsync(second)).Should().ContainSingle().Which.Should().NotBe(Sent().Id);
    }

    [Fact]
    public async Task A_device_the_store_refuses_is_given_no_records_and_the_one_after_it_is_given_its_own()
    {
        var tenant = await SeedTenantAsync();
        var refused = new PatientDevice
        {
            Id = Guid.CreateVersion7(),
            DeviceCategory = DeviceCategory.CGM,
            Manufacturer = "Dexcom",
            Model = "G7",
            SerialNumber = new string('x', 257),
        };
        var history = new Mock<IPatientDeviceHistory>();
        history.Setup(h => h.ExplainAsync(It.IsAny<PatientDevice?>(), It.IsAny<PatientDevice>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        await SyncAsync(tenant, history.Object, refused, Sent());

        var stored = (await StoredIdsAsync(tenant)).Should().ContainSingle().Subject;
        history.Verify(h => h.ExplainAsync(null, It.Is<PatientDevice>(d => d.Id == stored), It.IsAny<CancellationToken>()), Times.Once);
        history.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_deleted_device_keeps_the_id_it_was_stored_under()
    {
        var tenant = await SeedTenantAsync();
        var stored = await Devices(tenant).CreateAsync(Sent(), WriteOrigin.Live);
        await Devices(tenant).DeleteAsync(stored.Id, WriteOrigin.Live);

        (await Devices(tenant).StoredIdAsync(Sent().Id)).Should().Be(stored.Id);
        (await Devices(await SeedTenantAsync()).StoredIdAsync(Sent().Id)).Should().NotBe(stored.Id);
    }

    [Fact]
    public async Task An_erased_device_keeps_the_id_it_was_stored_under()
    {
        var tenant = await SeedTenantAsync();
        await using (var db = Context(tenant))
        {
            db.RecreationBlocks.Add(new RecreationBlockEntity
            {
                TenantId = tenant,
                RecordTable = "patient_devices",
                KeyKind = RecreationBlockKind.Id,
                Key = Sent().Id.ToString(),
            });
            await db.SaveChangesAsync();
        }

        (await Devices(tenant).StoredIdAsync(Sent().Id)).Should().Be(Sent().Id);
    }
}
