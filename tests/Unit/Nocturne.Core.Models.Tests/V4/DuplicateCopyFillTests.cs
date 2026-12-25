using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

public class DuplicateCopyFillTests
{
    [Fact]
    public void A_field_the_primary_lacks_comes_from_the_first_copy_that_has_it()
    {
        var primary = new SensorGlucose { Mgdl = 121 };
        var lacking = new SensorGlucose { Mgdl = 118 };
        var trending = new SensorGlucose { Mgdl = 119, Direction = GlucoseDirection.Flat, TrendRate = 0.1, Rssi = -70 };
        var later = new SensorGlucose { Mgdl = 117, Direction = GlucoseDirection.FortyFiveUp };

        DuplicateCopyFill.Fill(primary, [lacking, trending, later]);

        primary.Direction.Should().Be(GlucoseDirection.Flat);
        primary.TrendRate.Should().Be(0.1);
        primary.Rssi.Should().Be(-70);
    }

    [Fact]
    public void A_field_both_have_keeps_the_primarys_value()
    {
        var primary = new SensorGlucose { Mgdl = 121, Noise = 1, Rssi = -60 };

        DuplicateCopyFill.Fill(primary, [new SensorGlucose { Mgdl = 118, Noise = 4, Rssi = -80 }]);

        primary.Mgdl.Should().Be(121);
        primary.Noise.Should().Be(1);
        primary.Rssi.Should().Be(-60);
    }

    [Fact]
    public void A_running_temp_basal_is_not_ended_by_a_copy()
    {
        var primary = new TempBasal { StartTimestamp = new DateTime(2026, 9, 3, 8, 0, 0, DateTimeKind.Utc), Rate = 1.2 };

        DuplicateCopyFill.Fill(primary, [new TempBasal
        {
            StartTimestamp = primary.StartTimestamp,
            EndTimestamp = primary.StartTimestamp.AddMinutes(30),
            Rate = 1.2,
            OriginEvidence = TempBasalOriginEvidence.Reported,
            ScheduledRate = 0.8,
            ExtendedBolusRate = 0.4,
        }]);

        primary.EndTimestamp.Should().BeNull("the device's own temp basal is still running");
        primary.OriginEvidence.Should().BeNull("how the copy's origin was decided says nothing of the primary's");
        primary.ExtendedBolusRate.Should().BeNull("a temp basal does not become a bolus by its copy");
        primary.ScheduledRate.Should().Be(0.8, "a field the upload left out is still filled");
    }

    [Fact]
    public void A_readings_quality_is_not_taken_from_a_copy()
    {
        var primary = new SensorGlucose { Mgdl = 121 };

        DuplicateCopyFill.Fill(primary, [new SensorGlucose
        {
            Mgdl = 118,
            Quality = SensorGlucoseQuality.Valid,
            SensorStatus = "G7:Errors/info2",
            OutsideSensorRange = SensorRangeSide.Above,
            Noise = 2,
        }]);

        primary.Quality.Should().BeNull();
        primary.SensorStatus.Should().BeNull();
        primary.OutsideSensorRange.Should().BeNull("the copy says it of its own value");
        primary.Noise.Should().Be(2);
    }

    [Fact]
    public void An_inferred_events_window_is_not_taken_from_a_copy()
    {
        var primary = new DeviceEvent { EventType = DeviceEventType.SiteChange };

        DuplicateCopyFill.Fill(primary, [new DeviceEvent
        {
            EventType = DeviceEventType.SiteChange,
            LatestPossibleMills = 1_788_000_000_000,
            Notes = "relay",
        }]);

        primary.LatestPossibleMills.Should().BeNull();
        primary.Notes.Should().Be("relay");
    }

    [Fact]
    public void What_names_the_record_or_its_source_is_never_filled()
    {
        var primary = new Bolus { Insulin = 2 };
        var copy = new Bolus
        {
            Insulin = 2,
            LegacyId = "relay",
            Device = "relay-device",
            App = "relay-app",
            DataSource = "glooko-connector",
            SyncIdentifier = "relay-sync",
            PumpRecordId = "relay-pump",
            PatientDeviceId = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid(),
        };

        DuplicateCopyFill.Fill(primary, [copy]);

        primary.LegacyId.Should().BeNull();
        primary.Device.Should().BeNull();
        primary.App.Should().BeNull();
        primary.DataSource.Should().BeNull();
        primary.SyncIdentifier.Should().BeNull();
        primary.PumpRecordId.Should().BeNull();
        primary.PatientDeviceId.Should().BeNull();
        primary.CorrelationId.Should().BeNull();
    }

    [Fact]
    public void Uploaded_fields_merge_with_the_primarys_own_kept()
    {
        var primary = new Bolus { Insulin = 2, AdditionalProperties = new() { ["shared"] = "primary" } };
        var copy = new Bolus { Insulin = 2, AdditionalProperties = new() { ["shared"] = "copy", ["only"] = "copy" } };

        DuplicateCopyFill.Fill(primary, [copy]);

        primary.AdditionalProperties.Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["shared"] = "primary",
            ["only"] = "copy",
        });
    }

    [Fact]
    public void A_primary_with_no_uploaded_fields_takes_a_copys_without_sharing_them()
    {
        var primary = new Bolus { Insulin = 2 };
        var copy = new Bolus { Insulin = 2, AdditionalProperties = new() { ["only"] = "copy" } };

        DuplicateCopyFill.Fill(primary, [copy]);
        primary.AdditionalProperties!["added"] = "served";

        primary.AdditionalProperties.Should().ContainKey("only");
        copy.AdditionalProperties.Should().NotContainKey("added", "serving the group must not change a stored copy");
    }

    [Fact]
    public void A_copy_of_another_type_fills_nothing()
    {
        var primary = new Bolus { Insulin = 2 };

        DuplicateCopyFill.Fill(primary, [new CarbIntake { Carbs = 30, UtcOffset = 600, AdditionalProperties = new() { ["only"] = "carbs" } }]);

        primary.UtcOffset.Should().BeNull();
        primary.AdditionalProperties.Should().BeNullOrEmpty();
    }
}
