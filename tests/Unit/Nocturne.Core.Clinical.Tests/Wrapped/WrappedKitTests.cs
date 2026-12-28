using Nocturne.Core.Clinical.Wrapped;
using static Nocturne.Core.Clinical.Tests.Wrapped.WrappedTherapyFixtures;

namespace Nocturne.Core.Clinical.Tests.Wrapped;

public class WrappedKitTests
{
    private static readonly long From = At(0, 0);
    private static readonly long To = At(30, 0);

    [Fact]
    public void A_change_and_a_start_of_one_sensor_count_once_and_site_changes_merge_the_same_way()
    {
        var result = WrappedKit.Calculate(
        [
            Event(At(1, 8), DeviceEventType.SensorChange),
            Event(At(1, 9, 30), DeviceEventType.SensorStart),
            Event(At(11, 8), DeviceEventType.SensorStart),
            Event(At(11, 8, 5), DeviceEventType.SensorStart),
            Event(At(2, 20), DeviceEventType.PodChange),
            Event(At(2, 20, 30), DeviceEventType.PodActivated),
            Event(At(5, 20), DeviceEventType.CannulaChange),
            Event(At(8, 20), DeviceEventType.SiteChange),
            Event(At(9, 20), DeviceEventType.InsulinChange),
        ], From, To);

        result.Should().Be(new WrappedKitResult(2, 3));
    }

    [Fact]
    public void A_transmitter_and_sensor_insert_is_not_a_sensor_renewal()
    {
        var result = WrappedKit.Calculate(
        [
            Event(At(1, 8), DeviceEventType.SensorStart),
            Event(At(11, 8), DeviceEventType.TransmitterSensorInsert),
        ], From, To);

        result.Should().Be(new WrappedKitResult(1, 0));
    }

    [Fact]
    public void A_sensor_whose_first_record_is_before_the_window_is_not_counted_in_it()
    {
        var result = WrappedKit.Calculate(
        [
            Event(From - Hour, DeviceEventType.SensorChange),
            Event(From + 30 * Minute, DeviceEventType.SensorStart),
            Event(At(10, 8), DeviceEventType.SensorStart),
            Event(To, DeviceEventType.SensorStart),
        ], From, To);

        result.Should().Be(new WrappedKitResult(1, 0));
    }

    [Fact]
    public void No_sensor_does_not_qualify_even_with_site_changes() =>
        WrappedKit.Calculate([Event(At(3, 8), DeviceEventType.SiteChange)], From, To).Should().BeNull();
}
