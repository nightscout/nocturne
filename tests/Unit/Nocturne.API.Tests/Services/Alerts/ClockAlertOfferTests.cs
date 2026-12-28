using FluentAssertions;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Moq;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Tests.Services.BackgroundServices;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// What a clock face offers on an alarm it shows: each action only behind its own opt-in and while the
/// owner may give <c>alerts.readwrite</c>, and a snooze never of an urgent alarm nor of one snoozed as
/// many times as its rule allows.
/// </summary>
[Trait("Category", "Unit")]
public class ClockAlertOfferTests
{
    private static readonly DateTime Now = new(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);
    private static readonly IReadOnlySet<string> ChangesAlerts = new HashSet<string> { Scope.AlertsReadWrite };
    private static readonly IReadOnlySet<string> ReadsAlerts = new HashSet<string> { Scope.AlertsRead };

    private readonly AlertEngineErrors _engineErrors = new(new TestMeterFactory(), TimeProvider.System);
    private readonly ListLogger<ClockAlertActions> _log = new();

    private IClockAlertActions Actions => new ClockAlertActions(
        Mock.Of<INocturneDbContextFactory>(MockBehavior.Strict),
        Mock.Of<IAlertAcknowledgementService>(MockBehavior.Strict),
        Mock.Of<IAlertSnoozeService>(MockBehavior.Strict),
        new ExcursionLifecycle(_engineErrors),
        Mock.Of<ITenantAccessor>(MockBehavior.Strict),
        TimeProvider.System,
        _log);

    private static ClockFace Face(bool acknowledge, bool snooze, bool showAlerts = true) => new()
    {
        Id = Guid.CreateVersion7(),
        Name = "Kitchen",
        Config = new ClockFaceConfig
        {
            Settings = new ClockSettings { ShowAlerts = showAlerts, AllowAcknowledge = acknowledge, AllowSnooze = snooze },
        },
    };

    private static AlertExcursionEntity Alarm(
        AlertRuleSeverity? severity = AlertRuleSeverity.Warning,
        bool acknowledged = false,
        string? clientConfiguration = null,
        params int[] snoozeCounts)
    {
        var excursion = new AlertExcursionEntity
        {
            Id = Guid.CreateVersion7(),
            StartedAt = Now.AddMinutes(-10),
            AcknowledgedAt = acknowledged ? Now.AddMinutes(-1) : null,
            AlertRule = severity is { } s
                ? new AlertRuleEntity { Name = "Low", Severity = s, ClientConfiguration = clientConfiguration ?? "{}" }
                : null,
        };
        foreach (var count in snoozeCounts.Length == 0 ? [0] : snoozeCounts)
            excursion.Instances.Add(new AlertInstanceEntity
            {
                Id = Guid.CreateVersion7(), Status = "triggered", TriggeredAt = Now.AddMinutes(-10), SnoozeCount = count,
            });
        return excursion;
    }

    private ClockAlertOffer Offer(ClockFace face, IReadOnlySet<string> owner, AlertExcursionEntity alarm) =>
        Actions.Offer(face, owner, alarm, Now);

    [Fact]
    public void A_face_with_both_opt_ins_offers_both_actions_and_a_short_snooze()
    {
        Offer(Face(true, true), ChangesAlerts, Alarm())
            .Should().Be(new ClockAlertOffer(true, ClockAlertActions.MaxSnoozeMinutes, null));
        ClockAlertActions.MaxSnoozeMinutes.Should().Be(15);
    }

    [Fact]
    public void Each_action_is_behind_its_own_opt_in()
    {
        Offer(Face(true, false), ChangesAlerts, Alarm()).Should().Be(new ClockAlertOffer(true, null, null));
        Offer(Face(false, true), ChangesAlerts, Alarm()).Should().Be(new ClockAlertOffer(false, 15, null));
    }

    [Fact]
    public void An_urgent_alarm_is_never_offered_a_snooze_and_says_why_but_may_be_acknowledged()
    {
        Offer(Face(true, true), ChangesAlerts, Alarm(AlertRuleSeverity.Critical))
            .Should().Be(new ClockAlertOffer(true, null, ClockSnoozeRefusal.Urgent));
        Offer(Face(true, false), ChangesAlerts, Alarm(AlertRuleSeverity.Critical))
            .SnoozeRefused.Should().BeNull("the face does not snooze anything");
    }

    [Fact]
    public void An_alarm_whose_rule_is_missing_or_unreadable_counts_as_urgent()
    {
        Offer(Face(true, true), ChangesAlerts, Alarm(severity: null))
            .Should().Be(new ClockAlertOffer(true, null, ClockSnoozeRefusal.Urgent));
        Offer(Face(true, true), ChangesAlerts, Alarm((AlertRuleSeverity)99))
            .Should().Be(new ClockAlertOffer(true, null, ClockSnoozeRefusal.Urgent));
    }

    [Fact]
    public void An_alarm_snoozed_the_most_times_its_rule_allows_is_not_offered_a_snooze_and_says_why()
    {
        const string twoSnoozes = """{"snooze":{"maxCount":2}}""";

        Offer(Face(true, true), ChangesAlerts, Alarm(clientConfiguration: twoSnoozes, snoozeCounts: [1]))
            .Should().Be(new ClockAlertOffer(true, 15, null));
        Offer(Face(true, true), ChangesAlerts, Alarm(clientConfiguration: twoSnoozes, snoozeCounts: [2]))
            .Should().Be(new ClockAlertOffer(true, null, ClockSnoozeRefusal.LimitReached));
        Offer(Face(true, true), ChangesAlerts, Alarm(clientConfiguration: twoSnoozes, snoozeCounts: [0, 2]))
            .Should().Be(new ClockAlertOffer(true, null, ClockSnoozeRefusal.LimitReached),
                "a clock snoozes every instance of the alarm or none");
    }

    [NativeFact]
    public void An_alarm_the_engine_cannot_check_is_offered_nothing_and_the_others_keep_their_offer()
    {
        var face = Face(true, true);
        var refused = Alarm(snoozeCounts: [-1]);

        Offer(face, ChangesAlerts, refused).Should().Be(new ClockAlertOffer(false, null, null));
        Offer(face, ChangesAlerts, Alarm()).Should().Be(new ClockAlertOffer(true, 15, null));
        _log.Warnings.Should().ContainSingle().Which.Should().Contain(refused.Id.ToString());
        _log.Text.Should().NotContain(t => t.Contains(face.Id.ToString()));
    }

    [NativeFact]
    public void An_offer_check_is_not_counted_with_the_engine_calls_that_decide_an_alarm()
    {
        var face = Face(true, true);

        Offer(face, ChangesAlerts, Alarm());
        Offer(face, ChangesAlerts, Alarm(snoozeCounts: [-1]));

        _engineErrors.Window().Should().Be((0L, 0L));
        _engineErrors.Latest.Should().BeNull();
    }

    [Fact]
    public void Nothing_is_offered_by_an_owner_who_may_not_change_alerts_or_on_a_face_that_hides_them()
    {
        var none = new ClockAlertOffer(false, null, null);

        Offer(Face(true, true), ReadsAlerts, Alarm()).Should().Be(none);
        Offer(Face(true, true, showAlerts: false), ChangesAlerts, Alarm()).Should().Be(none);
    }

    [Fact]
    public void Nothing_is_offered_on_an_alarm_someone_acknowledged()
    {
        Offer(Face(true, true), ChangesAlerts, Alarm(acknowledged: true))
            .Should().Be(new ClockAlertOffer(false, null, null));
    }
}
