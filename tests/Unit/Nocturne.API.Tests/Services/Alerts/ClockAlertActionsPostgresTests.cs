using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Interceptors;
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

    public sealed class Database() : MigratedDatabase("clock_alert_actions");

    /// <summary>The scope of a request to a public clock: authenticated as no one.</summary>
    private static readonly TestAuditActor Anonymous = new()
    {
        AuthType = nameof(AuthType.None),
        Endpoint = "POST /api/v4/clockfaces/{id}/alerts/{excursionId}/acknowledge",
    };

    private NocturneDbContext Context(Guid tenant) =>
        TestContexts.Context(database.AppConnectionString, tenant, [new MutationAuditInterceptor()])
            .ActingAs(Anonymous);

    private ClockAlertActions Actions(Guid tenant)
    {
        var contexts = new SuppliedContextFactory(() => Context(tenant));
        var tenantAccessor = SettableTenantAccessor.Resolved(tenant);
        var acknowledgements = new AlertAcknowledgementService(
            contexts,
            Mock.Of<ISignalRBroadcastService>(),
            Mock.Of<ITenantMemberService>(MockBehavior.Strict),
            Mock.Of<IEngineAlarmRelay>(),
            Lifecycles.Engine(_time),
            _ackLog,
            _time);
        var snoozes = new AlertSnoozeService(
            contexts,
            tenantAccessor,
            Mock.Of<IAlertRepository>(),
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
        return new ClockAlertActions(contexts, acknowledgements, snoozes, tenantAccessor, _time);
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
        AlertRuleSeverity severity = AlertRuleSeverity.Warning, bool ended = false, int instances = 1)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"clock-{tenant:N}", "clock-alert-actions-test");
        }

        var rule = Guid.CreateVersion7();
        var excursion = Guid.CreateVersion7();
        var instanceIds = Enumerable.Range(0, instances).Select(_ => Guid.CreateVersion7()).ToArray();
        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        db.AlertRules.Add(new AlertRuleEntity
        {
            Id = rule, TenantId = tenant, Name = "Low", ConditionType = AlertConditionType.Threshold,
            ConditionParams = """{"schema_version":2,"operator":"<","value":70}""", Severity = severity,
            ScopeClass = RuleScopeClass.Low, IsEnabled = true, CreatedAt = Now.AddHours(-1), UpdatedAt = Now.AddHours(-1),
        });
        db.AlertExcursions.Add(new AlertExcursionEntity
        {
            Id = excursion, TenantId = tenant, AlertRuleId = rule, StartedAt = Now.AddMinutes(-10),
            EndedAt = ended ? Now.AddMinutes(-1) : null,
        });
        foreach (var id in instanceIds)
            db.AlertInstances.Add(new AlertInstanceEntity
            {
                Id = id, TenantId = tenant, AlertExcursionId = excursion, Status = "triggered",
                TriggeredAt = Now.AddMinutes(-10), ResolvedAt = ended ? Now.AddMinutes(-1) : null,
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

    private async Task AssertUnchangedAsync(Guid tenant, Guid instance)
    {
        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        var stored = await db.AlertInstances.AsNoTracking().Include(i => i.AlertExcursion).SingleAsync(i => i.Id == instance);
        (stored.SnoozedUntil, stored.AlertExcursion!.AcknowledgedAt).Should().Be(((DateTime?)null, (DateTime?)null));
        (await EventsAsync(tenant)).Should().BeEmpty();
    }
}
