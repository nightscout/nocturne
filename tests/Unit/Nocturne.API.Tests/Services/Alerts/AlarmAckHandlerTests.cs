using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;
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

    private AlarmAckHandler CreateHandler()
    {
        _legacy
            .Setup(l => l.AckNotificationAsync(It.IsAny<NotificationAckRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _legacyAnswer);
        var relay = _tenant.Relay();
        var snooze = new AlertSnoozeService(
            _tenant.Contexts.AsNocturneFactory(),
            _tenant.Accessor,
            new Mock<IAlertRepository>().RecordingSnoozesIn(_tenant.Contexts.AsNocturneFactory()).Object,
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
            snooze,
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

    [Fact]
    public async Task An_ack_for_an_excursion_of_another_tenant_finds_nothing()
    {
        var foreign = await _tenant.SeedAsync(tenantId: Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"));

        var result = await CreateHandler().AckAsync(2, foreign.ExcursionId.ToString(), 60_000, actingFor: null, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.StillSounds.Should().BeFalse();
        result.Message.Should().Contain(nameof(SnoozeResult.NotFound));
        (await _tenant.InstanceAsync(foreign.InstanceId)).SnoozedUntil.Should().BeNull();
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
        LegacyAck(group: "default", sendClear: true);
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
        LegacyAck(group: "default", sendClear: false, level: 1);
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
        LegacyAck(group: "default", sendClear: false);
    }

    [Fact]
    public async Task An_alarm_raised_while_the_default_group_is_silenced_is_snoozed_by_the_next_ack()
    {
        _legacyAnswer = new NotificationAckResponse { Success = false, Message = "already snoozed" };
        var urgent = await _tenant.SeedAsync();

        var result = await CreateHandler().AckAsync(2, "default", 60_000, actingFor: null, CancellationToken.None);

        result.StillSounds.Should().BeFalse();
        (await _tenant.InstanceAsync(urgent.InstanceId)).SnoozedUntil.Should().NotBeNull();
    }

    [Fact]
    public async Task Another_group_reaches_only_the_legacy_snooze_and_clears_nothing_while_an_alarm_sounds()
    {
        var urgent = await _tenant.SeedAsync();

        var result = await CreateHandler().AckAsync(2, "Time Ago", 60_000, actingFor: null, CancellationToken.None);

        result.Success.Should().BeTrue();
        LegacyAck(group: "Time Ago", sendClear: false);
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

    private void LegacyAck(string group, bool sendClear, int level = 2) =>
        _legacy.Verify(l => l.AckNotificationAsync(
            It.Is<NotificationAckRequest>(r => r.Level == level && r.Group == group && r.SendClear == sendClear),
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
