using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;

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

    private static readonly DateTime Created = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Devices saved together tie on rank, start date and creation time, so the id decides, as it did in
    /// v0.4.1, whatever their serials, catalog ids and models. The ids differ in each group of the uuid,
    /// with the top bit set in some, so a read that compared them other than as the in-memory order does
    /// would fail.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Devices_saved_together_read_in_id_order_whatever_their_serials(bool serialsFollowTheIds)
    {
        var run = serialsFollowTheIds ? 1 : 2;
        Guid[] idsInOrder =
        [
            Guid.Parse($"00000000-0000-7000-8000-{run}00000000001"),
            Guid.Parse($"00000000-0000-7000-8000-{run}00000000002"),
            Guid.Parse($"00000000-0000-7000-9000-{run}00000000000"),
            Guid.Parse($"00000000-0000-8000-8000-{run}00000000000"),
            Guid.Parse($"00000000-8000-7000-8000-{run}00000000000"),
            Guid.Parse($"7fffffff-0000-7000-8000-{run}00000000000"),
            Guid.Parse($"80000000-0000-7000-8000-{run}00000000000"),
        ];
        using var scope = await _fx.BeginTenantScopeAsync(Guid.NewGuid());
        await using (var db = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync())
        {
            foreach (var (id, index) in idsInOrder.Select((id, index) => (id, index)).Reverse())
            {
                var serialIndex = serialsFollowTheIds ? index : idsInOrder.Length - index;
                db.PatientDevices.Add(new PatientDeviceEntity
                {
                    Id = id,
                    TenantId = db.TenantId,
                    DeviceCategory = nameof(DeviceCategory.CGM),
                    Manufacturer = "Dexcom",
                    Model = $"G{serialIndex}",
                    SerialNumber = $"s{serialIndex}",
                    CatalogId = $"c{serialIndex}",
                    IsCurrent = true,
                    StartDate = new DateOnly(2026, 3, 1),
                    SysCreatedAt = Created,
                });
            }
            await db.SaveChangesAsync();
        }
        var repo = scope.ServiceProvider.GetRequiredService<IPatientDeviceRepository>();

        var all = (await repo.GetAllAsync(CancellationToken.None)).ToList();
        var current = (await repo.GetCurrentAsync(CancellationToken.None)).ToList();
        var inRange = (await repo.GetByDateRangeAsync(
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc),
            CancellationToken.None)).ToList();

        all.Select(d => d.Id).Should().Equal(idsInOrder);
        all.AsEnumerable().Reverse().InPriorityOrder().Select(d => d.Id).Should().Equal(idsInOrder);
        current.Select(d => d.Id).Should().Equal(idsInOrder);
        inRange.Select(d => d.Id).Should().Equal(idsInOrder);

        var at = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var readings = all.Select((d, index) => new SensorGlucose
        {
            Id = Guid.NewGuid(),
            Timestamp = at.AddSeconds(index),
            Mgdl = 100 + index,
            PatientDeviceId = d.Id,
        }).ToList();
        CanonicalGlucoseStream.Select(readings, [.. all.AsEnumerable().Reverse()])
            .Should().ContainSingle().Which.PatientDeviceId.Should().Be(idsInOrder[0]);
    }
}
