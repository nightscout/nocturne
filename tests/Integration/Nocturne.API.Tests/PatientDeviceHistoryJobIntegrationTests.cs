using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A write of a device asks for the job in its own transaction, and the job gives the device its records when the
/// writer did not, as after a restart between the two.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class PatientDeviceHistoryJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string TrackerName = "Sensor of the test";

    private static PatientDevice Cgm() => new()
    {
        DeviceCategory = DeviceCategory.CGM,
        Manufacturer = "Dexcom",
        Model = "G7",
        CatalogId = "dexcom-g7",
        IsCurrent = true,
    };

    private IJobLedger Ledger => Fixture.Services.GetRequiredService<IJobLedger>();

    private async Task<JobLedgerEntry?> RowAsync() =>
        await Ledger.FindAsync(IPatientDeviceRepository.ExplainRequestedJob, Fixture.TenantId, default);

    private async Task StoreReadingAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        db.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Fixture.TenantId,
            Timestamp = DateTime.UtcNow.AddHours(-3),
            Mgdl = 110,
            Device = "Dexcom G7",
        });
        await db.SaveChangesAsync();
    }

    private async Task<Guid?> OwnerOfTheReadingAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return (await db.SensorGlucose.SingleAsync()).PatientDeviceId;
    }

    private async Task<PatientDeviceEntity> StoredAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.PatientDevices.AsNoTracking().SingleAsync();
    }

    private async Task<JobLedgerEntry> RunJobAsync()
    {
        IScheduledJob[] jobs = [Fixture.Services.GetServices<IScheduledJob>().Single(j => j.Name == IPatientDeviceRepository.ExplainRequestedJob)];
        var scheduler = ActivatorUtilities.CreateInstance<JobScheduler>(Fixture.Services, (object)jobs);
        (await scheduler.PollAsync(default)).Should().Be(1);
        await scheduler.DrainAsync();
        return (await RowAsync())!;
    }

    private async Task PassTheWritersTimeAsync()
    {
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            await db.PatientDevices.IncludingDeleted().Where(d => d.UnexplainedSince != null)
                .ExecuteUpdateAsync(u => u.SetProperty(d => d.UnexplainedSince, DateTime.UtcNow - IPatientDeviceRepository.ExplainDelay));
        }

        await Ledger.RequestAsync(IPatientDeviceRepository.ExplainRequestedJob, Fixture.TenantId, default);
    }

    /// <summary>A sensor start inferred for <paramref name="cgm"/>, as a pass writes it.</summary>
    private Task<DeviceEvent> InferStartAsync(Guid cgm, DateTime at) => StoreEventAsync(new DeviceEvent
    {
        Timestamp = at,
        EventType = DeviceEventType.SensorStart,
        PatientDeviceId = cgm,
        DataSource = DataSources.SensorSessionInference,
        SyncIdentifier = $"{cgm:N}:{new DateTimeOffset(at).ToUnixTimeMilliseconds()}",
        IsInferred = true,
    });

    private Task<DeviceEvent> StoreEventAsync(DeviceEvent change) => WithTenantScopeAsync(services =>
        services.GetRequiredService<IDeviceEventRepository>().CreateAsync(change, WriteOrigin.Live));

    private async Task<List<Guid>> StartsAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.DeviceEvents.Where(e => e.DataSource == DataSources.SensorSessionInference).Select(e => e.Id).ToListAsync();
    }

    /// <summary>
    /// The withdrawal comes after the delete, so it has to find the starts of a device that is gone, and offer the
    /// tracker the change a person entered, which the inferred run had passed over.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deleted_CGM_loses_its_inferred_starts_and_the_tracker_follows_the_recorded_change(bool writerEndedEarly)
    {
        (await AuthenticatedClient.PostAsJsonAsync("/api/v4/patient-record/devices", Cgm())).EnsureSuccessStatusCode();
        var cgm = (await StoredAsync()).Id;
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            db.TrackerDefinitions.Add(new TrackerDefinitionEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = Fixture.TenantId,
                CreatedBy = "owner",
                Name = TrackerName,
                LifespanHours = 240,
                Mode = TrackerMode.Duration,
                TriggerEventTypes = """["Sensor Start","Sensor Change"]""",
            });
            await db.SaveChangesAsync();
        }

        var at = DateTime.UtcNow.AddHours(-20);
        var inferred = await InferStartAsync(cgm, at.AddHours(10));
        var recorded = await StoreEventAsync(new DeviceEvent { Timestamp = at, EventType = DeviceEventType.SensorChange });
        (await RunningAsync()).Should().Be(inferred.Id.ToString());

        if (writerEndedEarly)
        {
            await WithTenantScopeAsync(async services =>
            {
                await services.GetRequiredService<IPatientDeviceRepository>().DeleteAsync(cgm, WriteOrigin.Live);
                return true;
            });
            (await StartsAsync()).Should().Equal(inferred.Id);
            await PassTheWritersTimeAsync();
            (await RunJobAsync()).NextDueAt.Should().BeNull();
        }
        else
        {
            (await AuthenticatedClient.DeleteAsync($"/api/v4/patient-record/devices/{cgm}")).EnsureSuccessStatusCode();
        }

        (await StartsAsync()).Should().BeEmpty();
        (await RunningAsync()).Should().Be(recorded.Id.ToString());
    }

    private async Task<string?> RunningAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return (await db.TrackerInstances.SingleAsync(run => run.CompletedAt == null && run.Definition.Name == TrackerName)).StartTreatmentId;
    }

    /// <summary>The live pass can read the device before the delete and write a start after the writer took them back.</summary>
    [Fact]
    public async Task A_start_written_after_the_delete_goes_with_the_next_run_of_the_job()
    {
        (await AuthenticatedClient.PostAsJsonAsync("/api/v4/patient-record/devices", Cgm())).EnsureSuccessStatusCode();
        var cgm = (await StoredAsync()).Id;
        (await AuthenticatedClient.DeleteAsync($"/api/v4/patient-record/devices/{cgm}")).EnsureSuccessStatusCode();
        await InferStartAsync(cgm, DateTime.UtcNow.AddHours(-10));

        await PassTheWritersTimeAsync();
        await RunJobAsync();

        (await StartsAsync()).Should().BeEmpty();
        (await RowAsync())!.NextDueAt.Should().BeNull();
    }

    [Fact]
    public async Task A_device_added_on_the_page_is_given_its_records_at_once()
    {
        await StoreReadingAsync();

        (await AuthenticatedClient.PostAsJsonAsync("/api/v4/patient-record/devices", Cgm())).EnsureSuccessStatusCode();

        var device = await StoredAsync();
        (await OwnerOfTheReadingAsync()).Should().Be(device.Id);
        device.UnexplainedSince.Should().BeNull();
    }

    [Fact]
    public async Task A_device_whose_writer_ended_early_is_given_its_records_by_the_job()
    {
        await StoreReadingAsync();
        await WithTenantScopeAsync(services =>
            services.GetRequiredService<IPatientDeviceRepository>().CreateAsync(Cgm(), WriteOrigin.Live));

        (await RunJobAsync()).NextDueAt.Should().Be(
            new DateTimeOffset((await StoredAsync()).UnexplainedSince!.Value) + IPatientDeviceRepository.ExplainDelay, "the writer still has its time");
        (await OwnerOfTheReadingAsync()).Should().BeNull();

        await PassTheWritersTimeAsync();
        var row = await RunJobAsync();

        var device = await StoredAsync();
        (await OwnerOfTheReadingAsync()).Should().Be(device.Id);
        device.UnexplainedSince.Should().BeNull();
        (row.NextDueAt, row.Attempts).Should().Be((null, 0));
    }

    [Fact]
    public async Task A_rename_asks_for_nothing()
    {
        (await AuthenticatedClient.PostAsJsonAsync("/api/v4/patient-record/devices", Cgm())).EnsureSuccessStatusCode();
        await RunJobAsync();
        var device = Cgm();
        device.Notes = "left arm";

        (await AuthenticatedClient.PutAsJsonAsync($"/api/v4/patient-record/devices/{(await StoredAsync()).Id}", device)).EnsureSuccessStatusCode();

        (await RowAsync())!.NextDueAt.Should().BeNull();
    }
}
