using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.Infrastructure.Data.Tests.V4Goldens;

/// <summary>
/// Every read of the patient devices serves the order <see cref="PatientDevicePriority"/> gives in
/// memory, which is the order the glucose stream obeys.
/// </summary>
[Trait("Category", "Integration")]
[Collection("V4 goldens")]
public class PatientDevicePriorityReadTests
{
    private readonly V4GoldenFixture _fx;

    public PatientDevicePriorityReadTests(V4GoldenFixture fx) => _fx = fx;

    private static PatientDevice Device(string serial, int? rank, DateOnly? start, bool current = true) => new()
    {
        DeviceCategory = DeviceCategory.CGM,
        Manufacturer = "Dexcom",
        Model = "G7",
        SerialNumber = serial,
        Rank = rank,
        StartDate = start,
        IsCurrent = current,
    };

    private async Task<(IPatientDeviceRepository Repo, List<PatientDevice> Created, IDisposable Scope)> SeedAsync()
    {
        var scope = await _fx.BeginTenantScopeAsync(Guid.NewGuid());
        var repo = scope.ServiceProvider.GetRequiredService<IPatientDeviceRepository>();
        var created = new List<PatientDevice>();
        foreach (var device in new[]
        {
            Device("s1", null, new DateOnly(2026, 1, 1)),
            Device("s2", 2, new DateOnly(2026, 1, 1)),
            Device("s3", null, null),
            Device("s4", 1, new DateOnly(2025, 1, 1)),
            Device("s5", null, new DateOnly(2026, 3, 1)),
            Device("s6", null, new DateOnly(2026, 2, 1), current: false),
        })
            created.Add(await repo.CreateAsync(device, WriteOrigin.Live, CancellationToken.None));
        return (repo, created, scope);
    }

    [Fact]
    public async Task The_device_list_reads_in_priority_order()
    {
        var (repo, created, scope) = await SeedAsync();
        using var _ = scope;

        var all = (await repo.GetAllAsync(CancellationToken.None)).ToList();

        all.Select(d => d.Id).Should().Equal(created.InPriorityOrder().Select(d => d.Id));
        all.Select(d => d.SerialNumber).Should().Equal("s4", "s2", "s5", "s6", "s1", "s3");
    }

    [Fact]
    public async Task The_current_devices_read_in_priority_order()
    {
        var (repo, created, scope) = await SeedAsync();
        using var _ = scope;

        var current = (await repo.GetCurrentAsync(CancellationToken.None)).ToList();

        current.Select(d => d.Id).Should().Equal(created.Where(d => d.IsCurrent).InPriorityOrder().Select(d => d.Id));
        current.Select(d => d.SerialNumber).Should().Equal("s4", "s2", "s5", "s1", "s3");
    }

    [Fact]
    public async Task The_devices_of_a_date_range_read_in_priority_order()
    {
        var (repo, created, scope) = await SeedAsync();
        using var _ = scope;

        var inRange = (await repo.GetByDateRangeAsync(
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc),
            CancellationToken.None)).ToList();

        inRange.Select(d => d.Id).Should().Equal(created.InPriorityOrder().Select(d => d.Id));
    }
}
