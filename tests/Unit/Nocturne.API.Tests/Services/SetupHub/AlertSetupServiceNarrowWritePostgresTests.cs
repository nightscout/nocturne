using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.SetupHub;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.SetupHub;

/// <summary>
/// Saving the alert setup writes only the fields it owns of a starter rule it has read, on PostgreSQL
/// under the runtime role and Row Level Security, so an edit another writer makes to the rest while the
/// save runs is kept, and a rule deleted meanwhile is skipped.
/// </summary>
[Trait("Category", "Integration")]
public class AlertSetupServiceNarrowWritePostgresTests(AlertSetupServiceNarrowWritePostgresTests.Database database)
    : IClassFixture<AlertSetupServiceNarrowWritePostgresTests.Database>
{
    private const string TelegramUserId = "864203571";
    private static readonly Guid Caller = Guid.NewGuid();
    private static readonly AlertRenotify EditedRepeat = new(5);

    public sealed class Database() : MigratedDatabase("alert_setup_narrow_write");

    private sealed class Interleaving
    {
        private Func<Task>? _edit;

        public void Arm(Func<Task> edit) => _edit = edit;

        public void Classified()
        {
            var edit = _edit;
            _edit = null;
            edit?.Invoke().GetAwaiter().GetResult();
        }

        public bool Fired => _edit is null;
    }

    private sealed record Setup(AlertSetupService Service, Guid Tenant, Interleaving Interleaving);

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private AlertRuleRepository PersonRepository(Guid tenant) =>
        new(new SuppliedContextFactory(() => Context(tenant)), TimeProvider.System);

    private static SaveAlertSetupRequest Request(decimal lowMgdl) => new()
    {
        Rules =
        [
            new StarterAlertRuleRequest { Kind = StarterAlertKind.UrgentLow, IsEnabled = true, Threshold = 54 },
            new StarterAlertRuleRequest { Kind = StarterAlertKind.Low, IsEnabled = true, Threshold = lowMgdl },
            new StarterAlertRuleRequest { Kind = StarterAlertKind.High, IsEnabled = true, Threshold = 250 },
            new StarterAlertRuleRequest { Kind = StarterAlertKind.NoReadings, IsEnabled = true },
        ],
        Channels = [new CreateAlertRuleChannelRequest { ChannelType = ChannelType.TelegramDm, Destination = TelegramUserId }],
    };

    /// <summary>
    /// A tenant whose starter rules a first save has stored. With <paramref name="actor"/>, the
    /// service's saves are audited as that actor's.
    /// </summary>
    private async Task<Setup> CreateAsync(IAuditContext? actor = null)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"setup-{tenant:N}", "alert-setup");
        }

        var interleaving = new Interleaving();
        var classifier = new Mock<IRuleScopeClassifier>();
        classifier
            .Setup(c => c.Classify(It.IsAny<AlertConditionType>(), It.IsAny<string>()))
            .Callback(interleaving.Classified)
            .Returns(RuleScopeClass.Undirected);
        var contexts = new SuppliedContextFactory(() => actor is null
            ? Context(tenant)
            : TestContexts.Context(database.AppConnectionString, tenant, [new MutationAuditInterceptor()]).ActingAs(actor));
        var service = new AlertSetupService(
            contexts,
            new TenantRepository(contexts),
            Mock.Of<ITenantGlucoseUnits>(u => u.ResolveAsync(It.IsAny<CancellationToken>()) == Task.FromResult("mg/dl")),
            new TenantMembershipRepository(contexts, AccountLinkRoutes.Off),
            new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System),
            new AlertRuleRepository(contexts, TimeProvider.System),
            classifier.Object,
            Mock.Of<ISecretEncryptionService>(),
            Mock.Of<IAlertDeliveryService>(),
            Rearms.Unannounced(),
            new AlertRuleRetirement(Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            TimeProvider.System,
            TestRelayGate.Off,
            AlertDeliveryChecks.Over(contexts));
        await service.SaveAsync(new(Caller, null, ReadAsMember: false), Request(70), CancellationToken.None);
        return new Setup(service, tenant, interleaving);
    }

    private async Task<Guid> RuleOfAsync(Guid tenant, StarterAlertKind kind) =>
        (await PersonRepository(tenant).GetStarterRulesAsync(CancellationToken.None))[kind].Rule.Id;

    private async Task StoreRepeatAsync(Guid tenant, Guid rule, string json)
    {
        await using var db = Context(tenant);
        await db.Database.ExecuteSqlRawAsync("UPDATE alert_rules SET renotify = {0}::jsonb WHERE id = {1}", json, rule);
    }

    [Fact]
    public async Task An_edit_made_between_the_read_and_the_write_is_kept_and_the_setup_still_writes_its_fields()
    {
        var setup = await CreateAsync();
        var rule = await RuleOfAsync(setup.Tenant, StarterAlertKind.Low);
        await StoreRepeatAsync(setup.Tenant, rule, "{\"interval_minutes\": 15}");
        setup.Interleaving.Arm(async () =>
        {
            var repository = PersonRepository(setup.Tenant);
            var stored = (await repository.GetStarterRulesAsync(CancellationToken.None))[StarterAlertKind.Low];
            await repository.UpdateAsync(rule, AlertRuleWrite.Of(stored) with
            {
                Name = "Mine",
                Description = "Edited",
                Severity = AlertRuleSeverity.Info,
                Renotify = EditedRepeat,
            }, CancellationToken.None);
        });

        await setup.Service.SaveAsync(new(Caller, null, ReadAsMember: false), Request(65), CancellationToken.None);

        setup.Interleaving.Fired.Should().BeTrue();
        await using var read = Context(setup.Tenant);
        var stored = await read.AlertRules.AsNoTracking().SingleAsync(r => r.Id == rule);
        (stored.Name, stored.Description, stored.Severity).Should().Be(("Mine", "Edited", AlertRuleSeverity.Info));
        AlertRenotify.FromStored(stored.Renotify)!.IntervalMinutes.Should().Be(EditedRepeat.IntervalMinutes);
        stored.ConditionParams.Should().Contain("65");
    }

    [Fact]
    public async Task A_repeat_stored_in_another_text_form_than_the_repository_writes_is_not_rewritten()
    {
        var setup = await CreateAsync();
        var rule = await RuleOfAsync(setup.Tenant, StarterAlertKind.Low);
        await StoreRepeatAsync(setup.Tenant, rule, "{\"interval_minutes\": 15}");

        await setup.Service.SaveAsync(new(Caller, null, ReadAsMember: false), Request(65), CancellationToken.None);

        await using var db = Context(setup.Tenant);
        (await db.AlertRules.AsNoTracking().SingleAsync(r => r.Id == rule)).ConditionParams.Should().Contain("65");
        (await db.Database
            .SqlQuery<bool>($"SELECT renotify = '{{\"interval_minutes\": 15}}'::jsonb AS \"Value\" FROM alert_rules WHERE id = {rule}")
            .SingleAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task A_rule_deleted_between_the_read_and_the_write_is_skipped_and_the_other_rules_are_saved()
    {
        var setup = await CreateAsync();
        var urgent = await RuleOfAsync(setup.Tenant, StarterAlertKind.UrgentLow);
        var low = await RuleOfAsync(setup.Tenant, StarterAlertKind.Low);
        setup.Interleaving.Arm(() => PersonRepository(setup.Tenant).DeleteAsync(urgent, CancellationToken.None));

        await setup.Service.SaveAsync(new(Caller, null, ReadAsMember: false), Request(65), CancellationToken.None);

        setup.Interleaving.Fired.Should().BeTrue();
        await using var read = Context(setup.Tenant);
        (await read.AlertRules.AsNoTracking().AnyAsync(r => r.Id == urgent)).Should().BeFalse();
        (await read.AlertRules.AsNoTracking().SingleAsync(r => r.Id == low)).ConditionParams.Should().Contain("65");
    }

    private async Task StoreColumnAsync(Guid tenant, Guid rule, string column, string value)
    {
        await using var db = Context(tenant);
        await db.Database.ExecuteSqlRawAsync($"UPDATE alert_rules SET {column} = {{0}} WHERE id = {{1}}", value, rule);
    }

    /// <summary>The stored condition type, severity and review reason, as text.</summary>
    private async Task<string> StoredColumnsAsync(Guid tenant, Guid rule)
    {
        await using var db = Context(tenant);
        return await db.Database
            .SqlQuery<string>($"SELECT condition_type || ',' || severity || ',' || coalesce(review_reason, 'none') AS \"Value\" FROM alert_rules WHERE id = {rule}")
            .SingleAsync();
    }

    [Theory]
    [InlineData("severity", "normal", "threshold", "critical", AlertRuleReviewReasons.SeverityUnrecognized)]
    [InlineData("condition_type", "threshold_low", "composite", "warning", AlertRuleReviewReasons.ConditionTypeUnrecognized)]
    public async Task A_value_still_unrecognized_at_the_write_is_stored_as_its_stand_in_with_the_reason_that_says_so(
        string column, string unrecognized, string conditionType, string severity, string reason)
    {
        var setup = await CreateAsync();
        var rule = await RuleOfAsync(setup.Tenant, StarterAlertKind.Low);
        await StoreColumnAsync(setup.Tenant, rule, column, unrecognized);

        await setup.Service.SaveAsync(new(Caller, null, ReadAsMember: false), Request(65), CancellationToken.None);

        (await StoredColumnsAsync(setup.Tenant, rule)).Should().Be($"{conditionType},{severity},{reason}");
    }

    [Fact]
    public async Task A_setup_save_keeps_every_reason_to_review_the_rule()
    {
        var setup = await CreateAsync();
        var rule = await RuleOfAsync(setup.Tenant, StarterAlertKind.Low);
        await StoreColumnAsync(setup.Tenant, rule, "severity", "normal");
        await StoreColumnAsync(setup.Tenant, rule, "review_reason", AlertRuleReviewReasons.LegacyThresholdImplausible);

        for (var save = 0; save < 2; save++)
        {
            await setup.Service.SaveAsync(new(Caller, null, ReadAsMember: false), Request(65), CancellationToken.None);

            (await PersonRepository(setup.Tenant).GetStarterRulesAsync(CancellationToken.None))[StarterAlertKind.Low].ShownReviewReasons
                .Should().BeEquivalentTo(AlertRuleReviewReasons.SeverityUnrecognized, AlertRuleReviewReasons.LegacyThresholdImplausible);
        }
    }

    [NativeFact]
    public async Task A_starter_rule_that_reads_a_rule_that_is_gone_is_not_turned_on()
    {
        var setup = await CreateAsync();
        var rule = await RuleOfAsync(setup.Tenant, StarterAlertKind.NoReadings);
        await using (var db = Context(setup.Tenant))
        {
            var stored = await db.AlertRules.SingleAsync(r => r.Id == rule);
            stored.ConditionType = AlertConditionType.AlertState;
            stored.ConditionParams = $$"""{"schema_version":2,"alert_id":"{{Guid.CreateVersion7()}}","state":"firing"}""";
            await db.SaveChangesAsync();
        }

        await setup.Service.SaveAsync(new(Caller, null, ReadAsMember: false), Request(65), CancellationToken.None);
        await using (var db = Context(setup.Tenant))
        {
            (await db.AlertRules.SingleAsync(r => r.Id == rule)).IsEnabled = false;
            await db.SaveChangesAsync();
        }
        var act = () => setup.Service.SaveAsync(new(Caller, null, ReadAsMember: false), Request(66), CancellationToken.None);

        await act.Should().ThrowAsync<InputRefusedException>();
        await using var read = Context(setup.Tenant);
        (await read.AlertRules.AsNoTracking().SingleAsync(r => r.Id == rule)).IsEnabled.Should().BeFalse();
    }

    [Theory]
    [InlineData("severity", "normal", "threshold,info,none")]
    [InlineData("condition_type", "threshold_low", "threshold,warning,none")]
    public async Task An_owner_who_saves_a_member_over_a_stand_in_during_a_setup_save_waits_for_it_and_their_save_stands(
        string column, string unrecognized, string expected)
    {
        var setup = await CreateAsync();
        var rule = await RuleOfAsync(setup.Tenant, StarterAlertKind.Low);
        await StoreColumnAsync(setup.Tenant, rule, column, unrecognized);
        RuleEditorSave? save = null;
        setup.Interleaving.Arm(async () =>
        {
            var starters = await PersonRepository(setup.Tenant).GetStarterRulesAsync(CancellationToken.None);
            var form = AlertRuleWrite.Of(starters[StarterAlertKind.Low]) with { ReviewReason = null };
            var edit = column == "severity"
                ? form with { Severity = AlertRuleSeverity.Info }
                : form with { ConditionType = AlertConditionType.Threshold };
            save = RuleEditorSave.Start(new SuppliedContextFactory(() => Context(setup.Tenant)), rule, edit);
        });

        await setup.Service.SaveAsync(new(Caller, null, ReadAsMember: false), Request(65), CancellationToken.None);
        await save!.Saved;

        save.Waited.Should().BeTrue("setup holds the relation lock from its read to its commit");
        (await StoredColumnsAsync(setup.Tenant, rule)).Should().Be(expected);
    }

    [Fact]
    public async Task A_stand_in_and_its_reason_are_recorded_in_the_mutation_audit_log()
    {
        var setup = await CreateAsync(new TestAuditActor { Endpoint = "PUT /api/v4/setup/alerts" });
        var rule = await RuleOfAsync(setup.Tenant, StarterAlertKind.Low);
        await StoreColumnAsync(setup.Tenant, rule, "severity", "normal");

        await setup.Service.SaveAsync(new(Caller, null, ReadAsMember: false), Request(65), CancellationToken.None);

        await using var read = Context(setup.Tenant);
        var changes = await read.MutationAuditLog.AsNoTracking()
            .Where(a => a.EntityId == rule && a.Action == "update")
            .Select(a => a.ChangesJson)
            .ToListAsync();
        changes.Should().ContainSingle(c => c!.Contains("\"Severity\"") && c.Contains("\"ReviewReason\"") && c.Contains("severity_unrecognized"));
    }

    private async Task<(bool AllowThroughDnd, string? AutoResolveParams)> StoredAsync(Guid tenant, Guid rule)
    {
        await using var db = Context(tenant);
        var stored = await db.AlertRules.AsNoTracking().SingleAsync(r => r.Id == rule);
        return (stored.AllowThroughDnd, stored.AutoResolveParams);
    }

    private async Task SetDndAsync(Guid tenant, Guid rule, bool value)
    {
        await using var db = Context(tenant);
        await db.Database.ExecuteSqlRawAsync("UPDATE alert_rules SET allow_through_dnd = {0} WHERE id = {1}", value, rule);
    }

    private async Task SetResolveAsync(Guid tenant, Guid rule, string json)
    {
        await using var db = Context(tenant);
        await db.Database.ExecuteSqlRawAsync("UPDATE alert_rules SET auto_resolve_params = {0}::jsonb WHERE id = {1}", json, rule);
    }

    [Fact]
    public async Task Through_do_not_disturb_is_turned_on_for_the_urgent_low_rule_and_left_as_the_person_set_it_on_the_others()
    {
        var setup = await CreateAsync();
        var urgent = await RuleOfAsync(setup.Tenant, StarterAlertKind.UrgentLow);
        var low = await RuleOfAsync(setup.Tenant, StarterAlertKind.Low);
        var high = await RuleOfAsync(setup.Tenant, StarterAlertKind.High);
        await SetDndAsync(setup.Tenant, urgent, false);
        await SetDndAsync(setup.Tenant, low, true);
        await SetDndAsync(setup.Tenant, high, false);

        await setup.Service.SaveAsync(new(Caller, null, ReadAsMember: false), Request(65), CancellationToken.None);

        (await StoredAsync(setup.Tenant, urgent)).AllowThroughDnd.Should().BeTrue();
        (await StoredAsync(setup.Tenant, low)).AllowThroughDnd.Should().BeTrue();
        (await StoredAsync(setup.Tenant, high)).AllowThroughDnd.Should().BeFalse();
    }

    [Fact]
    public async Task A_resolve_condition_still_opposite_the_threshold_follows_it_and_one_the_person_edited_stays()
    {
        var setup = await CreateAsync();
        var low = await RuleOfAsync(setup.Tenant, StarterAlertKind.Low);
        var high = await RuleOfAsync(setup.Tenant, StarterAlertKind.High);
        var lowBefore = (await StoredAsync(setup.Tenant, low)).AutoResolveParams;
        const string Edited = "{\"schema_version\":2,\"operator\":\">\",\"value\":999}";
        await SetResolveAsync(setup.Tenant, high, Edited);

        await setup.Service.SaveAsync(new(Caller, null, ReadAsMember: false), Request(65) with { Rules = [.. Request(65).Rules.Select(r => r.Kind == StarterAlertKind.High ? r with { Threshold = 260 } : r)] }, CancellationToken.None);

        (await StoredAsync(setup.Tenant, low)).AutoResolveParams.Should().NotBe(lowBefore).And.NotBeNull();
        (await StoredAsync(setup.Tenant, high)).AutoResolveParams.Should().Contain("999");
    }

    [Fact]
    public async Task A_person_turning_through_do_not_disturb_off_between_the_read_and_the_write_is_kept_for_a_rule_setup_does_not_force_on()
    {
        var setup = await CreateAsync();
        var low = await RuleOfAsync(setup.Tenant, StarterAlertKind.Low);
        await SetDndAsync(setup.Tenant, low, true);
        setup.Interleaving.Arm(() => SetDndAsync(setup.Tenant, low, false));

        await setup.Service.SaveAsync(new(Caller, null, ReadAsMember: false), Request(65), CancellationToken.None);

        setup.Interleaving.Fired.Should().BeTrue();
        (await StoredAsync(setup.Tenant, low)).AllowThroughDnd.Should().BeFalse();
    }
}
