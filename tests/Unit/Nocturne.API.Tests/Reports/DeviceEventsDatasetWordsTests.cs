using FluentAssertions;
using Nocturne.API.Reports.Datasets;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Reports;

[Trait("Category", "Unit")]
public class DeviceEventsDatasetWordsTests
{
    // Mirror of device-event-types.test.ts ("words every kind as the report lanes do"): a change to one side fails until the other follows.
    private static readonly Dictionary<DeviceEventType, string> Expected = new()
    {
        [DeviceEventType.SensorStart] = "Sensor start",
        [DeviceEventType.SensorChange] = "Sensor change",
        [DeviceEventType.SensorStop] = "Sensor stop",
        [DeviceEventType.SiteChange] = "Site change",
        [DeviceEventType.InsulinChange] = "Insulin change",
        [DeviceEventType.PumpBatteryChange] = "Pump battery change",
        [DeviceEventType.PodChange] = "Pod change",
        [DeviceEventType.ReservoirChange] = "Reservoir change",
        [DeviceEventType.CannulaChange] = "Cannula change",
        [DeviceEventType.TransmitterSensorInsert] = "Transmitter and sensor insert",
        [DeviceEventType.PodActivated] = "Pod start",
        [DeviceEventType.PodDeactivated] = "Pod stop",
        [DeviceEventType.PumpSuspend] = "Pump suspend",
        [DeviceEventType.PumpResume] = "Pump resume",
        [DeviceEventType.Priming] = "Priming",
        [DeviceEventType.TubePriming] = "Tube priming",
        [DeviceEventType.NeedlePriming] = "Needle priming",
        [DeviceEventType.Rewind] = "Rewind",
        [DeviceEventType.DateChanged] = "Pump date change",
        [DeviceEventType.TimeChanged] = "Pump time change",
        [DeviceEventType.BolusMaxChanged] = "Maximum bolus change",
        [DeviceEventType.BasalMaxChanged] = "Maximum basal change",
        [DeviceEventType.ProfileSwitch] = "Profile switch",
        [DeviceEventType.Unknown] = "Unknown device event",
    };

    [Fact]
    public void EveryKindHasItsWords()
    {
        Expected.Keys.Should().BeEquivalentTo(Enum.GetValues<DeviceEventType>());
        foreach (var (type, words) in Expected)
            DeviceEventsDataset.Words(type).Should().Be(words);
    }

    [Fact]
    public void AnUndefinedKind_Throws() =>
        FluentActions.Invoking(() => DeviceEventsDataset.Words((DeviceEventType)999))
            .Should().Throw<ArgumentOutOfRangeException>();
}
