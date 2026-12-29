using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// A rule's re-arm hold (docs/alerts/engine-semantics.md §6.3) and its recorded next change
/// (§5.3) are dropped by an edit of its conditions or enablement, and kept by any other edit.
/// </summary>
[Trait("Category", "Unit")]
public class AlertRulesControllerRearmTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid RuleId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private const string Body = """{"schema_version":2,"operator":"<","value":70}""";
    private const string Resolve = """{"schema_version":2,"type":"threshold","threshold":{"operator":">","value":80}}""";

    private static readonly DateTime NextChange = new(2026, 1, 5, 12, 10, 0, DateTimeKind.Utc);

    private static async Task<(AlertRulesController Controller, NocturneDbContext Db)> CreateAsync(
        AlertRuleEvaluationGate? gate = null, int? glucoseFreshnessMinutes = null, bool awaitingRearm = true)
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var db = new NocturneDbContext(options) { TenantId = Tenant };
        db.AlertRules.Add(new AlertRuleEntity
        {
            Id = RuleId,
            TenantId = Tenant,
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = Body,
            IsEnabled = true,
            AutoResolveEnabled = true,
            AutoResolveParams = Resolve,
            GlucoseFreshnessMinutes = glucoseFreshnessMinutes,
        });
        db.AlertTrackerState.Add(new AlertTrackerStateEntity
        {
            AlertRuleId = RuleId,
            TenantId = Tenant,
            State = "idle",
            AwaitingRearm = awaitingRearm,
            NextChangeAt = NextChange,
            NextChangeKnown = true,
        });
        await db.SaveChangesAsync();

        var validator = new Mock<IAlertRuleConditionValidator>();
        validator
            .Setup(v => v.Validate(
                It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Returns([]);
        var controller = new AlertRulesController(
            TestRelayGate.Off,
            new TestNocturneDbContextFactory(db),
            new TenantMembershipRepository(new TestNocturneDbContextFactory(db), AccountLinkRoutes.Off),
            new SubjectRepository(new TestNocturneDbContextFactory(db), AccountLinkRoutes.Off, time: TimeProvider.System),
            new AlertRepository(new TestNocturneDbContextFactory(db)),
            new AlertRuleRepository(new TestNocturneDbContextFactory(db), TimeProvider.System),
            new DndWindowRepository(new TestNocturneDbContextFactory(db), TimeProvider.System),
            SettableTenantAccessor.Resolved(db.TenantId),
            Mock.Of<IAlertReferenceService>(),
            Mock.Of<IAlertDeliveryService>(),
            Mock.Of<IRuleScopeClassifier>(),
            validator.Object,
            Mock.Of<ISecretEncryptionService>(),
            Rearms.Unannounced(gate),
            new AlertRuleRetirement(Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            Mock.Of<ILogger<AlertRulesController>>(), TimeProvider.System).AsOwner();
        return (controller, db);
    }

    private static UpdateAlertRuleRequest Unchanged(string name = "Low") => new()
    {
        Name = name,
        ConditionType = AlertConditionType.Threshold,
        ConditionParams = JsonSerializer.Deserialize<JsonElement>(Body),
        IsEnabled = true,
        AutoResolveEnabled = true,
        AutoResolveParams = JsonSerializer.Deserialize<JsonElement>(Resolve),
    };

    private static async Task<bool> AwaitingRearm(NocturneDbContext db) =>
        (await db.AlertTrackerState.AsNoTracking().SingleAsync(s => s.AlertRuleId == RuleId)).AwaitingRearm;

    public static TheoryData<string, Func<UpdateAlertRuleRequest, UpdateAlertRuleRequest>> ConditionEdits => new()
    {
        { "body", r => { r.ConditionParams = JsonSerializer.Deserialize<JsonElement>("""{"schema_version":2,"operator":"<","value":60}"""); return r; } },
        { "auto-resolve tree", r => { r.AutoResolveParams = JsonSerializer.Deserialize<JsonElement>("""{"schema_version":2,"type":"threshold","threshold":{"operator":">","value":90}}"""); return r; } },
        { "auto-resolve off", r => { r.AutoResolveEnabled = false; return r; } },
        { "disabled", r => { r.IsEnabled = false; return r; } },
        { "on_unknown", r => { r.OnUnknown = AlertRuleOnUnknown.Met; return r; } },
        { "glucose freshness", r => { r.GlucoseFreshnessMinutes = 30; return r; } },
    };

    [Theory]
    [MemberData(nameof(ConditionEdits))]
    public async Task An_edit_of_the_conditions_or_enablement_rearms_the_rule(
        string edit, Func<UpdateAlertRuleRequest, UpdateAlertRuleRequest> change)
    {
        var (controller, db) = await CreateAsync();

        await controller.UpdateRule(RuleId, change(Unchanged()), CancellationToken.None);

        (await AwaitingRearm(db)).Should().BeFalse(edit);
    }

    [Theory]
    [MemberData(nameof(ConditionEdits))]
    public async Task An_edit_of_the_conditions_or_enablement_drops_the_next_change_of_a_rule_that_awaits_no_rearm(
        string edit, Func<UpdateAlertRuleRequest, UpdateAlertRuleRequest> change)
    {
        var (controller, db) = await CreateAsync(awaitingRearm: false);

        await controller.UpdateRule(RuleId, change(Unchanged()), CancellationToken.None);

        var state = await db.AlertTrackerState.AsNoTracking().SingleAsync(s => s.AlertRuleId == RuleId);
        state.Should().BeEquivalentTo(new { NextChangeKnown = false, NextChangeAt = (DateTime?)null }, edit);
    }

    /// <summary>
    /// A client that does not know the bound (the rule editor) sends none: the stored bound, the
    /// hold and the recorded next change all stand.
    /// </summary>
    [Fact]
    public async Task An_update_that_omits_the_glucose_freshness_bound_keeps_it_and_the_hold()
    {
        var (controller, db) = await CreateAsync(glucoseFreshnessMinutes: 30);

        await controller.UpdateRule(RuleId, Unchanged(), CancellationToken.None);

        (await db.AlertRules.AsNoTracking().SingleAsync()).GlucoseFreshnessMinutes.Should().Be(30);
        var state = await db.AlertTrackerState.AsNoTracking().SingleAsync(s => s.AlertRuleId == RuleId);
        state.Should().BeEquivalentTo(new { AwaitingRearm = true, NextChangeKnown = true, NextChangeAt = (DateTime?)NextChange });
    }

    [Fact]
    public async Task Clearing_the_glucose_freshness_bound_removes_it_and_rearms_the_rule()
    {
        var (controller, db) = await CreateAsync(glucoseFreshnessMinutes: 30);
        var request = Unchanged();
        request.ClearGlucoseFreshness = true;

        await controller.UpdateRule(RuleId, request, CancellationToken.None);

        (await db.AlertRules.AsNoTracking().SingleAsync()).GlucoseFreshnessMinutes.Should().BeNull();
        var state = await db.AlertTrackerState.AsNoTracking().SingleAsync(s => s.AlertRuleId == RuleId);
        state.Should().BeEquivalentTo(new { AwaitingRearm = false, NextChangeKnown = false, NextChangeAt = (DateTime?)null });
    }

    [Fact]
    public async Task A_save_leaves_the_rule_free_for_its_next_evaluation()
    {
        var gate = new AlertRuleEvaluationGate();
        var (controller, _) = await CreateAsync(gate);

        await controller.SetRuleEnabled(RuleId, new() { Enabled = false }, CancellationToken.None);

        gate.StripeCount.Should().Be(0, "an evaluation waits for ever for a lease the save keeps");
    }

    [Fact]
    public async Task Another_edit_keeps_the_hold()
    {
        var (controller, db) = await CreateAsync();

        await controller.UpdateRule(RuleId, Unchanged(name: "Low glucose"), CancellationToken.None);

        (await AwaitingRearm(db)).Should().BeTrue();
        var state = await db.AlertTrackerState.AsNoTracking().SingleAsync(s => s.AlertRuleId == RuleId);
        state.Should().BeEquivalentTo(new { NextChangeKnown = true, NextChangeAt = (DateTime?)NextChange });
    }

    [Fact]
    public async Task A_tree_reformatted_but_equal_as_json_keeps_the_hold_and_its_stored_text()
    {
        var (controller, db) = await CreateAsync();
        var request = Unchanged();
        request.ConditionParams = JsonSerializer.Deserialize<JsonElement>("""{ "schema_version": 2, "value": 70, "operator": "<" }""");
        request.AutoResolveParams = JsonSerializer.Deserialize<JsonElement>(
            """{ "schema_version": 2, "threshold": {"value": 80, "operator": ">"}, "type": "threshold" }""");

        await controller.UpdateRule(RuleId, request, CancellationToken.None);

        (await AwaitingRearm(db)).Should().BeTrue();
        var stored = await db.AlertRules.AsNoTracking().SingleAsync(r => r.Id == RuleId);
        stored.ConditionParams.Should().Be(Body);
        stored.AutoResolveParams.Should().Be(Resolve);
    }

    [Fact]
    public async Task A_corrected_number_token_is_saved_and_rearms_the_rule()
    {
        var (controller, db) = await CreateAsync();
        var stored = await db.AlertRules.SingleAsync(r => r.Id == RuleId);
        stored.ConditionType = AlertConditionType.SignalLoss;
        stored.ConditionParams = """{"schema_version":2,"timeout_minutes":15.0}""";
        await db.SaveChangesAsync();
        var request = Unchanged();
        request.ConditionType = AlertConditionType.SignalLoss;
        request.ConditionParams = JsonSerializer.Deserialize<JsonElement>("""{"schema_version":2,"timeout_minutes":15}""");

        await controller.UpdateRule(RuleId, request, CancellationToken.None);

        (await db.AlertRules.AsNoTracking().SingleAsync(r => r.Id == RuleId)).ConditionParams
            .Should().Be("""{"schema_version":2,"timeout_minutes":15}""");
        (await AwaitingRearm(db)).Should().BeFalse();
    }

    [Fact]
    public async Task The_hold_is_cleared_only_once_an_evaluation_holding_the_rule_lets_go()
    {
        var gate = new AlertRuleEvaluationGate();
        var (controller, db) = await CreateAsync(gate);
        var evaluation = await gate.AcquireAsync(RuleId, CancellationToken.None);

        var save = controller.SetRuleEnabled(RuleId, new() { Enabled = false }, CancellationToken.None);
        await Task.Delay(100);
        save.IsCompleted.Should().BeFalse();
        (await AwaitingRearm(db)).Should().BeTrue();

        evaluation.Dispose();
        await save.WaitAsync(Eventually.DefaultPatience);
        (await AwaitingRearm(db)).Should().BeFalse();
    }

    [Fact]
    public async Task A_hold_an_evaluation_sets_while_holding_the_rule_is_cleared_after_it()
    {
        var gate = new AlertRuleEvaluationGate();
        var (controller, db) = await CreateAsync(gate);
        await SetHold(db, false);
        var evaluation = await gate.AcquireAsync(RuleId, CancellationToken.None);

        var save = controller.SetRuleEnabled(RuleId, new() { Enabled = false }, CancellationToken.None);
        await Task.Delay(100);
        await SetHold(db, true);
        evaluation.Dispose();
        await save.WaitAsync(Eventually.DefaultPatience);

        (await AwaitingRearm(db)).Should().BeFalse();
    }

    [Fact]
    public async Task A_request_aborted_before_its_save_neither_saves_nor_clears()
    {
        var gate = new AlertRuleEvaluationGate();
        var (controller, db) = await CreateAsync(gate);
        var evaluation = await gate.AcquireAsync(RuleId, CancellationToken.None);
        using var request = new CancellationTokenSource();

        var save = controller.SetRuleEnabled(RuleId, new() { Enabled = false }, request.Token);
        await Task.Delay(100);
        await request.CancelAsync();
        evaluation.Dispose();

        await save.Invoking(t => t.WaitAsync(Eventually.DefaultPatience))
            .Should().ThrowAsync<OperationCanceledException>();
        (await db.AlertRules.AsNoTracking().SingleAsync(r => r.Id == RuleId)).IsEnabled.Should().BeTrue();
        (await AwaitingRearm(db)).Should().BeTrue();
    }

    private static async Task SetHold(NocturneDbContext db, bool held)
    {
        var state = await db.AlertTrackerState.SingleAsync(s => s.AlertRuleId == RuleId);
        state.AwaitingRearm = held;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Turning_a_rule_off_rearms_it()
    {
        var (controller, db) = await CreateAsync();

        await controller.SetRuleEnabled(RuleId, new() { Enabled = false }, CancellationToken.None);

        (await AwaitingRearm(db)).Should().BeFalse();
    }

    [Fact]
    public async Task Setting_a_rule_on_that_is_on_keeps_its_hold()
    {
        var (controller, db) = await CreateAsync();

        await controller.SetRuleEnabled(RuleId, new() { Enabled = true }, CancellationToken.None);

        (await AwaitingRearm(db)).Should().BeTrue();
    }
}
