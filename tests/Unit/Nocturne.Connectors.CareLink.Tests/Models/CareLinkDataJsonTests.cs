using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.CareLink.Mappers;
using Nocturne.Core.Models.V4;
using System.Text.Json;
using FluentAssertions;
using Nocturne.Connectors.CareLink.Models;
using Nocturne.Connectors.Core.Utilities;
using Xunit;

namespace Nocturne.Connectors.CareLink.Tests.Models;

public class CareLinkDataJsonTests
{
    [Theory]
    [InlineData("bgUnits")]
    [InlineData("bgunits")]
    [InlineData("BGUNITS")]
    public void Deserialize_BindsBgUnits_WhateverTheCasing(string key)
    {
        var json = $"{{\"{key}\":\"MMOL/L\"}}";

        var data = JsonSerializer.Deserialize<CareLinkData>(json, JsonDefaults.CaseInsensitive);

        data!.BgUnits.Should().Be("MMOL/L");
    }

    [Fact]
    public void Deserialize_BindsTheDeviceHealthFields()
    {
        const string json = """
            {
              "sensorDurationMinutes": 6266,
              "reservoirLevelPercent": 33,
              "pumpCommunicationState": true,
              "gstCommunicationState": true
            }
            """;

        var data = JsonSerializer.Deserialize<CareLinkData>(json, JsonDefaults.CaseInsensitive)!;

        data.SensorDurationMinutes.Should().Be(6266);
        data.ReservoirLevelPercent.Should().Be(33);
        data.PumpCommunicationState.Should().BeTrue();
        data.GstCommunicationState.Should().BeTrue();
        data.PatientData.Should().BeNull();
    }

    [Fact]
    public void Deserialize_MarksThePatientDataFormat()
    {
        var data = JsonSerializer.Deserialize<CareLinkData>(
            """{"metadata":{},"patientData":{"pumpBatteryLevelPercent":100}}""", JsonDefaults.CaseInsensitive)!;

        data.PatientData.Should().NotBeNull();
        data.MedicalDeviceBatteryLevelPercent.Should().BeNull();
    }

    /// <summary>
    /// Every CareLink model must be usable with the connector's case-insensitive options. Two
    /// <see cref="System.Text.Json.Serialization.JsonPropertyNameAttribute"/> values that differ
    /// only in case are the same property name to System.Text.Json, and it throws while building
    /// the type's metadata — before any response body is read. That takes out every endpoint at
    /// once and surfaces only as a generic "endpoint unavailable" warning.
    /// </summary>
    [Fact]
    public void CareLinkModels_HaveNoCaseInsensitivePropertyNameCollisions()
    {
        var models = typeof(CareLinkData).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false, IsPublic: true }
                        && !t.IsGenericTypeDefinition
                        && t.Namespace == typeof(CareLinkData).Namespace)
            .ToList();

        models.Should().NotBeEmpty();

        foreach (var model in models)
        {
            var buildMetadata = () => JsonDefaults.CaseInsensitive.GetTypeInfo(model);
            buildMetadata.Should().NotThrow(
                $"{model.Name} must deserialize under the connector's case-insensitive options");
        }
    }

    /// <summary>
    /// The doses and the pump state of a payload, under the names CareLink writes them. The insulin on board carries a
    /// time of its own, older than the pump's.
    /// </summary>
    [Fact]
    public void Deserialize_BindsTheDosesAndThePumpState()
    {
        var data = JsonSerializer.Deserialize<CareLinkData>("""
            {
              "medicalDeviceFamily": "NGP",
              "sMedicalDeviceTime": "2026-06-10T12:00:00",
              "medicalDeviceSuspended": true,
              "therapyAlgorithmState": { "autoModeShieldState": "AUTO_BASAL" },
              "activeInsulin": { "datetime": "2026-06-10T11:40:00", "amount": 1.25 },
              "lastSG": { "sg": 120, "datetime": "2026-06-10T12:00:00", "kind": "SG" },
              "lastSGTrend": "DOWN",
              "sgs": [{ "sg": 120, "datetime": "2026-06-10T12:00:00", "kind": "SG" }],
              "markers": [
                { "type": "INSULIN", "dateTime": "2026-06-10T11:00:00", "id": 1, "bolusType": "DUAL", "activationType": "MANUAL",
                  "programmedFastAmount": 1, "deliveredFastAmount": 1,
                  "programmedExtendedAmount": 3, "deliveredExtendedAmount": 3, "programmedDuration": 90 },
                { "type": "INSULIN", "dateTime": "2026-06-10T11:30:00", "id": 2, "bolusType": "FAST", "activationType": "AUTOCORRECTION",
                  "programmedFastAmount": 0.3, "deliveredFastAmount": 0.3, "programmedDuration": 0 }
              ]
            }
            """, JsonDefaults.CaseInsensitive)!;

        CareLinkTreatmentMapper.MapBoluses(data, pumpOffsetMs: 0)
            .Select(bolus => (bolus.Insulin, bolus.Programmed, bolus.Duration, bolus.Automatic))
            .Should().Equal((4, 4, 90, false), (0.3, 0.3, null, true));
        new CareLinkSensorGlucoseMapper(NullLogger.Instance).Map(data, pumpOffsetMs: 0)
            .Should().ContainSingle().Which.Direction.Should().Be(GlucoseDirection.SingleDown);
        var pump = CareLinkDeviceStatusMapper.Map(data, pumpOffsetMs: 0)!.Pump!;
        pump.Status!.Suspended.Should().BeTrue();
        pump.PumpMode.Should().Be("Automatic");
        pump.Iob!.Iob.Should().Be(1.25);
        DateTimeOffset.Parse(pump.Iob.Timestamp!, CultureInfo.InvariantCulture)
            .Should().Be(new DateTimeOffset(2026, 6, 10, 11, 40, 0, TimeSpan.Zero));
    }
}
