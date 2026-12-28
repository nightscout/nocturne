using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Services.Glucose;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// A rule whose stored body cannot be evaluated tells its recipients once per version of its
/// condition, through its own channels and behind the Do Not Disturb gate its excursions pass, and
/// the notice is resolved once the rule can run again or is retired. The store is shared between
/// the processes of a run, so a process with a fresh <see cref="ConditionVersionLog"/> is a restart,
/// and two at once are two instances. A dispatch writes a delivery row, as the real one does, since
/// that row is what records that the notice was sent. On PostgreSQL under the runtime role, since
/// the notice rows are read and settled by statements the in-memory store cannot run.
/// </summary>
[Trait("Category", "Integration")]
public sealed class UnevaluableRuleNoticePostgresTests(UnevaluableRuleNoticePostgresTests.Database database)
    : IClassFixture<UnevaluableRuleNoticePostgresTests.Database>
{
    private static readonly DateTime Now = new(2026, 11, 21, 8, 0, 0, DateTimeKind.Utc);

    private const string Broken = """{"schema_version": 2, "threshold": 54, "direction": "below"}""";
    private const string OtherBroken = """{"schema_version": 2, "threshold": 55, "direction": "below"}""";
    private const string Valid = """{"schema_version": 2, "operator": "<", "value": 54}""";

    private const string SchemaOneAutoResolve = """{"type": "threshold", "threshold": {"direction": "above", "value": 80}}""";
    private const string OtherSchemaOneAutoResolve = """{"type": "threshold", "threshold": {"direction": "above", "value": 90}}""";
    private const string ValidAutoResolve = """{"schema_version": 2, "type": "threshold", "threshold": {"operator": ">", "value": 80}}""";
    private const string SchemaOneSnooze =
        """{"audio": {"enabled": true}, "snooze": {"smartSnooze": true, "conditions": [{"type": "trend", "trend": {"bucket": "rising"}}]}}""";
    private const string SchemaOneSnoozeSilenced =
        """{"audio": {"enabled": false}, "snooze": {"smartSnooze": true, "conditions": [{"type": "trend", "trend": {"bucket": "rising"}}]}}""";

    private static readonly RustValidationIssue BodyIssue = new("condition", "threshold", "field_missing", "value");
    private static readonly RustValidationIssue AutoResolveIssue = new("auto_resolve", "auto_resolve", "unsupported_schema", "schema_version");
    private static readonly RustValidationIssue SnoozeIssue = new("snooze", "snooze[0]", "unsupported_schema", "schema_version");

    public sealed class Database() : MigratedDatabase("unevaluable_rule_notice");

    /// <summary>
    /// The repository, over a store whose rule holds the condition the run read unless
    /// <paramref name="storeHoldsWhatTheRunRead"/> is false, so a test changes a rule's condition by
    /// handing the run a new snapshot, as an edit before the run would.
    /// </summary>
    private sealed class CountingRepository(INocturneDbContextFactory contexts, bool storeHoldsWhatTheRunRead = true)
        : AlertRepository(contexts)
    {
        public int Records { get; private set; }

        public override async Task<NoticeRecorded?> RecordUnevaluableNoticeAsync(
            AlertRuleSnapshot rule, string conditionVersion, DateTime at, CancellationToken ct)
        {
            Records++;
            if (storeHoldsWhatTheRunRead)
            {
                await using var db = await contexts.CreateAsync(ct);
                var stored = await db.AlertRules.SingleAsync(r => r.Id == rule.Id, ct);
                (stored.ConditionType, stored.ConditionParams) = (rule.ConditionType, rule.ConditionParams);
                (stored.AutoResolveEnabled, stored.AutoResolveParams, stored.ClientConfiguration) =
                    (rule.AutoResolveEnabled, rule.AutoResolveParams, rule.ClientConfiguration);
                await db.SaveChangesAsync(ct);
            }
            return await base.RecordUnevaluableNoticeAsync(rule, conditionVersion, at, ct);
        }
    }

    /// <summary>One tenant with three enabled rules whose body cannot be evaluated, and the pieces of the processes over its store.</summary>
    private sealed class Run
    {
        public required Guid Tenant { get; init; }
        public required Func<NocturneDbContext> Context { get; init; }
        public Guid RuleId { get; } = Guid.CreateVersion7();
        public Guid OtherRuleId { get; } = Guid.CreateVersion7();
        public Guid FailsDelivery { get; } = Guid.CreateVersion7();
        public Mock<IAlertDeliveryService> Delivery { get; } = new();
        public Mock<IExcursionResolutionHandler> Resolution { get; } = new();
        public Mock<IAlertRuleConditionValidator> Validator { get; } = new();
        public Mock<ISensorContextEnricher> Enricher { get; } = new();
        public Mock<IPredictionService> Predictions { get; } = new();
        public Mock<IStateSpanService> States { get; } = new();
        public IReadOnlySet<DndScope> Dnd { get; set; } = new HashSet<DndScope>();

        /// <summary>
        /// The channels of a rule, by its id; unset, each rule has one webhook at level 0 that sends. A
        /// rule given none is left out of the read, as the repository leaves out a rule with no channel.
        /// </summary>
        public Func<Guid, IReadOnlyList<AlertRuleChannelSnapshot>>? ChannelsOf { get; set; }

        public ListLogger<UnevaluableRuleNotice> Log { get; } = new();

        public AlertRepository Repository() => new(new SuppliedContextFactory(Context));

        public CountingRepository Counting(bool storeHoldsWhatTheRunRead = true) =>
            new(new SuppliedContextFactory(Context), storeHoldsWhatTheRunRead);

        public void ConfigureMocks()
        {
            Validator
                .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(),
                    It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
                .Returns([]);
            BodyCannotBeEvaluated(Broken);
            BodyCannotBeEvaluated(OtherBroken);

            Delivery
                .Setup(d => d.DispatchAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
                    It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()))
                .Returns((Guid instanceId, IReadOnlyList<AlertRuleChannelSnapshot> _, AlertPayload _, CancellationToken ct) =>
                    RecordDeliveryAsync(instanceId, ct));

            Enricher
                .Setup(e => e.EnrichAsync(It.IsAny<SensorContext>(), It.IsAny<IEnumerable<AlertRuleSnapshot>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((SensorContext c, IEnumerable<AlertRuleSnapshot> _, CancellationToken _) =>
                    c with { ActiveDndScopes = Dnd });

            ResolutionResolvesInstances();
        }

        public void ResolutionResolvesInstances() =>
            Resolution
                .Setup(h => h.HandleClosedAsync(It.IsAny<ExcursionTransition>(), Tenant, It.IsAny<CancellationToken>()))
                .Returns((ExcursionTransition t, Guid _, CancellationToken ct) => ResolveInstancesAsync(t, ct));

        public void BodyCannotBeEvaluated(string body) =>
            Validator
                .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), body, It.IsAny<bool>(),
                    It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
                .Returns([BodyIssue]);

        public void AutoResolveCannotBeEvaluated(string autoResolve) =>
            Validator
                .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), It.IsAny<string>(), true,
                    autoResolve, It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
                .Returns([AutoResolveIssue]);

        public void RepeatCannotBeEvaluated(AlertRenotify renotify) =>
            Validator
                .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(),
                    It.IsAny<string?>(), It.IsAny<string?>(), renotify))
                .Returns([new RustValidationIssue("renotify", "renotify", "out_of_range", "interval_minutes")]);

        public void SnoozeCannotBeEvaluated(string clientConfiguration) =>
            Validator
                .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(),
                    It.IsAny<string?>(), clientConfiguration, It.IsAny<AlertRenotify?>()))
                .Returns([SnoozeIssue]);

        public async Task ResolveInstancesAsync(ExcursionTransition transition, CancellationToken ct)
        {
            await using var db = Context();
            foreach (var instance in await db.AlertInstances.Where(i => i.AlertExcursionId == transition.ExcursionId).ToListAsync(ct))
                instance.ResolvedAt = Now;
            await db.SaveChangesAsync(ct);
        }

        public async Task RecordDeliveryAsync(Guid instanceId, CancellationToken ct)
        {
            await using var db = Context();
            db.AlertDeliveries.Add(new AlertDeliveryEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = Tenant,
                AlertInstanceId = instanceId,
                ChannelType = ChannelType.Webhook,
                Destination = "https://example.test/hook",
                Payload = "{}",
                Status = "delivered",
                CreatedAt = Now,
            });
            await db.SaveChangesAsync(ct);
        }

        public async Task SetEnabledAsync(Guid ruleId, bool enabled)
        {
            await using var db = Context();
            (await db.AlertRules.SingleAsync(r => r.Id == ruleId)).IsEnabled = enabled;
            await db.SaveChangesAsync();
        }

        /// <summary>Closes the rule as a delete does, short of removing it, so what it wrote can be read.</summary>
        public async Task CloseForDeleteAsync(AlertRuleRetirement retirement)
        {
            await using var unit = await DbUnitOfWork.OpenAsync(new SuppliedContextFactory(Context));
            await unit.CommitAsync(ct => retirement.CloseForDeleteAsync(unit, [RuleId], ct));
        }

        public AlertRuleSnapshot Rule(string body, AlertRuleSeverity severity = AlertRuleSeverity.Warning, Guid? id = null) =>
            new(id ?? RuleId, Tenant, "Urgent Low", AlertConditionType.Threshold, body,
                severity, "{}", 0, false, null);

        public AlertRuleSnapshot AutoResolving(string body, string autoResolve) =>
            Rule(body) with { AutoResolveEnabled = true, AutoResolveParams = autoResolve };

        private IAlertRuleRepository ChannelRepository()
        {
            var rules = new Mock<IAlertRuleRepository>();
            rules
                .Setup(r => r.GetChannelsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => ids
                    .Select(id => (Id: id, Channels: ChannelsOf?.Invoke(id)
                        ?? [new AlertRuleChannelSnapshot(Guid.CreateVersion7(), id, ChannelType.Webhook, "https://example.test/hook", null, 0)]))
                    .Where(r => r.Channels.Count > 0)
                    .ToDictionary(r => r.Id, r => r.Channels));
            return rules.Object;
        }

        public UnevaluableRuleNotice Process(
            ConditionVersionLog? log = null, AlertRepository? repository = null, bool forecastRegistered = true) =>
            new(
                repository ?? Counting(),
                ChannelRepository(),
                SettableTenantAccessor.Resolved(Tenant),
                Delivery.Object,
                Enricher.Object,
                Resolution.Object,
                log ?? new ConditionVersionLog(),
                Validator.Object,
                States.Object,
                new FakeTimeProvider(new DateTimeOffset(Now)),
                Log,
                forecastRegistered ? Predictions.Object : null);

        /// <summary>The setting the forecast lacks from now on; null when none is missing.</summary>
        public void ForecastLacks(MissingTherapySetting? missing) =>
            Predictions.Setup(p => p.MissingSettingAsync(It.IsAny<CancellationToken>())).ReturnsAsync(missing);

        public AlertRuleSnapshot Forecasting(
            string body = ForecastBody, AlertConditionType type = AlertConditionType.Predicted,
            AlertRuleSeverity severity = AlertRuleSeverity.Critical) =>
            new(RuleId, Tenant, "Urgent Low", type, body, severity, "{}", 0, false, null) { AllowThroughDnd = true };

        public void VerifySentForecastOff(
            Times times, MissingTherapySetting missing, AlertRuleSeverity severity = AlertRuleSeverity.Critical) =>
            Delivery.Verify(d => d.DispatchAsync(
                    It.IsAny<Guid>(),
                    It.Is<IReadOnlyList<AlertRuleChannelSnapshot>>(c => c.Single().AlertRuleId == RuleId),
                    It.Is<AlertPayload>(p => p.Kind == AlertPayloadKind.ForecastOff && p.MissingSetting == missing
                                             && p.Severity == severity && p.GlucoseValue == null),
                    It.IsAny<CancellationToken>()),
                times);

        /// <summary>Whether the states of <paramref name="category"/> are past their longest run from now on.</summary>
        public void Overrun(StateSpanCategory category, bool overrun = true, string? state = null) =>
            States.Setup(s => s.IsOverrunAtAsync(category, state, Now, It.IsAny<CancellationToken>())).ReturnsAsync(overrun);

        public AlertRuleSnapshot Reading(string body, AlertRuleSeverity severity = AlertRuleSeverity.Critical) =>
            new(RuleId, Tenant, "Urgent Low", AlertConditionType.Composite, body, severity, "{}", 0, false, null)
            { AllowThroughDnd = true };

        public void VerifySentOpenState(Times times, AlertRuleSeverity severity = AlertRuleSeverity.Critical) =>
            Delivery.Verify(d => d.DispatchAsync(
                    It.IsAny<Guid>(),
                    It.Is<IReadOnlyList<AlertRuleChannelSnapshot>>(c => c.Single().AlertRuleId == RuleId),
                    It.Is<AlertPayload>(p => p.Kind == AlertPayloadKind.OpenState && p.Severity == severity
                                             && p.OpenState!.RuleCannotAlert == (severity == AlertRuleSeverity.Critical)
                                             && p.GlucoseValue == null),
                    It.IsAny<CancellationToken>()),
                times);

        /// <summary>The members the channels are judged by; unset, the tenant's own.</summary>
        public ITenantMembershipRepository? Members { get; set; }

        /// <summary>One sweep's check: the channels of the rules are read once and handed to the notice.</summary>
        public async Task CheckAsync(UnevaluableRuleNotice notice, EnabledAlertRules enabled, CancellationToken ct)
        {
            var channels = await RuleChannelStates.LoadAsync(
                [.. enabled.Rules.Select(r => r.Id)],
                ChannelRepository(),
                Tenant,
                Now,
                Members ?? new TenantMembershipRepository(new SuppliedContextFactory(Context), AccountLinkRoutes.Off),
                new SuppliedContextFactory(Context),
                TestRelayGate.Off,
                ct);
            await notice.CheckAsync(enabled, channels, ct);
        }

        public void VerifySent(Times times, Guid? ruleId = null, string because = "") =>
            Delivery.Verify(d => d.DispatchAsync(
                    It.IsAny<Guid>(),
                    It.Is<IReadOnlyList<AlertRuleChannelSnapshot>>(c => c.Single().AlertRuleId == (ruleId ?? RuleId)),
                    It.Is<AlertPayload>(p => p.Kind == AlertPayloadKind.Unevaluable && p.GlucoseValue == null),
                    It.IsAny<CancellationToken>()),
                times, because);

        public void VerifySentPartly(Times times, string because = "") =>
            Delivery.Verify(d => d.DispatchAsync(
                    It.IsAny<Guid>(),
                    It.Is<IReadOnlyList<AlertRuleChannelSnapshot>>(c => c.Single().AlertRuleId == RuleId),
                    It.Is<AlertPayload>(p => p.Kind == AlertPayloadKind.PartlyUnevaluable && p.GlucoseValue == null
                                             && p.RuleName == "Urgent Low"),
                    It.IsAny<CancellationToken>()),
                times, because);

        public async Task<List<Guid>> StandingAsync()
        {
            await using var db = Context();
            return await db.AlertExcursions.AsNoTracking()
                .Where(e => e.UnevaluableConditionVersion != null && e.Instances.Any(i => i.ResolvedAt == null))
                .Select(e => e.Id)
                .ToListAsync();
        }

        public void VerifyResolved(Guid excursionId, ExcursionCloseReason reason) =>
            Resolution.Verify(h => h.HandleClosedAsync(
                    It.Is<ExcursionTransition>(t => t.ExcursionId == excursionId
                                                    && t.Type == ExcursionTransitionType.ExcursionClosed
                                                    && t.CloseReason == reason),
                    Tenant, It.IsAny<CancellationToken>()),
                Times.Once);

        public async Task<List<AlertExcursionEntity>> ExcursionsAsync()
        {
            await using var db = Context();
            return await db.AlertExcursions.AsNoTracking().ToListAsync();
        }

        public async Task<List<AlertInstanceEntity>> InstancesAsync()
        {
            await using var db = Context();
            return await db.AlertInstances.AsNoTracking().ToListAsync();
        }

        public async Task<int> DeliveryCountAsync()
        {
            await using var db = Context();
            return await db.AlertDeliveries.CountAsync();
        }
    }

    private async Task<Run> SeedAsync()
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(
            database.MigratorConnectionString, tenant, $"unevaluable-{tenant:N}", "unevaluable-rule-notice");

        var run = new Run
        {
            Tenant = tenant,
            Context = () => TestContexts.Context(database.AppConnectionString, tenant),
        };
        await using (var seed = run.Context())
        {
            foreach (var id in new[] { run.RuleId, run.OtherRuleId, run.FailsDelivery })
            {
                seed.AlertRules.Add(new AlertRuleEntity
                {
                    Id = id,
                    TenantId = tenant,
                    Name = "Urgent Low",
                    ConditionType = AlertConditionType.Threshold,
                    ConditionParams = Broken,
                    Severity = AlertRuleSeverity.Warning,
                    IsEnabled = true,
                    CreatedAt = Now,
                    UpdatedAt = Now,
                });
            }
            await seed.SaveChangesAsync();
        }

        run.ConfigureMocks();
        return run;
    }

    private static EnabledAlertRules Enabled(params AlertRuleSnapshot[] rules) => new(rules, []);

    [Fact]
    public async Task An_enabled_rule_whose_body_cannot_be_evaluated_tells_its_channels_once()
    {
        var run = await SeedAsync();
        var process = run.Process();

        await run.CheckAsync(process, Enabled(run.Rule(Broken)), CancellationToken.None);
        await run.CheckAsync(process, Enabled(run.Rule(Broken)), CancellationToken.None);

        run.VerifySent(Times.Once());
        run.Delivery.Verify(d => d.DispatchAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
            It.Is<AlertPayload>(p => p.RuleName == "Urgent Low" && p.Severity == AlertRuleSeverity.Warning
                                     && p.Trend == null && p.TrendRate == null),
            It.IsAny<CancellationToken>()), Times.Once);
        (await run.StandingAsync()).Should().ContainSingle();
        (await run.ExcursionsAsync()).Should().ContainSingle().Which.EndedAt.Should().Be(AlertExcursionEntity.NoticeStandingEnd,
            "a standing notice is never an open excursion, and never one the history clamp hides");
    }

    [Fact]
    public async Task A_rule_that_can_be_evaluated_leaves_the_notice_of_another_rule_standing()
    {
        var run = await SeedAsync();
        var process = run.Process();
        var enabled = Enabled(run.Rule(Broken), run.Rule(Valid, id: run.OtherRuleId));

        await run.CheckAsync(process, enabled, CancellationToken.None);
        var notice = (await run.StandingAsync()).Should().ContainSingle().Subject;
        await run.CheckAsync(process, enabled, CancellationToken.None);
        await run.CheckAsync(process, enabled, CancellationToken.None);

        run.VerifySent(Times.Once());
        (await run.StandingAsync()).Should().Equal(notice);
    }

    [Fact]
    public async Task A_disabled_rule_whose_body_cannot_be_evaluated_is_not_told()
    {
        var run = await SeedAsync();
        await run.SetEnabledAsync(run.RuleId, false);
        await run.SetEnabledAsync(run.FailsDelivery, false);
        var enabledRules = await run.Repository().GetEnabledRulesAsync(CancellationToken.None);
        foreach (var rule in enabledRules)
            run.BodyCannotBeEvaluated(rule.ConditionParams); // jsonb hands the body back in its own key order

        await run.CheckAsync(run.Process(), new EnabledAlertRules(enabledRules, []), CancellationToken.None);

        run.VerifySent(Times.Never(), run.RuleId);
        run.VerifySent(Times.Once(), run.OtherRuleId);
    }

    [Fact]
    public async Task A_restart_or_a_second_instance_does_not_send_it_again()
    {
        var run = await SeedAsync();
        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);

        var restarted = run.Process();
        var secondInstance = run.Process();
        await run.CheckAsync(restarted, Enabled(run.Rule(Broken)), CancellationToken.None);
        await run.CheckAsync(secondInstance, Enabled(run.Rule(Broken)), CancellationToken.None);

        run.VerifySent(Times.Once());
        (await run.ExcursionsAsync()).Should().HaveCount(1);
    }

    [Fact]
    public async Task An_edit_to_another_condition_that_cannot_be_evaluated_sends_it_again()
    {
        var run = await SeedAsync();
        var process = run.Process();
        await run.CheckAsync(process, Enabled(run.Rule(Broken)), CancellationToken.None);
        var first = (await run.StandingAsync()).Single();

        await run.CheckAsync(process, Enabled(run.Rule(OtherBroken)), CancellationToken.None);

        run.VerifySent(Times.Exactly(2));
        run.VerifyResolved(first, ExcursionCloseReason.Manual);
        (await run.StandingAsync()).Should().ContainSingle().Which.Should().NotBe(first);
    }

    [Fact]
    public async Task An_edit_to_a_condition_that_can_be_evaluated_resolves_it()
    {
        var run = await SeedAsync();
        var process = run.Process();
        await run.CheckAsync(process, Enabled(run.Rule(Broken)), CancellationToken.None);
        var notice = (await run.StandingAsync()).Single();

        await run.CheckAsync(process, Enabled(run.Rule(Valid)), CancellationToken.None);

        run.VerifyResolved(notice, ExcursionCloseReason.Manual);
        (await run.StandingAsync()).Should().BeEmpty();
        run.VerifySent(Times.Once());
    }

    [Fact]
    public async Task A_rule_whose_auto_resolve_cannot_be_evaluated_is_told_once_that_part_of_it_cannot_run()
    {
        var run = await SeedAsync();
        run.AutoResolveCannotBeEvaluated(SchemaOneAutoResolve);
        var process = run.Process();

        await run.CheckAsync(process, Enabled(run.AutoResolving(Valid, SchemaOneAutoResolve)), CancellationToken.None);
        await run.CheckAsync(process, Enabled(run.AutoResolving(Valid, SchemaOneAutoResolve)), CancellationToken.None);
        await run.CheckAsync(run.Process(), Enabled(run.AutoResolving(Valid, SchemaOneAutoResolve)), CancellationToken.None);

        run.VerifySentPartly(Times.Once());
        run.VerifySent(Times.Never(), because: "the rule still fires, so it is not told that it cannot");
        (await run.StandingAsync()).Should().ContainSingle();
        (await run.ExcursionsAsync()).Should().ContainSingle(e => e.AlertRuleId == run.RuleId)
            .Which.UnevaluableConditionVersion.Should().Be(
                UnevaluableRuleNotice.PartsVersionOf(run.AutoResolving(Valid, SchemaOneAutoResolve), [AutoResolveIssue]));
    }

    [Fact]
    public async Task A_rule_whose_auto_resolve_reads_a_deleted_rule_is_told_once_until_it_is_edited()
    {
        var run = await SeedAsync();
        var process = run.Process();
        var reading = run.AutoResolving(Valid, AlertStateTrees.NotFiring(Guid.NewGuid()));

        await run.CheckAsync(process, Enabled(reading), CancellationToken.None);
        await run.CheckAsync(run.Process(), Enabled(reading), CancellationToken.None);

        run.VerifySentPartly(Times.Once());
        (await run.StandingAsync()).Should().ContainSingle();

        await run.CheckAsync(process, Enabled(run.AutoResolving(Valid, AlertStateTrees.NotFiring(run.RuleId))), CancellationToken.None);

        run.VerifySentPartly(Times.Once());
        (await run.StandingAsync()).Should().BeEmpty();
    }

    [NativeFact]
    public async Task A_rule_whose_auto_resolve_and_smart_snooze_read_a_rule_that_is_turned_off_is_not_told()
    {
        var run = await SeedAsync();
        await run.SetEnabledAsync(run.OtherRuleId, false);
        var reading = run.AutoResolving(Valid, AlertStateTrees.NotFiring(run.OtherRuleId)) with
        {
            ClientConfiguration = AlertStateTrees.Snoozing(run.OtherRuleId),
        };

        await run.CheckAsync(run.Process(), Enabled(reading), CancellationToken.None);

        (await run.StandingAsync()).Should().BeEmpty();
    }

    [NativeFact]
    public async Task A_rule_with_auto_resolve_off_is_not_told_of_the_deleted_rule_its_stored_tree_names()
    {
        var run = await SeedAsync();
        var tree = AlertStateTrees.NotFiring(Guid.NewGuid());
        var resolving = run.AutoResolving(Valid, tree) with { Id = run.OtherRuleId };
        var off = run.AutoResolving(Valid, tree) with { AutoResolveEnabled = false };

        await run.CheckAsync(run.Process(), Enabled(resolving, off), CancellationToken.None);

        (await run.ExcursionsAsync()).Select(e => e.AlertRuleId).Should().Equal(run.OtherRuleId);
    }

    [Fact]
    public async Task A_rule_whose_repeat_policy_is_refused_is_told_once_that_its_repeat_cannot_run_and_again_after_an_edit()
    {
        var run = await SeedAsync();
        var refused = new AlertRenotify(0);
        var refusedOtherwise = new AlertRenotify(2000);
        run.RepeatCannotBeEvaluated(refused);
        run.RepeatCannotBeEvaluated(refusedOtherwise);
        var process = run.Process();

        await run.CheckAsync(process, Enabled(run.Rule(Valid) with { Renotify = refused }), CancellationToken.None);
        await run.CheckAsync(process, Enabled(run.Rule(Valid) with { Renotify = refused }), CancellationToken.None);
        var first = (await run.StandingAsync()).Single();
        await run.CheckAsync(process, Enabled(run.Rule(Valid) with { Renotify = refusedOtherwise }), CancellationToken.None);

        run.Delivery.Verify(d => d.DispatchAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
            It.Is<AlertPayload>(p => p.Kind == AlertPayloadKind.RepeatUnevaluable && p.Severity == AlertRuleSeverity.Info),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
        run.VerifyResolved(first, ExcursionCloseReason.Manual);
        var standing = (await run.StandingAsync()).Should().ContainSingle().Which;
        (await run.ExcursionsAsync()).Single(e => e.Id == standing).UnevaluableConditionVersion.Should().Be(
            UnevaluableRuleNotice.PartsVersionOf(
                run.Rule(Valid) with { Renotify = refusedOtherwise },
                [new RustValidationIssue("renotify", "renotify", "out_of_range", "interval_minutes")]));
    }

    [Fact]
    public async Task An_edit_that_fixes_only_the_auto_resolve_resolves_its_notice()
    {
        var run = await SeedAsync();
        run.AutoResolveCannotBeEvaluated(SchemaOneAutoResolve);
        var process = run.Process();
        await run.CheckAsync(process, Enabled(run.AutoResolving(Valid, SchemaOneAutoResolve)), CancellationToken.None);
        var notice = (await run.StandingAsync()).Single();

        await run.CheckAsync(process, Enabled(run.AutoResolving(Valid, ValidAutoResolve)), CancellationToken.None);

        run.VerifyResolved(notice, ExcursionCloseReason.Manual);
        (await run.StandingAsync()).Should().BeEmpty("the same process sees the edit, though the body did not change");
        run.VerifySentPartly(Times.Once());
    }

    [Fact]
    public async Task An_edit_to_the_body_alone_does_not_send_it_again_and_another_broken_auto_resolve_does()
    {
        var run = await SeedAsync();
        run.AutoResolveCannotBeEvaluated(SchemaOneAutoResolve);
        run.AutoResolveCannotBeEvaluated(OtherSchemaOneAutoResolve);
        const string otherValid = """{"schema_version": 2, "operator": "<", "value": 60}""";
        var process = run.Process();

        await run.CheckAsync(process, Enabled(run.AutoResolving(Valid, SchemaOneAutoResolve)), CancellationToken.None);
        await run.CheckAsync(process, Enabled(run.AutoResolving(otherValid, SchemaOneAutoResolve)), CancellationToken.None);
        run.VerifySentPartly(Times.Once());

        await run.CheckAsync(process, Enabled(run.AutoResolving(otherValid, OtherSchemaOneAutoResolve)), CancellationToken.None);
        run.VerifySentPartly(Times.Exactly(2));
        (await run.StandingAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task A_body_that_cannot_be_evaluated_either_is_told_only_that_the_rule_cannot_run()
    {
        var run = await SeedAsync();
        run.AutoResolveCannotBeEvaluated(SchemaOneAutoResolve);
        var process = run.Process();
        await run.CheckAsync(process, Enabled(run.AutoResolving(Valid, SchemaOneAutoResolve)), CancellationToken.None);
        var partly = (await run.StandingAsync()).Single();
        run.Validator
            .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), Broken, true, SchemaOneAutoResolve, It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Returns([BodyIssue, AutoResolveIssue]);

        await run.CheckAsync(process, Enabled(run.AutoResolving(Broken, SchemaOneAutoResolve)), CancellationToken.None);

        run.VerifyResolved(partly, ExcursionCloseReason.Manual);
        run.VerifySent(Times.Once());
        run.VerifySentPartly(Times.Once());
        (await run.StandingAsync()).Should().ContainSingle().Which.Should().NotBe(partly);
    }

    [Fact]
    public async Task Fixing_one_of_two_broken_trees_leaves_the_notice_standing_for_the_other()
    {
        var run = await SeedAsync();
        run.AutoResolveCannotBeEvaluated(SchemaOneAutoResolve);
        run.Validator
            .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), Valid, true, SchemaOneAutoResolve, SchemaOneSnooze, It.IsAny<AlertRenotify?>()))
            .Returns([AutoResolveIssue, SnoozeIssue]);
        var process = run.Process();
        var both = run.AutoResolving(Valid, SchemaOneAutoResolve) with { ClientConfiguration = SchemaOneSnooze };
        await run.CheckAsync(process, Enabled(both), CancellationToken.None);
        var notice = (await run.StandingAsync()).Single();

        await run.CheckAsync(process, Enabled(both with { ClientConfiguration = "{}" }), CancellationToken.None);

        (await run.StandingAsync()).Should().Equal(notice);
        run.VerifySentPartly(Times.Once());
        run.Resolution.Verify(h => h.HandleClosedAsync(It.IsAny<ExcursionTransition>(), run.Tenant, It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Two_rules_with_the_same_broken_snooze_each_keep_their_own_notice()
    {
        var run = await SeedAsync();
        run.SnoozeCannotBeEvaluated(SchemaOneSnooze);
        run.Validator
            .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), Valid, true, SchemaOneAutoResolve, SchemaOneSnooze, It.IsAny<AlertRenotify?>()))
            .Returns([AutoResolveIssue, SnoozeIssue]);
        var process = run.Process();
        var snoozeOnly = run.Rule(Valid) with { ClientConfiguration = SchemaOneSnooze };
        var both = run.AutoResolving(Valid, SchemaOneAutoResolve) with { Id = run.OtherRuleId, ClientConfiguration = SchemaOneSnooze };

        await run.CheckAsync(process, Enabled(both), CancellationToken.None);
        await run.CheckAsync(process, Enabled(both, snoozeOnly), CancellationToken.None);
        await run.CheckAsync(process, Enabled(both, snoozeOnly), CancellationToken.None);

        run.VerifySentPartly(Times.Once());
        (await run.StandingAsync()).Should().HaveCount(2);
        (await run.ExcursionsAsync()).Should().ContainSingle(e => e.AlertRuleId == run.RuleId)
            .Which.UnevaluableConditionVersion.Should().Be(UnevaluableRuleNotice.PartsVersionOf(snoozeOnly, [SnoozeIssue]));
        run.Resolution.Verify(h => h.HandleClosedAsync(It.IsAny<ExcursionTransition>(), run.Tenant, It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task The_partly_notice_of_an_urgent_rule_that_pierces_do_not_disturb_is_sent_as_info()
    {
        var run = await SeedAsync();
        run.AutoResolveCannotBeEvaluated(SchemaOneAutoResolve);
        var urgent = run.AutoResolving(Valid, SchemaOneAutoResolve) with
        {
            Severity = AlertRuleSeverity.Critical,
            AllowThroughDnd = true,
        };

        await run.CheckAsync(run.Process(), Enabled(urgent), CancellationToken.None);

        run.Delivery.Verify(d => d.DispatchAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
            It.Is<AlertPayload>(p => p.Kind == AlertPayloadKind.PartlyUnevaluable && p.Severity == AlertRuleSeverity.Info),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Do_not_disturb_silences_the_partly_notice_of_an_urgent_rule_that_pierces_it()
    {
        var run = await SeedAsync();
        run.AutoResolveCannotBeEvaluated(SchemaOneAutoResolve);
        run.Dnd = new HashSet<DndScope> { DndScope.All };
        var urgent = run.AutoResolving(Valid, SchemaOneAutoResolve) with
        {
            Severity = AlertRuleSeverity.Critical,
            AllowThroughDnd = true,
        };

        await run.CheckAsync(run.Process(), Enabled(urgent), CancellationToken.None);

        run.Delivery.VerifyNoOtherCalls();
        (await run.InstancesAsync()).Should().ContainSingle().Which.SuppressionReason.Should().Be("dnd:all");
    }

    [Fact]
    public async Task A_rule_whose_smart_snooze_cannot_be_evaluated_is_told_once_whatever_else_its_configuration_holds()
    {
        var run = await SeedAsync();
        run.SnoozeCannotBeEvaluated(SchemaOneSnooze);
        run.SnoozeCannotBeEvaluated(SchemaOneSnoozeSilenced);
        var process = run.Process();

        await run.CheckAsync(process, Enabled(run.Rule(Valid) with { ClientConfiguration = SchemaOneSnooze }), CancellationToken.None);
        await run.CheckAsync(process, Enabled(run.Rule(Valid) with { ClientConfiguration = SchemaOneSnoozeSilenced }), CancellationToken.None);

        run.VerifySentPartly(Times.Once(), "only the snooze conditions are its version");
        (await run.StandingAsync()).Should().ContainSingle();
    }

    private static readonly DateTime Ended = Now.AddDays(-1);

    private static AlertRuleChannelSnapshot Webhook(Guid ruleId, int fromLevel, DateTime? stopsAt = null) =>
        new(Guid.CreateVersion7(), ruleId, ChannelType.Webhook, "https://example.test/hook", null, 0,
            StopsAt: stopsAt, FromLevel: fromLevel);

    private static void VerifySentNoLevelZeroChannel(Run run, Times times, string because = "") =>
        run.Delivery.Verify(d => d.DispatchAsync(
                It.IsAny<Guid>(),
                It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
                It.Is<AlertPayload>(p => p.Kind == AlertPayloadKind.NoLevelZeroChannel && p.GlucoseValue == null
                                         && p.RuleName == "Urgent Low"),
                It.IsAny<CancellationToken>()),
            times, because);

    [Fact]
    public async Task A_rule_whose_only_level_0_channel_stopped_is_told_once_through_its_channels_at_info()
    {
        var run = await SeedAsync();
        run.ChannelsOf = id => [Webhook(id, 0, stopsAt: Ended), Webhook(id, 1)];
        var urgent = run.Rule(Valid, AlertRuleSeverity.Critical) with { AllowThroughDnd = true };
        var process = run.Process();

        await run.CheckAsync(process, Enabled(urgent), CancellationToken.None);
        await run.CheckAsync(process, Enabled(urgent), CancellationToken.None);
        await run.CheckAsync(run.Process(), Enabled(urgent), CancellationToken.None);

        run.Delivery.Verify(d => d.DispatchAsync(It.IsAny<Guid>(),
            It.Is<IReadOnlyList<AlertRuleChannelSnapshot>>(c => c.Count == 2),
            It.Is<AlertPayload>(p => p.Kind == AlertPayloadKind.NoLevelZeroChannel && p.Severity == AlertRuleSeverity.Info),
            It.IsAny<CancellationToken>()), Times.Once);
        run.Delivery.Verify(d => d.DispatchAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
            It.Is<AlertPayload>(p => p.Kind != AlertPayloadKind.NoLevelZeroChannel), It.IsAny<CancellationToken>()), Times.Never);
        var notice = (await run.ExcursionsAsync()).Should().ContainSingle().Subject;
        notice.UnevaluableConditionVersion.Should().Be(UnevaluableRuleNotice.NoLevelZeroChannelVersion);
        var instance = (await run.InstancesAsync()).Should().ContainSingle().Subject;
        run.Log.Messages.Should().Contain(
            $"Notice {instance.Id} sent that no level 0 channel sends for alert rule {run.RuleId}");
    }

    [Fact]
    public async Task Each_rule_with_no_level_0_channel_that_sends_is_told_although_another_rule_was()
    {
        var run = await SeedAsync();
        run.ChannelsOf = id => [Webhook(id, 0, stopsAt: Ended), Webhook(id, 1)];
        var process = run.Process();
        await run.CheckAsync(process, Enabled(run.Rule(Valid)), CancellationToken.None);

        await run.CheckAsync(process, Enabled(run.Rule(Valid), run.Rule(Valid, id: run.OtherRuleId)), CancellationToken.None);

        VerifySentNoLevelZeroChannel(run, Times.Exactly(2));
        (await run.ExcursionsAsync()).Select(e => e.AlertRuleId).Should().BeEquivalentTo([run.RuleId, run.OtherRuleId]);
    }

    [Fact]
    public async Task Do_not_disturb_silences_the_notice_that_no_level_0_channel_sends_whatever_the_rule_pierces()
    {
        var run = await SeedAsync();
        run.ChannelsOf = id => [Webhook(id, 0, stopsAt: Ended), Webhook(id, 1)];
        run.Dnd = new HashSet<DndScope> { DndScope.All };
        var urgent = run.Rule(Valid, AlertRuleSeverity.Critical) with { AllowThroughDnd = true };

        await run.CheckAsync(run.Process(), Enabled(urgent), CancellationToken.None);

        run.Delivery.VerifyNoOtherCalls();
        (await run.InstancesAsync()).Should().ContainSingle().Which.SuppressionReason.Should().Be("dnd:all");
    }

    [Fact]
    public async Task The_notice_that_no_level_0_channel_sends_resolves_once_one_does_and_is_raised_again_after_a_new_loss()
    {
        var run = await SeedAsync();
        var stopsAt = (DateTime?)Ended;
        run.ChannelsOf = id => [Webhook(id, 0, stopsAt: stopsAt), Webhook(id, 1)];
        var process = run.Process();

        await run.CheckAsync(process, Enabled(run.Rule(Valid)), CancellationToken.None);
        var first = (await run.StandingAsync()).Should().ContainSingle().Subject;

        stopsAt = null;
        await run.CheckAsync(process, Enabled(run.Rule(Valid)), CancellationToken.None);

        run.VerifyResolved(first, ExcursionCloseReason.Manual);
        (await run.StandingAsync()).Should().BeEmpty();

        stopsAt = Ended;
        await run.CheckAsync(process, Enabled(run.Rule(Valid)), CancellationToken.None);

        (await run.StandingAsync()).Should().ContainSingle().Which.Should().NotBe(first);
        VerifySentNoLevelZeroChannel(run, Times.Exactly(2));
    }

    [Fact]
    public async Task A_rule_with_a_level_0_channel_that_sends_or_with_no_channel_that_sends_is_not_told()
    {
        var run = await SeedAsync();
        run.ChannelsOf = id =>
            id == run.RuleId ? [Webhook(id, 0, stopsAt: Ended), Webhook(id, 0), Webhook(id, 1)]
            : id == run.OtherRuleId ? [Webhook(id, 0, stopsAt: Ended), Webhook(id, 1, stopsAt: Ended)]
            : [];

        await run.CheckAsync(run.Process(),
            Enabled(run.Rule(Valid), run.Rule(Valid, id: run.OtherRuleId), run.Rule(Valid, id: run.FailsDelivery)),
            CancellationToken.None);

        run.Delivery.VerifyNoOtherCalls();
        (await run.StandingAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_action_neither_gets_the_notice_nor_is_passed_over_by_the_opening()
    {
        var run = await SeedAsync();
        AlertRuleChannelSnapshot DeviceAction(Guid ruleId, int fromLevel) =>
            new(Guid.CreateVersion7(), ruleId, ChannelType.DeviceAction, "phone", null, 0, FromLevel: fromLevel);
        run.ChannelsOf = id => id == run.RuleId
            ? [Webhook(id, 0, stopsAt: Ended), DeviceAction(id, 1)]
            : [Webhook(id, 0, stopsAt: Ended), DeviceAction(id, 0), Webhook(id, 1)];

        await run.CheckAsync(run.Process(),
            Enabled(run.Rule(Valid), run.Rule(Valid, id: run.OtherRuleId)), CancellationToken.None);

        run.Delivery.VerifyNoOtherCalls();
        (await run.StandingAsync()).Should().BeEmpty(
            "a notice never goes to a device action, and an opening that reaches one at level 0 does not fall back");
    }

    [Fact]
    public async Task The_notice_that_no_level_0_channel_sends_and_the_notice_that_the_rule_cannot_run_stand_side_by_side()
    {
        var run = await SeedAsync();
        run.ChannelsOf = id => [Webhook(id, 0, stopsAt: Ended), Webhook(id, 1)];
        var process = run.Process();

        await run.CheckAsync(process, Enabled(run.Rule(Broken)), CancellationToken.None);
        await run.CheckAsync(process, Enabled(run.Rule(Broken)), CancellationToken.None);

        (await run.StandingAsync()).Should().HaveCount(2);
        VerifySentNoLevelZeroChannel(run, Times.Once());
        run.Delivery.Verify(d => d.DispatchAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
            It.Is<AlertPayload>(p => p.Kind == AlertPayloadKind.Unevaluable), It.IsAny<CancellationToken>()), Times.Once);
        run.Resolution.Verify(h => h.HandleClosedAsync(It.IsAny<ExcursionTransition>(), It.IsAny<Guid>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Disabling_a_rule_resolves_its_notice_that_no_level_0_channel_sends()
    {
        var run = await SeedAsync();
        run.ChannelsOf = id => [Webhook(id, 0, stopsAt: Ended), Webhook(id, 1)];
        var process = run.Process();
        await run.CheckAsync(process, Enabled(run.Rule(Valid)), CancellationToken.None);
        var notice = (await run.StandingAsync()).Should().ContainSingle().Subject;

        await run.CheckAsync(process, Enabled(), CancellationToken.None);

        run.VerifyResolved(notice, ExcursionCloseReason.RuleDisabled);
        (await run.StandingAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Channels_that_could_not_be_read_leave_the_notice_that_no_level_0_channel_sends_as_it_is()
    {
        var run = await SeedAsync();
        var member = Guid.CreateVersion7();
        run.ChannelsOf = id =>
        [
            new AlertRuleChannelSnapshot(Guid.CreateVersion7(), id, ChannelType.InApp, member.ToString(), null, 0),
            Webhook(id, 1),
        ];
        var members = new Mock<ITenantMembershipRepository>();
        members.Setup(m => m.ListLivePeopleAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<TenantMemberRecord>());
        run.Members = members.Object;
        var process = run.Process();
        await run.CheckAsync(process, Enabled(run.Rule(Valid)), CancellationToken.None);
        var notice = (await run.StandingAsync()).Should().ContainSingle().Subject;

        await process.CheckAsync(Enabled(run.Rule(Valid)), null, CancellationToken.None);

        (await run.StandingAsync()).Should().Equal(notice);
        run.Resolution.Verify(h => h.HandleClosedAsync(It.IsAny<ExcursionTransition>(), It.IsAny<Guid>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_level_0_notice_of_a_rule_that_became_unreadable_is_resolved()
    {
        var run = await SeedAsync();
        run.ChannelsOf = id => [Webhook(id, 0, stopsAt: Ended), Webhook(id, 1)];
        var process = run.Process();
        await run.CheckAsync(process, Enabled(run.Rule(Valid)), CancellationToken.None);
        var notice = (await run.StandingAsync()).Should().ContainSingle().Subject;
        var unreadable = new UnreadableAlertRule(
            run.RuleId, "Urgent Low", "legacy_type", Valid, "warning", AlertRuleSeverity.Warning,
            "undirected", RuleScopeClass.Undirected, false);

        await run.CheckAsync(process, new EnabledAlertRules([], [unreadable]), CancellationToken.None);

        run.VerifyResolved(notice, ExcursionCloseReason.Manual);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retiring_the_rule_by_disabling_or_deleting_it_resolves_it(bool delete)
    {
        var run = await SeedAsync();
        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);
        var notice = (await run.StandingAsync()).Single();
        var tracker = new Mock<IExcursionTracker>();
        tracker.SetReturnsDefault(Task.FromResult(new ExcursionTransition(ExcursionTransitionType.None)));

        var retirement = new AlertRuleRetirement(tracker.Object, run.Resolution.Object, run.Process(), Mock.Of<IAlertSupersessionCheck>());
        if (delete)
            await run.CloseForDeleteAsync(retirement);
        else
            await retirement.CloseDisabledAsync([run.RuleId], run.Tenant, CancellationToken.None);

        run.VerifyResolved(notice, ExcursionCloseReason.RuleDisabled);
        (await run.StandingAsync()).Should().BeEmpty();
        (await run.ExcursionsAsync()).Should().ContainSingle().Which.EndedAt.Should().Be(Now);
    }

    [Fact]
    public async Task A_rule_disabled_and_enabled_again_while_still_broken_is_told_again()
    {
        var run = await SeedAsync();
        var log = new ConditionVersionLog();
        var tracker = new Mock<IExcursionTracker>();
        tracker.SetReturnsDefault(Task.FromResult(new ExcursionTransition(ExcursionTransitionType.None)));

        await run.CheckAsync(run.Process(log), Enabled(run.Rule(Broken)), CancellationToken.None);
        await new AlertRuleRetirement(tracker.Object, run.Resolution.Object, run.Process(log), Mock.Of<IAlertSupersessionCheck>())
            .CloseDisabledAsync([run.RuleId], run.Tenant, CancellationToken.None);
        await run.CheckAsync(run.Process(log), Enabled(run.Rule(Broken)), CancellationToken.None);

        run.VerifySent(Times.Exactly(2));
        (await run.StandingAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task A_rule_disabled_through_another_instance_and_enabled_again_is_told_again()
    {
        var run = await SeedAsync();
        var thisInstance = run.Process();
        await run.CheckAsync(thisInstance, Enabled(run.Rule(Broken)), CancellationToken.None);
        await run.Process().ResolveAsync(run.RuleId, ExcursionCloseReason.RuleDisabled, CancellationToken.None);

        await run.CheckAsync(thisInstance, Enabled(run.Rule(Broken)), CancellationToken.None);

        run.VerifySent(Times.Exactly(2));
    }

    [Fact]
    public async Task A_notice_whose_dispatch_failed_after_its_row_was_written_is_sent_by_a_later_pass()
    {
        var run = await SeedAsync();
        var calls = 0;
        run.Enricher
            .Setup(e => e.EnrichAsync(It.IsAny<SensorContext>(), It.IsAny<IEnumerable<AlertRuleSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SensorContext c, IEnumerable<AlertRuleSnapshot> _, CancellationToken _) =>
                ++calls == 1 ? throw new TimeoutException("enricher timed out") : c);
        var process = run.Process();

        await run.CheckAsync(process, Enabled(run.Rule(Broken)), CancellationToken.None);
        run.VerifySent(Times.Never());
        (await run.StandingAsync()).Should().ContainSingle();

        await run.CheckAsync(process, Enabled(run.Rule(Broken)), CancellationToken.None);
        await run.CheckAsync(process, Enabled(run.Rule(Broken)), CancellationToken.None);

        run.VerifySent(Times.Once());
        (await run.ExcursionsAsync()).Should().HaveCount(1);
    }

    [Fact]
    public async Task A_notice_whose_dispatch_was_cancelled_is_sent_after_a_restart()
    {
        var run = await SeedAsync();
        var dispatches = 0;
        using var shutdown = new CancellationTokenSource();
        run.Delivery
            .Setup(d => d.DispatchAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
                It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()))
            .Returns((Guid instanceId, IReadOnlyList<AlertRuleChannelSnapshot> _, AlertPayload _, CancellationToken ct) =>
            {
                if (++dispatches > 1)
                    return run.RecordDeliveryAsync(instanceId, ct);
                shutdown.Cancel();
                throw new OperationCanceledException(shutdown.Token);
            });

        var cancelled = () => run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), shutdown.Token);
        await cancelled.Should().ThrowAsync<OperationCanceledException>();

        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);
        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);

        run.VerifySent(Times.Exactly(2));
        (await run.DeliveryCountAsync()).Should().Be(1, "one dispatch completed for the version");
    }

    [Fact]
    public async Task A_rules_notice_waits_for_do_not_disturb_to_end_and_is_then_sent_once()
    {
        var run = await SeedAsync();
        run.Dnd = new HashSet<DndScope> { DndScope.All };
        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);
        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);
        run.VerifySent(Times.Never());

        run.Dnd = new HashSet<DndScope>();
        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);
        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);

        run.VerifySent(Times.Once());
        (await run.InstancesAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task A_notice_whose_problem_ends_during_do_not_disturb_is_never_sent()
    {
        var run = await SeedAsync();
        run.Dnd = new HashSet<DndScope> { DndScope.All };
        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);
        await run.CheckAsync(run.Process(), Enabled(run.Rule(Valid)), CancellationToken.None);

        run.Dnd = new HashSet<DndScope>();
        await run.CheckAsync(run.Process(), Enabled(run.Rule(Valid)), CancellationToken.None);

        run.VerifySent(Times.Never());
        (await run.StandingAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// An earlier version settled a notice that Do Not Disturb silenced, and its row still stands. A send that
    /// stops after its first channel is finished by the next run.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_silenced_notice_that_an_earlier_version_settled_is_sent_once(bool stopsAfterTheFirstChannel)
    {
        var run = await SeedAsync();
        run.Dnd = new HashSet<DndScope> { DndScope.All };
        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);
        await using (var db = run.Context())
            await db.AlertExcursions.ExecuteUpdateAsync(s => s.SetProperty(e => e.OpenedOwedAt, (DateTime?)null));

        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);
        run.VerifySent(Times.Never());
        run.Dnd = new HashSet<DndScope>();
        if (stopsAfterTheFirstChannel)
        {
            run.Delivery
                .Setup(d => d.DispatchAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
                    It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()))
                .Returns(async (Guid instanceId, IReadOnlyList<AlertRuleChannelSnapshot> _, AlertPayload _, CancellationToken ct) =>
                {
                    await run.RecordDeliveryAsync(instanceId, ct);
                    throw new NpgsqlException("The connection was closed");
                });
            await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);
            run.ConfigureMocks();
        }
        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);
        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);

        run.VerifySent(Times.Exactly(stopsAfterTheFirstChannel ? 2 : 1));
    }

    [Fact]
    public async Task Reporting_for_evaluation_logs_once_and_sends_nothing()
    {
        var run = await SeedAsync();
        var logger = new ListLogger<UnevaluableRuleNotice>();
        var log = new ConditionVersionLog();
        var notice = new UnevaluableRuleNotice(
            Mock.Of<IAlertRepository>(MockBehavior.Strict),
            Mock.Of<IAlertRuleRepository>(MockBehavior.Strict),
            SettableTenantAccessor.Resolved(run.Tenant),
            Mock.Of<IAlertDeliveryService>(MockBehavior.Strict),
            Mock.Of<ISensorContextEnricher>(MockBehavior.Strict),
            Mock.Of<IExcursionResolutionHandler>(MockBehavior.Strict),
            log,
            run.Validator.Object,
            Mock.Of<IStateSpanService>(MockBehavior.Strict),
            new FakeTimeProvider(new DateTimeOffset(Now)),
            logger);

        notice.Report([run.Rule(Broken)]);
        notice.Report([run.Rule(Broken)]);

        logger.Warnings.Should().ContainSingle();
        await run.CheckAsync(run.Process(log), Enabled(run.Rule(Broken)), CancellationToken.None);
        run.VerifySent(Times.Once(), because: "the sweep still sends a version that evaluation logged first");
    }

    [Theory]
    [InlineData("auto_resolve")]
    [InlineData("snooze")]
    public async Task A_tree_other_than_the_body_that_cannot_be_evaluated_sends_only_the_notice_that_part_of_the_rule_cannot_run(string scope)
    {
        var run = await SeedAsync();
        run.Validator
            .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), Valid, It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Returns([new RustValidationIssue(scope, scope, "field_missing", "value")]);

        await run.CheckAsync(run.Process(), Enabled(run.Rule(Valid)), CancellationToken.None);

        run.VerifySent(Times.Never(), because: "the rule still fires");
        run.VerifySentPartly(Times.Once());
        (await run.ExcursionsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task Do_not_disturb_silences_a_warning_rules_notice_as_it_would_its_excursion()
    {
        var run = await SeedAsync();
        run.Dnd = new HashSet<DndScope> { DndScope.All };

        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);

        run.Delivery.VerifyNoOtherCalls();
        (await run.InstancesAsync()).Should().ContainSingle().Which.SuppressionReason.Should().Be("dnd:all");
    }

    [Theory]
    [InlineData(AlertRuleSeverity.Critical, false)]
    [InlineData(AlertRuleSeverity.Warning, true)]
    public async Task Do_not_disturb_does_not_silence_the_notice_of_a_rule_it_does_not_silence(
        AlertRuleSeverity severity, bool allowThroughDnd)
    {
        var run = await SeedAsync();
        run.Dnd = new HashSet<DndScope> { DndScope.All };
        var rule = run.Rule(Broken, severity) with { AllowThroughDnd = allowThroughDnd };

        await run.CheckAsync(run.Process(), Enabled(rule), CancellationToken.None);

        run.VerifySent(Times.Once());
        (await run.InstancesAsync()).Should().ContainSingle().Which.SuppressionReason.Should().BeNull();
    }

    [Fact]
    public async Task A_failing_check_or_delivery_for_one_rule_does_not_stop_another()
    {
        var run = await SeedAsync();
        const string throwsOnCheck = """{"schema_version": 2, "threshold": 1}""";
        run.Validator
            .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), throwsOnCheck, It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Throws(new RustAlertEngineException("validator failed"));
        var failsDelivery = run.FailsDelivery;
        run.Delivery
            .Setup(d => d.DispatchAsync(It.IsAny<Guid>(),
                It.Is<IReadOnlyList<AlertRuleChannelSnapshot>>(c => c.Single().AlertRuleId == failsDelivery),
                It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("delivery failed"));

        await run.CheckAsync(run.Process(),
            Enabled(run.Rule(throwsOnCheck), run.Rule(Broken, id: failsDelivery), run.Rule(Broken, id: run.OtherRuleId)),
            CancellationToken.None);

        run.VerifySent(Times.Once(), run.OtherRuleId);
    }

    [Fact]
    public async Task A_defect_sending_a_notice_is_not_swallowed()
    {
        var run = await SeedAsync();
        var defect = new InvalidOperationException("a second operation was started on this context");
        run.Delivery
            .Setup(d => d.DispatchAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
                It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);

        var check = () => run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);

        (await check.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(defect);
    }

    [Fact]
    public async Task A_defect_resolving_a_superseded_notice_is_not_swallowed()
    {
        var run = await SeedAsync();
        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);
        var first = (await run.StandingAsync()).Single();
        var defect = new InvalidOperationException("a second operation was started on this context");
        run.Resolution
            .Setup(h => h.HandleClosedAsync(It.Is<ExcursionTransition>(t => t.ExcursionId == first), run.Tenant, It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);

        var check = () => run.CheckAsync(run.Process(), Enabled(run.Rule(OtherBroken)), CancellationToken.None);

        (await check.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(defect);
    }

    [Fact]
    public async Task A_notice_recorded_as_a_disable_lands_is_resolved_by_the_next_run_and_told_again_on_enable()
    {
        var run = await SeedAsync();
        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);
        var notice = (await run.StandingAsync()).Single();
        await run.SetEnabledAsync(run.RuleId, false);

        await run.CheckAsync(run.Process(), Enabled(), CancellationToken.None);

        run.VerifyResolved(notice, ExcursionCloseReason.RuleDisabled);
        (await run.StandingAsync()).Should().BeEmpty();

        await run.SetEnabledAsync(run.RuleId, true);
        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);
        run.VerifySent(Times.Exactly(2), because: "a rule enabled again while still broken is told again");
    }

    [Fact]
    public async Task A_run_that_read_a_condition_the_rule_no_longer_has_records_nothing()
    {
        var run = await SeedAsync();
        var process = run.Process(repository: run.Counting(storeHoldsWhatTheRunRead: false));

        await run.CheckAsync(process, Enabled(run.Rule(OtherBroken)), CancellationToken.None);

        run.VerifySent(Times.Never(), because: "the store holds Broken; OtherBroken was edited away before the run recorded it");
        (await run.ExcursionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_run_that_read_the_rule_before_it_was_disabled_records_nothing()
    {
        var run = await SeedAsync();
        var readBeforeTheDisable = run.Rule(Broken);
        await run.SetEnabledAsync(run.RuleId, false);

        await run.CheckAsync(run.Process(), Enabled(readBeforeTheDisable), CancellationToken.None);

        run.VerifySent(Times.Never());
        (await run.ExcursionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_notice_whose_retirement_failed_is_resolved_by_the_next_run()
    {
        var run = await SeedAsync();
        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);
        var notice = (await run.StandingAsync()).Single();
        run.Resolution
            .Setup(h => h.HandleClosedAsync(It.IsAny<ExcursionTransition>(), run.Tenant, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("resolution failed"));
        await run.SetEnabledAsync(run.RuleId, false);
        var retire = () => run.Process().ResolveAsync(run.RuleId, ExcursionCloseReason.RuleDisabled, CancellationToken.None);
        await retire.Should().ThrowAsync<TimeoutException>();

        run.ResolutionResolvesInstances();
        await run.CheckAsync(run.Process(), Enabled(), CancellationToken.None);

        (await run.StandingAsync()).Should().BeEmpty();
        run.Resolution.Verify(h => h.HandleClosedAsync(
            It.Is<ExcursionTransition>(t => t.ExcursionId == notice && t.CloseReason == ExcursionCloseReason.RuleDisabled),
            run.Tenant, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task A_superseded_notice_that_cannot_be_resolved_does_not_hold_back_the_new_one()
    {
        var run = await SeedAsync();
        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);
        var first = (await run.StandingAsync()).Single();
        run.Resolution
            .Setup(h => h.HandleClosedAsync(It.Is<ExcursionTransition>(t => t.ExcursionId == first), run.Tenant, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("resolution failed"));

        await run.CheckAsync(run.Process(), Enabled(run.Rule(OtherBroken)), CancellationToken.None);

        run.VerifySent(Times.Exactly(2));
    }

    [Fact]
    public async Task A_dispatched_notice_is_not_recorded_again_by_later_runs()
    {
        var run = await SeedAsync();
        var repository = run.Counting();
        var process = run.Process(repository: repository);

        await run.CheckAsync(process, Enabled(run.Rule(Broken)), CancellationToken.None);
        await run.CheckAsync(process, Enabled(run.Rule(Broken)), CancellationToken.None);
        await run.CheckAsync(process, Enabled(run.Rule(Broken)), CancellationToken.None);

        repository.Records.Should().Be(1, "a run that finds the notice dispatched opens no write transaction");
        run.VerifySent(Times.Once());
    }

    [Fact]
    public async Task A_notice_of_a_rule_that_can_be_evaluated_again_is_resolved_by_a_later_run_when_the_first_try_fails()
    {
        var run = await SeedAsync();
        await run.CheckAsync(run.Process(), Enabled(run.Rule(Broken)), CancellationToken.None);
        var notice = (await run.StandingAsync()).Single();
        var failing = true;
        run.Resolution
            .Setup(h => h.HandleClosedAsync(It.IsAny<ExcursionTransition>(), run.Tenant, It.IsAny<CancellationToken>()))
            .Returns((ExcursionTransition t, Guid _, CancellationToken ct) =>
                failing ? throw new TimeoutException("resolution failed") : run.ResolveInstancesAsync(t, ct));
        var log = new ConditionVersionLog();

        await run.CheckAsync(run.Process(log), Enabled(run.Rule(Valid)), CancellationToken.None);
        failing = false;
        await run.CheckAsync(run.Process(log), Enabled(run.Rule(Valid)), CancellationToken.None);

        (await run.StandingAsync()).Should().BeEmpty();
        notice.Should().NotBeEmpty();
    }

    private const string ForecastBody = """{"schema_version": 2, "operator": "<", "value": 70, "within_minutes": 30}""";

    private const string ForecastAndHigh =
        """{"schema_version": 2, "operator": "and", "conditions": [{"type": "predicted", "predicted": {"operator": "<", "value": 70, "within_minutes": 30}}, {"type": "threshold", "threshold": {"operator": "<", "value": 120}}]}""";

    private const string ForecastOrLow =
        """{"schema_version": 2, "operator": "or", "conditions": [{"type": "predicted", "predicted": {"operator": "<", "value": 70, "within_minutes": 30}}, {"type": "threshold", "threshold": {"operator": "<", "value": 54}}]}""";

    private const string NotForecastOrHigh =
        """{"schema_version": 2, "child": {"type": "composite", "composite": {"operator": "or", "conditions": [{"type": "predicted", "predicted": {"operator": "<", "value": 70, "within_minutes": 30}}, {"type": "threshold", "threshold": {"operator": "<", "value": 120}}]}}}""";

    private const string NotForecastAndHigh =
        """{"schema_version": 2, "child": {"type": "composite", "composite": {"operator": "and", "conditions": [{"type": "predicted", "predicted": {"operator": "<", "value": 70, "within_minutes": 30}}, {"type": "threshold", "threshold": {"operator": "<", "value": 120}}]}}}""";

    private const string OrOfTheForecastAlone =
        """{"schema_version": 2, "operator": "or", "conditions": [{"type": "predicted", "predicted": {"operator": "<", "value": 70, "within_minutes": 30}}]}""";

    private const string NotSustainedForecastAndHigh =
        """{"schema_version": 2, "child": {"type": "sustained", "sustained": {"minutes": 10, "child": {"type": "composite", "composite": {"operator": "and", "conditions": [{"type": "predicted", "predicted": {"operator": "<", "value": 70, "within_minutes": 30}}, {"type": "threshold", "threshold": {"operator": "<", "value": 120}}]}}}}}""";

    private const string EmptyComposite = """{"schema_version": 2, "operator": "and", "conditions": []}""";

    private const string ForecastSnooze =
        """{"snooze": {"smartSnooze": true, "conditions": [{"schema_version": 2, "type": "predicted", "predicted": {"operator": ">", "value": 90, "within_minutes": 30}}]}}""";

    private const string ForecastAutoResolve =
        """{"schema_version": 2, "type": "predicted", "predicted": {"operator": ">", "value": 90, "within_minutes": 30}}""";

    [NativeFact]
    public async Task A_rule_that_reads_a_rule_that_is_gone_is_told_once_until_it_is_edited()
    {
        var run = await SeedAsync();
        AlertRuleSnapshot Reads(Guid target) => run.Rule(
            $$"""{"schema_version":2,"alert_id":"{{target}}","state":"firing"}""") with
        { ConditionType = AlertConditionType.AlertState };
        var chained = Reads(Guid.CreateVersion7());

        await run.CheckAsync(run.Process(), Enabled(chained), CancellationToken.None);
        await run.CheckAsync(run.Process(), Enabled(chained), CancellationToken.None);

        run.VerifySent(Times.Once());
        var standing = (await run.StandingAsync()).Should().ContainSingle().Subject;

        await run.CheckAsync(run.Process(), Enabled(Reads(run.OtherRuleId)), CancellationToken.None);

        run.VerifySent(Times.Once(), because: "the rule it reads now exists");
        run.VerifyResolved(standing, ExcursionCloseReason.Manual);
    }

    [NativeFact]
    public async Task A_rule_that_reads_one_that_is_turned_off_or_unreadable_or_itself_is_not_told()
    {
        var run = await SeedAsync();
        await run.SetEnabledAsync(run.OtherRuleId, false);
        AlertRuleSnapshot Reads(Guid target) => run.Rule(
            $$"""{"schema_version":2,"alert_id":"{{target}}","state":"firing"}""") with
        { ConditionType = AlertConditionType.AlertState };

        foreach (var target in new[] { run.OtherRuleId, run.RuleId })
            await run.CheckAsync(run.Process(), Enabled(Reads(target)), CancellationToken.None);
        var unreadable = new UnreadableAlertRule(
            run.OtherRuleId, "Legacy", "legacy_type", Valid, "warning", AlertRuleSeverity.Warning,
            "undirected", RuleScopeClass.Undirected, false);
        await run.SetEnabledAsync(run.OtherRuleId, true);
        await using (var db = run.Context())
            await db.Database.ExecuteSqlAsync($"UPDATE alert_rules SET condition_type = 'legacy_type' WHERE id = {run.OtherRuleId}");
        await run.CheckAsync(run.Process(), new EnabledAlertRules([Reads(run.OtherRuleId)], [unreadable]), CancellationToken.None);

        run.VerifySent(Times.Never());
        (await run.StandingAsync()).Should().BeEmpty();
    }

    [NativeFact]
    public async Task A_rule_of_forecast_conditions_alone_is_told_once_at_its_severity_which_setting_the_forecast_lacks()
    {
        var run = await SeedAsync();
        run.ForecastLacks(MissingTherapySetting.Sensitivity);
        var process = run.Process();

        await run.CheckAsync(process, Enabled(run.Forecasting()), CancellationToken.None);
        await run.CheckAsync(process, Enabled(run.Forecasting()), CancellationToken.None);
        await run.CheckAsync(run.Process(), Enabled(run.Forecasting()), CancellationToken.None);

        run.VerifySentForecastOff(Times.Once(), MissingTherapySetting.Sensitivity);
        run.Delivery.Verify(d => d.DispatchAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
            It.Is<AlertPayload>(p => p.Kind != AlertPayloadKind.ForecastOff), It.IsAny<CancellationToken>()), Times.Never);
        (await run.ExcursionsAsync()).Should().ContainSingle()
            .Which.UnevaluableConditionVersion.Should().Be("forecast:sensitivity");
    }

    [NativeFact]
    public async Task A_rule_whose_and_needs_the_forecast_cannot_fire_so_is_told_at_its_severity()
    {
        var run = await SeedAsync();
        run.ForecastLacks(MissingTherapySetting.Sensitivity);

        await run.CheckAsync(
            run.Process(), Enabled(run.Forecasting(ForecastAndHigh, AlertConditionType.Composite)), CancellationToken.None);

        run.VerifySentForecastOff(Times.Once(), MissingTherapySetting.Sensitivity, AlertRuleSeverity.Critical);
    }

    [NativeFact]
    public async Task A_rule_that_is_not_an_or_with_the_forecast_cannot_fire_so_is_told_at_its_severity()
    {
        var run = await SeedAsync();
        run.ForecastLacks(MissingTherapySetting.Sensitivity);

        await run.CheckAsync(
            run.Process(), Enabled(run.Forecasting(NotForecastOrHigh, AlertConditionType.Not)), CancellationToken.None);

        run.VerifySentForecastOff(Times.Once(), MissingTherapySetting.Sensitivity, AlertRuleSeverity.Critical);
    }

    [NativeFact]
    public async Task A_rule_whose_or_holds_the_forecast_alone_cannot_fire_so_is_told_at_its_severity()
    {
        var run = await SeedAsync();
        run.ForecastLacks(MissingTherapySetting.Sensitivity);

        await run.CheckAsync(
            run.Process(), Enabled(run.Forecasting(OrOfTheForecastAlone, AlertConditionType.Composite)), CancellationToken.None);

        run.VerifySentForecastOff(Times.Once(), MissingTherapySetting.Sensitivity, AlertRuleSeverity.Critical);
    }

    [NativeTheory]
    [InlineData(NotForecastAndHigh)]
    [InlineData(NotSustainedForecastAndHigh)]
    public async Task A_rule_that_is_not_an_and_with_the_forecast_can_still_fire_so_is_told_at_info(string body)
    {
        var run = await SeedAsync();
        run.ForecastLacks(MissingTherapySetting.Sensitivity);

        await run.CheckAsync(
            run.Process(), Enabled(run.Forecasting(body, AlertConditionType.Not)), CancellationToken.None);

        run.VerifySentForecastOff(Times.Once(), MissingTherapySetting.Sensitivity, AlertRuleSeverity.Info);
    }

    [NativeFact]
    public async Task A_forecast_rule_is_told_and_the_rule_without_the_forecast_beside_it_is_not()
    {
        var run = await SeedAsync();
        run.ForecastLacks(MissingTherapySetting.Sensitivity);

        await run.CheckAsync(
            run.Process(), Enabled(run.Rule(Valid, id: run.OtherRuleId), run.Forecasting()), CancellationToken.None);

        run.VerifySentForecastOff(Times.Once(), MissingTherapySetting.Sensitivity);
        (await run.ExcursionsAsync()).Should().ContainSingle().Which.AlertRuleId.Should().Be(run.RuleId);
    }

    [NativeFact]
    public async Task A_notice_standing_when_the_forecast_service_goes_is_resolved()
    {
        var run = await SeedAsync();
        run.ForecastLacks(MissingTherapySetting.Sensitivity);
        await run.CheckAsync(run.Process(), Enabled(run.Forecasting()), CancellationToken.None);
        var notice = (await run.StandingAsync()).Single();

        await run.CheckAsync(run.Process(forecastRegistered: false), Enabled(run.Forecasting()), CancellationToken.None);

        run.VerifyResolved(notice, ExcursionCloseReason.Manual);
        (await run.StandingAsync()).Should().BeEmpty();
    }

    [NativeFact]
    public async Task A_rule_that_reads_the_forecast_in_some_conditions_is_told_at_info_and_never_through_do_not_disturb()
    {
        var run = await SeedAsync();
        run.ForecastLacks(MissingTherapySetting.InsulinActionTime);

        await run.CheckAsync(run.Process(), Enabled(run.Forecasting(ForecastOrLow, AlertConditionType.Composite)), CancellationToken.None);

        run.VerifySentForecastOff(Times.Once(), MissingTherapySetting.InsulinActionTime, AlertRuleSeverity.Info);
    }

    [NativeFact]
    public async Task A_rule_that_reads_the_forecast_only_to_close_its_alert_is_told_at_info()
    {
        var run = await SeedAsync();
        run.ForecastLacks(MissingTherapySetting.Sensitivity);
        var rule = run.Rule(Valid, AlertRuleSeverity.Critical) with { AutoResolveEnabled = true, AutoResolveParams = ForecastAutoResolve };

        await run.CheckAsync(run.Process(), Enabled(rule), CancellationToken.None);

        run.VerifySentForecastOff(Times.Once(), MissingTherapySetting.Sensitivity, AlertRuleSeverity.Info);
    }

    [NativeFact]
    public async Task A_rule_that_reads_the_forecast_only_in_its_smart_snooze_is_told_at_info()
    {
        var run = await SeedAsync();
        run.ForecastLacks(MissingTherapySetting.Sensitivity);
        var rule = run.Rule(Valid, AlertRuleSeverity.Critical) with { ClientConfiguration = ForecastSnooze };

        await run.CheckAsync(run.Process(), Enabled(rule), CancellationToken.None);

        run.VerifySentForecastOff(Times.Once(), MissingTherapySetting.Sensitivity, AlertRuleSeverity.Info);
    }

    [NativeFact]
    public async Task Do_not_disturb_silences_the_forecast_notice_of_a_rule_that_still_fires_on_its_other_conditions()
    {
        var run = await SeedAsync();
        run.ForecastLacks(MissingTherapySetting.Sensitivity);
        run.Dnd = new HashSet<DndScope> { DndScope.All };

        await run.CheckAsync(run.Process(), Enabled(run.Forecasting(ForecastOrLow, AlertConditionType.Composite)), CancellationToken.None);

        run.Delivery.VerifyNoOtherCalls();
        (await run.InstancesAsync()).Should().ContainSingle().Which.SuppressionReason.Should().Be("dnd:all");
    }

    [NativeFact]
    public async Task A_different_missing_setting_resolves_the_notice_and_sends_one_naming_the_new_setting()
    {
        var run = await SeedAsync();
        var process = run.Process();
        run.ForecastLacks(MissingTherapySetting.Sensitivity);
        await run.CheckAsync(process, Enabled(run.Forecasting()), CancellationToken.None);
        var first = (await run.StandingAsync()).Single();

        run.ForecastLacks(MissingTherapySetting.InsulinActionTime);
        await run.CheckAsync(process, Enabled(run.Forecasting()), CancellationToken.None);

        run.VerifyResolved(first, ExcursionCloseReason.Manual);
        run.VerifySentForecastOff(Times.Once(), MissingTherapySetting.Sensitivity);
        run.VerifySentForecastOff(Times.Once(), MissingTherapySetting.InsulinActionTime);
        (await run.StandingAsync()).Should().ContainSingle().Which.Should().NotBe(first);
    }

    [NativeFact]
    public async Task Setting_what_the_forecast_lacks_resolves_the_notice()
    {
        var run = await SeedAsync();
        var process = run.Process();
        run.ForecastLacks(MissingTherapySetting.Sensitivity);
        await run.CheckAsync(process, Enabled(run.Forecasting()), CancellationToken.None);
        var notice = (await run.StandingAsync()).Single();

        run.ForecastLacks(null);
        await run.CheckAsync(process, Enabled(run.Forecasting()), CancellationToken.None);

        run.VerifyResolved(notice, ExcursionCloseReason.Manual);
        (await run.StandingAsync()).Should().BeEmpty();
    }

    [NativeFact]
    public async Task An_edit_that_drops_the_forecast_condition_resolves_the_notice()
    {
        var run = await SeedAsync();
        var process = run.Process();
        run.ForecastLacks(MissingTherapySetting.Sensitivity);
        await run.CheckAsync(process, Enabled(run.Forecasting()), CancellationToken.None);
        var notice = (await run.StandingAsync()).Single();

        await run.CheckAsync(process, Enabled(run.Rule(Valid)), CancellationToken.None);

        run.VerifyResolved(notice, ExcursionCloseReason.Manual);
        (await run.StandingAsync()).Should().BeEmpty();
        run.VerifySentForecastOff(Times.Once(), MissingTherapySetting.Sensitivity);
    }

    [NativeFact]
    public async Task Disabling_the_rule_resolves_the_notice()
    {
        var run = await SeedAsync();
        var process = run.Process();
        run.ForecastLacks(MissingTherapySetting.Sensitivity);
        await run.CheckAsync(process, Enabled(run.Forecasting()), CancellationToken.None);
        var notice = (await run.StandingAsync()).Single();

        await run.CheckAsync(process, Enabled(), CancellationToken.None);

        run.VerifyResolved(notice, ExcursionCloseReason.RuleDisabled);
        (await run.StandingAsync()).Should().BeEmpty();
    }

    [NativeFact]
    public async Task Nothing_is_sent_while_no_setting_the_forecast_needs_is_missing()
    {
        var run = await SeedAsync();
        run.ForecastLacks(null);

        await run.CheckAsync(run.Process(), Enabled(run.Forecasting()), CancellationToken.None);

        run.Delivery.VerifyNoOtherCalls();
        (await run.StandingAsync()).Should().BeEmpty();
    }

    [NativeFact]
    public async Task A_rule_that_does_not_read_the_forecast_is_not_told_and_the_settings_are_not_read()
    {
        var run = await SeedAsync();
        run.ForecastLacks(MissingTherapySetting.Sensitivity);

        await run.CheckAsync(run.Process(), Enabled(run.Rule(Valid)), CancellationToken.None);

        run.Delivery.VerifyNoOtherCalls();
        run.Predictions.Verify(p => p.MissingSettingAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [NativeFact]
    public async Task A_rule_whose_body_has_no_conditions_does_not_read_the_forecast()
    {
        var run = await SeedAsync();
        run.ForecastLacks(MissingTherapySetting.Sensitivity);

        await run.CheckAsync(
            run.Process(), Enabled(run.Rule(EmptyComposite) with { ConditionType = AlertConditionType.Composite }),
            CancellationToken.None);

        run.Predictions.Verify(p => p.MissingSettingAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [NativeFact]
    public async Task A_failure_reading_the_settings_leaves_the_notice_standing_until_the_next_run()
    {
        var run = await SeedAsync();
        var process = run.Process();
        run.ForecastLacks(MissingTherapySetting.Sensitivity);
        await run.CheckAsync(process, Enabled(run.Forecasting()), CancellationToken.None);
        var notice = (await run.StandingAsync()).Single();

        run.Predictions.Setup(p => p.MissingSettingAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Npgsql.NpgsqlException("connection refused"));
        await run.CheckAsync(process, Enabled(run.Forecasting()), CancellationToken.None);

        (await run.StandingAsync()).Should().Equal(notice);
        run.Resolution.Verify(h => h.HandleClosedAsync(It.IsAny<ExcursionTransition>(), run.Tenant, It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private const string Low = """{"type":"threshold","threshold":{"operator":"<","value":70}}""";

    private static string State(string category, bool active, string? state = null) =>
        $$$"""{"type":"state_span_active","state_span_active":{"category":"{{{category}}}","is_active":{{{(active ? "true" : "false")}}}{{{(state is null ? "" : $",\"state\":\"{state}\"")}}}}}""";

    private static string Joined(string op, params string[] conditions) =>
        $$"""{"schema_version":2,"operator":"{{op}}","conditions":[{{string.Join(',', conditions)}}]}""";

    private static readonly string LowAndNoExercise = Joined("and", Low, State("Exercise", active: false));

    [NativeFact]
    public async Task A_rule_that_needs_a_state_past_its_longest_run_is_told_once_at_its_severity()
    {
        var run = await SeedAsync();
        run.Overrun(StateSpanCategory.Exercise);

        await run.CheckAsync(run.Process(), Enabled(run.Reading(LowAndNoExercise)), CancellationToken.None);
        await run.CheckAsync(run.Process(), Enabled(run.Reading(LowAndNoExercise)), CancellationToken.None);

        run.VerifySentOpenState(Times.Once());
        (await run.ExcursionsAsync()).Should().ContainSingle()
            .Which.UnevaluableConditionVersion.Should().Be("open_state:Exercise:silent");
    }

    [NativeFact]
    public async Task A_state_that_is_known_again_resolves_the_notice_and_the_next_overrun_is_told_again()
    {
        var run = await SeedAsync();
        run.Overrun(StateSpanCategory.Exercise);
        await run.CheckAsync(run.Process(), Enabled(run.Reading(LowAndNoExercise)), CancellationToken.None);
        var notice = (await run.StandingAsync()).Should().ContainSingle().Subject;

        run.Overrun(StateSpanCategory.Exercise, overrun: false);
        await run.CheckAsync(run.Process(), Enabled(run.Reading(LowAndNoExercise)), CancellationToken.None);

        run.VerifyResolved(notice, ExcursionCloseReason.Manual);
        (await run.StandingAsync()).Should().BeEmpty();

        run.Overrun(StateSpanCategory.Exercise);
        await run.CheckAsync(run.Process(), Enabled(run.Reading(LowAndNoExercise)), CancellationToken.None);
        run.VerifySentOpenState(Times.Exactly(2));
    }

    [NativeFact]
    public async Task An_active_state_beside_one_past_its_longest_run_sends_nothing()
    {
        var run = await SeedAsync();
        run.Overrun(StateSpanCategory.Exercise);
        run.States
            .Setup(s => s.GetActiveAtAsync(StateSpanCategory.Exercise, null, Now, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StateSpan { Category = StateSpanCategory.Exercise });

        await run.CheckAsync(run.Process(), Enabled(run.Reading(LowAndNoExercise)), CancellationToken.None);

        run.VerifySentOpenState(Times.Never());
    }

    public static TheoryData<string, string> RulesThatStillAlert => new()
    {
        { Joined("or", Low, State("Exercise", active: true)), AlertRuleOnUnknown.Hold },
        { LowAndNoExercise, AlertRuleOnUnknown.Met },
    };

    [NativeTheory]
    [MemberData(nameof(RulesThatStillAlert))]
    public async Task A_rule_that_can_still_alert_is_told_at_info(string body, string onUnknown)
    {
        var run = await SeedAsync();
        run.Overrun(StateSpanCategory.Exercise);

        await run.CheckAsync(
            run.Process(), Enabled(run.Reading(body) with { OnUnknown = onUnknown }), CancellationToken.None);

        run.VerifySentOpenState(Times.Once(), AlertRuleSeverity.Info);
    }

    [NativeFact]
    public async Task A_rule_silent_only_because_both_its_states_are_unknown_is_told_of_each_at_its_severity()
    {
        var run = await SeedAsync();
        run.Overrun(StateSpanCategory.Exercise);
        run.Overrun(StateSpanCategory.PumpConnectivity);
        var body = Joined("or", State("Exercise", active: true), State("PumpConnectivity", active: true));

        await run.CheckAsync(run.Process(), Enabled(run.Reading(body)), CancellationToken.None);

        run.VerifySentOpenState(Times.Exactly(2));
    }

    [NativeFact]
    public async Task The_end_of_one_state_leaves_the_notice_for_the_other_category()
    {
        var run = await SeedAsync();
        run.Overrun(StateSpanCategory.Exercise);
        run.Overrun(StateSpanCategory.PumpConnectivity);
        var rule = run.Reading(Joined("and", Low, State("Exercise", active: false), State("PumpConnectivity", active: false)));
        await run.CheckAsync(run.Process(), Enabled(rule), CancellationToken.None);

        run.Overrun(StateSpanCategory.Exercise, overrun: false);
        await run.CheckAsync(run.Process(), Enabled(rule), CancellationToken.None);

        run.VerifySentOpenState(Times.Exactly(2));
        var standing = (await run.StandingAsync()).Should().ContainSingle().Subject;
        (await run.ExcursionsAsync()).Single(e => e.Id == standing)
            .UnevaluableConditionVersion.Should().Be("open_state:PumpConnectivity:silent");
    }

    [NativeFact]
    public async Task A_rule_that_reads_the_state_only_to_close_its_alert_or_extend_its_snooze_is_told_at_info()
    {
        var exercise = State("Exercise", active: true)[1..];
        var snooze = $$$"""{"snooze":{"smartSnooze":true,"conditions":[{"schema_version":2,{{{exercise}}}]}}""";
        foreach (var part in new Func<AlertRuleSnapshot, AlertRuleSnapshot>[]
                 {
                     r => r with { AutoResolveEnabled = true, AutoResolveParams = $$"""{"schema_version":2,{{exercise}}""" },
                     r => r with { ClientConfiguration = snooze },
                 })
        {
            var run = await SeedAsync();
            run.Overrun(StateSpanCategory.Exercise);

            await run.CheckAsync(
                run.Process(), Enabled(part(run.Rule(Valid, AlertRuleSeverity.Critical))), CancellationToken.None);

            run.VerifySentOpenState(Times.Once(), AlertRuleSeverity.Info);
        }
    }

    [NativeFact]
    public async Task A_smart_snooze_condition_that_is_not_in_use_sends_nothing()
    {
        var run = await SeedAsync();
        run.Overrun(StateSpanCategory.Exercise);
        var snooze = $$$"""{"snooze":{"smartSnooze":false,"conditions":[{"schema_version":2,{{{State("Exercise", active: true)[1..]}}}]}}""";

        await run.CheckAsync(
            run.Process(), Enabled(run.Rule(Valid) with { ClientConfiguration = snooze }), CancellationToken.None);

        run.VerifySentOpenState(Times.Never(), AlertRuleSeverity.Info);
    }

    [NativeFact]
    public async Task Only_the_state_the_rule_names_is_asked_about_and_a_state_with_no_longest_run_never_is()
    {
        var run = await SeedAsync();
        run.Overrun(StateSpanCategory.Exercise);
        run.Overrun(StateSpanCategory.Illness);
        var body = Joined("and", State("Exercise", active: false, "Running"), State("Illness", active: false));

        await run.CheckAsync(run.Process(), Enabled(run.Reading(body)), CancellationToken.None);

        run.VerifySentOpenState(Times.Never());
        run.States.Verify(s => s.IsOverrunAtAsync(
            StateSpanCategory.Exercise, "Running", Now, It.IsAny<CancellationToken>()), Times.Once);
    }

    [NativeFact]
    public async Task An_edit_that_drops_the_state_resolves_the_notice()
    {
        var run = await SeedAsync();
        run.Overrun(StateSpanCategory.Exercise);
        await run.CheckAsync(run.Process(), Enabled(run.Reading(LowAndNoExercise)), CancellationToken.None);
        var notice = (await run.StandingAsync()).Should().ContainSingle().Subject;

        await run.CheckAsync(run.Process(), Enabled(run.Rule(Valid)), CancellationToken.None);

        run.VerifyResolved(notice, ExcursionCloseReason.Manual);
    }

    [NativeFact]
    public async Task States_that_cannot_be_read_leave_the_notice_and_are_asked_about_again()
    {
        var run = await SeedAsync();
        run.Overrun(StateSpanCategory.Exercise);
        await run.CheckAsync(run.Process(), Enabled(run.Reading(LowAndNoExercise)), CancellationToken.None);

        run.States.Setup(s => s.IsOverrunAtAsync(StateSpanCategory.Exercise, null, Now, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException());
        await run.CheckAsync(run.Process(), Enabled(run.Reading(LowAndNoExercise)), CancellationToken.None);

        (await run.StandingAsync()).Should().ContainSingle();
        run.VerifySentOpenState(Times.Once());
    }

    [NativeFact]
    public async Task A_rule_that_becomes_silent_while_told_at_info_is_told_at_its_severity()
    {
        var run = await SeedAsync();
        run.Overrun(StateSpanCategory.Exercise);
        var either = run.Reading(Joined("or", Low, State("Exercise", active: false)));
        await run.CheckAsync(run.Process(), Enabled(either), CancellationToken.None);
        run.VerifySentOpenState(Times.Once(), AlertRuleSeverity.Info);
        var partly = (await run.StandingAsync()).Should().ContainSingle().Subject;

        await run.CheckAsync(run.Process(), Enabled(run.Reading(LowAndNoExercise)), CancellationToken.None);

        run.VerifySentOpenState(Times.Once());
        run.VerifyResolved(partly, ExcursionCloseReason.Manual);
        (await run.StandingAsync()).Should().ContainSingle();
    }

    [NativeFact]
    public async Task A_notice_that_do_not_disturb_silenced_is_sent_once_when_it_ends()
    {
        var run = await SeedAsync();
        run.Overrun(StateSpanCategory.Exercise);
        run.Dnd = new HashSet<DndScope> { DndScope.All };
        var rule = run.Reading(LowAndNoExercise, AlertRuleSeverity.Warning) with { AllowThroughDnd = false };
        void VerifySent(Times times) => run.Delivery.Verify(d => d.DispatchAsync(
            It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
            It.Is<AlertPayload>(p => p.Kind == AlertPayloadKind.OpenState), It.IsAny<CancellationToken>()), times);

        await run.CheckAsync(run.Process(), Enabled(rule), CancellationToken.None);
        await run.CheckAsync(run.Process(), Enabled(rule), CancellationToken.None);
        VerifySent(Times.Never());
        (await run.ExcursionsAsync()).Should().ContainSingle()
            .Which.OpenedOwedAt.Should().NotBeNull("a send that dies after its first channel is then finished by the next run");

        run.Dnd = new HashSet<DndScope>();
        await run.CheckAsync(run.Process(), Enabled(rule), CancellationToken.None);
        await run.CheckAsync(run.Process(), Enabled(rule), CancellationToken.None);

        VerifySent(Times.Once());
        (await run.InstancesAsync()).Should().ContainSingle();
        (await run.ExcursionsAsync()).Should().ContainSingle().Which.OpenedOwedAt.Should().BeNull();
    }

    [NativeFact]
    public async Task A_failed_read_of_one_state_leaves_the_notice_of_the_other()
    {
        var run = await SeedAsync();
        run.Overrun(StateSpanCategory.Exercise);
        run.Overrun(StateSpanCategory.PumpConnectivity);
        var rule = run.Reading(Joined("or", State("Exercise", active: true), State("PumpConnectivity", active: true)));
        await run.CheckAsync(run.Process(), Enabled(rule), CancellationToken.None);

        run.States.Setup(s => s.IsOverrunAtAsync(StateSpanCategory.PumpConnectivity, null, Now, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException());
        await run.CheckAsync(run.Process(), Enabled(rule), CancellationToken.None);

        run.VerifySentOpenState(Times.Exactly(2));
        run.VerifySentOpenState(Times.Never(), AlertRuleSeverity.Info);
        (await run.StandingAsync()).Should().HaveCount(2);
    }

    [NativeFact]
    public async Task A_rule_that_can_no_longer_be_read_keeps_only_the_notice_that_says_so()
    {
        var run = await SeedAsync();
        run.Overrun(StateSpanCategory.Exercise);
        await run.CheckAsync(run.Process(), Enabled(run.Reading(LowAndNoExercise)), CancellationToken.None);
        var notice = (await run.StandingAsync()).Should().ContainSingle().Subject;
        await using (var db = run.Context())
            await db.Database.ExecuteSqlAsync($"UPDATE alert_rules SET condition_type = 'legacy_type' WHERE id = {run.RuleId}");
        var unreadable = new UnreadableAlertRule(
            run.RuleId, "Legacy", "legacy_type", Valid, "warning", AlertRuleSeverity.Warning,
            "undirected", RuleScopeClass.Undirected, false);

        await run.CheckAsync(run.Process(), new EnabledAlertRules([], [unreadable]), CancellationToken.None);

        run.VerifyResolved(notice, ExcursionCloseReason.Manual);
    }
}
