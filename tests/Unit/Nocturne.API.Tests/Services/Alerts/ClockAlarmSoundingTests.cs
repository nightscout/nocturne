using FluentAssertions;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// Whether a clock face sounds an alarm it shows, and with which sound: exactly the excursions the
/// tenant's in-app alarm sounds.
/// </summary>
[Trait("Category", "Unit")]
public class ClockAlarmSoundingTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 3, 0, 0, DateTimeKind.Utc);

    private static AlertExcursionEntity Alarm(
        AlertRuleSeverity severity = AlertRuleSeverity.Warning,
        DateTime? snoozedUntil = null,
        bool acknowledged = false,
        bool silenced = false,
        bool resolved = false,
        bool ended = false,
        bool test = false,
        bool ruleEnabled = true,
        string? suppression = null)
    {
        var excursion = new AlertExcursionEntity
        {
            Id = Guid.CreateVersion7(),
            StartedAt = Now.AddMinutes(-10),
            EndedAt = ended ? Now.AddMinutes(-1) : null,
            AcknowledgedAt = acknowledged ? Now.AddMinutes(-1) : null,
            SilencedAt = silenced ? Now.AddMinutes(-2) : null,
            AlertRule = new AlertRuleEntity { Name = "Low", Severity = severity, IsEnabled = ruleEnabled },
        };
        excursion.Instances.Add(new AlertInstanceEntity
        {
            Id = Guid.CreateVersion7(),
            Status = "triggered",
            TriggeredAt = Now.AddMinutes(-10),
            ResolvedAt = resolved ? Now.AddMinutes(-1) : null,
            SnoozedUntil = snoozedUntil,
            SuppressionReason = suppression,
            IsTest = test,
        });
        return excursion;
    }

    [Theory]
    [InlineData(AlertRuleSeverity.Critical)]
    [InlineData(AlertRuleSeverity.Warning)]
    public void An_open_alarm_nobody_acted_on_sounds(AlertRuleSeverity severity) =>
        EngineAlarmRelay.IsAlarming(Alarm(severity), Now).Should().BeTrue();

    [Fact]
    public void An_info_alarm_never_sounds_as_the_in_app_alarm_raises_none() =>
        EngineAlarmRelay.IsAlarming(Alarm(AlertRuleSeverity.Info), Now).Should().BeFalse();

    [Fact]
    public void An_active_snooze_quiets_it() =>
        EngineAlarmRelay.IsAlarming(Alarm(snoozedUntil: Now.AddMinutes(5)), Now).Should().BeFalse();

    [Fact]
    public void A_lapsed_snooze_sounds_again_before_the_engine_resumes_it() =>
        EngineAlarmRelay.IsAlarming(Alarm(snoozedUntil: Now.AddMinutes(-1)), Now).Should().BeTrue();

    [Fact]
    public void An_acknowledged_alarm_is_quiet() =>
        EngineAlarmRelay.IsAlarming(Alarm(acknowledged: true), Now).Should().BeFalse();

    [Fact]
    public void An_alarm_silenced_by_a_rule_that_supersedes_it_is_quiet() =>
        EngineAlarmRelay.IsAlarming(Alarm(silenced: true), Now).Should().BeFalse();

    [Fact]
    public void A_suppressed_instance_is_quiet() =>
        EngineAlarmRelay.IsAlarming(Alarm(suppression: "dnd"), Now).Should().BeFalse();

    [Fact]
    public void A_resolved_instance_or_an_ended_excursion_is_quiet()
    {
        EngineAlarmRelay.IsAlarming(Alarm(resolved: true), Now).Should().BeFalse();
        EngineAlarmRelay.IsAlarming(Alarm(ended: true), Now).Should().BeFalse();
    }

    [Fact]
    public void A_test_fire_or_a_disabled_rule_is_quiet()
    {
        EngineAlarmRelay.IsAlarming(Alarm(test: true), Now).Should().BeFalse();
        EngineAlarmRelay.IsAlarming(Alarm(ruleEnabled: false), Now).Should().BeFalse();
    }

    [Theory]
    [InlineData(AlertRuleSeverity.Critical, ClockAlarmSound.Urgent)]
    [InlineData(AlertRuleSeverity.Warning, ClockAlarmSound.Alarm)]
    [InlineData((AlertRuleSeverity)99, ClockAlarmSound.Urgent)]
    public void The_sound_is_urgent_for_a_critical_rule_or_one_that_cannot_be_read(
        AlertRuleSeverity severity, ClockAlarmSound expected) =>
        ClockFaceAlertsController.SoundOf(Alarm(severity)).Should().Be(expected);

    [Fact]
    public void The_parts_name_the_longest_snooze_a_press_makes_on_the_snooze_setting_only()
    {
        var parts = ClockFaceReadScopes.Access(new HashSet<string> { Scope.AlertsReadWrite }).ToList();

        parts.Single(p => p.Feature == "allowSnooze").SnoozeMinutes.Should().Be(ClockAlertActions.MaxSnoozeMinutes);
        parts.Where(p => p.Feature != "allowSnooze").Should().OnlyContain(p => p.SnoozeMinutes == null);
    }
}
