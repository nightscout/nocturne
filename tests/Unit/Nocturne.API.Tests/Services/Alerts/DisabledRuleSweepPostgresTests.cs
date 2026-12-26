using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.Services.BackgroundServices;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Glucose;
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
/// A writer saves a rule as off and then closes its alert. When that close did not happen,
/// <see cref="AlertSweepJob"/> closes the alert (docs/alerts/engine-semantics.md §6.2), once, and what
/// it silenced can alert again. On PostgreSQL under the runtime role and Row Level Security, since it
/// rests on the rule's transition lock.
/// </summary>
[Trait("Category", "Integration")]
public class DisabledRuleSweepPostgresTests(DisabledRuleSweepPostgresTests.Database database)
    : IClassFixture<DisabledRuleSweepPostgresTests.Database>
{
    private static readonly DateTime Now = new(2026, 11, 22, 3, 0, 0, DateTimeKind.Utc);

    public sealed class Database() : MigratedDatabase("disabled_rule_sweep");

    /// <summary>Runs a hook, or throws, before a transition lock is taken.</summary>
    private sealed class HookedTracker(INocturneDbContextFactory contexts) : AlertTrackerRepository(contexts)
    {
        public Func<Guid, Task>? BeforeTransition;

        public override async Task<AlertTrackerState?> GetTrackerStateAsync(Guid alertRuleId, CancellationToken ct = default)
        {
            var state = await base.GetTrackerStateAsync(alertRuleId, ct);
            if (BeforeTransition is { } hook)
                await hook(alertRuleId);
            return state;
        }
    }

    private sealed class Site(Guid id, Func<NocturneDbContext> context)
    {
        public Guid Id => id;
        public readonly Mock<ISignalRBroadcastService> Broadcasts = new();
        public readonly Mock<IAlertDeliveryService> Deliveries = new();
        public readonly HookedTracker Tracker = new(new SuppliedContextFactory(context));

        public NocturneDbContext Context() => context();

        public async Task<(Guid Rule, Guid Excursion)> OpenAsync(
            string name, AlertRuleSeverity severity, bool enabled = true, DateTime? silencedAt = null, Guid[]? supersedes = null)
        {
            await using var db = Context();
            var rule = new AlertRuleEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = Id,
                Name = name,
                ConditionType = AlertConditionType.Threshold,
                ConditionParams = """{"schema_version":2,"operator":"<","value":55}""",
                Severity = severity,
                ScopeClass = RuleScopeClass.Low,
                IsEnabled = enabled,
                Supersedes = supersedes?.ToList(),
                CreatedAt = Now,
                UpdatedAt = Now,
            };
            var excursion = new AlertExcursionEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = Id,
                AlertRuleId = rule.Id,
                StartedAt = Now.AddMinutes(-20),
                SilencedAt = silencedAt,
            };
            db.AlertRules.Add(rule);
            db.AlertExcursions.Add(excursion);
            db.AlertInstances.Add(new AlertInstanceEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = Id,
                AlertExcursionId = excursion.Id,
                TriggeredAt = Now.AddMinutes(-20),
                Status = "triggered",
            });
            db.AlertTrackerState.Add(new AlertTrackerStateEntity
            {
                AlertRuleId = rule.Id,
                TenantId = Id,
                State = "active",
                ActiveExcursionId = excursion.Id,
                UpdatedAt = Now.AddMinutes(-20),
            });
            await db.SaveChangesAsync();
            return (rule.Id, excursion.Id);
        }

        public async Task SetEnabledAsync(Guid rule, bool enabled)
        {
            await using var db = Context();
            await db.AlertRules.Where(r => r.Id == rule).ExecuteUpdateAsync(s => s.SetProperty(r => r.IsEnabled, enabled));
        }

        public async Task<AlertExcursionEntity> ExcursionAsync(Guid excursion)
        {
            await using var db = Context();
            return await db.AlertExcursions.AsNoTracking().Include(e => e.Instances).SingleAsync(e => e.Id == excursion);
        }

        public IServiceProvider Process()
        {
            var enricher = new Mock<ISensorContextEnricher>();
            enricher
                .Setup(e => e.EnrichAsync(It.IsAny<SensorContext>(), It.IsAny<IEnumerable<AlertRuleSnapshot>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((SensorContext c, IEnumerable<AlertRuleSnapshot> _, CancellationToken _) => c);
            var canonical = new Mock<ICanonicalGlucoseService>();
            canonical
                .Setup(c => c.GetRecentAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            canonical.LooksBackOver(() => []);
            var time = new FakeTimeProvider(Now);
            return new ServiceCollection()
                .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
                .AddSingleton<TimeProvider>(time)
                .AddSingleton<INocturneDbContextFactory>(new SuppliedContextFactory(context))
                .AddSingleton<IAlertRepository>(new AlertRepository(new SuppliedContextFactory(context)))
                .AddSingleton(Broadcasts.Object)
                .AddSingleton(Deliveries.Object)
                .AddSingleton(Mock.Of<IEngineAlarmRelay>())
                .AddSingleton(Mock.Of<IInAppNotificationService>())
                .AddSingleton(Mock.Of<IExcursionOpenedHandler>())
                .AddSingleton(Mock.Of<IAlertOrchestrator>())
                .AddSingleton(Mock.Of<IAlertAcknowledgementService>())
                .AddSingleton(canonical.Object)
                .AddSingleton(enricher.Object)
                .AddScoped<IExcursionResolutionHandler, ExcursionResolutionHandler>()
                .AddSingleton<IExcursionTracker>(new ExcursionTracker(
                    Tracker, new AlertRuleEvaluationGate(), time, NullLogger<ExcursionTracker>.Instance,
                    new RustExcursionDecider(new AlertEngineErrors(new TestMeterFactory(), time))))
                .AddScoped<AlertRenotifier>()
                .AddScoped<IAlertSnoozeService, AlertSnoozeService>()
                .AddScoped<IAlertSupersessionCheck, AlertSupersessionCheck>()
                .AddSweepServices()
                .BuildServiceProvider();
        }

        public Task SweepAsync() =>
            new AlertSweepJob(NullLogger<AlertSweepJob>.Instance).RunAsync(Process(), Id, new DateTimeOffset(Now));

        /// <summary>The close a writer runs after it saved <paramref name="rule"/> as off.</summary>
        public async Task RetireAsync(Guid rule)
        {
            await using var scope = TenantJobScope.Open(
                Process(), new Core.Contracts.Multitenancy.TenantContext(Id, "slug", "Slug", true, IsDemo: false), "test");
            await scope.ServiceProvider.GetRequiredService<AlertRuleRetirement>()
                .CloseDisabledAsync([rule], Id, CancellationToken.None);
        }

        public void VerifyResolved(Guid excursion, Times times) =>
            Broadcasts.Verify(
                b => b.BroadcastAlertResolvedAsync(It.Is<AlertResolvedEvent>(
                    e => e.ExcursionId == excursion && e.Reason == ExcursionCloseReason.RuleDisabled)),
                times);

        public void VerifySent(Guid excursion, Times times) =>
            Deliveries.Verify(
                d => d.RenotifyAsync(
                    It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
                    It.Is<AlertPayload>(p => p.ExcursionId == excursion), It.IsAny<CancellationToken>()),
                times);
    }

    private async Task<Site> SeedAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"disabled-{tenant:N}", "disabled-rule-test");
        return new Site(tenant, () => TestContexts.Context(database.AppConnectionString, tenant));
    }

    [Fact]
    public async Task An_alert_whose_close_failed_after_its_rule_was_turned_off_is_closed_by_the_next_sweep_once()
    {
        var site = await SeedAsync();
        var (rule, excursion) = await site.OpenAsync("Urgent low", AlertRuleSeverity.Critical);
        await site.SetEnabledAsync(rule, false);
        site.Tracker.BeforeTransition = _ => throw new InvalidOperationException("the close failed");
        await site.Invoking(s => s.RetireAsync(rule)).Should().ThrowAsync<InvalidOperationException>();
        (await site.ExcursionAsync(excursion)).EndedAt.Should().BeNull();
        site.Tracker.BeforeTransition = null;

        await site.SweepAsync();
        await site.SweepAsync();

        var closed = await site.ExcursionAsync(excursion);
        closed.EndedAt.Should().Be(Now);
        closed.ClosedOwedAt.Should().BeNull();
        closed.Instances.Single().ResolutionReason.Should().Be(ExcursionCloseReason.RuleDisabled.ToWireString());
        site.VerifyResolved(excursion, Times.Once());
    }

    /// <summary>
    /// "Backup" waits on "Low" and "Fall", and "Low" holds it back. A rule that waits on one that is off is not
    /// evaluated, so no evaluation ends the period.
    /// </summary>
    [NativeTheory]
    [InlineData(null, false)]
    [InlineData("Backup", true)]
    [InlineData("Low", true)]
    [InlineData("Fall", true)]
    public async Task The_sweep_ends_what_holds_a_rule_back_once_the_rule_is_not_evaluated_any_more(string? off, bool ends)
    {
        var site = await SeedAsync();
        var rules = new[] { "Backup", "Low", "Fall" }.ToDictionary(name => name, _ => Guid.CreateVersion7());
        string Unless(string name) =>
            $$$$$"""{"type":"not","not":{"child":{"type":"alert_state","alert_state":{"alert_id":"{{{{{rules[name]}}}}}","state":"firing"}}}}""";
        await using (var db = site.Context())
        {
            db.AlertRules.AddRange(rules.Select(rule => new AlertRuleEntity
            {
                Id = rule.Value,
                TenantId = site.Id,
                Name = rule.Key,
                ConditionType = rule.Key == "Backup" ? AlertConditionType.Composite : AlertConditionType.Threshold,
                ConditionParams = rule.Key == "Backup"
                    ? $$"""{"schema_version":2,"operator":"and","conditions":[{{Unless("Low")}},{{Unless("Fall")}}]}"""
                    : """{"schema_version":2,"operator":"<","value":55}""",
                IsEnabled = rule.Key != off,
                CreatedAt = Now,
                UpdatedAt = Now,
            }));
            db.AlertHoldBacks.Add(new AlertHoldBackEntity
            {
                TenantId = site.Id,
                AlertRuleId = rules["Backup"],
                HeldBackById = rules["Low"],
                HeldBackByName = "Low",
                StartedAt = Now.AddMinutes(-20),
            });
            await db.SaveChangesAsync();
        }

        await site.SweepAsync();

        await using var after = site.Context();
        (await after.AlertHoldBacks.SingleAsync()).EndedAt.Should().Be(ends ? Now : null);
    }

    [Fact]
    public async Task The_alert_that_a_rule_turned_off_kept_silent_is_sent_once_the_sweep_closed_it()
    {
        var site = await SeedAsync();
        var (low, lowExcursion) = await site.OpenAsync("Low", AlertRuleSeverity.Warning, silencedAt: Now.AddMinutes(-10));
        var (_, higher) = await site.OpenAsync("Urgent low", AlertRuleSeverity.Critical, enabled: false, supersedes: [low]);

        await site.SweepAsync();

        (await site.ExcursionAsync(higher)).EndedAt.Should().Be(Now);
        var released = await site.ExcursionAsync(lowExcursion);
        released.EndedAt.Should().BeNull();
        released.SilencedAt.Should().BeNull();
        site.VerifySent(lowExcursion, Times.Once());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rule_turned_on_again_before_its_alert_is_closed_keeps_the_alert(bool sweep)
    {
        var site = await SeedAsync();
        var (rule, excursion) = await site.OpenAsync("Urgent low", AlertRuleSeverity.Critical, enabled: false);
        site.Tracker.BeforeTransition = id => site.SetEnabledAsync(id, true);

        if (sweep)
            await site.SweepAsync();
        else
            await site.RetireAsync(rule);

        (await site.ExcursionAsync(excursion)).EndedAt.Should().BeNull();
        site.VerifyResolved(excursion, Times.Never());
    }

    [Fact]
    public async Task A_rule_that_is_on_keeps_its_alert_and_one_that_cannot_be_closed_does_not_keep_the_next_open()
    {
        var site = await SeedAsync();
        var (_, on) = await site.OpenAsync("Low", AlertRuleSeverity.Warning);
        var first = await site.OpenAsync("High", AlertRuleSeverity.Warning, enabled: false);
        var second = await site.OpenAsync("Urgent low", AlertRuleSeverity.Critical, enabled: false);
        var failing = Guid.Empty;
        site.Tracker.BeforeTransition = id =>
        {
            if (failing == Guid.Empty)
                failing = id;
            return id == failing ? throw new InvalidOperationException("the close failed") : Task.CompletedTask;
        };

        await site.SweepAsync();

        (await site.ExcursionAsync(on)).EndedAt.Should().BeNull();
        var (stuck, closed) = failing == first.Rule ? (first, second) : (second, first);
        (await site.ExcursionAsync(stuck.Excursion)).EndedAt.Should().BeNull();
        (await site.ExcursionAsync(closed.Excursion)).EndedAt.Should().Be(Now);
    }

    [Fact]
    public async Task A_rule_that_is_off_and_cannot_be_read_does_not_keep_its_alert_open()
    {
        var site = await SeedAsync();
        var (rule, excursion) = await site.OpenAsync("Urgent low", AlertRuleSeverity.Critical, enabled: false);
        await using (var db = site.Context())
            await db.Database.ExecuteSqlAsync($"UPDATE alert_rules SET condition_type = 'from_a_newer_build' WHERE id = {rule}");

        await site.SweepAsync();

        (await site.ExcursionAsync(excursion)).EndedAt.Should().Be(Now);
        site.VerifyResolved(excursion, Times.Once());
    }
}
