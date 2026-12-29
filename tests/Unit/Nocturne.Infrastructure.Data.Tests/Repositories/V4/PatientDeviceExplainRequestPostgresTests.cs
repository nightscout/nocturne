using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// Each write that lists a device requests <see cref="IPatientDeviceRepository.ExplainRequestedJob"/>, and the two commit
/// together: a listed device with no request would wait for the next write of any device.
/// </summary>
[Trait("Category", "Integration")]
public class PatientDeviceExplainRequestPostgresTests() : MigratedDatabase("patient_device_explain_request")
{
    private sealed class FailingCommit : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("no commit");
    }

    private static PatientDevice Pump(Guid id = default, string serial = "SN-1") => new()
    {
        Id = id,
        DeviceCategory = DeviceCategory.InsulinPump,
        Manufacturer = "Tandem",
        Model = "Mobi",
        SerialNumber = serial,
    };

    private PatientDeviceRepository Devices(Guid tenant, params IInterceptor[] interceptors) =>
        new(new SuppliedContextFactory(() => TestContexts.Context(AppConnectionString, tenant, interceptors)),
            NullLogger<PatientDeviceRepository>.Instance, TimeProvider.System);

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = await OpenMigratorConnectionAsync();
        await conn.SeedTenantAsync(tenant, $"explain-{tenant:N}", "explain-request-test");
        return tenant;
    }

    private async Task<bool> TakeRequestAsync(Guid tenant)
    {
        await using var conn = await OpenMigratorConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM job_ledger WHERE job = @job AND tenant_id = @tenant AND next_due_at <= now() + interval '1 minute'";
        cmd.Parameters.AddWithValue("job", IPatientDeviceRepository.ExplainRequestedJob);
        cmd.Parameters.AddWithValue("tenant", tenant);
        return await cmd.ExecuteNonQueryAsync() == 1;
    }

    [Fact]
    public async Task EveryWriteThatListsADevice_RequestsTheJob_AndNoOther()
    {
        var tenant = await SeedTenantAsync();
        var devices = Devices(tenant);

        var device = await devices.CreateAsync(Pump(), WriteOrigin.Live);
        (await TakeRequestAsync(tenant)).Should().BeTrue("the device is new");

        device.Notes = "spare";
        await devices.UpdateAsync(device.Id, device, WriteOrigin.Live);
        await devices.ReorderAsync([(device.Id, 4)], WriteOrigin.Live);
        (await TakeRequestAsync(tenant)).Should().BeFalse("neither changes what it explains");

        device.SerialNumber = "SN-2";
        await devices.UpdateAsync(device.Id, device, WriteOrigin.Live);
        (await TakeRequestAsync(tenant)).Should().BeTrue("the serial number changed");

        await devices.MarkUnexplainedAsync(device.Id);
        (await TakeRequestAsync(tenant)).Should().BeTrue("it is listed again");

        await devices.DeleteAsync(device.Id, WriteOrigin.Live);
        (await TakeRequestAsync(tenant)).Should().BeTrue("it was still listed");
        await devices.RestoreAsync(device.Id, WriteOrigin.Live);
        (await TakeRequestAsync(tenant)).Should().BeTrue("it is restored");
        await devices.DeleteAsync(device.Id, WriteOrigin.Live);
        (await TakeRequestAsync(tenant)).Should().BeTrue("it was still listed");
        await devices.BulkRestoreAsync([device.Id], WriteOrigin.Live);
        (await TakeRequestAsync(tenant)).Should().BeTrue("it is restored");
    }

    [Fact]
    public async Task ADeletedPumpThatWasFinished_RequestsNothing_AndACgmDoes()
    {
        var tenant = await SeedTenantAsync();
        var devices = Devices(tenant);
        var cgm = Pump(serial: "SN-2");
        cgm.DeviceCategory = DeviceCategory.CGM;
        foreach (var (sent, requested) in new[] { (Pump(), false), (cgm, true) })
        {
            var device = await devices.CreateAsync(sent, WriteOrigin.Live);
            await devices.MarkExplainedAsync((await devices.GetUnexplainedAsync()).Single(d => d.Device.Id == device.Id));
            await TakeRequestAsync(tenant);

            await devices.DeleteAsync(device.Id, WriteOrigin.Live);

            (await TakeRequestAsync(tenant)).Should().Be(requested);
        }
    }

    [Fact]
    public async Task ACopyOfAnotherInstance_RequestsTheJobOnlyWhenItIsListed()
    {
        var tenant = await SeedTenantAsync();
        var id = Guid.CreateVersion7();

        await Devices(tenant).MirrorAsync([Pump(id)], []);
        (await TakeRequestAsync(tenant)).Should().BeTrue();

        await Devices(tenant).MirrorAsync([Pump(id)], [id]);
        (await TakeRequestAsync(tenant)).Should().BeFalse();

        await Devices(tenant).MirrorAsync([Pump(id, "SN-2")], [id]);
        (await TakeRequestAsync(tenant)).Should().BeTrue();
    }

    [Fact]
    public async Task AWriteThatDoesNotCommit_RequestsNothing()
    {
        var tenant = await SeedTenantAsync();

        var write = () => Devices(tenant, new FailingCommit()).CreateAsync(Pump(), WriteOrigin.Live);

        await write.Should().ThrowAsync<InvalidOperationException>();
        (await TakeRequestAsync(tenant)).Should().BeFalse();
        (await Devices(tenant).GetAllAsync()).Should().BeEmpty();
    }
}
