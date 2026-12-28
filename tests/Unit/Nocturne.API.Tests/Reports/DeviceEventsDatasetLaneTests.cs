using FluentAssertions;
using Nocturne.API.Reports.Datasets;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Reports;

[Trait("Category", "Unit")]
public class DeviceEventsDatasetLaneTests
{
    [Theory]
    [InlineData(DeviceEventType.SensorStart, "Sensor")]
    [InlineData(DeviceEventType.SensorChange, "Sensor")]
    [InlineData(DeviceEventType.SensorStop, "Sensor")]
    [InlineData(DeviceEventType.TransmitterSensorInsert, "Sensor")]
    [InlineData(DeviceEventType.SiteChange, "Site")]
    [InlineData(DeviceEventType.CannulaChange, "Site")]
    [InlineData(DeviceEventType.PodChange, "Site")]
    [InlineData(DeviceEventType.PodActivated, "Site")]
    [InlineData(DeviceEventType.PodDeactivated, "Site")]
    [InlineData(DeviceEventType.InsulinChange, "Site")]
    [InlineData(DeviceEventType.ReservoirChange, "Site")]
    [InlineData(DeviceEventType.Rewind, "Site")]
    [InlineData(DeviceEventType.Priming, "Site")]
    [InlineData(DeviceEventType.TubePriming, "Site")]
    [InlineData(DeviceEventType.NeedlePriming, "Site")]
    [InlineData(DeviceEventType.PumpBatteryChange, "Pump")]
    [InlineData(DeviceEventType.PumpSuspend, "Pump")]
    [InlineData(DeviceEventType.PumpResume, "Pump")]
    [InlineData(DeviceEventType.DateChanged, "Pump")]
    [InlineData(DeviceEventType.TimeChanged, "Pump")]
    [InlineData(DeviceEventType.BolusMaxChanged, "Pump")]
    [InlineData(DeviceEventType.BasalMaxChanged, "Pump")]
    [InlineData(DeviceEventType.ProfileSwitch, null)]
    [InlineData(DeviceEventType.Unknown, null)]
    public void EveryKindHasItsLane(DeviceEventType type, string? lane) =>
        (DeviceEventsDataset.GroupOf(type)?.ToString()).Should().Be(lane);
}
