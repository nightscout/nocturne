using FluentAssertions;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// What a clock face offers on an alarm it shows: each action only behind its own opt-in and while the
/// owner may give <c>alerts.readwrite</c>, and a snooze never of an urgent alarm.
/// </summary>
[Trait("Category", "Unit")]
public class ClockAlertOfferTests
{
    private static readonly IReadOnlySet<string> ChangesAlerts = new HashSet<string> { Scope.AlertsReadWrite };
    private static readonly IReadOnlySet<string> ReadsAlerts = new HashSet<string> { Scope.AlertsRead };

    private static ClockFace Face(bool acknowledge, bool snooze, bool showAlerts = true) => new()
    {
        Name = "Kitchen",
        Config = new ClockFaceConfig
        {
            Settings = new ClockSettings { ShowAlerts = showAlerts, AllowAcknowledge = acknowledge, AllowSnooze = snooze },
        },
    };

    [Fact]
    public void A_face_with_both_opt_ins_offers_both_actions_and_a_short_snooze()
    {
        ClockAlertActions.Offer(Face(true, true), ChangesAlerts, AlertRuleSeverity.Warning, acknowledged: false)
            .Should().Be(new ClockAlertOffer(true, ClockAlertActions.MaxSnoozeMinutes, false));
        ClockAlertActions.MaxSnoozeMinutes.Should().Be(15);
    }

    [Fact]
    public void Each_action_is_behind_its_own_opt_in()
    {
        ClockAlertActions.Offer(Face(true, false), ChangesAlerts, AlertRuleSeverity.Warning, false)
            .Should().Be(new ClockAlertOffer(true, null, false));
        ClockAlertActions.Offer(Face(false, true), ChangesAlerts, AlertRuleSeverity.Warning, false)
            .Should().Be(new ClockAlertOffer(false, 15, false));
    }

    [Fact]
    public void An_urgent_alarm_is_never_offered_a_snooze_and_says_why()
    {
        ClockAlertActions.Offer(Face(true, true), ChangesAlerts, AlertRuleSeverity.Critical, false)
            .Should().Be(new ClockAlertOffer(true, null, true));
        ClockAlertActions.Offer(Face(true, false), ChangesAlerts, AlertRuleSeverity.Critical, false)
            .SnoozeRefusedAsUrgent.Should().BeFalse("the face does not snooze anything");
    }

    [Fact]
    public void Nothing_is_offered_by_an_owner_who_may_not_change_alerts_or_on_a_face_that_hides_them()
    {
        var none = new ClockAlertOffer(false, null, false);

        ClockAlertActions.Offer(Face(true, true), ReadsAlerts, AlertRuleSeverity.Warning, false).Should().Be(none);
        ClockAlertActions.Offer(Face(true, true, showAlerts: false), ChangesAlerts, AlertRuleSeverity.Warning, false)
            .Should().Be(none);
    }

    [Fact]
    public void Nothing_is_offered_on_an_alarm_someone_acknowledged()
    {
        ClockAlertActions.Offer(Face(true, true), ChangesAlerts, AlertRuleSeverity.Warning, acknowledged: true)
            .Should().Be(new ClockAlertOffer(false, null, false));
    }
}
