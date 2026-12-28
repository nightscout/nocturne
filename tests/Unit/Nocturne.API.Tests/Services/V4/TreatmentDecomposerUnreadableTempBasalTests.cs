using System.Text.Json;
using Nocturne.API.Configuration;
using Nocturne.API.Services.V4;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data.Mappers;
using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// What a temp basal delivers when its upload or edit sends a rate or length that is there and cannot be read, or
/// none at all: unknown is stored as unknown, never as 0 U/h.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerUnreadableTempBasalTests
{
    private const long Start = 1_780_000_000_000;

    private static Treatment Sent(string fields, long at = Start) =>
        JsonSerializer.Deserialize<Treatment>(
            $$"""{"eventType":"Temp Basal","mills":{{at}},{{fields}}}""", NightscoutJsonBody.Options)!;

    private static V4Models.TempBasal Written(Treatment treatment, V4Models.TempBasal? stored = null)
    {
        var written = TreatmentDecomposer.MapToTempBasal(treatment, correlationId: null, stored);
        TreatmentDecomposer.SettleAgainstStored(written, treatment, stored);
        return written;
    }

    private static V4Models.TempBasal Row(
        double? rate, double? minutes, double? percent = null, double? scheduled = null, bool fromSchedule = false) => new()
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(Start).UtcDateTime,
            EndTimestamp = minutes is { } length ? DateTimeOffset.FromUnixTimeMilliseconds(Start).UtcDateTime.AddMinutes(length) : null,
            Rate = rate,
            Percent = percent,
            ScheduledRate = scheduled,
            RateFromSchedule = fromSchedule,
            Origin = V4Models.TempBasalOrigin.Manual,
            OriginEvidence = V4Models.TempBasalOriginEvidence.Uploader,
        };

    /// <summary>A suspend that keeps no <c>suspend</c> reason, as a connector or a v4 client writes one.</summary>
    private static V4Models.TempBasal Suspend(double? minutes)
    {
        var suspend = Row(0, minutes);
        suspend.Origin = V4Models.TempBasalOrigin.Suspended;
        suspend.OriginEvidence = V4Models.TempBasalOriginEvidence.Reported;
        return suspend;
    }

    private static double? Minutes(V4Models.TempBasal temp) => (temp.EndTimestamp - temp.StartTimestamp)?.TotalMinutes;

    [Theory]
    [InlineData("\"rate\":\"0,8\",\"duration\":30", null, 30d)]
    [InlineData("\"rate\":{},\"duration\":30", null, 30d)]
    [InlineData("\"rate\":true,\"duration\":30", null, 30d)]
    [InlineData("\"rate\":\"0,8\",\"insulin\":0.4,\"duration\":30", null, 30d)]
    [InlineData("\"rate\":\"0,8\",\"absolute\":0.8,\"duration\":30", 0.8, 30d)]
    [InlineData("\"rate\":\"0,8\"", null, 0d)]
    [InlineData("\"rate\":\"0.8\",\"duration\":\"30\"", 0.8, 30d)]
    [InlineData("\"duration\":30", null, 30d)]
    [InlineData("\"rate\":null,\"duration\":30", null, 30d)]
    [InlineData("\"rate\":\"\",\"duration\":30", null, 30d)]
    [InlineData("\"rate\":0,\"duration\":30", 0d, 30d)]
    [InlineData("\"duration\":0", 0d, 0d)]
    [InlineData("\"notes\":\"cancel\"", 0d, 0d)]
    [InlineData("\"reason\":\"suspend\",\"duration\":30", 0d, 30d)]
    [InlineData("\"reason\":\"suspend\",\"rate\":\"0,8\",\"duration\":30", 0d, 30d)]
    [InlineData("\"reason\":\"suspend\",\"duration\":\"30 min\"", 0d, 0d)]
    [InlineData("\"absolute\":0.8,\"duration\":\"30 min\"", null, null)]
    [InlineData("\"percent\":-50,\"duration\":\"30 min\"", null, null)]
    [InlineData("\"absolute\":0.8,\"duration\":\"30 min\",\"durationInMilliseconds\":1800000", 0.8, 30d)]
    [InlineData("\"absolute\":0.8,\"duration\":20,\"durationInMilliseconds\":1230000", 0.8, 20.5)]
    public void A_new_temp_stores_what_it_was_sent_with_and_no_zero_for_what_is_unknown(
        string fields, double? rate, double? minutes)
    {
        var written = Written(Sent(fields));

        (written.Rate, Minutes(written)).Should().Be((rate, minutes));
    }

    [Fact]
    public void A_percent_of_zero_basal_says_nothing_about_the_scheduled_rate()
    {
        var written = Written(Sent("\"percent\":-100,\"rate\":0,\"duration\":30"));

        (written.Rate, written.ScheduledRate).Should().Be((0d, null));
    }

    [Theory]
    [InlineData("\"rate\":\"0,8\",\"duration\":0", null, null, null, 0d)]
    [InlineData("\"duration\":0", 0.8, null, 0d, 0d)]
    [InlineData("\"duration\":\"30 min\"", 0.8, 30d, null, 30d)]
    public void An_edit_without_a_readable_rate_ends_the_temp_where_it_says_and_calls_no_unknown_rate_zero(
        string fields, double? storedRate, double? storedMinutes, double? rate, double? minutes)
    {
        var written = Written(Sent(fields), Row(storedRate, storedMinutes));

        (written.Rate, Minutes(written)).Should().Be((rate, minutes));
    }

    [Fact]
    public void A_suspend_reason_stands_against_an_echoed_origin_the_stored_temp_never_had()
    {
        var written = Written(
            Sent("\"reason\":\"suspend\",\"absolute\":1.2,\"duration\":30,\"basalOrigin\":\"Algorithm\",\"originEvidence\":\"Reported\""),
            Row(1.2, 30));

        (written.Origin, written.Rate).Should().Be((V4Models.TempBasalOrigin.Suspended, 0d));
    }

    [Fact]
    public void A_temp_copied_from_another_server_with_its_origin_is_new_here()
    {
        var written = Written(
            Sent("\"absolute\":0.8,\"duration\":30,\"basalOrigin\":\"Algorithm\",\"originEvidence\":\"Uploader\""));

        (written.Rate, Minutes(written), written.OriginEvidence, written.ApsSnapshotId)
            .Should().Be((0.8, 30d, V4Models.TempBasalOriginEvidence.Uploader, null));
    }

    [Fact]
    public void An_edited_percent_is_no_longer_the_temp_the_loop_snapshot_confirmed()
    {
        var stored = Row(0.64, 30, percent: -20, scheduled: 0.8);
        (stored.Origin, stored.OriginEvidence, stored.ApsSnapshotId) =
            (V4Models.TempBasalOrigin.Algorithm, V4Models.TempBasalOriginEvidence.Snapshot, Guid.CreateVersion7());

        var written = Written(
            Sent("\"percent\":-50,\"duration\":30,\"basalOrigin\":\"Algorithm\",\"originEvidence\":\"Snapshot\""), stored);

        (written.OriginEvidence, written.ApsSnapshotId).Should().Be((V4Models.TempBasalOriginEvidence.Uploader, null));
    }

    [Fact]
    public void A_suspend_of_unreadable_length_withholds_no_basal_from_the_insulin_on_board()
    {
        const long at = Start + 3 * 60 * 60 * 1000;
        var calculator = new IobCalculator(
            Mock.Of<ITherapySettingsResolver>(), Mock.Of<ISensitivityResolver>(), Mock.Of<IBasalSegmentService>(),
            Mock.Of<IApsSnapshotRepository>(), Mock.Of<IPumpSnapshotRepository>(), Mock.Of<IStateSpanRepository>());
        var snapshot = new TherapySnapshot(4.0, 30.0, null, null, 0, null, null);
        double? BasalIob(string duration) => calculator.FromTempBasals(
            StatisticsService.ClipOverlappingTempBasals(
                [Written(Sent($"\"reason\":\"suspend\",\"duration\":{duration}"))], PumpSuspensions.None, at),
            snapshot, (_, _) => 1.0, at, at).BasalIob;

        BasalIob("60").Should().BeNegative();
        BasalIob("\"60 min\"").Should().BeNull();
    }

    [Theory]
    [InlineData("\"reason\":\"suspend\",\"duration\":\"30 min\"", null)]
    [InlineData("\"reason\":\"suspend\",\"duration\":\"30 min\"", 0.8)]
    [InlineData("\"reason\":\"suspend\"", null)]
    [InlineData("\"reason\":\"suspend\"", 0.8)]
    public void An_edit_with_no_readable_length_that_makes_an_open_temp_a_suspend_ends_it_at_its_start(
        string fields, double? storedRate)
    {
        var written = Written(Sent(fields), Row(storedRate, null));

        (written.Origin, written.Rate, Minutes(written)).Should().Be((V4Models.TempBasalOrigin.Suspended, 0d, 0d));
    }

    [Fact]
    public void A_notes_edit_of_an_open_suspend_leaves_it_open()
    {
        var stored = Suspend(null);
        var edit = TempBasalToTreatmentMapper.ToTreatment(stored);
        edit.Notes = "edited";

        var written = Written(edit, stored);

        (written.Origin, written.Rate, written.EndTimestamp).Should()
            .Be((V4Models.TempBasalOrigin.Suspended, 0d, (DateTime?)null));
    }

    [Theory]
    [InlineData(1.2, false, null)]
    [InlineData(1.2, true, null)]
    [InlineData(0d, false, 0d)]
    public void An_edit_that_makes_an_open_suspend_a_temp_knows_its_rate_only_at_zero(
        double absolute, bool durationIsUnread, double? rate)
    {
        var stored = Suspend(null);
        var edit = TempBasalToTreatmentMapper.ToTreatment(stored);
        edit.Automatic = false;
        edit.Absolute = absolute;
        if (durationIsUnread)
            edit.DurationOnWire = double.NaN;

        var written = Written(edit, stored);

        (written.Origin, written.Rate, written.EndTimestamp).Should()
            .Be((V4Models.TempBasalOrigin.Manual, rate, (DateTime?)null));
    }

    [Fact]
    public void A_rate_sent_over_an_open_suspend_leaves_it_an_open_suspend_of_zero()
    {
        var stored = Suspend(null);
        var edit = TempBasalToTreatmentMapper.ToTreatment(stored);
        edit.Absolute = 1.2;

        var written = Written(edit, stored);

        (written.Origin, written.Rate, written.EndTimestamp).Should()
            .Be((V4Models.TempBasalOrigin.Suspended, 0d, (DateTime?)null));
    }

    [Theory]
    [InlineData(30d)]
    [InlineData(null)]
    public void An_unreadable_rate_set_on_a_served_suspend_that_becomes_a_temp_is_unknown(double? minutes)
    {
        var stored = Suspend(minutes);
        var edit = TempBasalToTreatmentMapper.ToTreatment(stored);
        edit.Automatic = false;
        edit.Rate = double.NaN;

        var written = Written(edit, stored);

        (written.Origin, written.Rate, Minutes(written)).Should().Be((V4Models.TempBasalOrigin.Manual, null, minutes));
    }

    /// <summary>The row is served with <c>absolute</c> 0 and <c>rate</c> 0, which come back with the edit.</summary>
    [Theory]
    [InlineData(1.2, null, 1.2, null, null)]
    [InlineData(null, -50d, null, -50d, null)]
    [InlineData(0.6, -50d, 0.6, -50d, 1.2)]
    [InlineData(null, null, 0d, null, null)]
    public void An_edit_that_makes_a_suspend_a_temp_stores_the_rate_or_percent_it_states(
        double? sentRate, double? sentPercent, double? rate, double? percent, double? scheduled)
    {
        var stored = Suspend(30);
        var edit = TempBasalToTreatmentMapper.ToTreatment(stored);
        edit.Automatic = false;
        edit.Rate = sentRate ?? edit.Rate;
        edit.Percent = sentPercent;

        var written = Written(edit, stored);

        (written.Origin, written.Rate, written.Percent, written.ScheduledRate, Minutes(written))
            .Should().Be((V4Models.TempBasalOrigin.Manual, rate, percent, scheduled, 30d));
    }

    [Theory]
    [InlineData(1.2, null, null)]
    [InlineData(null, -50d, null)]
    [InlineData(null, -100d, 0d)]
    public void An_edit_that_makes_an_open_suspend_a_temp_leaves_a_stated_rate_unknown_but_zero(
        double? sentRate, double? percent, double? rate)
    {
        var stored = Suspend(null);
        var edit = TempBasalToTreatmentMapper.ToTreatment(stored);
        edit.Automatic = false;
        edit.Rate = sentRate ?? edit.Rate;
        edit.Percent = percent;

        var written = Written(edit, stored);

        (written.Rate, written.EndTimestamp).Should().Be((rate, (DateTime?)null));
    }

    [Theory]
    [InlineData(1.2, null, null)]
    [InlineData(null, 1.2, null)]
    [InlineData(null, null, -50d)]
    public void An_edit_that_leaves_a_suspend_one_stores_no_rate(double? absolute, double? sentRate, double? percent)
    {
        var stored = Suspend(30);
        var edit = TempBasalToTreatmentMapper.ToTreatment(stored);
        edit.Absolute = absolute ?? edit.Absolute;
        edit.Rate = sentRate ?? edit.Rate;
        edit.Percent = percent;

        var written = Written(edit, stored);

        (written.Origin, written.Rate, written.Percent, Minutes(written))
            .Should().Be((V4Models.TempBasalOrigin.Suspended, 0d, null, 30d));
    }

    [Fact]
    public void A_new_suspend_sent_with_a_rate_stores_none()
    {
        Written(Sent("\"reason\":\"suspend\",\"absolute\":1.2,\"duration\":30")).Rate.Should().Be(0);
    }

    [Fact]
    public void A_percent_beside_an_unreadable_rate_decides()
    {
        var written = Written(Sent("\"percent\":-50,\"rate\":\"0,8\",\"duration\":30"));

        (written.Percent, written.Rate, Minutes(written)).Should().Be((-50d, null, 30d));
    }

    [Fact]
    public void An_unreadable_rate_over_a_percent_temp_keeps_its_percent_and_uploaded_rate()
    {
        var stored = Row(0.7, 30, percent: -30, scheduled: 1.0);

        foreach (var fields in new[] { "\"rate\":\"0,7\",\"duration\":30", "\"percent\":-30,\"rate\":\"0,7\",\"duration\":30" })
        {
            var written = Written(Sent(fields), stored);
            (written.Percent, written.Rate, written.ScheduledRate).Should().Be((-30d, 0.7, 1.0), fields);
        }
    }

    [Fact]
    public void An_unreadable_rate_over_a_temp_resolved_from_the_schedule_leaves_it_to_be_resolved_again()
    {
        var written = Written(Sent("\"rate\":\"0,8\",\"duration\":30"), Row(0.4, 30, percent: -50, scheduled: 0.8, fromSchedule: true));

        (written.Percent, written.Rate).Should().Be((-50d, null));
    }

    [Fact]
    public void A_changed_percent_beside_an_unreadable_rate_does_not_keep_the_old_rate()
    {
        var written = Written(Sent("\"percent\":-10,\"rate\":\"0,9\",\"duration\":30"), Row(0.7, 30, percent: -30, scheduled: 1.0));

        (written.Percent, written.Rate).Should().Be((-10d, null));
    }

    [Fact]
    public void An_unreadable_rate_does_not_make_a_stored_suspend_a_temp_of_zero()
    {
        var stored = Written(Sent("\"reason\":\"suspend\",\"duration\":30"));

        Written(Sent("\"rate\":\"0,8\",\"duration\":30,\"automatic\":false"), stored).Rate.Should().BeNull();
    }

    [Fact]
    public void A_replacement_with_no_rate_drops_the_stored_one_as_unknown()
    {
        Written(Sent("\"duration\":30"), Row(0.8, 30)).Rate.Should().BeNull();
    }

    [Fact]
    public void An_unreadable_duration_keeps_the_stored_length_from_a_moved_start()
    {
        var written = Written(Sent("\"absolute\":0.8,\"duration\":\"30 min\"", at: Start + 60_000), Row(0.8, 30));

        written.StartMills.Should().Be(Start + 60_000);
        (written.Rate, Minutes(written)).Should().Be((0.8, 30d));
    }

    [Fact]
    public void An_unreadable_duration_over_a_cancel_leaves_it_a_cancel()
    {
        var cancel = Written(Sent("\"duration\":0"));

        var written = Written(Sent("\"duration\":\"abc\""), cancel);

        (written.Rate, Minutes(written)).Should().Be((0d, 0d));
    }

    /// <summary>A socket update and a PATCH send the stored document whole, with the fields they set changed.</summary>
    [Theory]
    [InlineData("\"absolute\":0.8,\"rate\":\"1,2\",\"duration\":30", 0.8, 30d)]
    [InlineData("\"absolute\":0.8,\"rate\":\"1,2\",\"duration\":45", 0.8, 45d)]
    [InlineData("\"absolute\":0.8,\"rate\":0.8,\"duration\":\"45 min\"", 0.8, 30d)]
    [InlineData("\"absolute\":1.2,\"rate\":0.8,\"duration\":\"45 min\"", 1.2, 30d)]
    public void A_stored_temp_sent_back_with_one_unreadable_value_keeps_what_is_stored_of_it(
        string fields, double rate, double minutes)
    {
        var written = Written(Sent(fields), Row(0.8, 30));

        (written.Rate, Minutes(written)).Should().Be((rate, minutes));
    }

    [Fact]
    public void A_resend_of_an_unreadable_duration_leaves_the_temp_open_and_unknown()
    {
        var resend = () => Sent("\"absolute\":0.8,\"duration\":\"30 min\"");

        var written = Written(resend(), Written(resend()));

        (written.Rate, written.EndTimestamp).Should().Be((null, (DateTime?)null));
    }

    /// <summary>A temp with no end is served as <c>duration</c> 0, so its read sent back is no statement of a length.</summary>
    [Fact]
    public void The_served_document_of_an_unknown_temp_sent_back_whole_leaves_it_open_and_unknown()
    {
        var served = JsonSerializer.Serialize(TempBasalToTreatmentMapper.ToTreatment(Row(null, null)));

        var written = Written(JsonSerializer.Deserialize<Treatment>(served, NightscoutJsonBody.Options)!, Row(null, null));

        (written.Rate, written.EndTimestamp).Should().Be((null, (DateTime?)null));
    }

    [Theory]
    [InlineData("\"absolute\":1.2")]
    [InlineData("\"absolute\":0")]
    [InlineData("\"percent\":-50")]
    [InlineData("\"absolute\":1.2,\"duration\":\"30 min\"")]
    public void A_rate_with_no_length_over_an_unknown_open_temp_leaves_it_open_and_unknown(string fields)
    {
        var written = Written(Sent(fields), Row(null, null));

        (written.Rate, written.Percent, written.EndTimestamp).Should().Be((null, null, (DateTime?)null));
    }

    [Theory]
    [InlineData("\"absolute\":0.8,\"duration\":30", 0.8, 30d)]
    [InlineData("\"duration\":30", null, 30d)]
    [InlineData("\"absolute\":0,\"duration\":0", 0d, 0d)]
    [InlineData("\"absolute\":0.8,\"duration\":0", 0.8, 0d)]
    [InlineData("\"absolute\":0.8,\"durationInMilliseconds\":0", 0.8, 0d)]
    public void An_edit_that_states_a_length_or_a_rate_beside_one_closes_an_unknown_temp(string fields, double? rate, double minutes)
    {
        var written = Written(Sent(fields), Row(null, null));

        (written.Rate, Minutes(written)).Should().Be((rate, (double?)minutes));
    }

    [Fact]
    public void The_duration_zero_and_rate_of_an_open_temp_sent_back_close_it_as_sent()
    {
        var written = Written(Sent("\"absolute\":0.8,\"duration\":0"), Row(0.8, null));

        (written.Rate, Minutes(written)).Should().Be((0.8, (double?)0));
    }
}
