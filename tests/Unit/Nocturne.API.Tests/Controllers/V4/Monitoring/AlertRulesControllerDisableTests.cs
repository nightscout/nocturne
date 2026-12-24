using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// Retiring a rule -- turning it off or deleting it -- closes its open excursion with reason
/// <c>rule-disabled</c> and resolves its instance through <see cref="IExcursionResolutionHandler"/>;
/// a full save that leaves it enabled or disabled does nothing new, a repeated "off" closes what an
/// earlier one left open, and a refused delete closes nothing (docs/alerts/engine-semantics.md §6.2).
/// </summary>
[Trait("Category", "Unit")]
public class AlertRulesControllerDisableTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid RuleId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private const string Body = """{"schema_version":2,"operator":"<","value":70}""";

    private static async Task<(
        AlertRulesController Controller,
        Guid ExcursionId,
        Mock<IExcursionTracker> Tracker,
        Mock<IExcursionResolutionHandler> Handler,
        Func<bool> RuleExistedAtClose)> CreateAsync(
        bool enabled,
        string? managedBy = null,
        IReadOnlyList<Guid>? referencing = null,
        TimeProvider? time = null,
        string? database = null,
        IAlertRepository? alerts = null,
        IExcursionResolutionHandler? resolution = null,
        IAlertSupersessionCheck? supersession = null)
    {
        var db = Context(database ?? Guid.NewGuid().ToString());
        db.AlertRules.Add(new AlertRuleEntity
        {
            Id = RuleId,
            TenantId = Tenant,
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = Body,
            IsEnabled = enabled,
            ManagedBy = managedBy,
        });
        await db.SaveChangesAsync();

        var validator = new Mock<IAlertRuleConditionValidator>();
        validator
            .Setup(v => v.Validate(
                It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Returns([]);

        var referenceService = new Mock<IAlertReferenceService>();
        referenceService
            .Setup(r => r.FindReferencingRulesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(referencing ?? (IReadOnlyList<Guid>)Array.Empty<Guid>());

        var excursionId = Guid.NewGuid();
        var ruleExistedAtClose = false;
        var tracker = new Mock<IExcursionTracker>();
        tracker
            .Setup(t => t.ForceCloseAsync(RuleId, ExcursionCloseReason.RuleDisabled, It.IsAny<CancellationToken>()))
            .Callback(() => ruleExistedAtClose = db.AlertRules.AsNoTracking().Any(r => r.Id == RuleId))
            .ReturnsAsync(new ExcursionTransition(
                ExcursionTransitionType.ExcursionClosed, excursionId, ExcursionCloseReason.RuleDisabled));
        tracker
            .Setup(t => t.CloseDisabledAsync(RuleId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExcursionTransition(
                ExcursionTransitionType.ExcursionClosed, excursionId, ExcursionCloseReason.RuleDisabled));
        var handler = new Mock<IExcursionResolutionHandler>();

        var controller = new AlertRulesController(
            TestRelayGate.Off,
            new TestNocturneDbContextFactory(db),
            new TenantMembershipRepository(new TestNocturneDbContextFactory(db), AccountLinkRoutes.Off),
            new SubjectRepository(new TestNocturneDbContextFactory(db), AccountLinkRoutes.Off, time: TimeProvider.System),
            alerts ?? new AlertRepository(new TestNocturneDbContextFactory(db)),
            new AlertRuleRepository(new TestNocturneDbContextFactory(db), time ?? TimeProvider.System),
            new DndWindowRepository(new TestNocturneDbContextFactory(db), time ?? TimeProvider.System),
            SettableTenantAccessor.Resolved(db.TenantId),
            referenceService.Object,
            Mock.Of<IAlertDeliveryService>(),
            Mock.Of<IRuleScopeClassifier>(),
            validator.Object,
            Mock.Of<ISecretEncryptionService>(),
            Rearms.Unannounced(),
            new AlertRuleRetirement(
                tracker.Object, resolution ?? handler.Object, Mock.Of<IUnevaluableRuleNotice>(),
                supersession ?? Mock.Of<IAlertSupersessionCheck>()),
            Mock.Of<ILogger<AlertRulesController>>(), time ?? TimeProvider.System);

        return (controller, excursionId, tracker, handler, () => ruleExistedAtClose);
    }

    private static NocturneDbContext Context(string database) =>
        new(new DbContextOptionsBuilder<NocturneDbContext>().UseInMemoryDatabase(database).Options) { TenantId = Tenant };

    private static async Task<AlertRuleEntity> StoredAsync(string database)
    {
        await using var db = Context(database);
        return await db.AlertRules.AsNoTracking().SingleAsync(r => r.Id == RuleId);
    }

    private static UpdateAlertRuleRequest Request(bool enabled) => new()
    {
        Name = "Low",
        ConditionType = AlertConditionType.Threshold,
        ConditionParams = JsonSerializer.Deserialize<JsonElement>(Body),
        IsEnabled = enabled,
    };

    private static void VerifyClosed(
        Guid excursionId, Mock<IExcursionTracker> tracker, Mock<IExcursionResolutionHandler> handler, bool deleted = false)
    {
        tracker.Verify(
            t => t.ForceCloseAsync(RuleId, ExcursionCloseReason.RuleDisabled, It.IsAny<CancellationToken>()),
            deleted ? Times.Once : Times.Never);
        tracker.Verify(
            t => t.CloseDisabledAsync(RuleId, It.IsAny<CancellationToken>()), deleted ? Times.Never : Times.Once);
        handler.Verify(
            h => h.HandleClosedAsync(
                It.Is<ExcursionTransition>(t => t.ExcursionId == excursionId),
                Tenant, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private static void VerifyNothingClosed(
        Mock<IExcursionTracker> tracker, Mock<IExcursionResolutionHandler> handler)
    {
        tracker.Verify(
            t => t.ForceCloseAsync(
                It.IsAny<Guid>(), It.IsAny<ExcursionCloseReason>(), It.IsAny<CancellationToken>()),
            Times.Never);
        tracker.Verify(t => t.CloseDisabledAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        handler.Verify(
            h => h.HandleClosedAsync(
                It.IsAny<ExcursionTransition>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Setting_an_enabled_rule_off_closes_with_rule_disabled_and_resolves()
    {
        var (controller, excursionId, tracker, handler, _) = await CreateAsync(enabled: true);

        await controller.SetRuleEnabled(RuleId, new() { Enabled = false }, CancellationToken.None);

        VerifyClosed(excursionId, tracker, handler);
    }

    [Fact]
    public async Task Setting_a_disabled_rule_on_closes_nothing()
    {
        var (controller, _, tracker, handler, _) = await CreateAsync(enabled: false);

        await controller.SetRuleEnabled(RuleId, new() { Enabled = true }, CancellationToken.None);

        VerifyNothingClosed(tracker, handler);
    }

    [Fact]
    public async Task Setting_a_disabled_rule_on_reports_when_it_was_enabled()
    {
        var (controller, _, _, _, _) = await CreateAsync(enabled: false);

        var result = await controller.SetRuleEnabled(RuleId, new() { Enabled = true }, CancellationToken.None);

        var response = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<AlertRuleResponse>().Subject;
        response.IsEnabled.Should().BeTrue();
        response.EnabledAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Setting_a_disabled_rule_on_stamps_the_injected_clocks_time()
    {
        var at = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var database = Guid.NewGuid().ToString();
        var (controller, _, _, _, _) = await CreateAsync(enabled: false, time: new FakeTimeProvider(at), database: database);

        await controller.SetRuleEnabled(RuleId, new() { Enabled = true }, CancellationToken.None);

        var stored = await StoredAsync(database);
        stored.EnabledAt.Should().Be(at.UtcDateTime);
        stored.UpdatedAt.Should().Be(at.UtcDateTime);
    }

    private static AlertRuleResponse Answered(ActionResult<AlertRuleResponse> result) =>
        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<AlertRuleResponse>().Subject;

    /// <summary>The real handler, over the broadcast and alarm relay a resolution reaches a person through.</summary>
    private static (IExcursionResolutionHandler Handler, Mock<ISignalRBroadcastService> Broadcast, Mock<IEngineAlarmRelay> Alarm)
        RealResolution()
    {
        var repository = new Mock<IAlertRepository>();
        repository.Setup(r => r.GetInstancesForExcursionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        repository.Setup(r => r.GetInAppDestinationsForExcursionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        repository.Setup(r => r.GetExcursionRuleAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExcursionRuleSnapshot(RuleId, "Low"));
        var broadcast = new Mock<ISignalRBroadcastService>();
        var alarm = new Mock<IEngineAlarmRelay>();
        return (
            new ExcursionResolutionHandler(
                repository.Object, broadcast.Object, Mock.Of<IInAppNotificationService>(), alarm.Object,
                TimeProvider.System, NullLogger<ExcursionResolutionHandler>.Instance),
            broadcast, alarm);
    }

    [Fact]
    public async Task Setting_a_rule_on_that_is_on_changes_and_closes_nothing_and_answers_the_rule()
    {
        var database = Guid.NewGuid().ToString();
        var (controller, _, tracker, handler, _) = await CreateAsync(enabled: true, database: database);
        var before = await StoredAsync(database);

        var response = Answered(await controller.SetRuleEnabled(RuleId, new() { Enabled = true }, CancellationToken.None));

        response.Id.Should().Be(RuleId);
        response.IsEnabled.Should().BeTrue();
        (await StoredAsync(database)).Should().BeEquivalentTo(before);
        VerifyNothingClosed(tracker, handler);
    }

    [Fact]
    public async Task Setting_a_rule_off_that_is_off_with_nothing_open_changes_nothing_and_sends_nothing()
    {
        var database = Guid.NewGuid().ToString();
        var (resolution, broadcast, alarm) = RealResolution();
        var (controller, _, tracker, _, _) = await CreateAsync(enabled: false, database: database, resolution: resolution);
        tracker
            .Setup(t => t.CloseDisabledAsync(RuleId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExcursionTransition(ExcursionTransitionType.None));
        var before = await StoredAsync(database);

        var response = Answered(await controller.SetRuleEnabled(RuleId, new() { Enabled = false }, CancellationToken.None));

        response.Id.Should().Be(RuleId);
        response.IsEnabled.Should().BeFalse();
        (await StoredAsync(database)).Should().BeEquivalentTo(before);
        broadcast.VerifyNoOtherCalls();
        alarm.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Setting_a_rule_on_twice_stamps_it_once_and_closes_nothing()
    {
        var database = Guid.NewGuid().ToString();
        var (controller, _, tracker, handler, _) = await CreateAsync(enabled: false, database: database);

        await controller.SetRuleEnabled(RuleId, new() { Enabled = true }, CancellationToken.None);
        var afterFirst = await StoredAsync(database);
        await controller.SetRuleEnabled(RuleId, new() { Enabled = true }, CancellationToken.None);

        afterFirst.IsEnabled.Should().BeTrue();
        (await StoredAsync(database)).Should().BeEquivalentTo(afterFirst);
        VerifyNothingClosed(tracker, handler);
    }

    [Fact]
    public async Task Setting_a_rule_off_twice_stamps_it_once_and_resolves_its_alert_once()
    {
        var database = Guid.NewGuid().ToString();
        var (resolution, broadcast, _) = RealResolution();
        var (controller, excursionId, tracker, _, _) = await CreateAsync(enabled: true, database: database, resolution: resolution);
        tracker
            .SetupSequence(t => t.CloseDisabledAsync(RuleId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExcursionTransition(
                ExcursionTransitionType.ExcursionClosed, excursionId, ExcursionCloseReason.RuleDisabled))
            .ReturnsAsync(new ExcursionTransition(ExcursionTransitionType.None));

        await controller.SetRuleEnabled(RuleId, new() { Enabled = false }, CancellationToken.None);
        var afterFirst = await StoredAsync(database);
        await controller.SetRuleEnabled(RuleId, new() { Enabled = false }, CancellationToken.None);

        afterFirst.IsEnabled.Should().BeFalse();
        (await StoredAsync(database)).Should().BeEquivalentTo(afterFirst);
        broadcast.Verify(
            b => b.BroadcastAlertResolvedAsync(It.Is<AlertResolvedEvent>(e => e.ExcursionId == excursionId)), Times.Once);
        broadcast.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Setting_a_rule_off_again_after_its_close_failed_closes_its_alert()
    {
        var database = Guid.NewGuid().ToString();
        var supersession = new Mock<IAlertSupersessionCheck>();
        var (controller, excursionId, tracker, handler, _) = await CreateAsync(
            enabled: true, database: database, supersession: supersession.Object);
        tracker
            .SetupSequence(t => t.CloseDisabledAsync(RuleId, CancellationToken.None))
            .ThrowsAsync(new InvalidOperationException("the close failed"))
            .ReturnsAsync(new ExcursionTransition(
                ExcursionTransitionType.ExcursionClosed, excursionId, ExcursionCloseReason.RuleDisabled));
        using var request = new CancellationTokenSource();

        await controller.Invoking(c => c.SetRuleEnabled(RuleId, new() { Enabled = false }, request.Token))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("the close failed");
        var afterFirst = await StoredAsync(database);
        var response = Answered(await controller.SetRuleEnabled(RuleId, new() { Enabled = false }, request.Token));

        response.IsEnabled.Should().BeFalse();
        afterFirst.IsEnabled.Should().BeFalse();
        (await StoredAsync(database)).Should().BeEquivalentTo(afterFirst);
        handler.Verify(
            h => h.HandleClosedAsync(
                It.Is<ExcursionTransition>(t => t.ExcursionId == excursionId), Tenant, CancellationToken.None),
            Times.Once);
        supersession.Verify(s => s.CheckAsync(CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task Setting_a_rule_off_that_another_request_turned_off_first_closes_it_and_rearms_nothing()
    {
        var database = Guid.NewGuid().ToString();
        var alerts = new Mock<IAlertRepository>();
        var (controller, excursionId, tracker, handler, _) = await CreateAsync(enabled: false, database: database, alerts: alerts.Object);
        await using var db = Context(database);
        db.AlertTrackerState.Add(new AlertTrackerStateEntity
        {
            AlertRuleId = RuleId,
            TenantId = Tenant,
            State = "idle",
            AwaitingRearm = true,
        });
        await db.SaveChangesAsync();
        var now = (await new AlertRepository(new TestNocturneDbContextFactory(db)).GetRuleAsync(RuleId, CancellationToken.None))!;
        alerts.SetupSequence(a => a.GetRuleAsync(RuleId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(now with { IsEnabled = true })
            .ReturnsAsync(now);
        alerts.Setup(a => a.GetRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([now]);
        alerts.Setup(a => a.GetHeldRuleStatesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var response = Answered(await controller.SetRuleEnabled(RuleId, new() { Enabled = false }, CancellationToken.None));

        response.IsEnabled.Should().BeFalse();
        (await db.AlertTrackerState.AsNoTracking().SingleAsync()).AwaitingRearm.Should().BeTrue();
        VerifyClosed(excursionId, tracker, handler);
    }

    [Fact]
    public async Task Setting_a_rule_deleted_since_it_was_read_is_not_found()
    {
        var database = Guid.NewGuid().ToString();
        var alerts = new Mock<IAlertRepository>();
        var (controller, _, tracker, handler, _) = await CreateAsync(enabled: true, database: database, alerts: alerts.Object);
        await using var db = Context(database);
        var read = await new AlertRepository(new TestNocturneDbContextFactory(db)).GetRuleAsync(RuleId, CancellationToken.None);
        alerts.Setup(a => a.GetRuleAsync(RuleId, It.IsAny<CancellationToken>())).ReturnsAsync(read);
        db.AlertRules.Remove(await db.AlertRules.SingleAsync(r => r.Id == RuleId));
        await db.SaveChangesAsync();

        var result = await controller.SetRuleEnabled(RuleId, new() { Enabled = false }, CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundResult>();
        VerifyNothingClosed(tracker, handler);
    }

    [Fact]
    public async Task Setting_a_rule_the_tenant_does_not_have_is_not_found()
    {
        var (controller, _, _, _, _) = await CreateAsync(enabled: true);

        var result = await controller.SetRuleEnabled(Guid.NewGuid(), new() { Enabled = false }, CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundResult>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_deprecated_toggle_sets_the_opposite_state(bool enabled)
    {
        var database = Guid.NewGuid().ToString();
        var (controller, excursionId, tracker, handler, _) = await CreateAsync(enabled, database: database);

#pragma warning disable CS0618
        var response = Answered(await controller.ToggleRule(RuleId, CancellationToken.None));
#pragma warning restore CS0618

        response.IsEnabled.Should().Be(!enabled);
        (await StoredAsync(database)).IsEnabled.Should().Be(!enabled);
        if (enabled)
            VerifyClosed(excursionId, tracker, handler);
        else
            VerifyNothingClosed(tracker, handler);
    }

    [Fact]
    public async Task Updating_a_disabled_rule_to_enabled_stamps_the_injected_clocks_time()
    {
        var at = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var database = Guid.NewGuid().ToString();
        var (controller, _, _, _, _) = await CreateAsync(enabled: false, time: new FakeTimeProvider(at), database: database);

        await controller.UpdateRule(RuleId, Request(enabled: true), CancellationToken.None);

        var stored = await StoredAsync(database);
        stored.EnabledAt.Should().Be(at.UtcDateTime);
        stored.UpdatedAt.Should().Be(at.UtcDateTime);
    }

    [Fact]
    public async Task Updating_an_enabled_rule_to_disabled_closes()
    {
        var (controller, excursionId, tracker, handler, _) = await CreateAsync(enabled: true);

        await controller.UpdateRule(RuleId, Request(enabled: false), CancellationToken.None);

        VerifyClosed(excursionId, tracker, handler);
    }

    [Fact]
    public async Task Updating_a_disabled_rule_that_stays_disabled_closes_nothing()
    {
        var (controller, _, tracker, handler, _) = await CreateAsync(enabled: false);

        await controller.UpdateRule(RuleId, Request(enabled: false), CancellationToken.None);

        VerifyNothingClosed(tracker, handler);
    }

    [Fact]
    public async Task Updating_a_disabled_rule_to_enabled_closes_nothing()
    {
        var (controller, _, tracker, handler, _) = await CreateAsync(enabled: false);

        await controller.UpdateRule(RuleId, Request(enabled: true), CancellationToken.None);

        VerifyNothingClosed(tracker, handler);
    }

    [Fact]
    public async Task Updating_an_enabled_rule_that_stays_enabled_closes_nothing()
    {
        var (controller, _, tracker, handler, _) = await CreateAsync(enabled: true);

        await controller.UpdateRule(RuleId, Request(enabled: true), CancellationToken.None);

        VerifyNothingClosed(tracker, handler);
    }

    [Fact]
    public async Task Deleting_an_enabled_rule_closes_before_removing_it()
    {
        var (controller, excursionId, tracker, handler, ruleExistedAtClose) = await CreateAsync(enabled: true);

        var result = await controller.DeleteRule(RuleId, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        VerifyClosed(excursionId, tracker, handler, deleted: true);
        ruleExistedAtClose().Should().BeTrue("the close must run while the rule still exists");
    }

    [Fact]
    public async Task Deleting_a_disabled_rule_closes_nothing()
    {
        var (controller, _, tracker, handler, _) = await CreateAsync(enabled: false);

        var result = await controller.DeleteRule(RuleId, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        VerifyNothingClosed(tracker, handler);
    }

    [Fact]
    public async Task Deleting_a_managed_rule_is_refused_and_closes_nothing()
    {
        var (controller, _, tracker, handler, _) = await CreateAsync(enabled: true, managedBy: "tracker:abc");

        var result = await controller.DeleteRule(RuleId, CancellationToken.None);

        result.Should().BeOfType<ConflictObjectResult>();
        VerifyNothingClosed(tracker, handler);
    }

    [Fact]
    public async Task Deleting_a_referenced_rule_is_refused_and_closes_nothing()
    {
        var (controller, _, tracker, handler, _) =
            await CreateAsync(enabled: true, referencing: [Guid.NewGuid()]);

        var result = await controller.DeleteRule(RuleId, CancellationToken.None);

        result.Should().BeOfType<ConflictObjectResult>();
        VerifyNothingClosed(tracker, handler);
    }
}
