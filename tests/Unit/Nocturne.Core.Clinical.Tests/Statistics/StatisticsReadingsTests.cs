using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Statistics;

public class StatisticsReadingsTests
{
    private static readonly DateTime Start = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void The_counted_readings_leave_out_the_untrusted_ones_and_those_inside_the_exclusions()
    {
        SensorGlucose[] readings =
        [
            Reading(0), Reading(5), Reading(10), Reading(15), Reading(20), Reading(25, SensorGlucoseQuality.Invalid),
        ];
        var exclusions = IntervalSet.Of(Start.AddMinutes(5).ToMills(), Start.AddMinutes(15).ToMills());

        StatisticsReadings.Counted(readings, exclusions).Select(r => r.Timestamp)
            .Should().Equal([Start, Start.AddMinutes(15), Start.AddMinutes(20)], "an exclusion covers its start and not its end");
    }

    [Fact]
    public void No_exclusions_leave_out_only_the_untrusted_readings()
    {
        SensorGlucose[] readings = [Reading(0), Reading(5, SensorGlucoseQuality.Invalid)];

        StatisticsReadings.Counted(readings, IntervalSet.Empty).Should().Equal([readings[0]]);
    }

    private static SensorGlucose Reading(int minutes, SensorGlucoseQuality? quality = null) =>
        new() { Id = Guid.NewGuid(), Timestamp = Start.AddMinutes(minutes), Mgdl = 120, Quality = quality };
}
