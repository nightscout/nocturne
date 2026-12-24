using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.CareLink.Mappers;
using Nocturne.Connectors.CareLink.Models;
using Nocturne.Connectors.CareLink.Utilities;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.CareLink.Tests.Mappers;

public class CareLinkSensorGlucoseMapperTests
{
    private readonly CareLinkSensorGlucoseMapper _mapper = new(NullLogger.Instance);

    private static CareLinkData CreateTestData(int sgValue = 120, string? bgUnits = null) => new()
    {
        Sgs =
        [
            new CareLinkSensorGlucose { Sg = sgValue, Datetime = "2024-01-15T14:30:00", Kind = "SG" },
            new CareLinkSensorGlucose { Sg = 115, Datetime = "2024-01-15T14:25:00", Kind = "SG" },
        ],
        LastSG = new CareLinkSensorGlucose { Sg = sgValue, Datetime = "2024-01-15T14:30:00", Kind = "SG" },
        LastSGTrend = "UP",
        MedicalDeviceTime = "2024-01-15T14:30:00",
        CurrentServerTime = new DateTimeOffset(2024, 1, 15, 13, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
        MedicalDeviceFamily = "BLE",
        BgUnits = bgUnits,
    };

    [Fact]
    public void Map_ReturnsSensorGlucoseRecords_FilteringZeroValues()
    {
        var data = CreateTestData();
        data.Sgs!.Add(new CareLinkSensorGlucose { Sg = 0, Datetime = "2024-01-15T14:20:00", Kind = "SG" });

        var result = MapSgs(data);

        result.Should().HaveCount(2);
        result.Should().OnlyContain(sg => sg.Mgdl > 0);
    }

    [Fact]
    public void Map_StoresTheUtcInstant_ForAPumpInAHalfHourZone()
    {
        var data = CreateTestData();
        data.MedicalDeviceTime = "2024-01-15T23:00:00";
        data.CurrentServerTime = new DateTimeOffset(2024, 1, 15, 13, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        data.Sgs = [new CareLinkSensorGlucose { Sg = 120, Datetime = "2024-01-15T22:55:00", Kind = "SG" }];

        var result = MapSgs(data);

        result.Should().ContainSingle()
            .Which.Timestamp.Should().Be(new DateTime(2024, 1, 15, 13, 25, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void Map_AppliesTrendToMostRecentOnly()
    {
        var data = CreateTestData();
        var result = MapSgs(data);

        result[0].Direction.Should().Be(GlucoseDirection.SingleUp);
        result[1].Direction.Should().Be(GlucoseDirection.None);
    }

    [Fact]
    public void Map_SetsMgdlDirectly_WhenNoUnitsSpecified()
    {
        var data = CreateTestData(120);
        var result = MapSgs(data);
        result[0].Mgdl.Should().Be(120);
    }

    [Theory]
    [InlineData("mmol/L")]
    [InlineData("mg/dL")]
    [InlineData(null)]
    public void Map_TakesSgAsMgdl_WhateverTheDisplayUnitsAre(string? bgUnits)
    {
        // bgUnits is the account's display preference, not a unit for sg. sg is an int, so a value
        // in mmol/L could only ever arrive quantised to whole numbers.
        var data = CreateTestData(0, bgUnits);
        data.Sgs = [new CareLinkSensorGlucose { Sg = 126, Datetime = "2024-01-15T14:30:00", Kind = "SG" }];

        var result = MapSgs(data);

        result.Should().NotBeEmpty();
        result[0].Mgdl.Should().Be(126);
    }

    [Fact]
    public void Map_SetsDevice()
    {
        var data = CreateTestData();
        var result = MapSgs(data);

        result[0].Device.Should().Be("CareLink BLE");
    }

    [Fact]
    public void Map_ReturnsEmpty_WhenSgsNull()
    {
        var data = new CareLinkData { Sgs = null };
        MapSgs(data).Should().BeEmpty();
    }

    [Fact]
    public void Map_FiltersNonSgKinds()
    {
        var data = CreateTestData();
        data.Sgs!.Add(new CareLinkSensorGlucose { Sg = 100, Datetime = "2024-01-15T14:20:00", Kind = "Insulin" });

        var result = MapSgs(data);
        result.Should().HaveCount(2);
    }

    private List<SensorGlucose> MapSgs(CareLinkData data) =>
        _mapper.Map(data, CareLinkPumpOffset.Resolve(data.MedicalDeviceTime, data.CurrentServerTime, null)?.Ms ?? 0);

    [Fact]
    public void Map_GivesTheTrendToTheNewestReading_WhateverTheOrder_AndLeavesOutOnlyTheOneWhoseTimeDoesNotRead()
    {
        var data = CreateTestData();
        data.LastSG!.Datetime = "2024-01-15T14:25:00";
        data.Sgs =
        [
            new CareLinkSensorGlucose { Sg = 100, Datetime = "2024-01-15T14:20:00", Kind = "SG" },
            new CareLinkSensorGlucose { Sg = 105, Datetime = "2024-01-15T14:22:99", Kind = "SG" },
            new CareLinkSensorGlucose { Sg = 110, Datetime = "2024-01-15T14:25:00", Kind = "SG" },
        ];

        MapSgs(data).OrderBy(reading => reading.Timestamp).Select(reading => (reading.Mgdl, reading.Direction))
            .Should().Equal((100, GlucoseDirection.None), (110, GlucoseDirection.SingleUp));
    }

    /// <summary>
    /// The trend belongs to the reading CareLink names as its last. One it names that is not the newest usable
    /// reading, or that it does not name at all, gives no reading an arrow.
    /// </summary>
    [Theory]
    [InlineData("2024-01-15T14:35:00")]
    [InlineData("2024-01-15T14:25:00")]
    [InlineData("not a time")]
    [InlineData(null)]
    public void Map_GivesNoReadingTheTrend_WhenTheNewestIsNotTheOneCareLinkNamesAsItsLast(string? lastSgTime)
    {
        var data = CreateTestData();
        data.LastSG!.Datetime = lastSgTime;

        MapSgs(data).Should().HaveCount(2).And.OnlyContain(sg => sg.Direction == GlucoseDirection.None);
    }

    [Fact]
    public void Map_GivesNoReadingTheTrend_WhenThePayloadNamesNoLastReading()
    {
        var data = CreateTestData();
        data.LastSG = null;

        MapSgs(data).Should().HaveCount(2).And.OnlyContain(sg => sg.Direction == GlucoseDirection.None);
    }

    /// <summary>
    /// A pump in UTC+1 that uploaded at <paramref name="uploadedAt"/> (UTC), read at 13:30 UTC with
    /// <paramref name="pumpTime"/> on its clock.
    /// </summary>
    private static CareLinkData UploadedAt(string uploadedAt, string pumpTime, params (string Time, int Sg)[] readings) => new()
    {
        CurrentServerTime = Utc("13:30").ToUnixTimeMilliseconds(),
        LastMedicalDeviceDataUpdateServerTime = Utc(uploadedAt).ToUnixTimeMilliseconds(),
        MedicalDeviceTime = $"2024-01-15T{pumpTime}:00",
        Sgs = [.. readings.Select(r => new CareLinkSensorGlucose { Sg = r.Sg, Datetime = $"2024-01-15T{r.Time}:00", Kind = "SG" })],
    };

    private static DateTimeOffset Utc(string time) =>
        new(DateTime.Parse($"2024-01-15T{time}:00", System.Globalization.CultureInfo.InvariantCulture), TimeSpan.Zero);

    private (string[] Stored, string[] LeftOut) MapSilent(CareLinkData data)
    {
        var leftOut = new List<DateTime>();
        var stored = _mapper.Map(
            data, CareLinkPumpOffset.Resolve(data.MedicalDeviceTime, data.CurrentServerTime, null)!.Ms, leftOut);
        return ([.. stored.Select(r => $"{r.Timestamp:HH:mm}")], [.. leftOut.Select(t => $"{t:HH:mm}")]);
    }

    [Fact]
    public void Map_StoresEveryReadingOfASilentPump_WhenItsClockRanOn()
    {
        var (stored, leftOut) = MapSilent(
            UploadedAt("12:30", "14:30", ("13:28", 120), ("13:23", 118), ("01:00", 90)));

        stored.Should().Equal("12:28", "12:23", "00:00");
        leftOut.Should().BeEmpty();
    }

    /// <summary>
    /// The offset then holds the silence too, so every reading would be dated an hour late: also the one that
    /// would still come before the upload.
    /// </summary>
    [Fact]
    public void Map_StoresNoReadingOfASilentPump_WhenItsClockStoodStill()
    {
        var (stored, leftOut) = MapSilent(
            UploadedAt("12:30", "13:30", ("13:28", 120), ("13:23", 118), ("01:00", 90)));

        stored.Should().BeEmpty();
        leftOut.Should().Equal("13:28", "13:23", "01:00");
    }

    /// <summary>A reading with no value still shows how far the pump's clock had come.</summary>
    [Fact]
    public void Map_SeesAClockThatStoodStill_ByAReadingWithNoValue()
    {
        var (stored, leftOut) = MapSilent(UploadedAt("12:30", "13:30", ("13:28", 0), ("11:00", 118)));

        stored.Should().BeEmpty();
        leftOut.Should().Equal("11:00");
    }

    [Fact]
    public void Map_StoresNoReadingOfASilentPump_WhosePumpTimeDoesNotRead()
    {
        var data = UploadedAt("12:30", "14:30", ("13:28", 120));
        data.MedicalDeviceTime = null;

        var (stored, leftOut) = MapSilent(data);

        stored.Should().BeEmpty();
        leftOut.Should().ContainSingle();
    }

    /// <summary>A clock six minutes fast dates its last reading after the upload that brought it.</summary>
    [Fact]
    public void Map_LeavesOutOnlyTheReadingsOfASilentPumpDatedAfterItsLastUpload()
    {
        var (stored, leftOut) = MapSilent(
            UploadedAt("12:30", "14:36", ("13:35", 120), ("13:30", 118), ("13:25", 116)));

        stored.Should().Equal("12:30", "12:25");
        leftOut.Should().Equal("12:35");
    }

    /// <summary>A newest reading ten minutes younger than the last upload is a fast clock, one of eleven is not.</summary>
    [Theory]
    [InlineData("13:40", 1)]
    [InlineData("13:41", 0)]
    public void Map_TakesTheClockOfASilentPumpToBeUpToTenMinutesFast(string newest, int stored) =>
        MapSilent(UploadedAt("12:30", "14:30", (newest, 120), ("13:25", 116))).Stored.Should().HaveCount(stored);

    /// <summary>The arrow does not pass to the reading before the one that was left out.</summary>
    [Fact]
    public void Map_GivesNoReadingTheTrend_WhenTheLastOneIsLeftOut()
    {
        var data = UploadedAt("12:30", "14:36", ("13:35", 120), ("13:30", 118));
        data.LastSG = data.Sgs![0];
        data.LastSGTrend = "UP";

        MapSgs(data).Should().ContainSingle().Which.Direction.Should().Be(GlucoseDirection.None);
    }

    [Theory]
    [InlineData("13:10", true)]
    [InlineData("13:09", false)]
    public void Map_ChecksTheClockOnlyOfAPumpSilentForMoreThanTwentyMinutes(string uploadedAt, bool stores)
    {
        var (stored, _) = MapSilent(UploadedAt(uploadedAt, "14:30", ("14:29", 120)));

        stored.Should().HaveCount(stores ? 1 : 0);
    }

    [Fact]
    public void Map_StoresTheReadings_WhenThePayloadDoesNotSayWhenThePumpUploaded()
    {
        var data = UploadedAt("12:30", "14:30", ("14:29", 120));
        data.LastMedicalDeviceDataUpdateServerTime = 0;

        MapSilent(data).Stored.Should().Equal("13:29");
    }
}
