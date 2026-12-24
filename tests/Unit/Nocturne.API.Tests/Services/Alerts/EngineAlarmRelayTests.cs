using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Identity;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Widget;
using Nocturne.Infrastructure.Data;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// The engine on the Nightscout <c>/alarm</c> namespace. Every <c>clear_alarm</c> consumer dismisses
/// every alarm it holds, so an all-clear sent while another alarm still sounds silences it.
/// </summary>
[Trait("Category", "Unit")]
public class EngineAlarmRelayTests
{
    private static readonly DateTimeOffset At = new(AlarmTestTenant.Now);
    private readonly AlarmTestTenant _tenant = new();

    private static AlertPayload Payload(AlertRuleSeverity severity, decimal? mgdl = 54m) => new()
    {
        AlertType = AlertConditionType.SignalLoss,
        RuleName = "Urgent low",
        Severity = severity,
        GlucoseValue = mgdl,
        Trend = null,
        TrendRate = null,
        ReadingTimestamp = AlarmTestTenant.Now,
        ExcursionId = Guid.Parse("0192a3b4-0000-7000-8000-000000000001"),
        InstanceId = Guid.NewGuid(),
        TenantId = AlarmTestTenant.Tenant,
        SubjectName = "Sleepy",
        ActiveExcursionCount = 1,
    };

    [Fact]
    public void A_critical_rule_raises_an_urgent_alarm_named_by_its_excursion()
    {
        var alarm = EngineAlarmRelay.Map(Payload(AlertRuleSeverity.Critical), useMmol: false, At);

        alarm!.EventName.Should().Be(EngineAlarmEvents.UrgentAlarm);
        alarm.Notify.Level.Should().Be(2);
        alarm.Notify.Group.Should().Be("0192a3b4-0000-7000-8000-000000000001");
        alarm.Notify.Plugin.Should().Be("signal_loss");
        alarm.Notify.EventName.Should().Be("signal_loss");
        alarm.Notify.Title.Should().Be("Urgent low");
        alarm.Notify.Message.Should().Be("BG Now: 54 mg/dL");
        alarm.Notify.Timestamp.Should().Be(At.ToUnixTimeMilliseconds());
        alarm.Notify.Clear.Should().BeFalse();
    }

    [Theory]
    [InlineData(RuleScopeClass.Low, "low")]
    [InlineData(RuleScopeClass.High, "high")]
    [InlineData(RuleScopeClass.Composite, "threshold")]
    [InlineData(RuleScopeClass.Undirected, "threshold")]
    public async Task An_alarm_with_one_glucose_direction_is_named_by_it(RuleScopeClass scope, string eventName)
    {
        var raised = EngineAlarmRelay.Map(
            Payload(AlertRuleSeverity.Critical) with { AlertType = AlertConditionType.Threshold, ScopeClass = scope },
            useMmol: false, At)!;
        await _tenant.SeedAsync(scopeClass: scope);
        var replayed = await _tenant.Relay().HighestAlarmingAsync(CancellationToken.None);

        raised.Notify.EventName.Should().Be(eventName);
        raised.Notify.Plugin.Should().Be("threshold");
        replayed!.Notify.EventName.Should().Be(eventName);
    }

    [Fact]
    public void A_warning_rule_raises_an_alarm()
    {
        var alarm = EngineAlarmRelay.Map(Payload(AlertRuleSeverity.Warning), useMmol: false, At);

        alarm!.EventName.Should().Be(EngineAlarmEvents.Alarm);
        alarm.Notify.Level.Should().Be(1);
    }

    [Fact]
    public void An_info_rule_raises_nothing()
    {
        EngineAlarmRelay.Map(Payload(AlertRuleSeverity.Info), useMmol: false, At).Should().BeNull();
    }

    [Fact]
    public void Glucose_reads_in_the_tenants_units()
    {
        EngineAlarmRelay.Map(Payload(AlertRuleSeverity.Critical, 54m), useMmol: true, At)!
            .Notify.Message.Should().Be("BG Now: 3.0 mmol/L");
    }

