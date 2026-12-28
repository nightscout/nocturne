using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// The notice that a rule's hold reached the engine's bound (docs/alerts/engine-semantics.md §6.4)
/// is kept to one per hold by its row, on PostgreSQL under the runtime role and Row Level Security:
/// across writers on separate connections at once, as two instances of the API would be, and across
/// a restart, which finds it dispatched.
/// </summary>
[Trait("Category", "Integration")]
public class HeldNoticePostgresTests(HeldNoticePostgresTests.Database database)
    : IClassFixture<HeldNoticePostgresTests.Database>
{
    private static readonly DateTime HeldSince = new(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc);
    private static DateTime Bound => HeldSince + RustAlertEngine.HoldBound();

    public sealed class Database() : MigratedDatabase("held_notice");

    private NocturneDbContext Context(Guid tenant) =>
        TestContexts.Context(database.AppConnectionString, tenant);

    /// <summary>A repository on connections of its own, as one instance of the API has.</summary>
    private AlertRepository Instance(Guid tenant) => new(new SuppliedContextFactory(() => Context(tenant)));

    /// <summary>
    /// A tenant with one enabled rule whose stored tracker state holds since
    /// <see cref="HeldSince"/>, its bound reported when <paramref name="reported"/>.
    /// </summary>
    private async Task<(Guid Tenant, Guid Rule)> SeedAsync(bool reported = true, string heldFacts = "glucose:stale")
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"held-{tenant:N}", "held-test");
        }

        return (tenant, await AddRuleAsync(tenant, reported, heldFacts));
    }

    /// <summary>An enabled rule of <paramref name="tenant"/>, holding as <see cref="SeedAsync"/> says.</summary>
    private async Task<Guid> AddRuleAsync(Guid tenant, bool reported = true, string heldFacts = "glucose:stale")
    {
        var rule = Guid.CreateVersion7();
        await using var seed = Context(tenant);
        seed.AlertRules.Add(new AlertRuleEntity
        {
            Id = rule,
            TenantId = tenant,
            Name = "Urgent Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = """{"schema_version": 2, "operator": "<", "value": 54}""",
            Severity = AlertRuleSeverity.Critical,
            IsEnabled = true,
            CreatedAt = HeldSince,
            UpdatedAt = HeldSince,
        });
        seed.AlertTrackerState.Add(new AlertTrackerStateEntity
        {
            AlertRuleId = rule,
            TenantId = tenant,
            State = "idle",
            UpdatedAt = reported ? Bound : HeldSince,
            HeldSince = HeldSince,
            HeldFacts = heldFacts,
        });
        await seed.SaveChangesAsync();
        return rule;
    }

    private static AlertRuleSnapshot Snapshot(Guid tenant, Guid rule) =>
        new(rule, tenant, "Urgent Low", AlertConditionType.Threshold, """{"schema_version": 2, "operator": "<", "value": 54}""",
            AlertRuleSeverity.Critical, "{}", 0, false, null);

    private sealed record Sent(Mock<IAlertDeliveryService> Delivery, HeldRuleNotice Notice);

    /// <summary>
    /// The notice service of one process, sending through a recorded delivery service and resolving a
    /// notice's instances as the real close does.
    /// </summary>
    private Sent Process(
        Guid tenant, Guid rule, Mock<IAlertDeliveryService>? delivery = null, AlertRepository? repository = null,
        bool doNotDisturb = false)
    {
        delivery ??= new Mock<IAlertDeliveryService>();
        var rules = new Mock<IAlertRuleRepository>();
        rules.Setup(r => r.GetChannelsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) =>
                ids.ToDictionary(id => id, IReadOnlyList<AlertRuleChannelSnapshot> (_) => []));
        var enricher = new Mock<ISensorContextEnricher>();
        enricher.Setup(e => e.EnrichAsync(It.IsAny<SensorContext>(), It.IsAny<IEnumerable<AlertRuleSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensorContext
            {
                LatestValue = null, LatestTimestamp = null, TrendRate = null, LastReadingAt = null,
                ActiveDndScopes = doNotDisturb ? new HashSet<DndScope> { DndScope.All } : new HashSet<DndScope>(),
            });
        var resolution = new Mock<IExcursionResolutionHandler>();
        resolution
            .Setup(h => h.HandleClosedAsync(It.IsAny<ExcursionTransition>(), tenant, It.IsAny<CancellationToken>()))
            .Returns((ExcursionTransition closed, Guid _, CancellationToken ct) =>
                Instance(tenant).ResolveInstancesForExcursionAsync(closed.ExcursionId!.Value, Bound, null, ct));
        var tenantAccessor = SettableTenantAccessor.Resolved(tenant);
        return new Sent(delivery, new HeldRuleNotice(
            repository ?? Instance(tenant), rules.Object, tenantAccessor, delivery.Object, enricher.Object,
            resolution.Object, TimeProvider.System, NullLogger<HeldRuleNotice>.Instance));
    }

    /// <summary>A delivery service whose send leaves the delivery row the real one does.</summary>
    private Mock<IAlertDeliveryService> Delivering(Guid tenant)
    {
        var delivery = new Mock<IAlertDeliveryService>();
        delivery.Setup(d => d.DispatchAsync(
                It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(), It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid instance, IReadOnlyList<AlertRuleChannelSnapshot> _, AlertPayload _, CancellationToken _) =>
            {
                await using var db = Context(tenant);
                db.AlertDeliveries.Add(new AlertDeliveryEntity
                {
                    Id = Guid.CreateVersion7(), TenantId = tenant, AlertInstanceId = instance,
                    ChannelType = ChannelType.Webhook, Destination = "hook", Payload = "{}",
                    Status = "delivered", CreatedAt = Bound,
                });
                await db.SaveChangesAsync();
            });
        return delivery;
    }

    private static void VerifySent(Mock<IAlertDeliveryService> delivery, Times times, string because = "") =>
        delivery.Verify(d => d.DispatchAsync(
            It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
            It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()), times, because);

    [Fact]
    public async Task Instances_recording_one_hold_at_once_record_one_notice()
    {
        var (tenant, rule) = await SeedAsync();

        var recorded = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            Instance(tenant).RecordHeldNoticeAsync(rule, HeldSince, Bound, CancellationToken.None)));

        recorded.Select(r => r!.ExcursionId).Distinct().Should().ContainSingle();
        await using var db = Context(tenant);
        var row = await db.AlertExcursions.SingleAsync(e => e.AlertRuleId == rule);
        row.HeldSince.Should().Be(HeldSince);
        row.UnevaluableConditionVersion.Should().StartWith("held:",
            "an image that predates the hold column excludes the row as a notice");
    }

    [Fact]
    public async Task No_notice_is_recorded_for_a_disabled_rule_or_a_hold_that_is_over()
    {
        var (tenant, rule) = await SeedAsync();
        await using (var db = Context(tenant))
        {
            (await db.AlertRules.SingleAsync(r => r.Id == rule)).IsEnabled = false;
            await db.SaveChangesAsync();
        }
        (await Instance(tenant).RecordHeldNoticeAsync(rule, HeldSince, Bound, CancellationToken.None))
            .Should().BeNull("a disable that committed first wins");

        var (otherTenant, otherRule) = await SeedAsync();
        (await Instance(otherTenant).RecordHeldNoticeAsync(otherRule, HeldSince.AddMinutes(-5), Bound, CancellationToken.None))
            .Should().BeNull("the stored state no longer holds since that instant");
    }

    [Fact]
    public async Task A_held_notice_is_neither_an_alert_nor_a_notice_that_the_rule_cannot_be_evaluated()
    {
        var (tenant, rule) = await SeedAsync();
        var repository = Instance(tenant);

        var notice = (await repository.RecordHeldNoticeAsync(rule, HeldSince, Bound, CancellationToken.None))!;

        (await repository.CountActiveExcursionsAsync(CancellationToken.None)).Should().Be(0);
        (await repository.GetActiveAlertSnapshotsAsync(CancellationToken.None)).Should().BeEmpty();
        (await repository.GetStandingUnevaluableNoticesAsync(null, CancellationToken.None)).Should().BeEmpty();
        (await repository.GetStandingHeldNoticesAsync(rule, CancellationToken.None))
            .Should().Equal(new StandingHeldNotice(notice.ExcursionId, notice.InstanceId, rule, HeldSince, false, Bound));
        var snapshot = (await repository.GetExcursionRuleAsync(notice.ExcursionId, CancellationToken.None))!;
        (snapshot.IsHeldNotice, snapshot.IsUnevaluableNotice).Should().Be((true, false));
    }

    [Fact]
    public async Task A_reported_hold_is_sent_once_across_a_restart_and_resolved_when_the_hold_ends()
    {
        var (tenant, rule) = await SeedAsync();
        var delivery = Delivering(tenant);

        await Process(tenant, rule, delivery).Notice.CheckAsync([Snapshot(tenant, rule)], CancellationToken.None);
        await Process(tenant, rule, delivery).Notice.CheckAsync([Snapshot(tenant, rule)], CancellationToken.None);

        delivery.Verify(d => d.DispatchAsync(
            It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
            It.Is<AlertPayload>(p => p.Kind == AlertPayloadKind.Held
                                     && p.GlucoseValue == null
                                     && p.HeldFacts!.Single() == new HeldFact("glucose", "stale")),
            It.IsAny<CancellationToken>()), Times.Once, "the second process finds the notice dispatched");

        await using (var db = Context(tenant))
        {
            var state = await db.AlertTrackerState.SingleAsync(s => s.AlertRuleId == rule);
            state.HeldSince = null;
            state.HeldFacts = null;
            await db.SaveChangesAsync();
        }
        await Process(tenant, rule).Notice.CheckAsync([Snapshot(tenant, rule)], CancellationToken.None);
        await using var read = Context(tenant);
        (await read.AlertExcursions.SingleAsync(e => e.AlertRuleId == rule)).EndedAt
            .Should().BeBefore(AlertExcursionEntity.NoticeStandingEnd, "a known root ended the hold the notice was for");
    }

    [Fact]
    public async Task Each_held_rule_is_sent_its_own_notice_although_another_rules_was_sent()
    {
        var (tenant, first) = await SeedAsync();
        var second = await AddRuleAsync(tenant);
        var delivery = Delivering(tenant);
        await Process(tenant, first, delivery).Notice.CheckAsync([Snapshot(tenant, first)], CancellationToken.None);
        VerifySent(delivery, Times.Once());

        await Process(tenant, first, delivery).Notice.CheckAsync(
            [Snapshot(tenant, first), Snapshot(tenant, second)], CancellationToken.None);

        VerifySent(delivery, Times.Exactly(2), "the first rule's notice tells nobody of the second rule");
        (await Instance(tenant).GetStandingHeldNoticesAsync(null, CancellationToken.None))
            .Select(n => (n.AlertRuleId, n.Dispatched)).Should().BeEquivalentTo([(first, true), (second, true)]);
    }

    [Fact]
    public async Task A_notice_recorded_by_a_process_that_died_before_its_send_is_sent_by_a_later_run()
    {
        var (tenant, rule) = await SeedAsync();
        var recorded = (await Instance(tenant).RecordHeldNoticeAsync(rule, HeldSince, Bound, CancellationToken.None))!;
        var delivery = Delivering(tenant);

        await Process(tenant, rule, delivery).Notice.CheckAsync([Snapshot(tenant, rule)], CancellationToken.None);
        await Process(tenant, rule, delivery).Notice.CheckAsync([Snapshot(tenant, rule)], CancellationToken.None);

        VerifySent(delivery, Times.Once());
        (await Instance(tenant).GetStandingHeldNoticesAsync(rule, CancellationToken.None))
            .Should().ContainSingle().Which.Should().Match<StandingHeldNotice>(n => n.InstanceId == recorded.InstanceId && n.Dispatched);
    }

    [Theory]
    [InlineData("glucose:stale")]
    [InlineData("state_spans:absent")]
    [InlineData("predictions:absent")]
    public async Task The_notice_of_a_hold_that_closed_an_open_alert_says_so_whatever_named_its_cause(string heldFacts)
    {
        var (tenant, rule) = await SeedAsync(heldFacts: heldFacts);
        await ToldAsync(tenant, rule, UnevaluableRuleNotice.OpenStateVersion(new AlertOpenState(StateSpanCategory.Exercise, true)));
        await ToldTheForecastIsOffAsync(tenant, rule);
        await using (var db = Context(tenant))
        {
            db.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = Guid.CreateVersion7(), TenantId = tenant, AlertRuleId = rule,
                StartedAt = HeldSince.AddMinutes(-5), EndedAt = Bound,
            });
            await db.SaveChangesAsync();
        }

        var sent = Process(tenant, rule);
        await sent.Notice.CheckAsync([Snapshot(tenant, rule)], CancellationToken.None);

        sent.Delivery.Verify(d => d.DispatchAsync(
            It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
            It.Is<AlertPayload>(p => p.Kind == AlertPayloadKind.HeldClosed), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Disabling_a_rule_that_still_holds_ends_its_notice_and_not_another_rules()
    {
        var (tenant, disabled) = await SeedAsync();
        var other = await AddRuleAsync(tenant);
        await Process(tenant, disabled).Notice.CheckAsync(
            [Snapshot(tenant, disabled), Snapshot(tenant, other)], CancellationToken.None);

        await Process(tenant, disabled).Notice.CheckAsync([Snapshot(tenant, other)], CancellationToken.None);

        (await Instance(tenant).GetStandingHeldNoticesAsync(null, CancellationToken.None))
            .Should().ContainSingle().Which.AlertRuleId.Should().Be(other);
    }

    private async Task HoldAgainAsync(Guid tenant, Guid rule, DateTime since)
    {
        await using var db = Context(tenant);
        var state = await db.AlertTrackerState.SingleAsync(s => s.AlertRuleId == rule);
        (state.HeldSince, state.UpdatedAt) = (since, since + RustAlertEngine.HoldBound());
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_new_hold_ends_the_notice_of_the_hold_before_it_and_has_its_own()
    {
        var (tenant, rule) = await SeedAsync();
        await Process(tenant, rule).Notice.CheckAsync([Snapshot(tenant, rule)], CancellationToken.None);
        var again = Bound.AddHours(1);
        await HoldAgainAsync(tenant, rule, again);

        await Process(tenant, rule).Notice.CheckAsync([Snapshot(tenant, rule)], CancellationToken.None);

        (await Instance(tenant).GetStandingHeldNoticesAsync(rule, CancellationToken.None))
            .Should().ContainSingle().Which.HeldSince.Should().Be(again);
    }

    /// <summary>The notice before it stands when the run that should have ended it failed to.</summary>
    [Fact]
    public async Task A_new_hold_is_recorded_its_own_notice_while_the_one_before_it_stands()
    {
        var (tenant, rule) = await SeedAsync();
        var before = (await Instance(tenant).RecordHeldNoticeAsync(rule, HeldSince, Bound, CancellationToken.None))!;
        var again = Bound.AddHours(1);
        await HoldAgainAsync(tenant, rule, again);

        var after = (await Instance(tenant).RecordHeldNoticeAsync(
            rule, again, again + RustAlertEngine.HoldBound(), CancellationToken.None))!;

        after.ExcursionId.Should().NotBe(before.ExcursionId);
    }

    [Fact]
    public async Task A_hold_that_begins_on_a_rule_with_stored_state_stores_the_facts_it_waits_for()
    {
        var (tenant, rule) = await SeedAsync();
        var tracker = new AlertTrackerRepository(new SuppliedContextFactory(() => Context(tenant)));

        await tracker.UpsertTrackerStateAsync(new AlertTrackerState
        {
            AlertRuleId = rule, State = "idle", UpdatedAt = Bound.AddHours(1), HeldSince = Bound.AddHours(1),
            HeldFacts = "predictions:absent",
        });

        (await Instance(tenant).GetHeldRuleStatesAsync(CancellationToken.None))
            .Should().ContainSingle().Which.HeldFacts.Should().Be("predictions:absent");
    }

    [Fact]
    public async Task A_hold_not_yet_reported_and_a_disabled_rule_are_sent_nothing()
    {
        var (tenant, rule) = await SeedAsync(reported: false);
        var notYet = Process(tenant, rule);
        await notYet.Notice.CheckAsync([Snapshot(tenant, rule)], CancellationToken.None);

        var (offTenant, offRule) = await SeedAsync();
        var disabled = Process(offTenant, offRule);
        await disabled.Notice.CheckAsync([], CancellationToken.None);

        foreach (var sent in new[] { notYet, disabled })
            sent.Delivery.VerifyNoOtherCalls();
        await using var db = Context(offTenant);
        (await db.AlertExcursions.CountAsync(e => e.AlertRuleId == offRule)).Should().Be(0);
    }

    [Fact]
    public async Task A_hold_that_reached_its_bound_unreported_is_due_and_one_reported_is_not()
    {
        var (tenant, rule) = await SeedAsync(reported: false);
        var (reportedTenant, reportedRule) = await SeedAsync();

        (await Process(tenant, rule).Notice.DueAsync([Snapshot(tenant, rule)], Bound, CancellationToken.None))
            .Select(r => r.Id).Should().Equal(rule);
        (await Process(tenant, rule).Notice.DueAsync([Snapshot(tenant, rule)], Bound.AddTicks(-10), CancellationToken.None))
            .Should().BeEmpty("the bound is not reached a microsecond early");
        (await Process(reportedTenant, reportedRule).Notice.DueAsync(
                [Snapshot(reportedTenant, reportedRule)], Bound.AddHours(1), CancellationToken.None))
            .Should().BeEmpty();
    }

    /// <summary>A repository whose record of one rule's notice fails with <paramref name="failure"/>.</summary>
    private sealed class FailingFor(Guid failing, Exception failure, Func<NocturneDbContext> create)
        : AlertRepository(new SuppliedContextFactory(create))
    {
        public override Task<NoticeRecorded?> RecordHeldNoticeAsync(
            Guid ruleId, DateTime heldSince, DateTime at, CancellationToken ct) =>
            ruleId == failing
                ? throw failure
                : base.RecordHeldNoticeAsync(ruleId, heldSince, at, ct);
    }

    [Fact]
    public async Task A_notice_that_fails_for_one_rule_does_not_stop_another()
    {
        var (tenant, failing) = await SeedAsync();
        var other = await AddRuleAsync(tenant, heldFacts: "glucose:absent");

        var sent = Process(
            tenant, failing, repository: new FailingFor(failing, new DbUpdateException("the write failed"), () => Context(tenant)));
        await sent.Notice.CheckAsync([Snapshot(tenant, failing), Snapshot(tenant, other)], CancellationToken.None);

        sent.Delivery.Verify(d => d.DispatchAsync(
            It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
            It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()), Times.Once);
        (await Instance(tenant).GetStandingHeldNoticesAsync(other, CancellationToken.None)).Should().ContainSingle();
        (await Instance(tenant).GetStandingHeldNoticesAsync(failing, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_defect_in_a_notice_is_not_swallowed()
    {
        var (tenant, failing) = await SeedAsync();
        var defect = new InvalidOperationException("a second operation was started on this context");

        var sent = Process(tenant, failing, repository: new FailingFor(failing, defect, () => Context(tenant)));
        var check = () => sent.Notice.CheckAsync([Snapshot(tenant, failing)], CancellationToken.None);

        (await check.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(defect);
    }

    [Fact]
    public async Task A_reported_hold_an_older_engine_wrote_over_is_not_sent()
    {
        var (tenant, rule) = await SeedAsync();
        await using (var db = Context(tenant))
        {
            var state = await db.AlertTrackerState.SingleAsync(s => s.AlertRuleId == rule);
            state.State = "active";
            state.UpdatedAt = Bound.AddDays(1);
            await db.SaveChangesAsync();
        }

        var sent = Process(tenant, rule);
        await sent.Notice.CheckAsync([Snapshot(tenant, rule)], CancellationToken.None);

        sent.Delivery.VerifyNoOtherCalls();
        (await Instance(tenant).GetStandingHeldNoticesAsync(rule, CancellationToken.None)).Should().BeEmpty(
            "an active state past the bound is one this engine never leaves while it holds");
    }

    /// <summary>Records a standing notice for <paramref name="version"/> of the rule, sent, or silenced and still owed when <paramref name="muted"/>.</summary>
    private async Task ToldAsync(Guid tenant, Guid rule, string version, bool muted = false)
    {
        var repository = Instance(tenant);
        var notice = await repository.RecordUnevaluableNoticeAsync(
            Snapshot(tenant, rule), version, HeldSince, CancellationToken.None);
        if (muted)
        {
            await repository.MarkInstanceSuppressedAsync(notice!.InstanceId, "dnd:all", CancellationToken.None);
            return;
        }
        await Delivering(tenant).Object.DispatchAsync(notice!.InstanceId, [], null!, CancellationToken.None);
        await repository.SettleTransitionAsync(
            notice.ExcursionId, ExcursionTransitionType.ExcursionOpened, notice.OpenedOwedAt!.Value, CancellationToken.None);
    }

    private Task ToldTheForecastIsOffAsync(Guid tenant, Guid rule) => ToldAsync(tenant, rule, "forecast:sensitivity");

    [Fact]
    public async Task A_hold_only_on_the_forecast_is_not_sent_while_the_rule_is_told_the_forecast_is_off()
    {
        var (tenant, rule) = await SeedAsync(heldFacts: "predictions:absent");
        await ToldTheForecastIsOffAsync(tenant, rule);

        var sent = Process(tenant, rule);
        await sent.Notice.CheckAsync([Snapshot(tenant, rule)], CancellationToken.None);

        sent.Delivery.VerifyNoOtherCalls();
        (await Instance(tenant).GetStandingHeldNoticesAsync(rule, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_hold_only_on_the_forecast_is_sent_while_another_notice_of_the_rule_stands()
    {
        var (tenant, rule) = await SeedAsync(heldFacts: "predictions:absent");
        (await Instance(tenant).RecordUnevaluableNoticeAsync(
            Snapshot(tenant, rule), UnevaluableRuleNotice.NoLevelZeroChannelVersion, HeldSince, CancellationToken.None))
            .Should().NotBeNull();

        await Process(tenant, rule).Notice.CheckAsync([Snapshot(tenant, rule)], CancellationToken.None);

        (await Instance(tenant).GetStandingHeldNoticesAsync(rule, CancellationToken.None)).Should().ContainSingle(
            "only the notice that the forecast is off names the cause of the hold");
    }

    [Theory]
    [InlineData("glucose:stale", true)]
    [InlineData("predictions:absent,glucose:stale", true)]
    [InlineData("predictions:absent", false)]
    public async Task A_hold_is_sent_when_it_waits_for_more_than_the_forecast_or_no_forecast_notice_stands(
        string heldFacts, bool toldTheForecastIsOff)
    {
        var (tenant, rule) = await SeedAsync(heldFacts: heldFacts);
        if (toldTheForecastIsOff)
            await ToldTheForecastIsOffAsync(tenant, rule);

        await Process(tenant, rule).Notice.CheckAsync([Snapshot(tenant, rule)], CancellationToken.None);

        (await Instance(tenant).GetStandingHeldNoticesAsync(rule, CancellationToken.None)).Should().ContainSingle();
    }

    [Theory]
    [InlineData("state_spans:absent", true, false, false)]
    [InlineData("state_spans:absent", false, true, true)]
    [InlineData("state_spans:absent,predictions:absent", true, false, true)]
    [InlineData("state_spans:absent,predictions:absent", true, true, false)]
    [InlineData("state_spans:absent,glucose:stale", true, true, true)]
    public async Task A_hold_is_sent_unless_a_standing_notice_names_the_cause_of_each_fact_it_waits_for(
        string heldFacts, bool toldOfTheOpenState, bool toldTheForecastIsOff, bool sent)
    {
        var (tenant, rule) = await SeedAsync(heldFacts: heldFacts);
        if (toldTheForecastIsOff)
            await ToldTheForecastIsOffAsync(tenant, rule);
        if (toldOfTheOpenState)
            await ToldAsync(tenant, rule, UnevaluableRuleNotice.OpenStateVersion(new AlertOpenState(StateSpanCategory.Exercise, true)));

        await Process(tenant, rule).Notice.CheckAsync([Snapshot(tenant, rule)], CancellationToken.None);

        (await Instance(tenant).GetStandingHeldNoticesAsync(rule, CancellationToken.None)).Should().HaveCount(sent ? 1 : 0);
    }

    [Fact]
    public async Task A_hold_is_sent_while_do_not_disturb_keeps_the_notice_that_names_its_cause()
    {
        var (tenant, rule) = await SeedAsync(heldFacts: "state_spans:absent");
        await ToldAsync(
            tenant, rule, UnevaluableRuleNotice.OpenStateVersion(new AlertOpenState(StateSpanCategory.Exercise, true)), muted: true);

        await Process(tenant, rule).Notice.CheckAsync([Snapshot(tenant, rule)], CancellationToken.None);

        (await Instance(tenant).GetStandingHeldNoticesAsync(rule, CancellationToken.None)).Should().ContainSingle();
    }

    [Theory]
    [InlineData(true, false, AlertPayloadKind.Held)]
    [InlineData(true, true, AlertPayloadKind.HeldClosed)]
    [InlineData(false, false, null)]
    [InlineData(false, true, null)]
    public async Task A_held_notice_waits_for_do_not_disturb_to_end_and_is_sent_only_if_the_hold_goes_on(
        bool goesOn, bool closedAnAlert, AlertPayloadKind? sent)
    {
        var (tenant, rule) = await SeedAsync();
        if (closedAnAlert)
        {
            await using var db = Context(tenant);
            db.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = Guid.CreateVersion7(), TenantId = tenant, AlertRuleId = rule,
                StartedAt = HeldSince.AddMinutes(-5), EndedAt = Bound,
            });
            await db.SaveChangesAsync();
        }
        var delivery = Delivering(tenant);
        AlertRuleSnapshot[] rules = [Snapshot(tenant, rule) with { Severity = AlertRuleSeverity.Warning }];

        await Process(tenant, rule, delivery, doNotDisturb: true).Notice.CheckAsync(rules, CancellationToken.None);
        VerifySent(delivery, Times.Never());
        if (!goesOn)
        {
            await using var db = Context(tenant);
            await db.AlertTrackerState.ExecuteUpdateAsync(s => s
                .SetProperty(t => t.HeldSince, (DateTime?)null).SetProperty(t => t.HeldFacts, (string?)null));
        }
        await Process(tenant, rule, delivery).Notice.CheckAsync(rules, CancellationToken.None);
        await Process(tenant, rule, delivery).Notice.CheckAsync(rules, CancellationToken.None);

        delivery.Invocations.Select(i => (AlertPayloadKind?)((AlertPayload)i.Arguments[2]!).Kind)
            .Should().Equal(sent is null ? [] : new[] { sent });
    }

    /// <summary>The sweep sends the notice of the cause before it looks at the holds.</summary>
    [Fact]
    public async Task A_hold_and_its_cause_that_waited_for_do_not_disturb_send_only_the_cause()
    {
        var (tenant, rule) = await SeedAsync(heldFacts: "predictions:absent");
        var delivery = Delivering(tenant);
        AlertRuleSnapshot[] rules = [Snapshot(tenant, rule) with { Severity = AlertRuleSeverity.Warning }];
        await ToldAsync(tenant, rule, "forecast:sensitivity", muted: true);
        await Process(tenant, rule, delivery, doNotDisturb: true).Notice.CheckAsync(rules, CancellationToken.None);
        (await Instance(tenant).GetStandingHeldNoticesAsync(rule, CancellationToken.None)).Should().ContainSingle();

        await ToldTheForecastIsOffAsync(tenant, rule);
        await Process(tenant, rule, delivery).Notice.CheckAsync(rules, CancellationToken.None);

        VerifySent(delivery, Times.Never());
    }
}
