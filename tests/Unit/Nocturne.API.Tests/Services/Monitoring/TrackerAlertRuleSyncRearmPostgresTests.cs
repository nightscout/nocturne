using System.Data.Common;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Monitoring;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Monitoring;

/// <summary>
/// A tracker sync that changes a managed rule's condition or disables it saves the rule and clears
/// its re-arm hold (docs/alerts/engine-semantics.md §6.3) in one transaction, on PostgreSQL under the
/// runtime role and Row Level Security, so a failure clearing the hold leaves the rule as it was.
/// </summary>
[Trait("Category", "Integration")]
public class TrackerAlertRuleSyncRearmPostgresTests(TrackerAlertRuleSyncRearmPostgresTests.Database database)
    : IClassFixture<TrackerAlertRuleSyncRearmPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("tracker_rule_rearm");

    /// <summary>Fails every statement writing <see cref="Table"/> once armed.</summary>
    private sealed class Failure : DbCommandInterceptor
    {
        public string? Table { get; set; }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        private void Check(DbCommand command)
        {
            if (Table is not null && command.CommandText.Contains($"UPDATE {Table} "))
                throw new InvalidOperationException($"injected failure writing {Table}");
        }
    }

    /// <summary>
    /// Runs one edit by another writer at the first call the sync makes between reading a rule and
    /// writing it: classifying a rule's condition, or asking what references a rule.
    /// </summary>
    private sealed class Interleaving
    {
        private Func<Task>? _edit;
        private AlertConditionType? _on;

        public void Arm(Func<Task> edit, AlertConditionType? on = null)
        {
            _edit = edit;
            _on = on;
        }

        public void Classified(AlertConditionType type)
        {
            if (_on is not null && _on != type) return;
            Fire();
        }

        public void Fire()
        {
            var edit = _edit;
            _edit = null;
            edit?.Invoke().GetAwaiter().GetResult();
        }

        public bool Fired => _edit is null;
    }

    private sealed record Setup(
        TrackerAlertRuleSyncService Sync,
        Mock<IAlertReferenceService> References,
        Guid Tenant,
        Guid Definition,
        Guid Rule,
        Guid? ReservoirRule,
        Failure Failure,
        Interleaving Interleaving,
        Mock<IExcursionTracker> Excursions);

    private NocturneDbContext Context(Guid tenant, Failure failure) =>
        TestContexts.Context(database.AppConnectionString, tenant, npgsql: TestContexts.RetryingBriefly, interceptors: [failure]);

    /// <summary>A definition with one 24h threshold, synced to its managed rule, which holds re-arm.</summary>
    private async Task<Setup> CreateAsync(bool lowReservoir = false)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"tracker-rearm-{tenant:N}", "tracker-rearm-test");
        }

        var failure = new Failure();
        var definition = await DefinitionAsync(tenant, lowReservoir);

        var interleaving = new Interleaving();
        var classifier = new Mock<IRuleScopeClassifier>();
        classifier
            .Setup(c => c.Classify(It.IsAny<AlertConditionType>(), It.IsAny<string>()))
            .Callback<AlertConditionType, string>((type, _) => interleaving.Classified(type))
            .Returns(RuleScopeClass.Undirected);
        var excursions = new Mock<IExcursionTracker>();
        var references = new Mock<IAlertReferenceService>();
        references
            .Setup(r => r.FindReferencingRulesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<Guid>());
        var sync = new TrackerAlertRuleSyncService(
            new SuppliedContextFactory(() => Context(tenant, failure)),
            classifier.Object,
            references.Object,
            Rearms.Unannounced(),
            new AlertRuleRetirement(excursions.Object, Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            TimeProvider.System,
            NullLogger<TrackerAlertRuleSyncService>.Instance, AccountLinkRoutes.Off);
        await sync.SyncDefinitionAsync(definition);

        Guid rule;
        await using (var db = Context(tenant, failure))
        {
            rule = (await db.AlertRules.AsNoTracking().SingleAsync(r => r.ConditionType == AlertConditionType.TrackerAge)).Id;
            db.AlertTrackerState.Add(new AlertTrackerStateEntity
            {
                AlertRuleId = rule,
                TenantId = tenant,
                State = "idle",
                AwaitingRearm = true,
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        Guid? reservoirRule = null;
        if (lowReservoir)
        {
            await using var db = Context(tenant, failure);
            reservoirRule = (await db.AlertRules.AsNoTracking().SingleAsync(r => r.ConditionType == AlertConditionType.Reservoir)).Id;
        }

        return new Setup(sync, references, tenant, definition, rule, reservoirRule, failure, interleaving, excursions);
    }

    /// <summary>A stored definition with one 24h threshold and no managed rules yet.</summary>
    private async Task<Guid> DefinitionAsync(Guid tenant, bool lowReservoir = false)
    {
        var definition = new TrackerDefinitionEntity
        {
            Id = Guid.NewGuid(),
            TenantId = tenant,
            CreatedBy = "user-1",
            Name = "Sensor",
            Mode = TrackerMode.Duration,
            LifespanHours = 240,
            Category = lowReservoir ? TrackerCategory.Reservoir : TrackerCategory.Consumable,
            LowReservoirUnits = lowReservoir ? 20 : null,
        };
        definition.NotificationThresholds.Add(new TrackerNotificationThresholdEntity
        {
            Id = Guid.NewGuid(),
            TenantId = tenant,
            TrackerDefinitionId = definition.Id,
            Hours = 24,
            Urgency = NotificationUrgency.Warn,
        });
        await using var seed = Context(tenant, new Failure());
        seed.TrackerDefinitions.Add(definition);
        await seed.SaveChangesAsync();
        return definition.Id;
    }

    private async Task MoveThresholdAsync(Guid tenant, int hours)
    {
        await using var db = Context(tenant, new Failure());
        var threshold = await db.TrackerNotificationThresholds.SingleAsync();
        threshold.Hours = hours;
        await db.SaveChangesAsync();
    }

    private void Referenced(Setup setup) =>
        setup.References
            .Setup(r => r.FindReferencingRulesAsync(setup.Rule, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Guid.NewGuid()]);

    private async Task<(int Minutes, bool Enabled, bool AwaitingRearm)> StoredAsync(Guid tenant, Guid rule)
    {
        await using var db = Context(tenant, new Failure());
        var stored = await db.AlertRules.AsNoTracking().SingleAsync(r => r.Id == rule);
        var state = await db.AlertTrackerState.AsNoTracking().SingleAsync(s => s.AlertRuleId == rule);
        var minutes = JsonDocument.Parse(stored.ConditionParams).RootElement.GetProperty("minutes").GetInt32();
        return (minutes, stored.IsEnabled, state.AwaitingRearm);
    }

    [Fact]
    public async Task A_sync_changing_the_condition_saves_the_rule_and_clears_the_hold()
    {
        var setup = await CreateAsync();
        await MoveThresholdAsync(setup.Tenant, 48);

        await setup.Sync.SyncDefinitionAsync(setup.Definition);

        (await StoredAsync(setup.Tenant, setup.Rule)).Should().Be((48 * 60, true, false));
    }

    [Fact]
    public async Task A_failure_clearing_the_hold_rolls_back_the_sync()
    {
        var setup = await CreateAsync();
        await MoveThresholdAsync(setup.Tenant, 48);
        setup.Failure.Table = "alert_tracker_state";

        var act = () => setup.Sync.SyncDefinitionAsync(setup.Definition);

        await act.Should().ThrowAsync<Exception>();
        (await StoredAsync(setup.Tenant, setup.Rule)).Should().Be((24 * 60, true, true));
    }

    [Fact]
    public async Task A_failure_clearing_the_hold_rolls_back_the_disable_on_definition_delete()
    {
        var setup = await CreateAsync();
        Referenced(setup);
        setup.Failure.Table = "alert_tracker_state";

        var act = () => setup.Sync.DeleteRulesForDefinitionAsync(setup.Definition);

        await act.Should().ThrowAsync<Exception>();
        (await StoredAsync(setup.Tenant, setup.Rule)).Should().Be((24 * 60, true, true));
    }

    [Fact]
    public async Task A_disable_on_definition_delete_clears_the_hold()
    {
        var setup = await CreateAsync();
        Referenced(setup);

        await setup.Sync.DeleteRulesForDefinitionAsync(setup.Definition);

        (await StoredAsync(setup.Tenant, setup.Rule)).Should().Be((24 * 60, false, false));
        setup.Excursions.Verify(
            e => e.ForceCloseAsync(setup.Rule, ExcursionCloseReason.RuleDisabled, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_definition_delete_closes_the_rule_it_deletes_and_a_second_delete_finds_nothing()
    {
        var setup = await CreateAsync();

        await setup.Sync.DeleteRulesForDefinitionAsync(setup.Definition);
        var again = () => setup.Sync.DeleteRulesForDefinitionAsync(setup.Definition);

        await again.Should().NotThrowAsync();
        setup.Excursions.Verify(
            e => e.ForceCloseAsync(setup.Rule, ExcursionCloseReason.RuleDisabled, It.IsAny<CancellationToken>()), Times.Once);
        await using var read = Context(setup.Tenant, new Failure());
        (await read.AlertRules.AsNoTracking().AnyAsync(r => r.Id == setup.Rule)).Should().BeFalse();
    }

    [Fact]
    public async Task Creating_the_rules_of_a_new_definition_waits_for_an_owners_editor_save_holding_the_relation_lock()
    {
        var setup = await CreateAsync();
        var definition = await DefinitionAsync(setup.Tenant);
        var contexts = new SuppliedContextFactory(() => Context(setup.Tenant, new Failure()));
        await using var editor = await DbUnitOfWork.OpenAsync(contexts, default);
        await using var transaction = await editor.Context.Database.BeginTransactionAsync();
        await new AlertRuleRepository(editor, TimeProvider.System).LockRelationsAsync(default);

        var create = Task.Run(async () =>
        {
            await using var unit = await DbUnitOfWork.OpenAsync(contexts, default);
            await unit.CommitAsync(token => setup.Sync.CreateRulesAsync(unit, definition, token));
        });

        create.Wait(TimeSpan.FromSeconds(1)).Should().BeFalse("the editor's transaction holds the relation lock");
        await transaction.CommitAsync();
        await create;
        await using var read = Context(setup.Tenant, new Failure());
        (await read.AlertRules.AsNoTracking().CountAsync(r => r.ManagedBy == TrackerAlertRuleSyncService.ManagedByTag(definition)))
            .Should().Be(1);
    }

    [Fact]
    public async Task Creating_the_rules_of_a_definition_that_has_them_is_refused()
    {
        var setup = await CreateAsync();
        await using var unit = await DbUnitOfWork.OpenAsync(
            new SuppliedContextFactory(() => Context(setup.Tenant, new Failure())), default);

        var create = () => unit.CommitAsync(token => setup.Sync.CreateRulesAsync(unit, setup.Definition, token));

        await create.Should().ThrowAsync<InvalidOperationException>();
    }

    private AlertRuleRepository PersonRepository(Guid tenant) =>
        new(new SuppliedContextFactory(() => Context(tenant, new Failure())), TimeProvider.System);

    private static readonly AlertRenotify StoredRepeat = new(15) { Steps = [new AlertEscalationStep(2, 1)] };
    private static readonly AlertRenotify EditedRepeat = new(5);
    private static readonly Guid Superseded = Guid.Parse("11111111-2222-3333-4444-555555555555");

    /// <summary>Stores what a person set on the rule before the sync reads it.</summary>
    private async Task SetRepeatAsync(Setup setup, Guid rule, AlertRenotify repeat)
    {
        var repository = PersonRepository(setup.Tenant);
        var stored = (await repository.GetManagedRulesAsync(TrackerAlertRuleSyncService.ManagedByTag(setup.Definition), default))[rule];
        await repository.UpdateAsync(rule, AlertRuleWrite.Of(stored) with { Renotify = repeat }, default);
    }

    /// <summary>The edit a person makes on the rule while a sync runs: every field the sync does not own.</summary>
    private Func<Task> PersonEdits(Setup setup, Guid rule, bool enables = false) => async () =>
    {
        var repository = PersonRepository(setup.Tenant);
        var stored = (await repository.GetManagedRulesAsync(TrackerAlertRuleSyncService.ManagedByTag(setup.Definition), default))[rule];
        await repository.UpdateAsync(rule, AlertRuleWrite.Of(stored) with
        {
            Renotify = EditedRepeat,
            AllowThroughDnd = true,
            SortOrder = 7,
            ClientConfiguration = "{\"audio\":\"edited\"}",
            AutoResolveEnabled = true,
            AutoResolveParams = "{\"delay_minutes\":3}",
            OnUnknown = AlertRuleOnUnknown.NotMet,
            GlucoseFreshnessMinutes = 11,
            Supersedes = [Superseded],
            IsEnabled = enables || stored.IsEnabled,
        }, default);
        await repository.ReplaceChannelsAsync(
            rule,
            [new AlertRuleChannelWrite(ChannelType.InApp, "edited-recipient", AddedBySubjectId: null, StopsAt: null, RecipientSubjectId: null)],
            kept: null,
            default);
    };

    private async Task AssertPersonEditsKeptAsync(Setup setup, Guid rule)
    {
        await using var db = Context(setup.Tenant, new Failure());
        var stored = await db.AlertRules.AsNoTracking().Include(r => r.Channels).SingleAsync(r => r.Id == rule);
        var repeat = AlertRenotify.FromStored(stored.Renotify);
        repeat!.IntervalMinutes.Should().Be(EditedRepeat.IntervalMinutes);
        repeat.Steps.Should().BeEmpty();
        stored.AllowThroughDnd.Should().BeTrue();
        stored.SortOrder.Should().Be(7);
        stored.ClientConfiguration.Should().Contain("edited");
        stored.AutoResolveEnabled.Should().BeTrue();
        stored.AutoResolveParams.Should().Contain("delay_minutes");
        stored.GlucoseFreshnessMinutes.Should().Be(11);
        stored.OnUnknown.Should().Be(AlertRuleOnUnknown.NotMet);
        stored.Supersedes.Should().Equal(Superseded);
        stored.Channels.Select(c => c.Destination).Should().Equal("edited-recipient");
    }

    [Fact]
    public async Task A_person_edit_made_during_a_definition_sync_is_kept_and_the_sync_still_writes_its_fields()
    {
        var setup = await CreateAsync();
        await SetRepeatAsync(setup, setup.Rule, StoredRepeat);
        await PersonRepository(setup.Tenant).SetEnabledAsync(setup.Rule, false, default);
        await MoveThresholdAsync(setup.Tenant, 48);
        setup.Interleaving.Arm(PersonEdits(setup, setup.Rule, enables: true), AlertConditionType.TrackerAge);

        await setup.Sync.SyncDefinitionAsync(setup.Definition);

        setup.Interleaving.Fired.Should().BeTrue();
        await AssertPersonEditsKeptAsync(setup, setup.Rule);
        await using (var read = Context(setup.Tenant, new Failure()))
        {
            var stored = await read.AlertRules.AsNoTracking().SingleAsync(r => r.Id == setup.Rule);
            stored.IsEnabled.Should().BeTrue();
            stored.EnabledAt.Should().NotBeNull();
        }

        (await StoredAsync(setup.Tenant, setup.Rule)).Minutes.Should().Be(48 * 60);
    }

    [Fact]
    public async Task A_person_edit_made_during_the_reservoir_rule_sync_is_kept_and_the_sync_still_writes_its_fields()
    {
        var setup = await CreateAsync(lowReservoir: true);
        var reservoir = setup.ReservoirRule!.Value;
        await SetRepeatAsync(setup, reservoir, StoredRepeat);
        await using (var db = Context(setup.Tenant, new Failure()))
        {
            var definition = await db.TrackerDefinitions.SingleAsync();
            definition.LowReservoirUnits = 35;
            await db.SaveChangesAsync();
        }

        setup.Interleaving.Arm(PersonEdits(setup, reservoir), AlertConditionType.Reservoir);

        await setup.Sync.SyncDefinitionAsync(setup.Definition);

        setup.Interleaving.Fired.Should().BeTrue();
        await AssertPersonEditsKeptAsync(setup, reservoir);
        await using var read = Context(setup.Tenant, new Failure());
        var stored = await read.AlertRules.AsNoTracking().SingleAsync(r => r.Id == reservoir);
        JsonDocument.Parse(stored.ConditionParams).RootElement.GetProperty("value").GetDouble().Should().Be(35);
    }

    [Fact]
    public async Task A_person_edit_made_while_a_referenced_rule_is_disabled_is_kept()
    {
        var setup = await CreateAsync();
        await SetRepeatAsync(setup, setup.Rule, StoredRepeat);
        setup.References
            .Setup(r => r.FindReferencingRulesAsync(setup.Rule, It.IsAny<CancellationToken>()))
            .Callback(() => setup.Interleaving.Fire())
            .ReturnsAsync([Guid.NewGuid()]);
        setup.Interleaving.Arm(PersonEdits(setup, setup.Rule));

        await setup.Sync.DeleteRulesForDefinitionAsync(setup.Definition);

        setup.Interleaving.Fired.Should().BeTrue();
        await AssertPersonEditsKeptAsync(setup, setup.Rule);
        (await StoredAsync(setup.Tenant, setup.Rule)).Enabled.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_repeat_stored_in_another_text_form_than_the_repository_writes_is_kept_when_edited_during_a_sync(bool reservoirRule)
    {
        var setup = await CreateAsync(lowReservoir: reservoirRule);
        var rule = reservoirRule ? setup.ReservoirRule!.Value : setup.Rule;
        await using (var db = Context(setup.Tenant, new Failure()))
        {
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE alert_rules SET renotify = {0}::jsonb WHERE id = {1}", "{\"interval_minutes\": 15}", rule);
        }

        if (reservoirRule)
        {
            await using var db = Context(setup.Tenant, new Failure());
            (await db.TrackerDefinitions.SingleAsync()).LowReservoirUnits = 35;
            await db.SaveChangesAsync();
        }
        else
            await MoveThresholdAsync(setup.Tenant, 48);

        setup.Interleaving.Arm(async () =>
        {
            var repository = PersonRepository(setup.Tenant);
            var stored = (await repository.GetManagedRulesAsync(TrackerAlertRuleSyncService.ManagedByTag(setup.Definition), default))[rule];
            await repository.UpdateAsync(rule, AlertRuleWrite.Of(stored) with { Renotify = EditedRepeat }, default);
        }, reservoirRule ? AlertConditionType.Reservoir : AlertConditionType.TrackerAge);

        await setup.Sync.SyncDefinitionAsync(setup.Definition);

        setup.Interleaving.Fired.Should().BeTrue();
        await using var read = Context(setup.Tenant, new Failure());
        var stored = await read.AlertRules.AsNoTracking().SingleAsync(r => r.Id == rule);
        AlertRenotify.FromStored(stored.Renotify)!.IntervalMinutes.Should().Be(EditedRepeat.IntervalMinutes);
    }

    private async Task SetColumnAsync(Guid tenant, Guid rule, string column, string? value)
    {
        await using var db = Context(tenant, new Failure());
        await db.Database.ExecuteSqlRawAsync($"UPDATE alert_rules SET {column} = {{0}} WHERE id = {{1}}", value!, rule);
    }

    private async Task<Setup> ResyncingAsync(bool reservoirRule)
    {
        var setup = await CreateAsync(lowReservoir: reservoirRule);
        if (reservoirRule)
        {
            await using var db = Context(setup.Tenant, new Failure());
            (await db.TrackerDefinitions.SingleAsync()).LowReservoirUnits = 35;
            await db.SaveChangesAsync();
        }
        else
            await MoveThresholdAsync(setup.Tenant, 48);

        return setup;
    }

    private async Task SetUrgencyAsync(Guid tenant, NotificationUrgency urgency)
    {
        await using var db = Context(tenant, new Failure());
        await db.TrackerNotificationThresholds.ExecuteUpdateAsync(s => s.SetProperty(t => t.Urgency, urgency));
        await db.TrackerDefinitions.ExecuteUpdateAsync(s => s.SetProperty(d => d.LowReservoirUrgency, urgency));
    }

    /// <summary>
    /// Starts the owner's editor save of <paramref name="rule"/> as their form shows it now, with
    /// <paramref name="edit"/> applied and the review reason cleared, as every editor save clears it.
    /// </summary>
    private async Task<RuleEditorSave> OwnerSavesAsync(Setup setup, Guid rule, Func<AlertRuleWrite, AlertRuleWrite> edit)
    {
        var form = (await PersonRepository(setup.Tenant).GetManagedRulesAsync(TrackerAlertRuleSyncService.ManagedByTag(setup.Definition), default))[rule];
        return RuleEditorSave.Start(
            new SuppliedContextFactory(() => Context(setup.Tenant, new Failure())),
            rule,
            edit(AlertRuleWrite.Of(form)) with { ReviewReason = null });
    }

    private async Task<(AlertRuleSeverity Severity, string? ReviewReason)> SeverityAndReasonAsync(Guid tenant, Guid rule)
    {
        await using var read = Context(tenant, new Failure());
        var stored = await read.AlertRules.AsNoTracking().SingleAsync(r => r.Id == rule);
        return (stored.Severity, stored.ReviewReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_owner_who_clears_a_review_reason_during_a_sync_waits_for_it_and_the_reason_stays_cleared(bool reservoirRule)
    {
        var setup = await ResyncingAsync(reservoirRule);
        var rule = reservoirRule ? setup.ReservoirRule!.Value : setup.Rule;
        await SetColumnAsync(setup.Tenant, rule, "review_reason", AlertRuleReviewReasons.LegacyConditionConverted);
        RuleEditorSave? save = null;
        setup.Interleaving.Arm(
            async () => save = await OwnerSavesAsync(setup, rule, w => w),
            reservoirRule ? AlertConditionType.Reservoir : AlertConditionType.TrackerAge);

        await setup.Sync.SyncDefinitionAsync(setup.Definition);
        await save!.Saved;

        save.Waited.Should().BeTrue("the sync holds the relation lock from its read to its commit");
        (await SeverityAndReasonAsync(setup.Tenant, rule)).ReviewReason.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sync_that_keeps_a_stand_in_severity_stores_the_reason_that_says_so(bool reservoirRule)
    {
        var setup = await ResyncingAsync(reservoirRule);
        var rule = reservoirRule ? setup.ReservoirRule!.Value : setup.Rule;
        await SetUrgencyAsync(setup.Tenant, NotificationUrgency.Urgent);
        await SetColumnAsync(setup.Tenant, rule, "severity", "normal");

        await setup.Sync.SyncDefinitionAsync(setup.Definition);

        (await SeverityAndReasonAsync(setup.Tenant, rule)).Should().Be((AlertRuleSeverity.Critical, AlertRuleReviewReasons.SeverityUnrecognized));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, AlertRuleReviewReasons.LegacyConditionConverted)]
    public async Task A_sync_that_replaces_a_stand_in_severity_with_another_member_adds_no_reason_and_keeps_the_stored_one(
        bool reservoirRule, string? storedReason)
    {
        var setup = await ResyncingAsync(reservoirRule);
        var rule = reservoirRule ? setup.ReservoirRule!.Value : setup.Rule;
        await SetColumnAsync(setup.Tenant, rule, "severity", "normal");
        if (storedReason is not null)
            await SetColumnAsync(setup.Tenant, rule, "review_reason", storedReason);

        await setup.Sync.SyncDefinitionAsync(setup.Definition);

        (await SeverityAndReasonAsync(setup.Tenant, rule)).Should().Be((AlertRuleSeverity.Warning, storedReason));
    }

    [Theory]
    [InlineData(NotificationUrgency.Warn, "condition_type_unrecognized", null)]
    [InlineData(NotificationUrgency.Warn, "legacy_condition_converted", "legacy_condition_converted")]
    [InlineData(NotificationUrgency.Warn, "severity_unrecognized", "severity_unrecognized")]
    [InlineData(NotificationUrgency.Urgent, "condition_type_unrecognized", "severity_unrecognized")]
    public async Task A_sync_that_replaces_a_stand_in_condition_type_clears_its_reason_and_keeps_any_other(
        NotificationUrgency urgency, string storedReason, string? expected)
    {
        var setup = await ResyncingAsync(reservoirRule: false);
        await SetUrgencyAsync(setup.Tenant, urgency);
        await SetColumnAsync(setup.Tenant, setup.Rule, "condition_type", "tracker_age_legacy");
        await SetColumnAsync(setup.Tenant, setup.Rule, "review_reason", storedReason);
        if (urgency == NotificationUrgency.Urgent)
            await SetColumnAsync(setup.Tenant, setup.Rule, "severity", "normal");

        await setup.Sync.SyncDefinitionAsync(setup.Definition);

        await using var read = Context(setup.Tenant, new Failure());
        var stored = await read.AlertRules.AsNoTracking().SingleAsync(r => r.Id == setup.Rule);
        (stored.ConditionType, stored.ReviewReason).Should().Be((AlertConditionType.TrackerAge, expected));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_owner_who_saves_a_member_over_a_stand_in_severity_during_a_sync_waits_for_it_and_their_save_stands(bool reservoirRule)
    {
        var setup = await ResyncingAsync(reservoirRule);
        var rule = reservoirRule ? setup.ReservoirRule!.Value : setup.Rule;
        await SetUrgencyAsync(setup.Tenant, NotificationUrgency.Urgent);
        await SetColumnAsync(setup.Tenant, rule, "severity", "normal");
        RuleEditorSave? save = null;
        setup.Interleaving.Arm(
            async () => save = await OwnerSavesAsync(setup, rule, w => w with { Severity = AlertRuleSeverity.Info }),
            reservoirRule ? AlertConditionType.Reservoir : AlertConditionType.TrackerAge);

        await setup.Sync.SyncDefinitionAsync(setup.Definition);
        await save!.Saved;

        save.Waited.Should().BeTrue("the sync holds the relation lock from its read to its commit");
        (await SeverityAndReasonAsync(setup.Tenant, rule)).Should().Be((AlertRuleSeverity.Info, (string?)null));
    }

    [Fact]
    public async Task An_owner_who_saves_a_member_over_a_stand_in_during_a_disable_waits_for_it_and_their_save_stands()
    {
        var setup = await CreateAsync();
        await SetColumnAsync(setup.Tenant, setup.Rule, "severity", "normal");
        setup.References
            .Setup(r => r.FindReferencingRulesAsync(setup.Rule, It.IsAny<CancellationToken>()))
            .Callback(() => setup.Interleaving.Fire())
            .ReturnsAsync([Guid.NewGuid()]);
        RuleEditorSave? save = null;
        setup.Interleaving.Arm(async () =>
            save = await OwnerSavesAsync(setup, setup.Rule, w => w with { Severity = AlertRuleSeverity.Info }));

        await setup.Sync.DeleteRulesForDefinitionAsync(setup.Definition);
        await save!.Saved;

        save.Waited.Should().BeTrue("the disable holds the relation lock from its read to its commit");
        (await SeverityAndReasonAsync(setup.Tenant, setup.Rule)).Should().Be((AlertRuleSeverity.Info, (string?)null));
    }

    [Fact]
    public async Task A_definition_save_waits_for_an_owners_editor_save_holding_the_relation_lock()
    {
        var setup = await ResyncingAsync(reservoirRule: false);
        await using var unit = await DbUnitOfWork.OpenAsync(
            new SuppliedContextFactory(() => Context(setup.Tenant, new Failure())), default);
        await using var transaction = await unit.Context.Database.BeginTransactionAsync();
        await new AlertRuleRepository(unit, TimeProvider.System).LockRelationsAsync(default);

        var sync = Task.Run(() => setup.Sync.SyncDefinitionAsync(setup.Definition));

        sync.Wait(TimeSpan.FromSeconds(1)).Should().BeFalse("the editor's transaction holds the relation lock");
        await transaction.CommitAsync();
        await sync;
        (await StoredAsync(setup.Tenant, setup.Rule)).Minutes.Should().Be(48 * 60);
    }

    [Fact]
    public async Task A_write_to_a_rule_deleted_since_the_units_read_returns_false_and_the_units_save_succeeds()
    {
        var setup = await CreateAsync();
        await using var unit = await DbUnitOfWork.OpenAsync(
            new SuppliedContextFactory(() => Context(setup.Tenant, new Failure())), default);
        var onUnit = new AlertRuleRepository(unit, TimeProvider.System);
        var tag = TrackerAlertRuleSyncService.ManagedByTag(setup.Definition);
        await onUnit.GetManagedRulesAsync(tag, default);
        await PersonRepository(setup.Tenant).DeleteAsync(setup.Rule, default);

        (await onUnit.SetManagedFieldsAsync(setup.Rule, new AlertRuleManagedFields(IsEnabled: false), default)).Should().BeFalse();
        (await onUnit.ReplaceChannelsAsync(setup.Rule, [], kept: null, default)).Should().BeFalse();
        var save = () => unit.Context.SaveChangesAsync();

        await save.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_rule_deleted_during_a_sync_is_skipped_and_the_syncs_other_writes_commit()
    {
        var setup = await CreateAsync(lowReservoir: true);
        var reservoir = setup.ReservoirRule!.Value;
        await MoveThresholdAsync(setup.Tenant, 48);
        await using (var db = Context(setup.Tenant, new Failure()))
        {
            (await db.TrackerDefinitions.SingleAsync()).LowReservoirUnits = 35;
            await db.SaveChangesAsync();
        }

        setup.Interleaving.Arm(
            () => PersonRepository(setup.Tenant).DeleteAsync(reservoir, default),
            AlertConditionType.TrackerAge);

        await setup.Sync.SyncDefinitionAsync(setup.Definition);

        setup.Interleaving.Fired.Should().BeTrue();
        (await StoredAsync(setup.Tenant, setup.Rule)).Minutes.Should().Be(48 * 60);
        await using var read = Context(setup.Tenant, new Failure());
        (await read.AlertRules.AsNoTracking().AnyAsync(r => r.ConditionType == AlertConditionType.Reservoir)).Should().BeFalse();
        setup.Excursions.Verify(
            e => e.ForceCloseAsync(reservoir, It.IsAny<ExcursionCloseReason>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_sync_changing_the_reservoir_condition_clears_the_reservoir_rules_hold()
    {
        var setup = await ResyncingAsync(reservoirRule: true);
        var reservoir = setup.ReservoirRule!.Value;
        await using (var db = Context(setup.Tenant, new Failure()))
        {
            db.AlertTrackerState.Add(new AlertTrackerStateEntity
            {
                AlertRuleId = reservoir,
                TenantId = setup.Tenant,
                State = "idle",
                AwaitingRearm = true,
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        await setup.Sync.SyncDefinitionAsync(setup.Definition);

        await using var read = Context(setup.Tenant, new Failure());
        (await read.AlertTrackerState.AsNoTracking().SingleAsync(s => s.AlertRuleId == reservoir)).AwaitingRearm.Should().BeFalse();
    }

    [Fact]
    public async Task A_referenced_rule_deleted_before_its_disable_is_not_closed()
    {
        var setup = await CreateAsync();
        setup.References
            .Setup(r => r.FindReferencingRulesAsync(setup.Rule, It.IsAny<CancellationToken>()))
            .Callback(() => setup.Interleaving.Fire())
            .ReturnsAsync([Guid.NewGuid()]);
        setup.Interleaving.Arm(() => PersonRepository(setup.Tenant).DeleteAsync(setup.Rule, default));

        await setup.Sync.DeleteRulesForDefinitionAsync(setup.Definition);

        setup.Interleaving.Fired.Should().BeTrue();
        setup.Excursions.Verify(
            e => e.ForceCloseAsync(setup.Rule, It.IsAny<ExcursionCloseReason>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_reservoir_rule_missing_before_a_sync_is_created_by_it()
    {
        var setup = await CreateAsync(lowReservoir: true);
        await PersonRepository(setup.Tenant).DeleteAsync(setup.ReservoirRule!.Value, default);

        await setup.Sync.SyncDefinitionAsync(setup.Definition);

        await using var read = Context(setup.Tenant, new Failure());
        var created = await read.AlertRules.AsNoTracking().SingleAsync(r => r.ConditionType == AlertConditionType.Reservoir);
        created.Id.Should().NotBe(setup.ReservoirRule.Value);
        created.ManagedBy.Should().Be(TrackerAlertRuleSyncService.ManagedByTag(setup.Definition));
    }

    [Fact]
    public async Task A_rule_adopted_by_a_replaced_threshold_and_deleted_during_the_sync_is_replaced_by_a_new_rule()
    {
        var setup = await CreateAsync();
        await using (var db = Context(setup.Tenant, new Failure()))
        {
            db.TrackerNotificationThresholds.RemoveRange(await db.TrackerNotificationThresholds.ToListAsync());
            db.TrackerNotificationThresholds.Add(new TrackerNotificationThresholdEntity
            {
                Id = Guid.NewGuid(),
                TenantId = setup.Tenant,
                TrackerDefinitionId = setup.Definition,
                Hours = 48,
                Urgency = NotificationUrgency.Warn,
            });
            await db.SaveChangesAsync();
        }

        setup.Interleaving.Arm(
            () => PersonRepository(setup.Tenant).DeleteAsync(setup.Rule, default),
            AlertConditionType.TrackerAge);

        await setup.Sync.SyncDefinitionAsync(setup.Definition);

        setup.Interleaving.Fired.Should().BeTrue();
        await using var read = Context(setup.Tenant, new Failure());
        var linked = (await read.TrackerNotificationThresholds.AsNoTracking().SingleAsync()).AlertRuleId;
        linked.Should().NotBeNull().And.NotBe(setup.Rule);
        (await read.AlertRules.AsNoTracking().SingleAsync(r => r.Id == linked)).ConditionParams.Should().Contain((48 * 60).ToString());
        (await read.AlertRules.AsNoTracking().AnyAsync(r => r.Id == setup.Rule)).Should().BeFalse();
        setup.Excursions.Verify(
            e => e.ForceCloseAsync(setup.Rule, It.IsAny<ExcursionCloseReason>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
