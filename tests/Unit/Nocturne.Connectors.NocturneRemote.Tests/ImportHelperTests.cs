using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.NocturneRemote.Tests;

/// <summary>
/// An imported record arrives with the ids the remote instance gave it and its links. None names a row
/// of the local database, so a kept one fails the foreign key it is written into.
/// </summary>
public class ImportHelperTests
{
    private static readonly Guid RemoteId = Guid.CreateVersion7();
    private static readonly Guid RemotePatientDevice = Guid.CreateVersion7();
    private static readonly Guid RemoteDevice = Guid.CreateVersion7();

    [Fact]
    public void TheRemoteIdBecomesTheLegacyId()
    {
        var glucose = new SensorGlucose { Id = RemoteId, Mgdl = 120 };

        var prepared = ImportHelper.PrepareForImport([glucose]).Single();

        prepared.Id.Should().Be(Guid.Empty);
        prepared.LegacyId.Should().Be(RemoteId.ToString());
    }

    [Fact]
    public void AGlucoseReadingLosesTheRemotePatientDevice()
    {
        var glucose = new SensorGlucose { Id = RemoteId, Mgdl = 120, PatientDeviceId = RemotePatientDevice };

        var prepared = ImportHelper.PrepareForImport([glucose]).Single();

        prepared.PatientDeviceId.Should().BeNull();
        prepared.Mgdl.Should().Be(120);
    }

    [Fact]
    public void ABolusLosesEveryRemoteLink()
    {
        var bolus = new Bolus
        {
            Id = RemoteId,
            Insulin = 2.5,
            PatientDeviceId = RemotePatientDevice,
            DeviceId = RemoteDevice,
            BolusCalculationId = Guid.CreateVersion7(),
            ApsSnapshotId = Guid.CreateVersion7(),
        };

        var prepared = ImportHelper.PrepareForImport([bolus]).Single();

        prepared.PatientDeviceId.Should().BeNull();
        prepared.DeviceId.Should().BeNull();
        prepared.BolusCalculationId.Should().BeNull();
        prepared.ApsSnapshotId.Should().BeNull();
        prepared.LegacyId.Should().Be(RemoteId.ToString());
        prepared.Insulin.Should().Be(2.5);
    }

    [Fact]
    public void ADeviceEventLosesTheRemoteDevices()
    {
        var deviceEvent = new DeviceEvent
        {
            Id = RemoteId,
            PatientDeviceId = RemotePatientDevice,
            DeviceId = RemoteDevice,
        };

        var prepared = ImportHelper.PrepareForImport([deviceEvent]).Single();

        prepared.PatientDeviceId.Should().BeNull();
        prepared.DeviceId.Should().BeNull();
        prepared.LegacyId.Should().Be(RemoteId.ToString());
    }

    [Fact]
    public void ARecordWithNoDeviceLinkKeepsItsFields()
    {
        var carbs = new CarbIntake { Id = RemoteId, Carbs = 30 };

        var prepared = ImportHelper.PrepareForImport([carbs]).Single();

        prepared.Carbs.Should().Be(30);
        prepared.LegacyId.Should().Be(RemoteId.ToString());
    }
}
