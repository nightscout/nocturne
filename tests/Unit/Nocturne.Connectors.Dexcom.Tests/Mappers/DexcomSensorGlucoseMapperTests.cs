using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Dexcom.Mappers;
using Nocturne.Connectors.Dexcom.Models;
using Xunit;

namespace Nocturne.Connectors.Dexcom.Tests.Mappers;

public class DexcomSensorGlucoseMapperTests
{
    /// <summary>
    /// A null in Share's array is one malformed record. It is dropped before mapping, so the readings
    /// beside it still publish rather than the run failing on every cycle.
    /// </summary>
    [Fact]
    public void MapBatchData_NullEntry_MapsTheOthers()
    {
        DexcomEntry[] entries =
        [
            null!,
            new() { Value = 120, Wt = "Date(1781956800000)" },
            null!,
        ];

        var readings = new DexcomSensorGlucoseMapper(NullLogger.Instance).MapBatchData(entries);

        readings.Should().ContainSingle().Which.Mgdl.Should().Be(120);
    }

    /// <summary>The milliseconds are the instant. The offset beside them is where the reading was shown.</summary>
    [Theory]
    [InlineData("Date(1781956800000)")]
    [InlineData("Date(1781956800000-0700)")]
    [InlineData("/Date(1781956800000+0530)/")]
    public void MapBatchData_ReadsTheMillisecondsAsUtc_WhateverTheOffsetBesideThem(string wt)
    {
        DexcomEntry[] entries = [new() { Value = 120, Wt = wt }];

        var reading = new DexcomSensorGlucoseMapper(NullLogger.Instance).MapBatchData(entries).Should().ContainSingle().Subject;

        reading.Timestamp.Should().Be(new DateTime(2026, 6, 20, 12, 0, 0, DateTimeKind.Utc));
        reading.Timestamp.Kind.Should().Be(DateTimeKind.Utc);
    }
}
