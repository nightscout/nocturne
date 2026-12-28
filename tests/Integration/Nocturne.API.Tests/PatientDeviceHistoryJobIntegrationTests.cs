using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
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
        await Ledger.RequestAsync(IPatientDeviceRepository.ExplainRequestedJob, Fixture.TenantId, default);
        IScheduledJob[] jobs = [Fixture.Services.GetServices<IScheduledJob>().Single(j => j.Name == IPatientDeviceRepository.ExplainRequestedJob)];
        var scheduler = ActivatorUtilities.CreateInstance<JobScheduler>(Fixture.Services, (object)jobs);
        (await scheduler.PollAsync(default)).Should().Be(1);
        await scheduler.DrainAsync();
        return (await RowAsync())!;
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
        var before = DateTimeOffset.UtcNow;
        await WithTenantScopeAsync(services =>
            services.GetRequiredService<IPatientDeviceRepository>().CreateAsync(Cgm(), WriteOrigin.Live));
        var requested = (await RowAsync())!.NextDueAt!.Value;
        requested.Should().BeOnOrAfter(before + IPatientDeviceRepository.ExplainDelay - TimeSpan.FromSeconds(1))
            .And.BeOnOrBefore(DateTimeOffset.UtcNow + IPatientDeviceRepository.ExplainDelay);

        (await RunJobAsync()).NextDueAt.Should().NotBeNull("the writer still has its time");
        (await OwnerOfTheReadingAsync()).Should().BeNull();

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            await db.PatientDevices.ExecuteUpdateAsync(u => u.SetProperty(d => d.UnexplainedSince, DateTime.UtcNow - IPatientDeviceRepository.ExplainDelay));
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
