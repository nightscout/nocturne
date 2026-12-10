using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>
/// A treatment uploaded with <c>isValid: false</c> is stored deleted, so the span and temp basal
/// upload fields keep only <c>isValid: true</c>.
/// </summary>
[Trait("Category", "Unit")]
public class UploadedIsValidTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, null)]
    [InlineData(null, null)]
    public void A_span_keeps_isValid_only_when_true(bool? uploaded, bool? kept)
    {
        var metadata = new Dictionary<string, object>();
        UploadedPumpFields.KeepInMetadata(metadata, new Treatment { IsValid = uploaded });

        var served = new Treatment();
        UploadedPumpFields.RestoreFromMetadata(served, metadata);

        served.IsValid.Should().Be(kept);
    }

    [Fact]
    public void A_temp_basal_keeps_a_duration_only_when_a_write_sent_it()
    {
        var sent = System.Text.Json.JsonSerializer.Deserialize<Treatment>("""{"duration":4.5}""")!;
        var computed = new Treatment { Duration = 4.5 };
        var cleared = System.Text.Json.JsonSerializer.Deserialize<Treatment>("""{"duration":4.5}""")!;
        cleared.DurationOnWire = null;
        var stored = new Treatment { Duration = 4.5, DurationIsUploaded = true };
        var storedThenCleared = new Treatment { Duration = 4.5, DurationIsUploaded = true };
        storedThenCleared.DurationOnWire = null;

        TempBasalUploadedFields.UploadedDuration(TempBasalUploadedFields.Keep(null, sent)).Should().Be(4.5);
        TempBasalUploadedFields.UploadedDuration(TempBasalUploadedFields.Keep(null, computed)).Should().BeNull();
        TempBasalUploadedFields.UploadedDuration(TempBasalUploadedFields.Keep(null, cleared)).Should().BeNull();
        TempBasalUploadedFields.UploadedDuration(TempBasalUploadedFields.Keep(null, stored)).Should().Be(4.5);
        TempBasalUploadedFields.UploadedDuration(TempBasalUploadedFields.Keep(null, storedThenCleared)).Should().BeNull();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, null)]
    [InlineData(null, null)]
    public void A_temp_basal_keeps_isValid_only_when_true(bool? uploaded, bool? kept)
    {
        var record = TempBasalUploadedFields.Keep(null, new Treatment { IsValid = uploaded });

        var served = new Treatment();
        TempBasalUploadedFields.Restore(served, new TempBasal { AdditionalProperties = record });

        served.IsValid.Should().Be(kept);
    }

    [Theory]
    [InlineData("OMNIPOD_DASH", null, "7", 7L)]
    [InlineData(null, "serial", "7", 7L)]
    [InlineData(null, null, "7", null)]
    [InlineData("OMNIPOD_DASH", null, "7,8", null)]
    [InlineData("OMNIPOD_DASH", null, null, null)]
    public void A_pump_id_is_served_only_for_a_record_whose_uploader_described_its_pump(
        string? pumpType, string? pumpSerial, string? pumpRecordId, long? served)
    {
        var record = UploadedPumpFields.Keep(null, new Treatment { PumpType = pumpType, PumpSerial = pumpSerial });

        var treatment = new Treatment();
        UploadedPumpFields.Restore(treatment, record, pumpRecordId);

        treatment.PumpId.Should().Be(served);
    }
}
