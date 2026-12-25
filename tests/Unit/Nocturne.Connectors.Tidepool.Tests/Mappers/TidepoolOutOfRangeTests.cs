using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Tidepool.Mappers;
using Nocturne.Connectors.Tidepool.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Tidepool.Tests.Mappers;

public class TidepoolOutOfRangeTests
{
    [Theory]
    [InlineData(39, """[{"code":"bg/out-of-range","value":"low","threshold":40}]""", SensorRangeSide.Below)]
    [InlineData(401, """[{"code":"other/note","value":7},null,{"code":"bg/out-of-range","value":"high","threshold":400}]""", SensorRangeSide.Above)]
    [InlineData(401, """[{"code":"bg/out-of-range","value":400}]""", null)]
    [InlineData(401, """[{"code":"other/note","value":"high"}]""", null)]
    [InlineData(401, "null", null)]
    public void OnlyWhatTheUploaderAnnotated_SaysThatAReadingWasPastTheRange(double value, string annotations, SensorRangeSide? side)
    {
        var datum = JsonSerializer.Deserialize<TidepoolBgValue>(
            $$"""{"id":"a","type":"cbg","units":"mg/dL","time":"2026-05-01T00:00:00Z","value":{{value}},"annotations":{{annotations}}}""")!;

        var reading = new TidepoolSensorGlucoseMapper(NullLogger.Instance, "tidepool").MapBgValues([datum]).Single();

        reading.OutsideSensorRange.Should().Be(side);
        reading.Mgdl.Should().Be(value);
    }
}
