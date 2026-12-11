using Nocturne.Core.Clinical.Treatments;

namespace Nocturne.Core.Clinical.Tests.Treatments;

public class DeviceReportedValuesTests
{
    private const long Minute = 60 * 1000;
    private const long At = 1_705_312_800_000;

    [Theory]
    [InlineData(true, At + 5 * Minute)]
    [InlineData(false, At)]
    public void A_live_window_reaches_past_now_by_the_clock_skew_tolerance(bool live, long to) =>
        DeviceReportedValues.Window(At, live).Should().Be((At - 30 * Minute, to));

    [Fact]
    public void An_undated_iob_of_an_older_status_does_not_beat_a_dated_one()
    {
        var dated = new DeviceReading(At - 10 * Minute, DeviceSource.Aps, 1.0, IobMills: At - 10 * Minute, Name: DeviceReading.OpenApsName);
        var undated = new DeviceReading(At - 20 * Minute, DeviceSource.Aps, 2.0, Name: DeviceReading.OpenApsName);

        var chosen = new DeviceReadings([undated, dated], []).At(At, live: false).Iob;

        chosen.Should().Be(dated);
    }

    [Fact]
    public void An_undated_iob_is_dated_by_its_status()
    {
        var undated = new DeviceReading(At - 20 * Minute, DeviceSource.Aps, 2.0);

        undated.IobTime.Should().Be(At - 20 * Minute);
    }

    [Fact]
    public void An_undated_aps_iob_beats_an_uncorrelated_pump_iob_of_the_same_time()
    {
        var pump = new DeviceReading(At - 5 * Minute, DeviceSource.Pump, 1.0, Name: "Pump");
        var undated = new DeviceReading(At - 5 * Minute, DeviceSource.Aps, 2.0, Name: DeviceReading.OpenApsName);

        new DeviceReadings([undated], [pump]).At(At, live: false).Iob.Should().Be(undated);
    }

    [Fact]
    public void Two_cobs_computed_at_one_time_go_to_the_later_status()
    {
        var earlier = new DeviceReading(At - 6 * Minute, DeviceSource.Aps, 1.0, Cob: 10, CobMills: At - 7 * Minute);
        var later = new DeviceReading(At - 4 * Minute, DeviceSource.Aps, 1.0, Cob: 20, CobMills: At - 7 * Minute);

        new DeviceReadings([earlier, later], []).At(At, live: false).Cob.Should().Be(later);
    }
}
