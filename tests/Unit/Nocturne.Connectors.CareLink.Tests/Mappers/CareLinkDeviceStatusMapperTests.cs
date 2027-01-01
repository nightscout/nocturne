using FluentAssertions;
using Nocturne.Connectors.CareLink.Mappers;
using Nocturne.Connectors.CareLink.Models;
using Nocturne.Connectors.CareLink.Utilities;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.CareLink.Tests.Mappers;

public class CareLinkDeviceStatusMapperTests
{
    private static CareLinkData CreatePumpData() => new()
    {
        MedicalDeviceFamily = "BLE",
        MedicalDeviceBatteryLevelPercent = 85,
        ConduitBatteryLevel = 72,
        ReservoirRemainingUnits = 150.5,
        MedicalDeviceTime = "2024-01-15T14:30:00",
        CurrentServerTime = new DateTimeOffset(2024, 1, 15, 13, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
        ActiveInsulin = new CareLinkActiveInsulin { Amount = 2.5, Datetime = "2024-01-15T14:30:00" },
    };

    private static CareLinkData CreateGuardianData() => new()
    {
        MedicalDeviceFamily = "Guardian",
        MedicalDeviceBatteryLevelPercent = 90,
        ConduitBatteryLevel = 60,
        MedicalDeviceTime = "2024-01-15T14:30:00",
        CurrentServerTime = new DateTimeOffset(2024, 1, 15, 13, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
    };

    [Fact]
    public void Map_GivesTheSamePayloadTheSameId()
    {
        var first = CareLinkDeviceStatusMapper.Map(CreatePumpData(), 0)!;
        var second = CareLinkDeviceStatusMapper.Map(CreatePumpData(), 0)!;

        first.Id.Should().NotBeNullOrEmpty().And.Be(second.Id);
    }

    [Fact]
    public void Map_GivesAnotherPumpAtTheSameTimeAnotherId()
    {
        var one = CreatePumpData();
        one.MedicalDeviceSerialNumber = "NG1";
        var other = CreatePumpData();
        other.MedicalDeviceSerialNumber = "NG2";

        CareLinkDeviceStatusMapper.Map(one, 0)!.Id
            .Should().NotBe(CareLinkDeviceStatusMapper.Map(other, 0)!.Id);
    }

    [Fact]
    public void Map_GivesAnotherStatusTimeAnotherId()
    {
        var later = CreatePumpData();
        later.MedicalDeviceTime = "2024-01-15T14:35:00";

        CareLinkDeviceStatusMapper.Map(CreatePumpData(), 0)!.Id
            .Should().NotBe(CareLinkDeviceStatusMapper.Map(later, 0)!.Id);
    }

    [Fact]
    public void Map_GivesAGuardianWithNoSerialAStableId()
    {
        CareLinkDeviceStatusMapper.Map(CreateGuardianData(), 0)!.Id
            .Should().Be(CareLinkDeviceStatusMapper.Map(CreateGuardianData(), 0)!.Id);
    }

    [Theory]
    [InlineData("AUTO_BASAL", "Automatic")]
    [InlineData("SAFE_BASAL", "Automatic")]
    [InlineData("MANUAL", "Manual")]
    [InlineData("SOME_UNKNOWN_STATE", "Manual")]
    public void Map_SetsPumpMode_FromTherapyAlgorithmShieldState(string shieldState, string expectedMode)
    {
        var data = CreatePumpData();
        data.TherapyAlgorithmState = new CareLinkTherapyAlgorithmState { AutoModeShieldState = shieldState };

        var result = MapStatus(data);

        result!.Pump!.PumpMode.Should().Be(expectedMode);
    }

    [Fact]
    public void Map_LeavesPumpModeNull_WhenNoTherapyAlgorithmState()
    {
        var data = CreatePumpData();

        var result = MapStatus(data);

        result!.Pump!.PumpMode.Should().BeNull();
    }

    [Fact]
    public void Map_ActiveInsulinWithNoAmount_StoresNoIob()
    {
        var data = CreatePumpData();
        data.ActiveInsulin = new CareLinkActiveInsulin { Amount = null, Datetime = "2024-01-15T14:30:00" };

        MapStatus(data)!.Pump!.Iob?.Iob.Should().BeNull();
    }

    [Fact]
    public void Map_ActiveInsulinWithAnAmountOfZero_StoresZeroIob()
    {
        var data = CreatePumpData();
        data.ActiveInsulin = new CareLinkActiveInsulin { Amount = 0, Datetime = "2024-01-15T14:30:00" };

        MapStatus(data)!.Pump!.Iob!.Iob.Should().Be(0);
    }

    [Fact]
    public void Map_NonGuardian_PopulatesPumpStatusWithBatteryReservoirAndIob()
    {
        var data = CreatePumpData();
        var result = MapStatus(data);

        result.Should().NotBeNull();
        result!.Pump.Should().NotBeNull();
        result.Pump!.Battery.Should().NotBeNull();
        result.Pump.Battery!.Percent.Should().Be(85);
        result.Pump.Reservoir.Should().Be(150.5);
        result.Pump.Iob.Should().NotBeNull();
        result.Pump.Iob!.Iob.Should().Be(2.5);
        result.Pump.Manufacturer.Should().Be("Medtronic");
    }

    [Fact]
    public void Map_NonGuardian_SetsUploaderBatteryFromConduit()
    {
        var data = CreatePumpData();
        var result = MapStatus(data);

        result!.Uploader.Should().NotBeNull();
        result.Uploader!.Battery.Should().Be(72);
    }

    [Fact]
    public void Map_Guardian_OmitsPumpStatus()
    {
        var data = CreateGuardianData();
        var result = MapStatus(data);

        result.Should().NotBeNull();
        result!.Pump.Should().BeNull();
    }

    [Fact]
    public void Map_Guardian_SetsUploaderBatteryFromMedicalDevice()
    {
        var data = CreateGuardianData();
        var result = MapStatus(data);

        result!.Uploader.Should().NotBeNull();
        result.Uploader!.Battery.Should().Be(90);
    }

    [Fact]
    public void Map_CarriesSensorLifeCalibrationAndTransmitterBatteryOnTheCgm()
    {
        var data = CreatePumpData();
        data.CgmInfo = new CareLinkCgmInfo { SensorType = "DURABLE" };
        data.SensorDurationMinutes = 6266;
        data.CalibStatus = "LESS_THAN_TWELVE_HRS";
        data.GstBatteryLevel = 92;

        var cgm = MapStatus(data)!.Cgm!;

        cgm.SessionTimeRemaining.Should().Be(6266);
        cgm.CalibrationStatus.Should().Be("LESS_THAN_TWELVE_HRS");
        cgm.TransmitterBattery.Should().Be(92);
    }

    [Theory]
    [InlineData(65535, null)]
    [InlineData(-1, null)]
    [InlineData(0, 0)]
    public void Map_ReadsSensorLifeLeft_WithTheUnknownMarkerAsNoReading(int minutes, int? expected)
    {
        var data = CreatePumpData();
        data.CgmInfo = new CareLinkCgmInfo { SensorType = "DURABLE" };
        data.SensorDurationMinutes = minutes;

        MapStatus(data)!.Cgm!.SessionTimeRemaining.Should().Be(expected);
    }

    [Fact]
    public void Map_KeepsReservoirPercentAsExtendedPumpData_WithoutDeviceInformation()
    {
        var data = CreatePumpData();
        data.ReservoirLevelPercent = 33;

        var extended = MapStatus(data)!.Pump!.Extended;

        extended.Should().ContainKey("reservoirLevelPercent").WhoseValue.Should().Be(33);
    }

    /// <summary>A 0 is no level (<see cref="CareLinkLevels"/>), and the rest of the upload is stored as it came.</summary>
    [Fact]
    public void Map_StoresNoLevelOfZero()
    {
        var data = CreatePumpData();
        data.CgmInfo = new CareLinkCgmInfo { SensorType = "DURABLE" };
        data.MedicalDeviceBatteryLevelPercent = 0;
        data.ReservoirRemainingUnits = 0;
        data.ReservoirLevelPercent = 0;
        data.ConduitBatteryLevel = 0;
        data.GstBatteryLevel = 0;

        var status = MapStatus(data)!;

        status.Pump!.Battery!.Percent.Should().BeNull();
        status.Pump.Reservoir.Should().BeNull();
        status.Pump.Extended?.Should().NotContainKey("reservoirLevelPercent");
        status.Uploader!.Battery.Should().BeNull();
        status.Cgm!.TransmitterBattery.Should().BeNull();
        status.Pump.Iob!.Iob.Should().Be(2.5);
        status.Pump.Clock.Should().NotBeNull();
    }

    [Fact]
    public void Map_StoresTheSmallestLevelAboveZero()
    {
        var data = CreatePumpData();
        data.MedicalDeviceBatteryLevelPercent = 1;
        data.ReservoirRemainingUnits = 0.1;

        var pump = MapStatus(data)!.Pump!;

        pump.Battery!.Percent.Should().Be(1);
        pump.Reservoir.Should().Be(0.1);
    }

    [Fact]
    public void Map_Guardian_StoresNoPhoneLevelOfZero()
    {
        var data = CreateGuardianData();
        data.MedicalDeviceBatteryLevelPercent = 0;

        MapStatus(data)!.Uploader!.Battery.Should().BeNull();
    }

    [Fact]
    public void Map_CarriesLinkStatesAndPhoneBatteryStatusOnTheConnectBlock()
    {
        var data = CreatePumpData();
        data.PumpCommunicationState = true;
        data.GstCommunicationState = false;
        data.ConduitBatteryStatus = "HIGH";

        var connect = System.Text.Json.JsonSerializer.SerializeToElement(MapStatus(data)!.Connect);

        connect.GetProperty("pumpCommunicationState").GetBoolean().Should().BeTrue();
        connect.GetProperty("gstCommunicationState").GetBoolean().Should().BeFalse();
        connect.GetProperty("conduitBatteryStatus").GetString().Should().Be("HIGH");
    }

    /// <summary>
    /// CareLink writes the pump's wall clock with a zero offset. The pump mode and suspend spans
    /// start at the pump clock, so a clock read as it stands moved every one of them by the pump's
    /// offset: an hour late in Central Europe in winter, as a captured 780G showed.
    /// </summary>
    [Theory]
    [InlineData("2026-11-30T18:59:00.418-00:00", 2026, 11, 30, 17, 59, "2026-11-30T18:59:00.418+01:00")]
    [InlineData("2026-11-30T18:59:00.418", 2026, 11, 30, 17, 59, "2026-11-30T18:59:00.418+01:00")]
    [InlineData("2026-07-01T09:15:00.000-00:00", 2026, 7, 1, 16, 15, "2026-07-01T09:15:00.000-07:00")]
    [InlineData("2026-07-01T16:15:00.000Z", 2026, 7, 1, 16, 15, "2026-07-01T16:15:00.000+00:00")]
    public void Map_WritesThePumpClockAndIobTimeAsTheInstantsTheyName(
        string pumpTime, int year, int month, int day, int hour, int minute, string expected)
    {
        var data = CreatePumpData();
        data.MedicalDeviceTime = pumpTime;
        data.CurrentServerTime = new DateTimeOffset(year, month, day, hour, minute, 20, TimeSpan.Zero)
            .ToUnixTimeMilliseconds();
        data.ActiveInsulin = new CareLinkActiveInsulin { Amount = 1.2, Datetime = pumpTime };

        var result = MapStatus(data)!;

        result.Pump!.Clock.Should().Be(expected);
        result.Pump.Iob!.Timestamp.Should().Be(expected);
        DateTimeOffset.Parse(result.Pump.Clock!, System.Globalization.CultureInfo.InvariantCulture)
            .ToUnixTimeMilliseconds().Should().Be(result.Mills, "the clock names the status's own instant");
    }

    /// <summary>
    /// A pump whose date is a day out, or a response with no server time, gives an offset no
    /// <see cref="DateTimeOffset"/> holds; the status is still mapped, its clock the instant it is dated.
    /// </summary>
    [Theory]
    [InlineData("2026-11-30T18:59:00.418-00:00", 2026, 11, 29, 17, 59)]
    [InlineData("2026-11-30T18:59:00.418-00:00", 2026, 12, 1, 17, 59)]
    [InlineData("2026-11-30T18:59:00.418-00:00", 2026, 11, 30, 2, 0)]
    [InlineData("2026-11-30T18:59:00.418-00:00", 2026, 11, 30, 3, 59)]
    public void Map_WithAPumpOffsetBeyondFourteenHours_WritesThePumpClockInUtc(
        string pumpTime, int year, int month, int day, int hour, int minute)
    {
        var data = CreatePumpData();
        data.MedicalDeviceTime = pumpTime;
        data.CurrentServerTime = new DateTimeOffset(year, month, day, hour, minute, 20, TimeSpan.Zero)
            .ToUnixTimeMilliseconds();
        data.ActiveInsulin = new CareLinkActiveInsulin { Amount = 1.2, Datetime = pumpTime };

        var result = MapStatus(data)!;

        result.Pump!.Clock.Should().EndWith("+00:00");
        result.Pump.Iob!.Timestamp.Should().Be(result.Pump.Clock);
        DateTimeOffset.Parse(result.Pump.Clock!, System.Globalization.CultureInfo.InvariantCulture)
            .ToUnixTimeMilliseconds().Should().Be(result.Mills, "the clock names the status's own instant");
    }

    [Fact]
    public void Map_WithAnUnreadablePumpTime_WritesNoPumpClock()
    {
        var data = CreatePumpData();
        data.MedicalDeviceTime = "not a time";

        MapStatus(data)!.Pump!.Clock.Should().BeNull();
    }

    [Fact]
    public void Map_SetsDeviceNameCorrectly()
    {
        var data = CreatePumpData();
        var result = MapStatus(data);

        result!.Device.Should().Be("CareLink BLE");
    }

    [Fact]
    public void Map_ReturnsNull_WhenDataIsNull()
    {
        MapStatus(null).Should().BeNull();
    }

    [Fact]
    public void Map_NonGuardian_PopulatesPumpModelAndSerialForRegistration()
    {
        var data = CreatePumpData();
        data.PumpModelNumber = "MMT-1885";
        data.MedicalDeviceSerialNumber = "NG4304436H";

        var result = MapStatus(data);

        result!.Pump!.Model.Should().Be("MMT-1885");
        result.Pump.Serial.Should().Be("NG4304436H");
    }

    [Fact]
    public void Map_WithSensorType_RegistersCgmWithGuardianModel()
    {
        var data = CreatePumpData();
        data.SensorState = "NO_ERROR_MESSAGE";
        data.CgmInfo = new CareLinkCgmInfo { SensorType = "DURABLE" };

        var result = MapStatus(data);

        result!.Cgm.Should().NotBeNull();
        result.Cgm!.Manufacturer.Should().Be("Medtronic");
        result.Cgm.Model.Should().Be("Guardian (DURABLE)");
    }

    [Fact]
    public void Map_WithSensorStateButNoCgmInfo_RegistersGenericGuardian()
    {
        var data = CreatePumpData();
        data.SensorState = "NO_ERROR_MESSAGE";

        var result = MapStatus(data);

        result!.Cgm.Should().NotBeNull();
        result.Cgm!.Model.Should().Be("Guardian");
    }

    [Fact]
    public void Map_WithNoSensorPresent_OmitsCgm()
    {
        var data = CreatePumpData();
        data.SensorState = null;
        data.CgmInfo = null;

        var result = MapStatus(data);

        result!.Cgm.Should().BeNull();
    }

    [Fact]
    public void Map_WithSuspendedFlag_SetsPumpSuspended()
    {
        var data = CreatePumpData();
        data.MedicalDeviceSuspended = true;

        var result = MapStatus(data);

        result!.Pump!.Status!.Suspended.Should().BeTrue();
    }

    [Fact]
    public void Map_WithGstBattery_SetsCgmTransmitterBattery()
    {
        var data = CreatePumpData();
        data.SensorState = "NO_ERROR_MESSAGE";
        data.GstBatteryLevel = 71;

        var result = MapStatus(data);

        result!.Cgm!.TransmitterBattery.Should().Be(71);
    }

    [Fact]
    public void Map_WithDeviceInformation_PrefersModelNumberAndCapturesFirmware()
    {
        var data = CreatePumpData();
        data.PumpModelNumber = "MMT-1885";
        data.MedicalDeviceInformation = new CareLinkMedicalDeviceInformation
        {
            ModelNumber = "MMT-1885",
            FirmwareRevision = "18.12.3",
            HardwareRevision = "A2.01",
        };

        var result = MapStatus(data);

        result!.Pump!.Model.Should().Be("MMT-1885");
        result.Pump.Extended.Should().ContainKey("firmwareRevision");
        result.Pump.Extended!["firmwareRevision"].Should().Be("18.12.3");
    }

    private static Nocturne.Core.Models.DeviceStatus? MapStatus(CareLinkData? data) =>
        CareLinkDeviceStatusMapper.Map(
            data,
            data is null
                ? 0
                : CareLinkPumpOffset.Resolve(data.MedicalDeviceTime, data.CurrentServerTime, null)?.Ms ?? 0);

    [Fact]
    public void Map_WithNoWordOnSuspension_DoesNotSayThePumpDelivers()
    {
        CareLinkDeviceStatusMapper.Map(new CareLinkData { MedicalDeviceFamily = "NGP", CurrentServerTime = 1767261600000 }, 0)!
            .Pump!.Status.Should().BeNull();
    }

    [Fact]
    public void Map_WithNoPumpTime_DatesTheStatusByTheServer()
    {
        CareLinkDeviceStatusMapper.Map(
                new CareLinkData { CurrentServerTime = 1767261600000, LastMedicalDeviceDataUpdateServerTime = 1767258000000 }, 0)!
            .Mills.Should().Be(1767261600000);
    }
}
