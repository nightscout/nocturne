using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class DeviceEventSerializationTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    [Fact]
    public void RecordedEvent_OmitsIsInferred()
    {
        var json = JsonSerializer.Serialize(
            new DeviceEvent { EventType = DeviceEventType.SensorStart },
            Options
        );

        JsonDocument.Parse(json).RootElement.TryGetProperty("isInferred", out _).Should().BeFalse();
    }

    [Fact]
    public void InferredEvent_WritesIsInferredTrue()
    {
        var json = JsonSerializer.Serialize(
            new DeviceEvent
            {
                EventType = DeviceEventType.SensorStart,
                IsInferred = true,
            },
            Options
        );

        JsonDocument.Parse(json).RootElement.GetProperty("isInferred").GetBoolean().Should().BeTrue();
    }

    /// <summary>
    /// Every field a renewing event, the body an upload is answered with, writes. A new one breaks an
    /// uploader on an older generated SDK, for the reason <see cref="DeviceEvent.IsInferred"/> gives.
    /// </summary>
    [Theory]
    [InlineData(DeviceEventType.SensorStart)]
    [InlineData(DeviceEventType.SiteChange)]
    [InlineData(DeviceEventType.ReservoirChange)]
    [InlineData(DeviceEventType.PumpBatteryChange)]
    public void RenewingEvent_WritesOnlyTheFieldsOlderUploadersKnow(DeviceEventType type)
    {
        var json = JsonSerializer.Serialize(new DeviceEvent { EventType = type }, Options);

        JsonDocument.Parse(json).RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
        [
            "id", "timestamp", "mills", "utcOffset", "device", "app", "dataSource", "correlationId", "legacyId",
            "createdAt", "modifiedAt", "additionalProperties", "deviceId", "patientDeviceId", "eventType", "notes",
            "syncIdentifier",
        ]);
    }
}
