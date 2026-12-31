using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// Someone at a clock acknowledges or snoozes an alarm with no sign-in, so the change is made by an
/// unauthenticated scope and recorded as the face. On PostgreSQL under the runtime role and Row Level
/// Security, since the change and its timeline event commit in one save, and the face must reach only
/// an alarm of its own tenant that it shows.
/// </summary>
[Trait("Category", "Integration")]
public class ClockAlertActionsPostgresTests(ClockAlertActionsPostgresTests.Database database)
    : IClassFixture<ClockAlertActionsPostgresTests.Database>
{
    private const string FaceName = "Kitchen clock";

    private static readonly DateTime Now = new(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);
    private static readonly IReadOnlySet<string> OwnerChangesAlerts =
        new HashSet<string> { Scope.GlucoseRead, Scope.AlertsReadWrite };

    private readonly FakeTimeProvider _time = new(Now);
    private readonly ListLogger<AlertAcknowledgementService> _ackLog = new();
    private readonly ListLogger<AlertSnoozeService> _snoozeLog = new();
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();

    public sealed class Database() : MigratedDatabase("clock_alert_actions");

    /// <summary>The scope of a request to a public clock: authenticated as no one.</summary>
    private static TestAuditActor Anonymous() => new()
    {
        AuthType = nameof(AuthType.None),
        Endpoint = "POST /api/v4/clockfaces/{id}/alerts/{excursionId}/acknowledge",
    };

    /// <summary>The scope the alert sweep runs in.</summary>
    private static TestAuditActor Sweep() => new() { IsSystem = true, Endpoint = "AlertSweepJob" };

    private NocturneDbContext Context(Guid tenant) =>
        TestContexts.Context(database.AppConnectionString, tenant, [new MutationAuditInterceptor()])
            .ActingAs(Anonymous());

    private ClockAlertActions Actions(Guid tenant)
    {
        var contexts = new SuppliedContextFactory(() => Context(tenant));
        var tenantAccessor = SettableTenantAccessor.Resolved(tenant);
        var acknowledgements = new AlertAcknowledgementService(
            contexts,
            _broadcast.Object,
            Mock.Of<ITenantMemberService>(MockBehavior.Strict),
            Mock.Of<IEngineAlarmRelay>(),
            AlertReceipts.Over(contexts, _time),
            Lifecycles.Engine(_time),
            _ackLog,
            _time);
        return new ClockAlertActions(contexts, acknowledgements, Snoozes(tenant), Lifecycles.Engine(_time), tenantAccessor, _time,
            NullLogger<ClockAlertActions>.Instance);
    }

    private AlertSnoozeService Snoozes(Guid tenant)
    {
        var contexts = new SuppliedContextFactory(() => Context(tenant));
        var tenantAccessor = SettableTenantAccessor.Resolved(tenant);
        return new AlertSnoozeService(
            contexts,
            tenantAccessor,
            new AlertRepository(contexts),
            new StoredSupersession(new AlertRepository(contexts)),
            Mock.Of<ISignalRBroadcastService>(),
            Mock.Of<IEngineAlarmRelay>(),
            new AlertRenotifier(
                tenantAccessor,
                Mock.Of<IAlertRepository>(),
                Mock.Of<IAlertRuleRepository>(),
                Mock.Of<IAlertDeliveryService>(),
                Mock.Of<ISensorContextEnricher>(),
                Mock.Of<ICanonicalGlucoseService>(),
                _time,
                NullLogger<AlertRenotifier>.Instance),
            Mock.Of<IExcursionResolutionHandler>(),
            Lifecycles.Engine(_time),
            _time,
            _snoozeLog);
    }

    private static ClockFace Face(bool acknowledge = true, bool snooze = true) => new()
    {
        Id = Guid.CreateVersion7(),
        Name = FaceName,
        UserId = Guid.NewGuid().ToString(),
        Config = new ClockFaceConfig
        {
            Settings = new ClockSettings { ShowAlerts = true, AllowAcknowledge = acknowledge, AllowSnooze = snooze },
        },
    };

    private async Task<(Guid Tenant, Guid Excursion, Guid[] Instances)> SeedFiringAsync(
        AlertRuleSeverity severity = AlertRuleSeverity.Warning, bool ended = false, int instances = 1,
        string? clientConfiguration = null, int[]? snoozeCounts = null)
    {
        snoozeCounts ??= new int[instances];
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"clock-{tenant:N}", "clock-alert-actions-test");
        }

        var rule = Guid.CreateVersion7();
        var excursion = Guid.CreateVersion7();
        var instanceIds = snoozeCounts.Select(_ => Guid.CreateVersion7()).ToArray();
        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        db.AlertRules.Add(new AlertRuleEntity
        {
            Id = rule,
            TenantId = tenant,
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = """{"schema_version":2,"operator":"<","value":70}""",
            Severity = severity,
            ScopeClass = RuleScopeClass.Low,
            IsEnabled = true,
            CreatedAt = Now.AddHours(-1),
            UpdatedAt = Now.AddHours(-1),
            ClientConfiguration = clientConfiguration ?? "{}",
        });
        db.AlertExcursions.Add(new AlertExcursionEntity
        {
            Id = excursion,
            TenantId = tenant,
            AlertRuleId = rule,
            StartedAt = Now.AddMinutes(-10),
            EndedAt = ended ? Now.AddMinutes(-1) : null,
        });
        foreach (var (id, count) in instanceIds.Zip(snoozeCounts))
            db.AlertInstances.Add(new AlertInstanceEntity
            {
                Id = id,
                TenantId = tenant,
                AlertExcursionId = excursion,
                Status = "triggered",
                TriggeredAt = Now.AddMinutes(-10),
                ResolvedAt = ended ? Now.AddMinutes(-1) : null,
                SnoozeCount = count,
            });
        await db.SaveChangesAsync();
        return (tenant, excursion, instanceIds);
    }

    private async Task<List<AlertExcursionEventEntity>> EventsAsync(Guid tenant)
    {
        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        return await db.AlertExcursionEvents.AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task An_unauthenticated_scope_cannot_record_a_change_without_a_named_actor()
    {
        await using var db = Context(Guid.NewGuid());

        var actorOf = () => AlertExcursionEventLog.ActorOf(db.AuditContext);

        actorOf.Should().Throw<UnattributedAlertChangeException>();
    }

    [Fact]
    public async Task A_clock_acknowledgement_is_made_for_everyone_and_recorded_as_the_face_in_one_save()
    {
        var (tenant, excursion, instances) = await SeedFiringAsync();
        var face = Face();

        var result = await Actions(tenant).AcknowledgeAsync(face, OwnerChangesAlerts, excursion, CancellationToken.None);

        result.Should().Be(ClockAlertActionResult.Done);
        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        var stored = await db.AlertExcursions.AsNoTracking().SingleAsync(e => e.Id == excursion);
        (stored.AcknowledgedAt, stored.AcknowledgedBy).Should().Be(((DateTime?)Now, FaceName));
        (await db.AlertInstances.AsNoTracking().SingleAsync(i => i.Id == instances[0])).Status.Should().Be("acknowledged");
        (await db.AlertExcursionMutes.AsNoTracking().AnyAsync()).Should().BeFalse("a clock acknowledges, it never mutes");
        (await EventsAsync(tenant)).Should().ContainSingle().Which.Should().Match<AlertExcursionEventEntity>(e =>
            e.Kind == AlertExcursionEventKind.Acknowledged && e.ActorKind == AlertActorKind.Clock
            && e.ActorId == face.Id && e.ActorLabel == FaceName && e.OccurredAt == Now);

        var audit = await db.MutationAuditLog.AsNoTracking().SingleAsync(r => r.EntityType == "AlertExcursion");
        audit.Endpoint.Should().NotContain(face.Id.ToString());
        JsonSerializer.Serialize(audit).Should().NotContain(face.Id.ToString());
    }

    [Fact]
    public async Task A_clock_acknowledgement_reaches_the_screens_and_devices_that_still_sound()
    {
        var (tenant, excursion, _) = await SeedFiringAsync();

        await Actions(tenant).AcknowledgeAsync(Face(), OwnerChangesAlerts, excursion, CancellationToken.None);

        _broadcast.Verify(b => b.BroadcastAlertAcknowledgedAsync(It.Is<AlertAcknowledgedEvent>(e =>
            e.TenantId == tenant && e.ExcursionIds.Single() == excursion && e.AcknowledgedBy == FaceName)), Times.Once);
    }

    [Fact]
    public async Task A_clock_snooze_snoozes_every_instance_and_records_the_face_with_each()
    {
        var (tenant, excursion, instances) = await SeedFiringAsync(instances: 2);
        var face = Face();

        var result = await Actions(tenant).SnoozeAsync(
            face, OwnerChangesAlerts, excursion, ClockAlertActions.MaxSnoozeMinutes, CancellationToken.None);

        result.Should().Be(ClockAlertActionResult.Done);
        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        (await db.AlertInstances.AsNoTracking().Where(i => instances.Contains(i.Id)).Select(i => i.SnoozedUntil).ToListAsync())
            .Should().AllBeEquivalentTo(Now.AddMinutes(15));
        (await EventsAsync(tenant)).Should().HaveCount(2).And.AllSatisfy(e =>
        {
            e.Kind.Should().Be(AlertExcursionEventKind.Snoozed);
            (e.ActorKind, e.ActorId, e.ActorLabel).Should().Be((AlertActorKind.Clock, (Guid?)face.Id, FaceName));
            e.SnoozedUntil.Should().Be(Now.AddMinutes(15));
        });
    }

    [Fact]
    public async Task The_timeline_names_the_face_and_returns_no_id()
    {
        var (tenant, excursion, _) = await SeedFiringAsync();
        var face = Face();
        await Actions(tenant).SnoozeAsync(face, OwnerChangesAlerts, excursion, 15, CancellationToken.None);
        await Actions(tenant).AcknowledgeAsync(face, OwnerChangesAlerts, excursion, CancellationToken.None);

        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        var receipts = await AlertReceiptService.ReadAsync(db, [excursion], onlyFor: null, CancellationToken.None);
        var timeline = await AlertTimeline.ReadAsync(db, [excursion], receipts, CancellationToken.None);
        var response = AlertTimelineEntryResponse.From(timeline[excursion]);

        response.Select(e => (e.Kind, e.ActorKind, e.ActorName)).Should().Equal(
            (AlertTimelineEntryKind.Snoozed, AlertActorKind.Clock, FaceName),
            (AlertTimelineEntryKind.Acknowledged, AlertActorKind.Clock, FaceName));
        receipts[excursion].Should().BeEmpty("no member is behind a clock face");
        JsonSerializer.Serialize(response).Should().NotContain(face.Id.ToString());
        _ackLog.Text.Concat(_snoozeLog.Text).Should().NotContain(t => t.Contains(face.Id.ToString()))
            .And.Contain(t => t.Contains(FaceName));
    }

    [Fact]
    public async Task A_snooze_of_an_urgent_alarm_is_refused_and_changes_nothing()
    {
        var (tenant, excursion, instances) = await SeedFiringAsync(AlertRuleSeverity.Critical);

        var result = await Actions(tenant).SnoozeAsync(Face(), OwnerChangesAlerts, excursion, 15, CancellationToken.None);

        result.Should().Be(ClockAlertActionResult.Urgent);
        await AssertUnchangedAsync(tenant, instances[0]);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(0)]
    public async Task A_snooze_longer_than_a_clock_may_make_is_refused(int minutes)
    {
        var (tenant, excursion, instances) = await SeedFiringAsync();

        var result = await Actions(tenant).SnoozeAsync(Face(), OwnerChangesAlerts, excursion, minutes, CancellationToken.None);

        result.Should().Be(ClockAlertActionResult.InvalidDuration);
        await AssertUnchangedAsync(tenant, instances[0]);
    }

    [Fact]
    public async Task An_alarm_of_another_tenant_is_not_reached()
    {
        var (otherTenant, otherExcursion, otherInstances) = await SeedFiringAsync();
        var (tenant, _, _) = await SeedFiringAsync();
        var actions = Actions(tenant);

        (await actions.AcknowledgeAsync(Face(), OwnerChangesAlerts, otherExcursion, CancellationToken.None))
            .Should().Be(ClockAlertActionResult.NotShown);
        (await actions.SnoozeAsync(Face(), OwnerChangesAlerts, otherExcursion, 15, CancellationToken.None))
            .Should().Be(ClockAlertActionResult.NotShown);

        await AssertUnchangedAsync(otherTenant, otherInstances[0]);
        (await EventsAsync(tenant)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_alarm_the_face_does_not_show_is_not_reached()
    {
        var (tenant, ended, instances) = await SeedFiringAsync(ended: true);
        var actions = Actions(tenant);

        (await actions.AcknowledgeAsync(Face(), OwnerChangesAlerts, ended, CancellationToken.None))
            .Should().Be(ClockAlertActionResult.NotShown);
        (await actions.SnoozeAsync(Face(), OwnerChangesAlerts, ended, 15, CancellationToken.None))
            .Should().Be(ClockAlertActionResult.NotShown);
        (await actions.AcknowledgeAsync(Face(), OwnerChangesAlerts, Guid.CreateVersion7(), CancellationToken.None))
            .Should().Be(ClockAlertActionResult.NotShown);

        await AssertUnchangedAsync(tenant, instances[0]);
    }

    [Fact]
    public async Task An_action_whose_opt_in_is_off_is_refused_though_the_other_is_on()
    {
        var (tenant, excursion, instances) = await SeedFiringAsync();
        var actions = Actions(tenant);

        (await actions.AcknowledgeAsync(Face(acknowledge: false), OwnerChangesAlerts, excursion, CancellationToken.None))
            .Should().Be(ClockAlertActionResult.NotOffered);
        (await actions.SnoozeAsync(Face(snooze: false), OwnerChangesAlerts, excursion, 15, CancellationToken.None))
            .Should().Be(ClockAlertActionResult.NotOffered);

        await AssertUnchangedAsync(tenant, instances[0]);
    }

    [Fact]
    public async Task A_clock_snooze_is_refused_as_a_whole_when_one_instance_was_snoozed_the_most_times_allowed()
    {
        var (tenant, excursion, instances) = await SeedFiringAsync(
            clientConfiguration: """{"snooze":{"maxCount":1}}""", snoozeCounts: [0, 1]);

        var result = await Actions(tenant).SnoozeAsync(Face(), OwnerChangesAlerts, excursion, 15, CancellationToken.None);

        result.Should().Be(ClockAlertActionResult.LimitReached);
        await AssertNothingSnoozedAsync(tenant, instances, [0, 1]);
    }

    [Fact]
    public async Task Snoozing_instances_together_stores_none_when_the_engine_refuses_one()
    {
        var (tenant, _, instances) = await SeedFiringAsync(
            clientConfiguration: """{"snooze":{"maxCount":1}}""", snoozeCounts: [0, 1]);

        var outcome = await Snoozes(tenant).SnoozeTogetherAsync(
            instances, 15, ClockAlertActions.Actor(Face()), Now, CancellationToken.None);

        outcome.Result.Should().Be(SnoozeResult.LimitReached);
        await AssertNothingSnoozedAsync(tenant, instances, [0, 1]);
    }

    [Fact]
    public async Task A_nightscout_ack_snoozes_none_when_one_instance_was_snoozed_the_most_times_allowed()
    {
        var (tenant, excursion, instances) = await SeedFiringAsync(
            clientConfiguration: """{"snooze":{"maxCount":1}}""", snoozeCounts: [1, 0]);

        var result = await AckHandler(tenant, Mock.Of<INotificationV1Service>(MockBehavior.Strict)).AckAsync(
            2, excursion.ToString(), 15 * 60_000, new AlertActor(AlertActorKind.NightscoutClient, null), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.StillSounds.Should().BeTrue();
        await AssertNothingSnoozedAsync(tenant, instances, [1, 0]);
        (await EventsAsync(tenant)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task A_nightscout_ack_of_the_default_group_snoozes_a_critical_alarm_only_at_its_level(int level, bool snoozed)
    {
        var (tenant, _, instances) = await SeedFiringAsync(AlertRuleSeverity.Critical, instances: 2);
        var (other, _, _) = await SeedFiringAsync(AlertRuleSeverity.Critical);
        var legacy = new Mock<INotificationV1Service>();
        legacy.Setup(l => l.AckNotificationAsync(It.IsAny<NotificationAckRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NotificationAckResponse { Success = true });

        await AckHandler(tenant, legacy.Object).AckAsync(
            level, "default", 30 * 60_000, new AlertActor(AlertActorKind.NightscoutClient, null), CancellationToken.None);

        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        (await db.AlertInstances.AsNoTracking().Select(i => i.SnoozedUntil).ToListAsync())
            .Should().HaveCount(instances.Length).And.OnlyContain(until => until == (snoozed ? Now.AddMinutes(30) : null));
        (await EventsAsync(tenant)).Should().HaveCount(snoozed ? instances.Length : 0);
        (await EventsAsync(other)).Should().BeEmpty();
        legacy.Verify(l => l.AckNotificationAsync(
            It.Is<NotificationAckRequest>(r => r.Clear == AlarmClearReach.WebOverlay), It.IsAny<CancellationToken>()), Times.Once);
    }

    private AlarmAckHandler AckHandler(Guid tenant, INotificationV1Service legacy)
    {
        var contexts = new SuppliedContextFactory(() => Context(tenant));
        return new AlarmAckHandler(
            contexts,
            new AlertRepository(contexts),
            Snoozes(tenant),
            new EngineAlarmRelay(
                contexts,
                SettableTenantAccessor.Resolved(tenant),
                Mock.Of<ITenantGlucoseUnits>(),
                Mock.Of<ICanonicalGlucoseService>(),
                Mock.Of<ISignalRBroadcastService>(),
                _time,
                NullLogger<EngineAlarmRelay>.Instance),
            legacy,
            _time,
            NullLogger<AlarmAckHandler>.Instance);
    }

    [Fact]
    public async Task Snoozes_stored_together_are_none_stored_when_another_write_changed_one_since_the_read()
    {
        var (tenant, _, instances) = await SeedFiringAsync(snoozeCounts: [0, 0]);
        var repository = new AlertRepository(new SuppliedContextFactory(() => Context(tenant)));
        var until = Now.AddMinutes(15);

        var stored = await repository.RecordSnoozesAsync(
            [
                new SnoozeClaim(instances[0], null, 0, until, 1),
                new SnoozeClaim(instances[1], null, 1, until, 2),
            ],
            ClockAlertActions.Actor(Face()), Now, CancellationToken.None);

        stored.Should().BeFalse();
        await AssertNothingSnoozedAsync(tenant, instances, [0, 0]);
    }

    [Fact]
    public async Task A_snooze_of_an_alarm_someone_acknowledged_is_not_offered()
    {
        var (tenant, excursion, instances) = await SeedFiringAsync();
        var actions = Actions(tenant);
        await actions.AcknowledgeAsync(Face(), OwnerChangesAlerts, excursion, CancellationToken.None);

        (await actions.SnoozeAsync(Face(), OwnerChangesAlerts, excursion, 15, CancellationToken.None))
            .Should().Be(ClockAlertActionResult.NotOffered);

        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        (await db.AlertInstances.AsNoTracking().SingleAsync(i => i.Id == instances[0])).SnoozedUntil.Should().BeNull();
        (await EventsAsync(tenant)).Should().ContainSingle().Which.Kind.Should().Be(AlertExcursionEventKind.Acknowledged);
    }

    [Fact]
    public async Task An_alarm_whose_rule_holds_a_severity_no_member_has_counts_as_urgent()
    {
        var (tenant, excursion, instances) = await SeedFiringAsync();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.PinTenantAsync(tenant);
            await conn.ExecuteAsync("UPDATE alert_rules SET severity = 'normal'");
        }

        var result = await Actions(tenant).SnoozeAsync(Face(), OwnerChangesAlerts, excursion, 15, CancellationToken.None);

        result.Should().Be(ClockAlertActionResult.Urgent);
        await AssertUnchangedAsync(tenant, instances[0]);
    }

    [Fact]
    public async Task A_clock_acknowledges_an_urgent_alarm_and_is_recorded_as_the_face()
    {
        var (tenant, excursion, _) = await SeedFiringAsync(AlertRuleSeverity.Critical);
        var face = Face();

        var result = await Actions(tenant).AcknowledgeAsync(face, OwnerChangesAlerts, excursion, CancellationToken.None);

        result.Should().Be(ClockAlertActionResult.Done);
        (await EventsAsync(tenant)).Should().ContainSingle().Which.Should().Match<AlertExcursionEventEntity>(e =>
            e.Kind == AlertExcursionEventKind.Acknowledged && e.ActorKind == AlertActorKind.Clock && e.ActorId == face.Id);
    }

    [Fact]
    public async Task A_clock_snooze_writes_no_audit_row_that_holds_the_face_id()
    {
        var (tenant, excursion, _) = await SeedFiringAsync();
        var face = Face();

        await Actions(tenant).SnoozeAsync(face, OwnerChangesAlerts, excursion, 15, CancellationToken.None);

        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        var audit = await db.MutationAuditLog.AsNoTracking().ToListAsync();
        JsonSerializer.Serialize(audit).Should().NotContain(face.Id.ToString());
        (await EventsAsync(tenant)).Should().ContainSingle().Which.ActorId.Should().Be(face.Id,
            "the face is named on the alarm's timeline, which only members read");
    }

    [NativeFact]
    public async Task The_smart_snooze_extends_a_clock_snooze_while_glucose_recovers_and_is_recorded_as_the_system()
    {
        var (tenant, excursion, instances) = await SeedFiringAsync(
            clientConfiguration: """{"snooze":{"smartSnooze":true}}""");
        await Actions(tenant).SnoozeAsync(Face(), OwnerChangesAlerts, excursion, 15, CancellationToken.None);

        var sweepAt = Now.AddMinutes(16);
        await SweepSnoozesAsync(tenant, sweepAt, rising: [58, 60, 65]);

        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        var stored = await db.AlertInstances.AsNoTracking().SingleAsync(i => i.Id == instances[0]);
        (stored.SnoozedUntil, stored.SnoozeCount)
            .Should().Be(((DateTime?)sweepAt.AddMinutes(Lifecycles.DefaultPolicy.ExtendMinutes), 2));
        (await EventsAsync(tenant)).OrderBy(e => e.OccurredAt).Select(e => (e.Kind, e.ActorKind)).Should().Equal(
            (AlertExcursionEventKind.Snoozed, AlertActorKind.Clock),
            (AlertExcursionEventKind.SnoozeExtended, AlertActorKind.System));
    }

    /// <summary>
    /// Runs the alert sweep at <paramref name="at"/> over this database's snoozes, as the system,
    /// with glucose of <paramref name="rising"/> five minutes apart up to a minute before.
    /// </summary>
    private async Task SweepSnoozesAsync(Guid tenant, DateTime at, double[] rising)
    {
        var stored = new AlertRepository(new SuppliedContextFactory(() =>
            TestContexts.Context(database.AppConnectionString, tenant).ActingAs(Sweep())));
        var repository = AlertSweepRuns.Repository(tenant, () => at.AddMinutes(-1));
        repository
            .Setup(r => r.GetExpiredSnoozedInstancesAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns((DateTime asOf, CancellationToken ct) => stored.GetExpiredSnoozedInstancesAsync(asOf, ct));
        repository
            .Setup(r => r.ExtendLapsedSnoozeAsync(
                It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .Returns((Guid id, DateTime lapsed, DateTime until, int count, DateTime extendedAt, CancellationToken ct) =>
                stored.ExtendLapsedSnoozeAsync(id, lapsed, until, count, extendedAt, ct));

        var readings = rising
            .Select((mgdl, i) => new SensorGlucose
            {
                Id = Guid.NewGuid(),
                Timestamp = at.AddMinutes(-1 - 5 * (rising.Length - 1 - i)),
                Mgdl = mgdl,
                TrendRate = i == 0 ? null : (mgdl - rising[i - 1]) / 5,
            })
            .ToList();
        var canonical = new Mock<ICanonicalGlucoseService>();
        canonical.Setup(c => c.GetRecentAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(readings.OrderByDescending(r => r.Timestamp).ToList());
        canonical.Setup(c => c.GetLatestAsync(It.IsAny<CancellationToken>())).ReturnsAsync(readings[^1]);
        canonical.Setup(c => c.GetLatestAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime notAfter, CancellationToken _) =>
                readings.Where(r => r.Timestamp <= notAfter).MaxBy(r => r.Timestamp));
        canonical.Setup(c => c.GetStreamSeriesAsync(It.IsAny<SensorGlucose>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SensorGlucose newest, DateTime since, CancellationToken _) => readings
                .Where(r => r.Timestamp <= newest.Timestamp && r.Timestamp >= since)
                .Select(r => (r, (Guid?)null))
                .ToList());
        var enricher = new Mock<ISensorContextEnricher>();
        enricher
            .Setup(e => e.EnrichAsync(It.IsAny<SensorContext>(), It.IsAny<IEnumerable<AlertRuleSnapshot>>(), It.IsAny<CancellationToken>()))
            .Returns(async (SensorContext ctx, IEnumerable<AlertRuleSnapshot> _, CancellationToken ct) =>
                RecentReadings.NewestOf(ctx) is { } newest
                    ? ctx with { GlucoseSeries = await RecentReadings.ReadAsync(newest, canonical.Object, ct) }
                    : ctx);

        List<AlertRule> rules;
        await using (var db = TestContexts.Context(database.AppConnectionString, tenant))
            rules = await db.AlertRules.AsNoTracking()
                .Select(r => new AlertRule { Id = r.Id, ClientConfiguration = r.ClientConfiguration })
                .ToListAsync();

        var clock = new FakeTimeProvider(new DateTimeOffset(at));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(repository.Object);
        services.AddSingleton(canonical.Object);
        services.AddSingleton(EvaluatedReadings.EveryNewest(canonical.Object, clock));
        services.AddSingleton(enricher.Object);
        services.AddSingleton(Mock.Of<IAlertOrchestrator>());
        services.AddSweepServices();
        services.AddSingleton<Nocturne.Core.Contracts.Repositories.IAlertTrackerRepository>(new InMemoryTrackerRepository(rules));
        services.AddSingleton<AlertRuleEvaluationGate>();
        services.AddScoped<ExcursionTracker>();
        services.AddScoped(_ => Mock.Of<IAlertSnoozeService>(MockBehavior.Strict));
        services.AddMetrics();
        services.AddSingleton<AlertEngineErrors>();
        services.AddSingleton<ConditionVersionLog>();
        services.AddSingleton<NotTrueRecordingFloor>();
        services.AddScoped<IAlertEvaluationEngine, RustBackedAlertEngine>();

        await using var provider = services.BuildServiceProvider();
        await new AlertSweepJob(NullLogger<AlertSweepJob>.Instance).RunAsync(provider, tenant, clock.GetUtcNow());
    }

    private async Task AssertNothingSnoozedAsync(Guid tenant, Guid[] instances, int[] counts)
    {
        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        var stored = await db.AlertInstances.AsNoTracking().Where(i => instances.Contains(i.Id)).ToListAsync();
        instances.Select(id => stored.Single(i => i.Id == id)).Select(i => (i.SnoozedUntil, i.SnoozeCount))
            .Should().Equal(counts.Select(c => ((DateTime?)null, c)));
        (await EventsAsync(tenant)).Should().BeEmpty();
    }

    private async Task AssertUnchangedAsync(Guid tenant, Guid instance)
    {
        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        var stored = await db.AlertInstances.AsNoTracking().Include(i => i.AlertExcursion).SingleAsync(i => i.Id == instance);
        (stored.SnoozedUntil, stored.AlertExcursion!.AcknowledgedAt).Should().Be(((DateTime?)null, (DateTime?)null));
        (await EventsAsync(tenant)).Should().BeEmpty();
    }
}
