using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary><see cref="UploadedPumpFields"/> over the metadata of a state span or profile activation.</summary>
[Trait("Category", "Unit")]
public class UploadedPumpFieldsTests
{
    private static Dictionary<string, object> Kept(Treatment treatment)
    {
        var metadata = new Dictionary<string, object>();
        UploadedPumpFields.KeepInMetadata(metadata, treatment);
        return metadata;
    }

    private static Dictionary<string, object> AsStored(Dictionary<string, object> metadata) =>
        JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(metadata))!;

    private static Treatment Served(IDictionary<string, object> metadata)
    {
        var treatment = new Treatment();
        UploadedPumpFields.RestoreFromMetadata(treatment, metadata);
        return treatment;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_pump_field_is_served_as_uploaded_in_memory_or_read_back(bool readBack)
    {
        var metadata = Kept(new Treatment
        {
            IsValid = true, PumpId = 4102, PumpType = "OMNIPOD_DASH", PumpSerial = "33013206",
        });

        var served = Served(readBack ? AsStored(metadata) : metadata);

        served.IsValid.Should().BeTrue();
        served.PumpId.Should().Be(4102);
        served.PumpType.Should().Be("OMNIPOD_DASH");
        served.PumpSerial.Should().Be("33013206");
    }

    [Fact]
    public void A_span_row_stored_before_the_rule_was_shared_serves_the_same_fields()
    {
        var stored = AsStored(new Dictionary<string, object>
        {
            ["isValid"] = true, ["pumpId"] = 4102L, ["pumpType"] = "OMNIPOD_DASH", ["pumpSerial"] = "33013206",
        });

        var served = Served(stored);

        served.IsValid.Should().BeTrue();
        served.PumpId.Should().Be(4102);
        served.PumpType.Should().Be("OMNIPOD_DASH");
        served.PumpSerial.Should().Be("33013206");
    }

    /// <summary>A record with no pump record id of its own, as AAPS finds it again by these fields.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_record_without_a_pump_record_id_serves_every_pump_field_as_uploaded(bool readBack)
    {
        var record = UploadedPumpFields.KeepWithPumpId(null, new Treatment
        {
            IsValid = true,
            PumpId = 4102,
            EndId = 4103,
            PumpType = "OMNIPOD_DASH",
            PumpSerial = "33013206",
            BolusType = "SMB",
        });
        var kept = readBack
            ? JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(record))
            : record;

        var served = new Treatment();
        UploadedPumpFields.RestoreWithPumpId(served, kept);

        served.IsValid.Should().BeTrue();
        served.PumpId.Should().Be(4102);
        served.EndId.Should().Be(4103);
        served.PumpType.Should().Be("OMNIPOD_DASH");
        served.PumpSerial.Should().Be("33013206");
        record.Should().NotContainKey("type");
    }

    [Fact]
    public void A_temp_basal_serves_the_sync_identifier_its_uploader_names_it_by()
    {
        var tempBasal = new Nocturne.Core.Models.V4.TempBasal
        {
            AdditionalProperties = TempBasalUploadedFields.Keep(null, new Treatment { SyncIdentifier = "loop-sync-1" }),
        };

        var served = new Treatment();
        TempBasalUploadedFields.Restore(served, tempBasal);

        served.SyncIdentifier.Should().Be("loop-sync-1");
    }

    [Theory]
    [InlineData(null, "v4-sync-1", "v4-sync-1")]
    [InlineData("loop-sync-1", "v4-sync-1", "loop-sync-1")]
    [InlineData(null, null, null)]
    public void A_temp_basal_serves_its_own_sync_identifier_when_it_kept_none(string? kept, string? column, string? expected)
    {
        var tempBasal = new Nocturne.Core.Models.V4.TempBasal
        {
            AdditionalProperties = TempBasalUploadedFields.Keep(null, new Treatment { SyncIdentifier = kept }),
            SyncIdentifier = column,
        };

        var served = new Treatment();
        TempBasalUploadedFields.Restore(served, tempBasal);

        served.SyncIdentifier.Should().Be(expected);
    }

    [Fact]
    public void A_span_keeps_no_type()
    {
        var metadata = Kept(new Treatment { BolusType = "NORMAL" });

        metadata.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_span_and_a_record_serve_an_empty_pump_type_and_serial_as_uploaded(bool readBack)
    {
        var uploaded = new Treatment { PumpType = "", PumpSerial = "" };

        var metadata = Kept(uploaded);
        var fromSpan = Served(readBack ? AsStored(metadata) : metadata);

        var fromRecord = new Treatment();
        UploadedPumpFields.Restore(fromRecord, UploadedPumpFields.Keep(null, uploaded), pumpRecordId: null);

        fromSpan.PumpType.Should().BeEmpty();
        fromSpan.PumpSerial.Should().BeEmpty();
        fromSpan.PumpType.Should().Be(fromRecord.PumpType);
        fromSpan.PumpSerial.Should().Be(fromRecord.PumpSerial);
    }

    [Fact]
    public void A_pump_id_is_served_from_a_span_without_a_pump_type_or_serial()
    {
        var served = Served(AsStored(Kept(new Treatment { PumpId = 4102 })));

        served.PumpId.Should().Be(4102);
        served.PumpType.Should().BeNull();
    }

    [Fact]
    public void A_span_with_nothing_kept_serves_nothing()
    {
        var served = Served(new Dictionary<string, object>());

        served.IsValid.Should().BeNull();
        served.PumpId.Should().BeNull();
        served.PumpType.Should().BeNull();
        served.PumpSerial.Should().BeNull();
    }
}
