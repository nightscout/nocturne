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
        data.Sgs =
        [
            new CareLinkSensorGlucose { Sg = 100, Datetime = "2024-01-15T14:20:00", Kind = "SG" },
            new CareLinkSensorGlucose { Sg = 105, Datetime = "2024-01-15T14:22:99", Kind = "SG" },
            new CareLinkSensorGlucose { Sg = 110, Datetime = "2024-01-15T14:25:00", Kind = "SG" },
        ];

        MapSgs(data).OrderBy(reading => reading.Timestamp).Select(reading => (reading.Mgdl, reading.Direction))
            .Should().Equal((100, GlucoseDirection.None), (110, GlucoseDirection.SingleUp));
    }
}
