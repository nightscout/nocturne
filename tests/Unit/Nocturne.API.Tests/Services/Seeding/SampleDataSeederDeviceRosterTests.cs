using FluentAssertions;
using Nocturne.API.Services.Seeding;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Services.Demo.Services;
using Xunit;

namespace Nocturne.API.Tests.Services.Seeding;

/// <summary>
/// The mapper falls back to CGM for a category it cannot parse, so a seeded device must store a member name. The
/// roster's order, not an id minted at random, decides which CGM wins a bucket both read.
/// </summary>
public class SampleDataSeederDeviceRosterTests
{
    [Theory]
    [InlineData("G7", DeviceCategory.CGM)]
    [InlineData("G6", DeviceCategory.CGM)]
    [InlineData("Omnipod DASH", DeviceCategory.InsulinPump)]
    [InlineData("Contour Next One", DeviceCategory.GlucoseMeter)]
    public void A_seeded_device_reads_back_as_its_category(string model, DeviceCategory expected)
    {
        var seed = SampleDataSeeder.DeviceRoster.Single(d => d.Model == model);

        var device = PatientDeviceMapper.ToDomainModel(SampleDataSeeder.BuildDevice(seed, Guid.NewGuid(), new DateOnly(2026, 3, 15)));

        device.DeviceCategory.Should().Be(expected);
    }

    [Theory]
    [InlineData("G7")]
    [InlineData("G6")]
    public void A_seeded_cgm_is_a_dexcom_device(string model)
    {
        var seed = SampleDataSeeder.DeviceRoster.Single(d => d.Model == model);

        var device = PatientDeviceMapper.ToDomainModel(SampleDataSeeder.BuildDevice(seed, Guid.NewGuid(), new DateOnly(2026, 3, 15)));

        device.Manufacturer.Should().Be("Dexcom");
    }

    [Fact]
    public void The_seeded_pump_reads_back_with_its_algorithm()
    {
        var seed = SampleDataSeeder.DeviceRoster.Single(d => d.Model == "Omnipod DASH");

        var device = PatientDeviceMapper.ToDomainModel(SampleDataSeeder.BuildDevice(seed, Guid.NewGuid(), new DateOnly(2026, 3, 15)));

        device.AidAlgorithm.Should().Be(AidAlgorithm.Trio);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_primary_cgm_wins_a_bucket_whatever_ids_the_devices_were_minted(bool primaryHasLowerId)
    {
        var today = new DateOnly(2026, 3, 15);
        var stamped = new DateTime(2026, 3, 15, 1, 2, 3, DateTimeKind.Utc);
        var ids = new[] { Guid.Parse("00000000-0000-7000-8000-000000000001"), Guid.Parse("00000000-0000-7000-8000-000000000002") };
        var devices = SampleDataSeeder.DevicesFor(archetype: null)
            .Where(seed => seed.Category == DeviceCategory.CGM)
            .Select((seed, index) =>
            {
                var entity = SampleDataSeeder.BuildDevice(seed, Guid.NewGuid(), today);
                entity.Id = ids[primaryHasLowerId ? index : 1 - index];
                entity.SysCreatedAt = stamped;
                return PatientDeviceMapper.ToDomainModel(entity);
            })
            .ToList();
        var primary = devices.Single(d => d.SerialNumber == DemoCoverageSeeds.PrimaryCgmSerial);
        var comparison = devices.Single(d => d.SerialNumber == DemoCoverageSeeds.ComparisonCgmSerial);
        var at = new DateTime(2026, 3, 15, 12, 0, 0, DateTimeKind.Utc);
        SensorGlucose[] readings =
        [
            new() { Id = Guid.NewGuid(), Timestamp = at, Mgdl = 110, PatientDeviceId = primary.Id },
            new() { Id = Guid.NewGuid(), Timestamp = at.AddMinutes(2), Mgdl = 111, PatientDeviceId = comparison.Id },
        ];

        var kept = CanonicalGlucoseStream.Select(readings, devices);

        kept.Should().ContainSingle().Which.PatientDeviceId.Should().Be(primary.Id);
    }
}