    [Fact]
    public void An_alarm_without_a_reading_says_what_fired()
    {
        EngineAlarmRelay.Map(Payload(AlertRuleSeverity.Critical, mgdl: null), useMmol: false, At)!
            .Notify.Message.Should().Be("Urgent low");
    }

    [Fact]
    public async Task Raising_reads_glucose_in_the_tenants_units()
    {
        _tenant.Units("mmol");

        await _tenant.Relay().RaiseAsync(Payload(AlertRuleSeverity.Warning, 72m), CancellationToken.None);

        _tenant.Sent.Should().ContainSingle().Which.Notify.Message.Should().Be("BG Now: 4.0 mmol/L");
    }

    [Fact]
    public async Task Raising_reads_glucose_in_the_setup_default_when_the_owner_saved_no_units()
    {
        _tenant.SetupDefaultUnits("mmol");

        await _tenant.Relay().RaiseAsync(Payload(AlertRuleSeverity.Warning, 72m), CancellationToken.None);

        _tenant.Sent.Should().ContainSingle().Which.Notify.Message.Should().Be("BG Now: 4.0 mmol/L");
    }

    [Fact]
    public async Task Raising_an_info_rule_sends_nothing()
    {
        await _tenant.Relay().RaiseAsync(Payload(AlertRuleSeverity.Info), CancellationToken.None);

        _tenant.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Raising_a_notice_about_a_rule_sends_nothing_however_severe_the_rule()
    {
        var notices = Enum.GetValues<AlertPayloadKind>().Where(k => k != AlertPayloadKind.Excursion);

        foreach (var kind in notices)
            await _tenant.Relay().RaiseAsync(Payload(AlertRuleSeverity.Critical, mgdl: null) with { Kind = kind }, CancellationToken.None);

        _tenant.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task The_all_clear_waits_while_another_alarm_still_sounds()
    {
        var closing = await _tenant.SeedAsync(AlertRuleSeverity.Warning, "High");
        await _tenant.SeedAsync(AlertRuleSeverity.Critical);
        await _tenant.ResolveAsync(closing.ExcursionId);

        await _tenant.Relay().ClearIfQuietAsync([closing.ExcursionId], CancellationToken.None);

        _tenant.Clears.Should().BeEmpty();
    }

    [Fact]
    public async Task The_all_clear_goes_out_when_the_last_alarm_resolves()
    {
        var first = await _tenant.SeedAsync(AlertRuleSeverity.Warning, "High");
        var last = await _tenant.SeedAsync(AlertRuleSeverity.Critical);
        var relay = _tenant.Relay();

        await _tenant.ResolveAsync(first.ExcursionId);
        await relay.ClearIfQuietAsync([first.ExcursionId], CancellationToken.None);
        await _tenant.ResolveAsync(last.ExcursionId);
        await relay.ClearIfQuietAsync([last.ExcursionId], CancellationToken.None);

        _tenant.Clears.Should().ContainSingle().Which.Notify.Clear.Should().BeTrue();
    }

    [Fact]
    public async Task A_members_mute_does_not_quiet_the_tenants_alarm()
    {
        var closing = await _tenant.SeedAsync(AlertRuleSeverity.Warning, "High");
        var muted = await _tenant.SeedAsync(AlertRuleSeverity.Critical);
        await _tenant.MuteAsync(muted.ExcursionId);
        await _tenant.ResolveAsync(closing.ExcursionId);

        await _tenant.Relay().ClearIfQuietAsync([closing.ExcursionId], CancellationToken.None);

        _tenant.Clears.Should().BeEmpty();
    }

    [Theory]
    [InlineData("acknowledged")]
    [InlineData("snoozed into the future")]
    [InlineData("suppressed by do not disturb")]
    [InlineData("of a disabled rule")]
    public async Task An_excursion_that_does_not_sound_does_not_hold_back_the_all_clear(string quiet)
    {
        var closing = await _tenant.SeedAsync(AlertRuleSeverity.Critical);
        await (quiet switch
        {
            "acknowledged" => _tenant.SeedAsync(acknowledged: true),
            "snoozed into the future" => _tenant.SeedAsync(snoozedUntil: AlarmTestTenant.Now.AddMinutes(10)),
            "suppressed by do not disturb" => _tenant.SeedAsync(suppressionReason: "quiet_hours"),
            _ => _tenant.SeedAsync(ruleEnabled: false),
        });
        await _tenant.ResolveAsync(closing.ExcursionId);

        await _tenant.Relay().ClearIfQuietAsync([closing.ExcursionId], CancellationToken.None);

        _tenant.Clears.Should().ContainSingle();
    }

    [Theory]
    [InlineData("whose snooze has lapsed")]
    [InlineData("in hysteresis")]
    public async Task An_open_excursion_holds_back_the_all_clear_and_is_replayed(string sounding)
    {
        var closing = await _tenant.SeedAsync(AlertRuleSeverity.Warning, "High");
        var open = await (sounding == "in hysteresis"
            ? _tenant.SeedAsync(inHysteresis: true)
            : _tenant.SeedAsync(snoozedUntil: AlarmTestTenant.Now.AddMinutes(-1), snoozeCount: 1));
        await _tenant.ResolveAsync(closing.ExcursionId);
        var relay = _tenant.Relay();

        await relay.ClearIfQuietAsync([closing.ExcursionId], CancellationToken.None);

        _tenant.Clears.Should().BeEmpty();
        (await relay.HighestAlarmingAsync(CancellationToken.None))!
            .Notify.Group.Should().Be(open.ExcursionId.ToString());
    }

    [Fact]
    public async Task A_change_to_an_excursion_that_raised_no_alarm_sends_no_all_clear()
    {
        await _tenant.SeedAsync(AlertRuleSeverity.Critical, "Ended earlier", resolved: true);
        var info = await _tenant.SeedAsync(AlertRuleSeverity.Info, "Note");
        var test = await _tenant.SeedAsync(AlertRuleSeverity.Critical, isTest: true);
        await _tenant.ResolveAsync(info.ExcursionId);
        await _tenant.ResolveAsync(test.ExcursionId);

        await _tenant.Relay().ClearIfQuietAsync([info.ExcursionId, test.ExcursionId], CancellationToken.None);

        _tenant.Clears.Should().BeEmpty();
    }

    [Fact]
    public async Task A_new_subscriber_hears_only_the_most_severe_sounding_alarm()
    {
        await _tenant.SeedAsync(AlertRuleSeverity.Warning, "High", triggeredAt: AlarmTestTenant.Now.AddMinutes(-1));
        await _tenant.SeedAsync(AlertRuleSeverity.Critical, "Older urgent low", triggeredAt: AlarmTestTenant.Now.AddMinutes(-40));
        var newest = await _tenant.SeedAsync(AlertRuleSeverity.Critical, "Urgent low", triggeredAt: AlarmTestTenant.Now.AddMinutes(-10));
        await _tenant.SeedAsync(AlertRuleSeverity.Critical, "Snoozed", triggeredAt: AlarmTestTenant.Now.AddMinutes(-2),
            snoozedUntil: AlarmTestTenant.Now.AddMinutes(10));
        _tenant.LatestReading(mgdl: 50);

        var alarm = await _tenant.Relay().HighestAlarmingAsync(CancellationToken.None);

        alarm!.EventName.Should().Be(EngineAlarmEvents.UrgentAlarm);
        alarm.Notify.Group.Should().Be(newest.ExcursionId.ToString());
        alarm.Notify.Title.Should().Be("Urgent low");
        alarm.Notify.Message.Should().Be("BG Now: 50 mg/dL");
    }

    [Fact]
    public async Task A_new_subscriber_reads_glucose_in_the_tenants_units()
    {
        _tenant.Units("mmol");
        await _tenant.SeedAsync();
        _tenant.LatestReading(mgdl: 54);

        var alarm = await _tenant.Relay().HighestAlarmingAsync(CancellationToken.None);

        alarm!.Notify.Message.Should().Be("BG Now: 3.0 mmol/L");
    }

    [Fact]
    public async Task A_rule_holding_a_severity_no_member_has_sounds_and_ranks_as_critical()
    {
        await _tenant.SeedAsync(AlertRuleSeverity.Critical, "Urgent low", triggeredAt: AlarmTestTenant.Now.AddMinutes(-40));
        var unreadable = await _tenant.SeedAsync((AlertRuleSeverity)(-1), "Legacy low", triggeredAt: AlarmTestTenant.Now.AddMinutes(-10));
        _tenant.LatestReading(mgdl: 50);

        var alarm = await _tenant.Relay().HighestAlarmingAsync(CancellationToken.None);

        alarm!.EventName.Should().Be(EngineAlarmEvents.UrgentAlarm);
        alarm.Notify.Group.Should().Be(unreadable.ExcursionId.ToString(), "both read as critical, so the newer one leads");
    }

    [Fact]
    public async Task A_new_subscriber_costs_no_read_for_a_trend_the_alarm_does_not_show()
    {
        await _tenant.SeedAsync(AlertRuleSeverity.Critical);
        _tenant.LatestReading(mgdl: 50);

        await _tenant.Relay().HighestAlarmingAsync(CancellationToken.None);

        _tenant.Canonical.Verify(
            c => c.GetStreamPredecessorAsync(It.IsAny<SensorGlucose>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task A_reading_dated_ahead_is_left_out_of_the_replayed_alarm()
    {
        await _tenant.SeedAsync(AlertRuleSeverity.Critical);
        _tenant.Canonical
            .Setup(c => c.GetLatestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensorGlucose { Timestamp = AlarmTestTenant.Now.AddHours(1), Mgdl = 300 });
        _tenant.Canonical
            .Setup(c => c.GetLatestAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensorGlucose { Timestamp = AlarmTestTenant.Now.AddMinutes(-2), Mgdl = 50 });

        var alarm = await _tenant.Relay().HighestAlarmingAsync(CancellationToken.None);

        alarm!.Notify.Message.Should().Be("BG Now: 50 mg/dL");
    }

    [Fact]
    public async Task A_stale_reading_is_left_out_of_the_replayed_alarm()
    {
        await _tenant.SeedAsync(AlertRuleSeverity.Critical);
        _tenant.LatestReading(mgdl: 50, minutesAgo: 30);

        var alarm = await _tenant.Relay().HighestAlarmingAsync(CancellationToken.None);

        alarm!.Notify.Message.Should().Be("Urgent low");
    }

    [Fact]
    public async Task An_invalid_reading_is_left_out_of_the_replayed_alarm()
    {
        await _tenant.SeedAsync(AlertRuleSeverity.Critical);
        _tenant.LatestReading(mgdl: 40, quality: SensorGlucoseQuality.Invalid);

        var alarm = await _tenant.Relay().HighestAlarmingAsync(CancellationToken.None);

        alarm!.Notify.Message.Should().Be("Urgent low");
    }

    [Fact]
    public async Task A_new_subscriber_hears_nothing_when_nothing_sounds()
    {
        await _tenant.SeedAsync(AlertRuleSeverity.Critical, acknowledged: true);
        await _tenant.SeedAsync(AlertRuleSeverity.Critical, resolved: true);
        await _tenant.SeedAsync(AlertRuleSeverity.Info, "Note");

        (await _tenant.Relay().HighestAlarmingAsync(CancellationToken.None)).Should().BeNull();
    }

    public static TheoryData<string> Excursions => new()
    {
        "critical", "warning", "info", "unreadable severity", "acknowledged", "resolved", "snoozed",
        "lapsed snooze", "suppressed", "disabled rule", "test fire", "in hysteresis",
    };

    [Theory]
    [MemberData(nameof(Excursions))]
    public async Task One_excursion_in_memory_sounds_exactly_when_the_store_reads_it_as_alarming(string excursion)
    {
        var now = AlarmTestTenant.Now;
        var seeded = await (excursion switch
        {
            "critical" => _tenant.SeedAsync(AlertRuleSeverity.Critical),
            "warning" => _tenant.SeedAsync(AlertRuleSeverity.Warning),
            "info" => _tenant.SeedAsync(AlertRuleSeverity.Info),
            "unreadable severity" => _tenant.SeedAsync((AlertRuleSeverity)(-1)),
            "acknowledged" => _tenant.SeedAsync(acknowledged: true),
            "resolved" => _tenant.SeedAsync(resolved: true),
            "snoozed" => _tenant.SeedAsync(snoozedUntil: now.AddMinutes(10)),
            "lapsed snooze" => _tenant.SeedAsync(snoozedUntil: now.AddMinutes(-1)),
            "suppressed" => _tenant.SeedAsync(suppressionReason: "quiet_hours"),
            "disabled rule" => _tenant.SeedAsync(ruleEnabled: false),
            "test fire" => _tenant.SeedAsync(isTest: true),
            _ => _tenant.SeedAsync(inHysteresis: true),
        });
        await using var db = await _tenant.Contexts.CreateDbContextAsync();
        var loaded = await db.AlertExcursions.AsNoTracking()
            .Include(e => e.AlertRule)
            .Include(e => e.Instances)
            .SingleAsync(e => e.Id == seeded.ExcursionId);

        var inStore = await _tenant.Relay().HighestAlarmingAsync(CancellationToken.None) is not null;

        EngineAlarmRelay.IsAlarming(loaded, now).Should().Be(inStore);
    }

    private sealed class FailingContexts(Exception failure) : IDbContextFactory<NocturneDbContext>
    {
        public NocturneDbContext CreateDbContext() => throw failure;
    }

    private EngineAlarmRelay RelayOverFailingStore(Exception failure, ListLogger<EngineAlarmRelay> logger) => new(
        new FailingContexts(failure).AsNocturneFactory(),
        _tenant.Accessor,
        Mock.Of<ITenantGlucoseUnits>(),
        _tenant.Canonical.Object,
        _tenant.Broadcast.Object,
        _tenant.Time,
        logger);

    public static TheoryData<Exception> Defects => new()
    {
        new InvalidOperationException("no tenant"),
        new NullReferenceException(),
        new TimeoutException(),
    };

    [Fact]
    public async Task A_failed_read_of_the_units_is_logged_and_raises_no_alarm()
    {
        _tenant.Appearance
            .Setup(a => a.GetTenantAppearanceAsync(AlarmTestTenant.Tenant, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("connection refused"));
        var logger = new ListLogger<EngineAlarmRelay>();
        var relay = new EngineAlarmRelay(
            _tenant.Contexts.AsNocturneFactory(), _tenant.Accessor,
            new TenantGlucoseUnits(_tenant.Accessor, _tenant.Appearance.Object, _tenant.SetupDefaults.Object),
            _tenant.Canonical.Object, _tenant.Broadcast.Object, _tenant.Time, logger);

        await relay.RaiseAsync(Payload(AlertRuleSeverity.Critical), CancellationToken.None);

        _tenant.Sent.Should().BeEmpty();
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Exception is NpgsqlException);
    }

    [Theory]
    [MemberData(nameof(Defects))]
    public async Task A_defect_raising_the_alarm_reaches_the_caller(Exception defect)
    {
        _tenant.Appearance
            .Setup(a => a.GetTenantAppearanceAsync(AlarmTestTenant.Tenant, It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);

        var raise = () => _tenant.Relay().RaiseAsync(Payload(AlertRuleSeverity.Critical), CancellationToken.None);

        (await raise.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
    }

    [Fact]
    public async Task A_failed_read_of_the_alarms_is_logged_and_sends_no_all_clear()
    {
        var logger = new ListLogger<EngineAlarmRelay>();

        await RelayOverFailingStore(new NpgsqlException("connection refused"), logger)
            .ClearIfQuietAsync([Guid.NewGuid()], CancellationToken.None);

        _tenant.Clears.Should().BeEmpty();
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Exception is NpgsqlException);
    }

    [Theory]
    [MemberData(nameof(Defects))]
    public async Task A_defect_deciding_the_all_clear_reaches_the_caller(Exception defect)
    {
        var closing = await _tenant.SeedAsync(AlertRuleSeverity.Warning, "High");
        await _tenant.ResolveAsync(closing.ExcursionId);
        _tenant.Broadcast
            .Setup(b => b.BroadcastEngineAlarmAsync(EngineAlarmEvents.ClearAlarm, It.IsAny<NotificationBase>()))
            .ThrowsAsync(defect);

        var clear = () => _tenant.Relay().ClearIfQuietAsync([closing.ExcursionId], CancellationToken.None);

        (await clear.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
    }

    private Task<V4AlarmState?> DisplayedAsync(Guid? subjectId = null) =>
        _tenant.Relay().DisplayedAlarmAsync(subjectId, CancellationToken.None);

    [Fact]
    public async Task A_display_shows_the_firing_alarm_and_nothing_once_it_ends()
    {
        var started = AlarmTestTenant.Now.AddMinutes(-7);
        var firing = await _tenant.SeedAsync(
            AlertRuleSeverity.Critical, "Night low", triggeredAt: started, scopeClass: RuleScopeClass.Low);

        (await DisplayedAsync()).Should().BeEquivalentTo(new V4AlarmState
        {
            Level = 2,
            Type = "urgent_low",
            Message = "Night low",
            TriggeredMills = new DateTimeOffset(started).ToUnixTimeMilliseconds(),
        });

        await _tenant.ResolveAsync(firing.ExcursionId);

        (await DisplayedAsync()).Should().BeNull();
    }

    [Theory]
    [InlineData(AlertRuleSeverity.Critical, RuleScopeClass.High, 2, "urgent_high")]
    [InlineData(AlertRuleSeverity.Warning, RuleScopeClass.High, 1, "high")]
    [InlineData(AlertRuleSeverity.Warning, RuleScopeClass.Low, 1, "low")]
    [InlineData(AlertRuleSeverity.Critical, RuleScopeClass.Undirected, 2, "signal_loss")]
    [InlineData(AlertRuleSeverity.Warning, RuleScopeClass.Composite, 1, "signal_loss")]
    [InlineData((AlertRuleSeverity)(-1), RuleScopeClass.Low, 2, "urgent_low")]
    public async Task A_displayed_alarm_has_the_hubs_level_and_names_its_direction_or_its_condition(
        AlertRuleSeverity severity, RuleScopeClass scopeClass, int level, string type)
    {
        await _tenant.SeedAsync(severity, conditionType: AlertConditionType.SignalLoss, scopeClass: scopeClass);

        var shown = await DisplayedAsync();

        shown!.Level.Should().Be(level);
        shown.Type.Should().Be(type);
    }

    [Theory]
    [InlineData("acknowledged", true)]
    [InlineData("snoozed", false)]
    [InlineData("suppressed", false)]
    public async Task An_alarm_that_does_not_sound_is_displayed_as_silenced(string quiet, bool acknowledged)
    {
        var until = AlarmTestTenant.Now.AddMinutes(10);
        await (quiet switch
        {
            "acknowledged" => _tenant.SeedAsync(acknowledged: true),
            "snoozed" => _tenant.SeedAsync(snoozedUntil: until),
            _ => _tenant.SeedAsync(suppressionReason: "dnd:all"),
        });

        var shown = await DisplayedAsync();

        shown!.IsSilenced.Should().BeTrue();
        shown.IsAcknowledged.Should().Be(acknowledged);
        shown.SilenceExpiresMills.Should().Be(
            quiet == "snoozed" ? new DateTimeOffset(until).ToUnixTimeMilliseconds() : (long?)null);
    }

    [Fact]
    public async Task An_acknowledged_alarm_does_not_sound_again_when_its_snooze_ends()
    {
        await _tenant.SeedAsync(acknowledged: true, snoozedUntil: AlarmTestTenant.Now.AddMinutes(10));

        (await DisplayedAsync())!.SilenceExpiresMills.Should().BeNull();
    }

    [Fact]
    public async Task A_lapsed_snooze_does_not_silence_a_displayed_alarm()
    {
        await _tenant.SeedAsync(snoozedUntil: AlarmTestTenant.Now.AddMinutes(-1));

        var shown = await DisplayedAsync();

        shown!.IsSilenced.Should().BeFalse();
        shown.SilenceExpiresMills.Should().BeNull();
    }

    [Fact]
    public async Task A_sounding_warning_is_displayed_before_an_acknowledged_critical_alarm()
    {
        await _tenant.SeedAsync(AlertRuleSeverity.Critical, "Urgent low", acknowledged: true);
        await _tenant.SeedAsync(AlertRuleSeverity.Warning, "High");

        var shown = await DisplayedAsync();

        shown!.Message.Should().Be("High");
        shown.IsSilenced.Should().BeFalse();
    }

    [Fact]
    public async Task Of_two_sounding_alarms_the_critical_one_is_displayed_though_it_is_older()
    {
        await _tenant.SeedAsync(AlertRuleSeverity.Critical, "Urgent low", triggeredAt: AlarmTestTenant.Now.AddMinutes(-40));
        await _tenant.SeedAsync(AlertRuleSeverity.Warning, "High", triggeredAt: AlarmTestTenant.Now.AddMinutes(-1));

        (await DisplayedAsync())!.Message.Should().Be("Urgent low");
    }

    [Fact]
    public async Task Of_two_equal_alarms_the_newest_is_displayed_and_then_the_lowest_id()
    {
        await _tenant.SeedAsync(name: "Older", triggeredAt: AlarmTestTenant.Now.AddMinutes(-40));
        var first = await _tenant.SeedAsync(name: "First", triggeredAt: AlarmTestTenant.Now.AddMinutes(-10));
        var second = await _tenant.SeedAsync(name: "Second", triggeredAt: AlarmTestTenant.Now.AddMinutes(-10));

        (await DisplayedAsync())!.Message.Should().Be(
            first.ExcursionId.CompareTo(second.ExcursionId) < 0 ? "First" : "Second");
    }

    [Fact]
    public async Task An_info_rule_and_a_test_fire_are_not_displayed_as_alarms()
    {
        await _tenant.SeedAsync(AlertRuleSeverity.Info, "Note");
        await _tenant.SeedAsync(AlertRuleSeverity.Critical, isTest: true);

        (await DisplayedAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_mute_silences_the_displayed_alarm_for_the_one_who_muted_it()
    {
        var muter = Guid.NewGuid();
        var firing = await _tenant.SeedAsync();
        await _tenant.MuteAsync(firing.ExcursionId, muter);

        var forMuter = await DisplayedAsync(muter);
        forMuter!.IsSilenced.Should().BeTrue();
        forMuter.IsAcknowledged.Should().BeFalse();
        (await DisplayedAsync(Guid.NewGuid()))!.IsSilenced.Should().BeFalse();
        (await DisplayedAsync())!.IsSilenced.Should().BeFalse();
    }

    [Fact]
    public async Task A_muted_alarm_does_not_sound_again_for_the_muter_when_its_snooze_ends()
    {
        var muter = Guid.NewGuid();
        var until = AlarmTestTenant.Now.AddMinutes(10);
        var snoozed = await _tenant.SeedAsync(snoozedUntil: until);
        await _tenant.MuteAsync(snoozed.ExcursionId, muter);

        (await DisplayedAsync(muter))!.SilenceExpiresMills.Should().BeNull();
        (await DisplayedAsync())!.SilenceExpiresMills.Should().Be(new DateTimeOffset(until).ToUnixTimeMilliseconds());
    }

    [Theory]
    [InlineData(SensorRangeSide.Above, 401, true, "BG Now: HIGH")]
    [InlineData(SensorRangeSide.Below, 39, false, "BG Now: LOW")]
    public void A_reading_past_the_sensors_range_is_said_as_the_word_without_a_unit(
        SensorRangeSide side, int mgdl, bool useMmol, string message)
    {
        EngineAlarmRelay.Map(Payload(AlertRuleSeverity.Critical, mgdl) with { OutsideSensorRange = side }, useMmol, At)!
            .Notify.Message.Should().Be(message);
    }

    [Fact]
    public async Task A_new_subscriber_hears_the_word_for_such_a_reading()
    {
        await _tenant.SeedAsync(AlertRuleSeverity.Critical);
        _tenant.LatestReading(mgdl: 401, outside: SensorRangeSide.Above);

        (await _tenant.Relay().HighestAlarmingAsync(CancellationToken.None))!.Notify.Message.Should().Be("BG Now: HIGH");
    }
}
