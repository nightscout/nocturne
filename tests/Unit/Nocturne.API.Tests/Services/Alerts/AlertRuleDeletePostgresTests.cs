using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Services.Monitoring;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.Services.BackgroundServices;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// A rule is deleted only once every alert it opened has ended and the clients were told, whatever
/// another process opens while the delete runs (docs/alerts/engine-semantics.md §6.2). On PostgreSQL
/// under the runtime role and Row Level Security, since it rests on the rule's transition lock.
/// </summary>
[Trait("Category", "Integration")]
public class AlertRuleDeletePostgresTests(AlertRuleDeletePostgresTests.Database database)
    : IClassFixture<AlertRuleDeletePostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("alert_rule_delete");

    private sealed class Site(Guid tenant, string connectionString)
    {
        private readonly AlertEngineErrors _errors = new(new TestMeterFactory(), TimeProvider.System);

        public readonly Mock<ISignalRBroadcastService> Broadcasts = new();

        public SuppliedContextFactory Contexts { get; } =
            new(() => TestContexts.Context(connectionString, tenant, npgsql: TestContexts.RetryingBriefly));

        /// <summary>Runs after each close the delete makes, before it takes the rules' locks.</summary>
        public Func<Task> AfterClose { get; set; } = () => Task.CompletedTask;

        public IAlertRepository Alerts => new AlertRepository(Contexts);

        /// <summary>A process of its own: it shares the store, and no lease, with every other.</summary>
        public ExcursionTracker Process() =>
            new(new AlertTrackerRepository(Contexts), new AlertRuleEvaluationGate(), TimeProvider.System,
                NullLogger<ExcursionTracker>.Instance, new RustExcursionDecider(_errors));

        public AlertRuleRetirement Retirement()
        {
            var supersession = new Mock<IAlertSupersessionCheck>();
            supersession.Setup(s => s.CheckAsync(It.IsAny<CancellationToken>())).Returns(() => AfterClose());
            return new AlertRuleRetirement(Process(), Resolution(), Mock.Of<IUnevaluableRuleNotice>(), supersession.Object);
        }

        private ExcursionResolutionHandler Resolution() =>
            new(Alerts, Broadcasts.Object, Mock.Of<IInAppNotificationService>(), Mock.Of<IEngineAlarmRelay>(),
                TimeProvider.System, NullLogger<ExcursionResolutionHandler>.Instance);

        public TrackerAlertRuleSyncService TrackerRules()
        {
            var references = new Mock<IAlertReferenceService>();
            references.SetReturnsDefault(Task.FromResult<IReadOnlyList<Guid>>([]));
            return new TrackerAlertRuleSyncService(
                Contexts, Mock.Of<IRuleScopeClassifier>(), references.Object, Rearms.Unannounced(), Retirement(),
                TimeProvider.System, NullLogger<TrackerAlertRuleSyncService>.Instance, AccountLinkRoutes.Off);
        }

        public async Task<Guid> RuleAsync(string? managedBy = null)
        {
            await using var db = await Contexts.CreateAsync();
            var rule = new AlertRuleEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                Name = "Urgent low",
                ConditionType = AlertConditionType.Threshold,
                ConditionParams = """{"schema_version":2,"operator":"<","value":55}""",
                Severity = AlertRuleSeverity.Critical,
                IsEnabled = true,
                ManagedBy = managedBy,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            };
            db.AlertRules.Add(rule);
            await db.SaveChangesAsync();
            return rule.Id;
        }

        public async Task<ExcursionTransition> EvaluateAsync(Guid rule, bool met = true)
        {
            var snapshot = (await Alerts.GetEnabledRulesAsync(CancellationToken.None)).Single(r => r.Id == rule);
            return await Process().ProcessEvaluationAsync(snapshot, met, null, CancellationToken.None);
        }

        /// <summary>Opens the rule's alert and records its send as done, unless it is still <paramref name="sending"/>.</summary>
        public async Task<ExcursionTransition> OpenAsync(Guid rule, bool sending = false)
        {
            var opened = await EvaluateAsync(rule);
            opened.Type.Should().Be(ExcursionTransitionType.ExcursionOpened);
            if (!sending)
                await SettleOpeningAsync(opened);
            return opened;
        }

        public Task SettleOpeningAsync(ExcursionTransition opened) =>
            Alerts.SettleTransitionAsync(
                opened.ExcursionId!.Value, ExcursionTransitionType.ExcursionOpened, opened.OwedAt!.Value, CancellationToken.None);

        public async Task DeleteAsync(Guid rule, Func<Task>? underTheLock = null)
        {
            await using var unit = await DbUnitOfWork.OpenAsync(Contexts);
            await unit.CommitAsync(async ct =>
            {
                await Retirement().CloseForDeleteAsync(unit, [rule], ct);
                if (underTheLock is not null)
                    await underTheLock();
                await new AlertRuleRepository(unit, TimeProvider.System).DeleteAsync(rule, ct);
                await unit.Context.SaveChangesAsync(ct);
            });
        }

        public async Task<bool> ExistsAsync(Guid rule)
        {
            await using var db = await Contexts.CreateAsync();
            return await db.AlertRules.AnyAsync(r => r.Id == rule);
        }

        public void VerifyEnded(ExcursionTransition opened) =>
            Broadcasts.Verify(
                b => b.BroadcastAlertResolvedAsync(It.Is<AlertResolvedEvent>(e => e.ExcursionId == opened.ExcursionId)),
                Times.AtLeastOnce);
    }

    private async Task<Site> SeedAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"delete-{tenant:N}", "delete-test");
        return new Site(tenant, database.AppConnectionString);
    }

    /// <summary>Opens the rule's alert in another process after the delete's first close.</summary>
    private static Func<ExcursionTransition?> OpensAfterFirstClose(Site site, Guid rule)
    {
        ExcursionTransition? opened = null;
        site.AfterClose = async () => opened ??= await site.OpenAsync(rule);
        return () => opened;
    }

    [Fact]
    public async Task An_alert_open_before_the_delete_ends_with_it()
    {
        var site = await SeedAsync();
        var rule = await site.RuleAsync();
        var opened = await site.OpenAsync(rule);

        await site.DeleteAsync(rule);

        (await site.ExistsAsync(rule)).Should().BeFalse();
        site.VerifyEnded(opened);
    }

    [Fact]
    public async Task An_alert_that_opens_between_the_close_and_the_delete_ends_before_the_rule_goes()
    {
        var site = await SeedAsync();
        var rule = await site.RuleAsync();
        var opened = OpensAfterFirstClose(site, rule);

        await site.DeleteAsync(rule);

        (await site.ExistsAsync(rule)).Should().BeFalse();
        site.VerifyEnded(opened()!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_alert_of_a_managed_rule_that_opens_between_the_close_and_the_delete_ends_first(bool definitionStays)
    {
        var site = await SeedAsync();
        var definition = Guid.NewGuid();
        if (definitionStays)
        {
            await using var db = await site.Contexts.CreateAsync();
            db.TrackerDefinitions.Add(new TrackerDefinitionEntity
            {
                Id = definition,
                TenantId = db.TenantId,
                CreatedBy = "user-1",
                Name = "Sensor",
                Mode = TrackerMode.Duration,
                LifespanHours = 240,
                Category = TrackerCategory.Consumable,
            });
            await db.SaveChangesAsync();
        }
        var rule = await site.RuleAsync(TrackerAlertRuleSyncService.ManagedByTag(definition));
        var opened = OpensAfterFirstClose(site, rule);

        if (definitionStays)
            await site.TrackerRules().SyncDefinitionAsync(definition);
        else
            await site.TrackerRules().DeleteRulesForDefinitionAsync(definition);

        (await site.ExistsAsync(rule)).Should().BeFalse();
        site.VerifyEnded(opened()!);
    }

    [Fact]
    public async Task An_alert_that_another_process_closed_and_did_not_finish_ends_before_the_rule_goes()
    {
        var site = await SeedAsync();
        var rule = await site.RuleAsync();
        ExcursionTransition? opened = null;
        site.AfterClose = async () =>
        {
            if (opened is not null)
                return;
            opened = await site.OpenAsync(rule);
            (await site.Process().ForceCloseAsync(rule, ExcursionCloseReason.Manual, CancellationToken.None))
                .Type.Should().Be(ExcursionTransitionType.ExcursionClosed);
        };

        await site.DeleteAsync(rule);

        site.VerifyEnded(opened!);
    }

    [Fact]
    public async Task An_evaluation_that_waits_for_the_delete_opens_nothing()
    {
        var site = await SeedAsync();
        var rule = await site.RuleAsync();
        Task<ExcursionTransition>? evaluation = null;

        await site.DeleteAsync(rule, async () =>
        {
            evaluation = site.EvaluateAsync(rule);
            await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, evaluation);
        });

        (await evaluation!).Type.Should().Be(ExcursionTransitionType.None);
        (await site.ExistsAsync(rule)).Should().BeFalse();
    }

    [Fact]
    public async Task The_rule_stays_while_the_alert_it_opened_is_being_sent()
    {
        var site = await SeedAsync();
        var rule = await site.RuleAsync();
        var opened = await site.OpenAsync(rule, sending: true);

        var delete = site.DeleteAsync(rule);
        await Eventually.UntilAsync(
            "the delete to close the alert",
            async () =>
            {
                await using var db = await site.Contexts.CreateAsync();
                return await db.AlertExcursions.AnyAsync(
                    e => e.Id == opened.ExcursionId && e.EndedAt != null && e.ClosedOwedAt == null);
            });
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        var existedWhenSent = await site.ExistsAsync(rule);
        delete.IsCompleted.Should().BeFalse();
        await site.SettleOpeningAsync(opened);
        await delete;

        existedWhenSent.Should().BeTrue();
        (await site.ExistsAsync(rule)).Should().BeFalse();
    }

    /// <summary>The process that opened and closed the alert in one evaluation runs the close after the send.</summary>
    [Fact]
    public async Task An_alert_closed_while_it_is_being_sent_ends_only_after_the_send()
    {
        var site = await SeedAsync();
        var rule = await site.RuleAsync();
        var opened = await site.OpenAsync(rule, sending: true);
        await site.Process().ForceCloseAsync(rule, ExcursionCloseReason.AutoResolve, CancellationToken.None);

        var delete = site.DeleteAsync(rule);
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        site.Broadcasts.Verify(b => b.BroadcastAlertResolvedAsync(It.IsAny<AlertResolvedEvent>()), Times.Never);
        await site.SettleOpeningAsync(opened);
        await delete;

        site.VerifyEnded(opened);
        (await site.ExistsAsync(rule)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_open_alert_that_the_tracker_state_does_not_name_ends_with_the_rule(bool hasState)
    {
        var site = await SeedAsync();
        var rule = await site.RuleAsync();
        var opened = await site.OpenAsync(rule);
        await using (var db = await site.Contexts.CreateAsync())
        {
            var state = db.AlertTrackerState.Where(s => s.AlertRuleId == rule);
            if (hasState)
                await state.ExecuteUpdateAsync(u => u
                    .SetProperty(s => s.State, "idle").SetProperty(s => s.ActiveExcursionId, (Guid?)null));
            else
                await state.ExecuteDeleteAsync();
        }

        await site.DeleteAsync(rule);

        site.VerifyEnded(opened);
        (await site.ExistsAsync(rule)).Should().BeFalse();
    }

    [Fact]
    public async Task A_send_that_died_does_not_keep_the_rule()
    {
        var site = await SeedAsync();
        var rule = await site.RuleAsync();
        await site.OpenAsync(rule, sending: true);

        await site.DeleteAsync(rule);

        (await site.ExistsAsync(rule)).Should().BeFalse();
    }

    [Fact]
    public async Task A_rule_whose_alert_opens_after_every_close_is_not_deleted()
    {
        var site = await SeedAsync();
        var rule = await site.RuleAsync();
        var closes = 0;
        site.AfterClose = async () =>
        {
            closes++;
            await site.OpenAsync(rule);
        };

        await site.Invoking(s => s.DeleteAsync(rule)).Should().ThrowAsync<InvalidOperationException>();

        closes.Should().Be(AlertRuleRetirement.MaxCloses);
        (await site.ExistsAsync(rule)).Should().BeTrue();
    }
}
