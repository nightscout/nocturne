using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// An <c>/alarm</c> ack names an engine alarm by its excursion and snoozes it through the engine; an
/// ack the engine refuses must leave the alarm sounding on every subscriber.
/// </summary>
[Trait("Category", "Unit")]
public class AlarmAckHandlerTests
{
    private readonly AlarmTestTenant _tenant = new();
    private readonly Mock<INotificationV1Service> _legacy = new();

    private NotificationAckResponse _legacyAnswer = new() { Success = true };

    private AlarmAckHandler CreateHandler(IAlertSnoozeService? snoozes = null)
    {
        _legacy
            .Setup(l => l.AckNotificationAsync(It.IsAny<NotificationAckRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _legacyAnswer);
        var relay = _tenant.Relay();
        var snooze = new AlertSnoozeService(
            _tenant.Contexts.AsNocturneFactory(),
            _tenant.Accessor,
            new Mock<IAlertRepository>().RecordingSnoozesIn(_tenant.Contexts.AsNocturneFactory()).Object,
            StoredSupersession.Of(AlertSupersession.None),
            _tenant.Broadcast.Object,
            relay,
            new AlertRenotifier(
                _tenant.Accessor,
                Mock.Of<IAlertRepository>(),
                Mock.Of<IAlertRuleRepository>(),
                Mock.Of<IAlertDeliveryService>(),
                Mock.Of<ISensorContextEnricher>(),
                _tenant.Canonical.Object,
                _tenant.Time,
                NullLogger<AlertRenotifier>.Instance),
            Mock.Of<IExcursionResolutionHandler>(),
            Lifecycles.Engine(_tenant.Time),
            _tenant.Time,
            NullLogger<AlertSnoozeService>.Instance);

        return new AlarmAckHandler(
            _tenant.Contexts.AsNocturneFactory(),
            new AlertRepository(_tenant.Contexts.AsNocturneFactory()),
            snoozes ?? snooze,
            relay,
            _legacy.Object,
            _tenant.Time,
            NullLogger<AlarmAckHandler>.Instance);
    }

    [Fact]
    public async Task An_ack_snoozes_the_excursion_for_the_silence_time_and_clears_the_last_alarm()
    {
        var urgent = await _tenant.SeedAsync();

        var result = await CreateHandler().AckAsync(2, urgent.ExcursionId.ToString(), 15 * 60_000 + 1, actingFor: null, CancellationToken.None);

        result.Success.Should().BeTrue();
        (await _tenant.InstanceAsync(urgent.InstanceId)).SnoozedUntil.Should().Be(AlarmTestTenant.Now.AddMinutes(16));
        _tenant.Clears.Should().ContainSingle();
        _legacy.VerifyNoOtherCalls();
    }

    /// <summary>The bridge sends 0 for a level that a client left out.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task An_ack_of_no_level_silences_and_clears_nothing(int level)
    {
        var urgent = await _tenant.SeedAsync();

        var result = await CreateHandler().AckAsync(level, "default", 60_000, actingFor: null, CancellationToken.None);

        (result.Success, result.StillSounds).Should().Be((false, true));
        (await _tenant.InstanceAsync(urgent.InstanceId)).SnoozedUntil.Should().BeNull();
        _legacy.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_ack_relayed_for_a_subscriber_puts_the_subscriber_on_the_timeline()
    {
        var urgent = await _tenant.SeedAsync();
        var subscriber = new AlertActor(AlertActorKind.Member, Guid.NewGuid(), GrantId: Guid.NewGuid());

        await CreateHandler().AckAsync(2, urgent.ExcursionId.ToString(), 60_000, subscriber, CancellationToken.None);

        await using var db = await _tenant.Contexts.CreateDbContextAsync();
        db.AlertExcursionEvents.Should().ContainSingle().Which.Should().Match<AlertExcursionEventEntity>(e =>
            e.Kind == AlertExcursionEventKind.Snoozed
            && e.ActorKind == AlertActorKind.Member
            && e.ActorId == subscriber.Id
            && e.GrantId == subscriber.GrantId);
    }

    [Fact]
    public async Task An_ack_of_an_excursion_with_several_instances_reads_as_one_snooze_on_the_timeline()
    {
        var urgent = await _tenant.SeedAsync();
        await using (var seed = await _tenant.Contexts.CreateDbContextAsync())
        {
            seed.TenantId = AlarmTestTenant.Tenant;
            seed.AlertInstances.Add(new AlertInstanceEntity
            {
                Id = Guid.NewGuid(), TenantId = AlarmTestTenant.Tenant, AlertExcursionId = urgent.ExcursionId,
                TriggeredAt = AlarmTestTenant.Now.AddMinutes(-20),
            });
            await seed.SaveChangesAsync();
        }
        _tenant.Time.AutoAdvanceAmount = TimeSpan.FromMilliseconds(3);
        var subscriber = new AlertActor(AlertActorKind.NightscoutClient, null);

        await CreateHandler().AckAsync(2, urgent.ExcursionId.ToString(), 60_000, subscriber, CancellationToken.None);

        await using var db = await _tenant.Contexts.CreateDbContextAsync();
        db.TenantId = AlarmTestTenant.Tenant;
        db.AlertExcursionEvents.Should().HaveCount(2, "each instance is snoozed");
        var timeline = await AlertTimeline.ReadAsync(
            db, [urgent.ExcursionId], Array.Empty<AlertReceipt>().ToLookup(_ => urgent.ExcursionId), CancellationToken.None);
        timeline[urgent.ExcursionId].Should().ContainSingle()
            .Which.Should().Match<AlertTimelineEntry>(e =>
                e.Kind == AlertTimelineEntryKind.Snoozed && e.ActorKind == AlertActorKind.NightscoutClient);
    }

    [Fact]
    public async Task An_ack_snoozes_the_instance_still_open_beside_a_resolved_one()
    {
        var urgent = await _tenant.SeedAsync();
        await using (var seed = await _tenant.Contexts.CreateDbContextAsync())
        {
            seed.TenantId = AlarmTestTenant.Tenant;
            seed.AlertInstances.Add(new AlertInstanceEntity
            {
                Id = Guid.NewGuid(), TenantId = AlarmTestTenant.Tenant, AlertExcursionId = urgent.ExcursionId,
                TriggeredAt = AlarmTestTenant.Now.AddMinutes(-40), ResolvedAt = AlarmTestTenant.Now.AddMinutes(-35),
            });
            await seed.SaveChangesAsync();
        }

        var result = await CreateHandler().AckAsync(2, urgent.ExcursionId.ToString(), 60_000, actingFor: null, CancellationToken.None);

        result.Success.Should().BeTrue();
        (await _tenant.InstanceAsync(urgent.InstanceId)).SnoozedUntil.Should().Be(AlarmTestTenant.Now.AddMinutes(1));
    }

    [Fact]
    public async Task An_ack_leaves_another_sounding_alarm_uncleared()
    {
        var urgent = await _tenant.SeedAsync();
        await _tenant.SeedAsync(AlertRuleSeverity.Warning, "High");

        var result = await CreateHandler().AckAsync(2, urgent.ExcursionId.ToString(), 60_000, actingFor: null, CancellationToken.None);

        result.Success.Should().BeTrue();
        _tenant.Clears.Should().BeEmpty();
    }

    [Fact]
    public async Task An_ack_past_the_snooze_limit_fails_and_clears_nothing()
    {
        var urgent = await _tenant.SeedAsync(snoozeCount: 3);

        var result = await CreateHandler().AckAsync(2, urgent.ExcursionId.ToString(), 60_000, actingFor: null, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.StillSounds.Should().BeTrue();
        (await _tenant.InstanceAsync(urgent.InstanceId)).SnoozedUntil.Should().BeNull();
        _tenant.Clears.Should().BeEmpty();
    }

    [Fact]
    public async Task An_ack_refused_for_an_alarm_someone_acknowledged_reports_nothing_sounding()
    {
        var quiet = await _tenant.SeedAsync(snoozeCount: 3, acknowledged: true);

        var result = await CreateHandler().AckAsync(2, quiet.ExcursionId.ToString(), 60_000, actingFor: null, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.StillSounds.Should().BeFalse();
    }

    [Theory]
    [InlineData("7F9C24E8-3B12-4FEF-91D0-5C6A2B7E8D90")]
    [InlineData("7f9c24e83b124fef91d05c6a2b7e8d90")]
    public async Task An_ack_of_a_uuid_group_that_names_no_excursion_reaches_the_v2_alarms(string group)
    {
        var result = await CreateHandler().AckAsync(2, group, 60_000, actingFor: null, CancellationToken.None);

        result.Should().BeSameAs(_legacyAnswer);
        LegacyAck(group, clear: AlarmClearReach.Every);
    }

    [Fact]
    public async Task An_ack_of_a_uuid_group_that_names_no_excursion_clears_only_the_overlay_while_an_alarm_sounds()
    {
        var urgent = await _tenant.SeedAsync();
        var group = Guid.NewGuid().ToString();

        await CreateHandler().AckAsync(2, group, 60_000, actingFor: null, CancellationToken.None);

        LegacyAck(group, clear: AlarmClearReach.WebOverlay);
        (await _tenant.InstanceAsync(urgent.InstanceId)).SnoozedUntil.Should().BeNull();
        _tenant.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task An_ack_of_an_ended_excursion_fails_and_reaches_no_v2_alarm()
    {
        var ended = await _tenant.SeedAsync(resolved: true);

        var result = await CreateHandler().AckAsync(2, ended.ExcursionId.ToString(), 60_000, actingFor: null, CancellationToken.None);

        (result.Success, result.StillSounds).Should().Be((false, false));
        result.Message.Should().Contain("was not snoozed");
        _legacy.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_ack_of_a_test_fire_snoozes_it_and_reaches_no_v2_alarm()
    {
        var test = await _tenant.SeedAsync(isTest: true);

        var result = await CreateHandler().AckAsync(2, test.ExcursionId.ToString(), 60_000, actingFor: null, CancellationToken.None);

        result.Success.Should().BeTrue();
        (await _tenant.InstanceAsync(test.InstanceId)).SnoozedUntil.Should().Be(AlarmTestTenant.Now.AddMinutes(1));
        _legacy.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_ack_of_a_notice_fails_and_reaches_no_v2_alarm()
    {
        var notice = await _tenant.SeedAsync();
        await using (var db = await _tenant.Contexts.CreateDbContextAsync())
        {
            (await db.AlertExcursions.SingleAsync(e => e.Id == notice.ExcursionId)).UnevaluableConditionVersion = "1";
            await db.SaveChangesAsync();
        }

        var result = await CreateHandler().AckAsync(2, notice.ExcursionId.ToString(), 60_000, actingFor: null, CancellationToken.None);

        result.Success.Should().BeFalse();
        (await _tenant.InstanceAsync(notice.InstanceId)).SnoozedUntil.Should().BeNull();
        _legacy.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_ack_of_an_excursion_without_an_instance_fails_and_reaches_no_v2_alarm()
    {
        var opening = await _tenant.SeedAsync();
        await using (var db = await _tenant.Contexts.CreateDbContextAsync())
        {
            db.AlertInstances.Remove(await db.AlertInstances.SingleAsync(i => i.Id == opening.InstanceId));
            await db.SaveChangesAsync();
        }

        var result = await CreateHandler().AckAsync(2, opening.ExcursionId.ToString(), 60_000, actingFor: null, CancellationToken.None);

        result.Success.Should().BeFalse();
        _legacy.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_ack_for_an_excursion_of_another_tenant_leaves_it_and_reads_as_a_group_of_this_one()
    {
        var foreign = await _tenant.SeedAsync(tenantId: Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"));

        await CreateHandler().AckAsync(2, foreign.ExcursionId.ToString(), 60_000, actingFor: null, CancellationToken.None);

        (await _tenant.InstanceAsync(foreign.InstanceId)).SnoozedUntil.Should().BeNull();
        LegacyAck(foreign.ExcursionId.ToString(), clear: AlarmClearReach.Every);
    }

    [Theory]
    [InlineData("default")]
    [InlineData("")]
    [InlineData(null)]
    public async Task An_ack_of_the_default_group_or_none_snoozes_every_sounding_alarm(string? group)
    {
        var urgent = await _tenant.SeedAsync();
        var warning = await _tenant.SeedAsync(AlertRuleSeverity.Warning, "High");
        var subscriber = new AlertActor(AlertActorKind.App, Guid.NewGuid());

        var result = await CreateHandler().AckAsync(2, group, 30 * 60_000, subscriber, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.StillSounds.Should().BeFalse();
        (await _tenant.InstanceAsync(urgent.InstanceId)).SnoozedUntil.Should().Be(AlarmTestTenant.Now.AddMinutes(30));
        (await _tenant.InstanceAsync(warning.InstanceId)).SnoozedUntil.Should().Be(AlarmTestTenant.Now.AddMinutes(30));
        _tenant.Clears.Should().ContainSingle("only the last snooze leaves nothing sounding");
        LegacyAck(group: "default", clear: AlarmClearReach.WebOverlay);
        await using var db = await _tenant.Contexts.CreateDbContextAsync();
        db.AlertExcursionEvents.Should().HaveCount(2).And.OnlyContain(e =>
            e.Kind == AlertExcursionEventKind.Snoozed && e.ActorId == subscriber.Id);
    }

    [Fact]
    public async Task A_warning_ack_leaves_a_critical_alarm_sounding_and_clears_nothing()
    {
        var urgent = await _tenant.SeedAsync();
        var warning = await _tenant.SeedAsync(AlertRuleSeverity.Warning, "High");

        await CreateHandler().AckAsync(1, "default", 60_000, actingFor: null, CancellationToken.None);

        (await _tenant.InstanceAsync(urgent.InstanceId)).SnoozedUntil.Should().BeNull();
        (await _tenant.InstanceAsync(warning.InstanceId)).SnoozedUntil.Should().NotBeNull();
        _tenant.Clears.Should().BeEmpty();
        LegacyAck(group: "default", clear: AlarmClearReach.WebOverlay, level: 1);
    }

    [Fact]
    public async Task A_warning_ack_of_a_critical_excursion_is_refused()
    {
        var urgent = await _tenant.SeedAsync();

        var result = await CreateHandler().AckAsync(1, urgent.ExcursionId.ToString(), 60_000, actingFor: null, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.StillSounds.Should().BeTrue();
        (await _tenant.InstanceAsync(urgent.InstanceId)).SnoozedUntil.Should().BeNull();
    }

    [Fact]
    public async Task A_warning_ack_does_not_extend_the_silence_of_a_critical_excursion()
    {
        var until = AlarmTestTenant.Now.AddMinutes(5);
        var snoozed = await _tenant.SeedAsync(snoozedUntil: until, snoozeCount: 1);

        var result = await CreateHandler().AckAsync(1, snoozed.ExcursionId.ToString(), 86_400_000, actingFor: null, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.StillSounds.Should().BeFalse();
        (await _tenant.InstanceAsync(snoozed.InstanceId)).SnoozedUntil.Should().Be(until);
    }

    [Theory]
    [InlineData("default")]
    [InlineData("Time Ago")]
    public async Task An_ack_with_no_engine_alarm_sounding_clears_every_client(string group)
    {
        await CreateHandler().AckAsync(2, group, 60_000, actingFor: null, CancellationToken.None);

        LegacyAck(group, clear: AlarmClearReach.Every);
    }

    [Fact]
    public async Task A_snooze_that_keeps_losing_is_reported_and_does_not_keep_the_others_sounding()
    {
        var first = await _tenant.SeedAsync();
        var second = await _tenant.SeedAsync(AlertRuleSeverity.Warning, "High");
        var snoozes = new Mock<IAlertSnoozeService>();
        snoozes
            .Setup(s => s.SnoozeTogetherAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<int>(), It.IsAny<AlertActor?>(),
                It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SnoozeOutcome(SnoozeResult.Snoozed));
        snoozes
            .Setup(s => s.SnoozeTogetherAsync(It.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(first.InstanceId)), It.IsAny<int>(),
                It.IsAny<AlertActor?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DbUpdateConcurrencyException());

        var result = await CreateHandler(snoozes.Object).AckAsync(2, "default", 60_000, actingFor: null, CancellationToken.None);

        result.StillSounds.Should().BeTrue();
        snoozes.Verify(s => s.SnoozeTogetherAsync(It.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(second.InstanceId)), 1,
            null, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task An_alarm_at_its_snooze_limit_is_reported_and_does_not_keep_the_others_sounding()
    {
        var limited = await _tenant.SeedAsync(snoozeCount: 3);
        var other = await _tenant.SeedAsync(AlertRuleSeverity.Warning, "High");

        var result = await CreateHandler().AckAsync(2, "default", 60_000, actingFor: null, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.StillSounds.Should().BeTrue();
        result.Message.Should().Contain(limited.ExcursionId.ToString()).And.NotContain(other.ExcursionId.ToString());
        (await _tenant.InstanceAsync(other.InstanceId)).SnoozedUntil.Should().NotBeNull();
        _tenant.Clears.Should().BeEmpty();
        LegacyAck(group: "default", clear: AlarmClearReach.WebOverlay);
    }

    [Fact]
    public async Task An_alarm_raised_while_the_default_group_is_silenced_is_snoozed_by_the_next_ack()
    {
        _legacyAnswer = new NotificationAckResponse { Success = false, Message = "already snoozed" };
        var urgent = await _tenant.SeedAsync();

        var result = await CreateHandler().AckAsync(2, "default", 60_000, actingFor: null, CancellationToken.None);

        result.StillSounds.Should().BeFalse();
        result.Success.Should().BeTrue();
        (await _tenant.InstanceAsync(urgent.InstanceId)).SnoozedUntil.Should().NotBeNull();
    }

    [Fact]
    public async Task Another_group_reaches_only_the_legacy_snooze_and_clears_only_the_overlay_while_an_alarm_sounds()
    {
        var urgent = await _tenant.SeedAsync();

        var result = await CreateHandler().AckAsync(2, "Time Ago", 60_000, actingFor: null, CancellationToken.None);

        result.Success.Should().BeTrue();
        LegacyAck(group: "Time Ago", clear: AlarmClearReach.WebOverlay);
        (await _tenant.InstanceAsync(urgent.InstanceId)).SnoozedUntil.Should().BeNull();
        _tenant.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_silence_time_of_zero_is_nightscouts_thirty_minutes()
    {
        var urgent = await _tenant.SeedAsync();

        await CreateHandler().AckAsync(2, urgent.ExcursionId.ToString(), 0, actingFor: null, CancellationToken.None);

        (await _tenant.InstanceAsync(urgent.InstanceId)).SnoozedUntil.Should().Be(AlarmTestTenant.Now.AddMinutes(30));
    }

    private void LegacyAck(string group, AlarmClearReach clear, int level = 2) =>
        _legacy.Verify(l => l.AckNotificationAsync(
            It.Is<NotificationAckRequest>(r => r.Level == level && r.Group == group && r.Clear == clear),
            It.IsAny<CancellationToken>()), Times.Once);

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    [InlineData(1, 1)]
    [InlineData(60_000, 1)]
    [InlineData(60_001, 2)]
    [InlineData(int.MaxValue, 24 * 60)]
    public void Silence_time_becomes_whole_minutes_between_one_and_a_day(int silenceTimeMs, int minutes)
    {
        AlarmAckHandler.SilenceMinutes(silenceTimeMs).Should().Be(minutes);
    }
}
