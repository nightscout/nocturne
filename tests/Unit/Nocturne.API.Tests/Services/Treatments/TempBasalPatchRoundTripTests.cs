using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// A v1 temp basal serves back what its uploader sent, and a PATCH, which merges into the stored
/// projection and decomposes it again, keeps what the stored row holds that the edit does not state.
/// </summary>
[Trait("Category", "Unit")]
public class TempBasalPatchRoundTripTests
{
    private const string UpsertKey = "66c0a2b4f1d3e5a7b9c1d3e5";

    private static TempBasal StoredByAV4Client() => new()
    {
        Id = Guid.CreateVersion7(),
        StartTimestamp = new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
        EndTimestamp = new DateTime(2026, 8, 1, 12, 30, 0, DateTimeKind.Utc),
        Rate = 1.2,
        ScheduledRate = 1.0,
        Origin = TempBasalOrigin.Manual,
        OriginEvidence = TempBasalOriginEvidence.Reported,
        App = "Trio",
        Device = "pump-1",
    };

    /// <summary>
    /// The edit as the service sees it: the stored row projected before the store gives it the upsert
    /// key, merged with the patch, and decomposed against the row as the store then holds it.
    /// </summary>
    private static TempBasal Patched(TempBasal stored, string patch)
    {
        var treatment = JsonSerializer.Deserialize<Treatment>(JsonSerializer.Serialize(TempBasalToTreatmentMapper.ToTreatment(stored)))!;
        stored.LegacyId = UpsertKey;
        using var body = JsonDocument.Parse(patch);
        TreatmentService.ApplyJsonPatch(treatment, body.RootElement,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance));
        var written = TreatmentDecomposer.MapToTempBasal(treatment, correlationId: null, stored);
        TreatmentDecomposer.SettleAgainstStored(written, treatment, stored);
        written.Id = stored.Id;
        return written;
    }

    private static TempBasal StoredByAV4ClientWithNoDevice()
    {
        var stored = StoredByAV4Client();
        stored.Device = null;
        return stored;
    }

    private static TempBasal StoredFor(int seconds)
    {
        var stored = StoredByAV4Client();
        stored.EndTimestamp = stored.StartTimestamp.AddSeconds(seconds);
        return stored;
    }

    [Theory]
    [InlineData(1, 0, 1000L)]
    [InlineData(45, 1, 45_000L)]
    [InlineData(60, 1, null)]
    [InlineData(0, 0, null)]
    public void ATempShorterThanAMinute_ServesItsMillisecondsBesideTheWholeMinutes(int seconds, int minutes, long? expected)
    {
        var served = TempBasalToTreatmentMapper.ToTreatment(StoredFor(seconds));

        served.DurationOnWire.Should().Be(minutes);
        served.DurationInMilliseconds.Should().Be(expected);
    }

    [Theory]
    [InlineData("""{"notes":"seen"}""", 1)]
    [InlineData("""{"duration":5}""", 300)]
    [InlineData("""{"durationInMilliseconds":2000}""", 2)]
    public void AnEditOfATempShorterThanAMinute_KeepsItsLengthUnlessItStatesOne(string patch, int seconds)
    {
        var written = Patched(StoredFor(1), patch);

        (written.EndTimestamp - written.StartTimestamp).Should().Be(TimeSpan.FromSeconds(seconds));
        written.Rate.Should().Be(1.2);
    }

    [Fact]
    public void AnUploadedShortDuration_ServesNoMillisecondsItsUploaderDidNotSend()
    {
        var stored = TreatmentDecomposer.MapToTempBasal(
            new Treatment { EventType = "Temp Basal", Mills = 1_750_000_000_000, DurationOnWire = 0.5, Absolute = 1.2 }, correlationId: null);

        var served = TempBasalToTreatmentMapper.ToTreatment(stored);

        (served.DurationOnWire, served.DurationInMilliseconds).Should().Be((0.5, null));
    }

    /// <summary>A V4 update stating <paramref name="origin"/>, as <c>TempBasalController</c> maps it.</summary>
    private static TempBasal EditedThroughV4(TempBasal stored, TempBasalOrigin origin)
    {
        stored.Origin = origin;
        stored.OriginEvidence = TempBasalOriginEvidence.Reported;
        stored.AdditionalProperties = TempBasalUploadedFields.Restate(stored.AdditionalProperties, origin);
        return stored;
    }

    private static TempBasal StoredLoopSuspend()
    {
        var stored = TreatmentDecomposer.MapToTempBasal(Uploaded("suspend"), correlationId: null);
        stored.Id = Guid.CreateVersion7();
        return stored;
    }

    private static Treatment Uploaded(string? reason) => new()
    {
        Id = "loop-1",
        EventType = TreatmentTypes.TempBasal,
        Mills = new DateTimeOffset(2026, 8, 1, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
        Duration = 30,
        Absolute = 0,
        Temp = "absolute",
        EnteredBy = "loop://iPhone",
        Reason = reason,
    };

    [Theory]
    [InlineData("suspend")]
    [InlineData("Occlusion alarm")]
    public void A_temp_basal_uploaded_with_a_reason_serves_it_back(string reason)
    {
        var stored = TreatmentDecomposer.MapToTempBasal(Uploaded(reason), correlationId: null);

        TempBasalToTreatmentMapper.ToTreatment(stored).Reason.Should().Be(reason);
    }

    [Fact]
    public void A_temp_basal_uploaded_with_no_reason_serves_none()
    {
        var stored = TreatmentDecomposer.MapToTempBasal(Uploaded(reason: null), correlationId: null);

        TempBasalToTreatmentMapper.ToTreatment(stored).Reason.Should().BeNull();
    }

    [Fact]
    public void A_reason_read_back_from_the_database_is_served_and_survives_a_patch()
    {
        var stored = TreatmentDecomposer.MapToTempBasal(Uploaded("suspend"), correlationId: null);
        stored.AdditionalProperties = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            JsonSerializer.Serialize(stored.AdditionalProperties));

        var patched = Patched(stored, """{"notes": "edited"}""");

        TempBasalToTreatmentMapper.ToTreatment(patched).Reason.Should().Be("suspend");
    }

    [Fact]
    public void A_v1_patch_of_a_suspend_that_names_no_origin_keeps_it_a_suspension()
    {
        var written = Patched(StoredLoopSuspend(), """{"notes": "edited"}""");

        written.Origin.Should().Be(TempBasalOrigin.Suspended);
        TempBasalToTreatmentMapper.ToTreatment(written).Reason.Should().Be("suspend");
    }

    [Fact]
    public void A_v1_patch_naming_an_origin_on_a_suspend_changes_it()
    {
        var written = Patched(StoredLoopSuspend(), """{"basalOrigin": "Manual"}""");

        written.Origin.Should().Be(TempBasalOrigin.Manual);
        written.OriginEvidence.Should().Be(TempBasalOriginEvidence.Reported);
        TempBasalToTreatmentMapper.ToTreatment(written).Reason.Should().BeNull();
    }

    [Fact]
    public void A_later_v1_patch_stating_a_suspend_reason_on_the_moved_origin_makes_it_a_suspension_again()
    {
        var moved = Patched(StoredLoopSuspend(), """{"basalOrigin": "Manual"}""");

        var again = Patched(moved, """{"reason": "suspend"}""");

        again.Origin.Should().Be(TempBasalOrigin.Suspended);
        TempBasalToTreatmentMapper.ToTreatment(again).Reason.Should().Be("suspend");
    }

    private static TempBasal StoredSuspendUploadedWith(bool automatic)
    {
        var upload = Uploaded("suspend");
        upload.Automatic = automatic;
        var stored = TreatmentDecomposer.MapToTempBasal(upload, correlationId: null);
        stored.Id = Guid.CreateVersion7();
        return stored;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_re_upload_of_a_suspend_that_carries_automatic_stays_a_suspension(bool automatic)
    {
        var upload = Uploaded("suspend");
        upload.Automatic = automatic;
        var first = TreatmentDecomposer.MapToTempBasal(upload, correlationId: null);
        TreatmentDecomposer.SettleAgainstStored(first, upload, stored: null);

        var second = TreatmentDecomposer.MapToTempBasal(upload, correlationId: null, first);
        TreatmentDecomposer.SettleAgainstStored(second, upload, first);

        first.Origin.Should().Be(TempBasalOrigin.Suspended);
        second.Origin.Should().Be(TempBasalOrigin.Suspended);
        TempBasalToTreatmentMapper.ToTreatment(second).Automatic.Should().Be(automatic);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_v1_notes_patch_of_a_suspend_uploaded_with_automatic_keeps_it_a_suspension(bool automatic)
    {
        var written = Patched(StoredSuspendUploadedWith(automatic), """{"notes": "edited"}""");

        written.Origin.Should().Be(TempBasalOrigin.Suspended);
        TempBasalToTreatmentMapper.ToTreatment(written).Reason.Should().Be("suspend");
    }

    [Fact]
    public void A_re_upload_naming_no_origin_leaves_a_v4_suspension_a_suspension_with_no_automatic_flag()
    {
        var stored = EditedThroughV4(StoredByAV4Client(), TempBasalOrigin.Suspended);
        stored.LegacyId = "aaps-1";
        var upload = Uploaded(reason: null);
        upload.Id = "aaps-1";
        upload.EnteredBy = "AAPS";
        upload.AdditionalProperties = new() { ["app"] = "AAPS" };
        var written = TreatmentDecomposer.MapToTempBasal(upload, correlationId: null, stored);
        TreatmentDecomposer.SettleAgainstStored(written, upload, stored);
        var entity = TempBasalMapper.ToEntity(stored);
        TempBasalMapper.UpdateEntity(entity, written);
        var rewritten = TempBasalMapper.ToDomainModel(entity);

        var patched = Patched(rewritten, """{"notes": "edited"}""");

        rewritten.Origin.Should().Be(TempBasalOrigin.Suspended);
        patched.Origin.Should().Be(TempBasalOrigin.Suspended);
        TempBasalToTreatmentMapper.ToTreatment(patched).Automatic.Should().BeNull();
    }

    [Fact]
    public void A_v1_patch_moving_a_row_into_a_suspension_drops_the_automatic_flag_kept_for_the_old_origin()
    {
        var upload = Uploaded(reason: null);
        upload.Automatic = false;
        var stored = TreatmentDecomposer.MapToTempBasal(upload, correlationId: null);
        stored.Id = Guid.CreateVersion7();
        TempBasalToTreatmentMapper.ToTreatment(stored).Automatic.Should().BeFalse();

        var written = Patched(stored, """{"reason": "suspend"}""");

        written.Origin.Should().Be(TempBasalOrigin.Suspended);
        TempBasalToTreatmentMapper.ToTreatment(written).Automatic.Should().BeNull();
    }

    [Theory]
    [InlineData("absolute")]
    [InlineData("rate")]
    public void A_v1_patch_of_only_the_rate_leaves_a_suspend_with_none(string field)
    {
        var written = Patched(StoredSuspendUploadedWith(automatic: false), $$"""{"{{field}}": 1.2}""");

        (written.Origin, written.Rate).Should().Be((TempBasalOrigin.Suspended, 0d));
    }

    [Theory]
    [InlineData("""{"basalOrigin": "Manual", "rate": 1.2}""", 1.2, null)]
    [InlineData("""{"basalOrigin": "Manual", "absolute": 1.2}""", 1.2, null)]
    [InlineData("""{"basalOrigin": "Manual", "percent": -50}""", null, -50d)]
    [InlineData("""{"basalOrigin": "Manual"}""", 0d, null)]
    public void A_v1_patch_that_makes_a_suspend_a_temp_stores_the_rate_or_percent_it_states(
        string patch, double? rate, double? percent)
    {
        var written = Patched(StoredSuspendUploadedWith(automatic: false), patch);

        (written.Origin, written.Rate, written.Percent).Should().Be((TempBasalOrigin.Manual, rate, percent));
    }

    [Fact]
    public void A_v1_patch_naming_an_origin_on_a_suspend_uploaded_with_automatic_changes_it_and_its_flag()
    {
        var written = Patched(StoredSuspendUploadedWith(automatic: true), """{"basalOrigin": "Manual"}""");

        written.Origin.Should().Be(TempBasalOrigin.Manual);
        var served = TempBasalToTreatmentMapper.ToTreatment(written);
        served.Reason.Should().BeNull();
        served.Automatic.Should().BeFalse();
    }

    [Fact]
    public void A_v1_patch_stating_a_suspend_reason_on_another_origin_makes_it_a_suspension()
    {
        var written = Patched(StoredByAV4Client(), """{"reason": "suspend"}""");

        written.Origin.Should().Be(TempBasalOrigin.Suspended);
    }

    [Fact]
    public void A_v4_origin_edit_of_a_suspend_drops_its_reason_and_a_later_v1_patch_keeps_the_new_origin()
    {
        var edited = EditedThroughV4(StoredLoopSuspend(), TempBasalOrigin.Manual);

        TempBasalToTreatmentMapper.ToTreatment(edited).Reason.Should().BeNull();

        var patched = Patched(edited, """{"notes": "edited"}""");

        patched.Origin.Should().Be(TempBasalOrigin.Manual);
        TempBasalToTreatmentMapper.ToTreatment(patched).Reason.Should().BeNull();
    }

    [Fact]
    public void A_v4_origin_edit_keeps_a_reason_that_is_not_a_suspension()
    {
        var stored = TreatmentDecomposer.MapToTempBasal(Uploaded("Occlusion alarm"), correlationId: null);

        TempBasalToTreatmentMapper.ToTreatment(EditedThroughV4(stored, TempBasalOrigin.Manual)).Reason
            .Should().Be("Occlusion alarm");
    }

    [Fact]
    public void A_v4_edit_to_a_suspension_drops_the_automatic_flag_kept_for_the_old_origin()
    {
        var uploaded = Uploaded(reason: null);
        uploaded.Automatic = true;
        var stored = TreatmentDecomposer.MapToTempBasal(uploaded, correlationId: null);
        TempBasalToTreatmentMapper.ToTreatment(stored).Automatic.Should().BeTrue();

        TempBasalToTreatmentMapper.ToTreatment(EditedThroughV4(stored, TempBasalOrigin.Suspended)).Automatic
            .Should().BeNull();
    }

    [Theory]
    [InlineData("""{"notes": "edited"}""")]
    [InlineData("""{"duration": 45}""")]
    public void A_patch_of_an_absolute_temp_basal_that_names_no_rate_keeps_its_scheduled_rate(string patch)
    {
        Patched(StoredByAV4Client(), patch).ScheduledRate.Should().Be(1.0);
    }

    [Fact]
    public void A_patch_naming_a_percent_changes_the_scheduled_rate()
    {
        var written = Patched(StoredByAV4Client(), """{"absolute": null, "temp": null, "percent": 50}""");

        written.Percent.Should().Be(50);
        written.ScheduledRate.Should().BeApproximately(0.8, 1e-9);
    }

    [Fact]
    public void A_patch_moving_the_start_does_not_keep_the_scheduled_rate_of_the_old_one()
    {
        var stored = StoredByAV4Client();
        var edited = TempBasalToTreatmentMapper.ToTreatment(stored);
        edited.Mills = new DateTimeOffset(2026, 8, 1, 13, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var written = TreatmentDecomposer.MapToTempBasal(edited, correlationId: null);

        TreatmentDecomposer.SettleAgainstStored(written, edited, stored);

        written.ScheduledRate.Should().BeNull();
    }

    [Fact]
    public void A_patch_that_names_no_device_keeps_the_device_a_v4_client_wrote()
    {
        var written = Patched(StoredByAV4Client(), """{"notes": "edited"}""");

        written.Device.Should().Be("pump-1");
        written.App.Should().Be("Trio");
    }

    [Fact]
    public void A_patch_keeps_the_absence_of_a_device_a_v4_client_wrote()
    {
        var first = Patched(StoredByAV4ClientWithNoDevice(), """{"notes": "edited"}""");
        first.LegacyId = UpsertKey;

        first.Device.Should().BeNull();
        Patched(first, """{"notes": "edited again"}""").Device.Should().BeNull();
    }

    [Fact]
    public void An_uploaders_re_upload_stores_the_device_its_first_write_did()
    {
        var upload = Uploaded(reason: null);
        upload.EnteredBy = "Trio";
        upload.AdditionalProperties = new() { ["app"] = "Trio", ["device"] = "pump-1" };
        var first = TreatmentDecomposer.MapToTempBasal(upload, correlationId: null);
        TreatmentDecomposer.SettleAgainstStored(first, upload, stored: null);

        var second = TreatmentDecomposer.MapToTempBasal(upload, correlationId: null, first);
        TreatmentDecomposer.SettleAgainstStored(second, upload, first);

        second.Device.Should().Be(first.Device);
    }

    [Fact]
    public void A_second_patch_keeps_the_device_as_well()
    {
        var first = Patched(StoredByAV4Client(), """{"notes": "edited"}""");
        first.LegacyId = UpsertKey;

        var second = Patched(first, """{"notes": "edited again"}""");

        second.Device.Should().Be("pump-1");
    }

    [Fact]
    public void A_patch_naming_a_device_changes_it()
    {
        Patched(StoredByAV4Client(), """{"device": "pump-2"}""").Device.Should().Be("pump-2");
    }

    [Fact]
    public void A_patch_naming_an_uploader_changes_the_device()
    {
        Patched(StoredByAV4Client(), """{"enteredBy": "loop://iPad"}""").Device.Should().Be("loop://iPad");
    }
}
