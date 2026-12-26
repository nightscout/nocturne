using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Devices;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Devices;

/// <summary>
/// A range finds the devices of its local days: the stored read reaches far enough for any zone, and
/// <see cref="PatientDeviceUsage.InUse"/> narrows it to the days of the person's zone.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DeviceRangeEdgeTests : IDisposable
{
    private const string LosAngeles = "America/Los_Angeles";
    private const string Adelaide = "Australia/Adelaide";
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly NocturneDbContext _context;
    private readonly PatientDeviceRepository _devices;

    public DeviceRangeEdgeTests()
    {
        _context = _db.CreateContext();
        _devices = new PatientDeviceRepository(
            new TestNocturneDbContextFactory(_context), NullLogger<PatientDeviceRepository>.Instance, TimeProvider.System);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
    }

    [Theory]
    // 10 December in Los Angeles is 08:00Z on the 10th to 08:00Z on the 11th.
    [InlineData(LosAngeles, null, "2025-12-10", "2025-12-11T02:00Z", "2025-12-11T07:00Z", true)]
    [InlineData(LosAngeles, null, "2025-12-10", "2025-12-11T08:00Z", "2025-12-11T12:00Z", false)]
    [InlineData(LosAngeles, "2025-12-10", null, "2025-12-10T01:00Z", "2025-12-10T08:00Z", false)]
    [InlineData(LosAngeles, "2025-12-10", null, "2025-12-10T01:00Z", "2025-12-10T09:00Z", true)]
    // 11 December in Adelaide is 13:30Z on the 10th to 13:30Z on the 11th.
    [InlineData(Adelaide, "2025-12-11", null, "2025-12-10T14:00Z", "2025-12-10T20:00Z", true)]
    [InlineData(Adelaide, "2025-12-11", null, "2025-12-10T10:00Z", "2025-12-10T13:30Z", false)]
    [InlineData(Adelaide, null, "2025-12-11", "2025-12-11T13:30Z", "2025-12-11T20:00Z", false)]
    [InlineData(Adelaide, null, "2025-12-11", "2025-12-11T13:00Z", "2025-12-11T20:00Z", true)]
    [InlineData(null, "2025-12-10", "2025-12-10", "2025-12-10T23:59Z", "2025-12-11T05:00Z", true)]
    [InlineData(Adelaide, "0001-01-01", "9999-12-31", "2025-12-10T14:00Z", "2025-12-10T20:00Z", true)]
    [InlineData(LosAngeles, "0001-01-01", "9999-12-31", "2025-12-10T14:00Z", "2025-12-10T20:00Z", true)]
    [InlineData(null, null, null, "0001-01-01T00:00Z", "9999-12-31T23:59Z", true)]
    public async Task ADeviceIsInUse_InTheHoursOfItsLocalDays(
        string? zone, string? start, string? end, string from, string to, bool inUse)
    {
        var device = await _devices.CreateAsync(new PatientDevice
        {
            DeviceCategory = DeviceCategory.InsulinPump,
            Manufacturer = "Tandem",
            Model = "t:slim X2",
            StartDate = start is null ? null : DateOnly.Parse(start, System.Globalization.CultureInfo.InvariantCulture),
            EndDate = end is null ? null : DateOnly.Parse(end, System.Globalization.CultureInfo.InvariantCulture),
        }, WriteOrigin.Live, CancellationToken.None);
        var clock = await (zone is null ? DeviceDateClockDoubles.Utc() : DeviceDateClockDoubles.Timeline(zone)).ResolveAsync(CancellationToken.None);
        var (fromUtc, toUtc) = (Utc(from), Utc(to));

        var found = PatientDeviceUsage.InUse(await _devices.GetByDateRangeAsync(fromUtc, toUtc), fromUtc, toUtc, clock);

        found.Select(d => d.Id).Should().Equal(inUse ? [device.Id] : Array.Empty<Guid>());
    }

    private static DateTime Utc(string at) => DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime;
}
