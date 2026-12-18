using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// A tracker transition whose commit landed but reported failure, on PostgreSQL under the runtime
/// role, with another writer changing the rule's tracker state between the commit and its check.
/// </summary>
[Trait("Category", "Integration")]
public class ExcursionTransitionLostCommitPostgresTests(ExcursionTransitionLostCommitPostgresTests.Database database)
    : IClassFixture<ExcursionTransitionLostCommitPostgresTests.Database>
{
    private static readonly DateTime Now = new(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);

    public sealed class Database() : MigratedDatabase("excursion_transition_lost_commit");

    private NocturneDbContext Context(Guid tenant, params IInterceptor[] interceptors) =>
        TestContexts.Context(
            database.AppConnectionString, tenant, interceptors, o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)));

    private async Task<(Guid Tenant, Guid Rule)> SeedRuleAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"transition-{tenant:N}", "excursion-transition-lost-commit-test");
        }

        var rule = Guid.CreateVersion7();
        await using var db = Context(tenant);
        db.AlertRules.Add(new AlertRuleEntity
        {
            Id = rule,
            TenantId = tenant,
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = """{"schema_version":2,"operator":"<","value":70}""",
            Severity = AlertRuleSeverity.Warning,
            ScopeClass = RuleScopeClass.Low,
            IsEnabled = true,
            CreatedAt = Now.AddHours(-1),
            UpdatedAt = Now.AddHours(-1),
        });
        await db.SaveChangesAsync();
        return (tenant, rule);
    }

    private async Task<(Guid Tenant, Guid Rule, Guid Excursion, AlertTrackerState Prior)> SeedActiveAsync()
    {
        var (tenant, rule) = await SeedRuleAsync();
        var prior = new AlertTrackerState
        {
            AlertRuleId = rule,
            State = TrackerPostState.Active,
            ActiveExcursionId = Guid.CreateVersion7(),
            UpdatedAt = Now.AddMinutes(-5),
        };
        await using var db = Context(tenant);
        db.AlertExcursions.Add(new AlertExcursionEntity
        {
            Id = prior.ActiveExcursionId.Value,
            TenantId = tenant,
            AlertRuleId = rule,
            StartedAt = Now.AddMinutes(-30),
        });
        db.AlertTrackerState.Add(new AlertTrackerStateEntity
        {
            AlertRuleId = rule,
            TenantId = tenant,
            State = prior.State,
            ActiveExcursionId = prior.ActiveExcursionId,
            UpdatedAt = prior.UpdatedAt,
        });
        await db.SaveChangesAsync();
        return (tenant, rule, prior.ActiveExcursionId.Value, prior);
    }

    private AlertTrackerRepository Other(Guid tenant) => new(new SuppliedContextFactory(() => Context(tenant)));

    private Task<(ExcursionTransition Transition, ExcursionTransition? AutoResolve)> ApplyAsync(
        Guid tenant, FirstTransactionFault fault, Guid rule, AlertTrackerState? prior, TrackerDecision decision) =>
        ExcursionTransitionWriter.ApplyAsync(
            new AlertTrackerRepository(new SuppliedContextFactory(() => Context(tenant, fault))),
            NullLogger.Instance,
            rule,
            prior,
            decision,
            decidedAgainst: null,
            Now,
            CancellationToken.None);

    private static TrackerDecision Open() => new(
        ExcursionTransitionType.ExcursionOpened,
        null,
        new TrackerPostState(TrackerPostState.Active, HasExcursion: true, Now, HysteresisStartedAt: null));

    [Fact]
    public async Task An_open_that_committed_is_written_once()
    {
        var (tenant, rule) = await SeedRuleAsync();
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit);

        var (opened, _) = await ApplyAsync(tenant, fault, rule, prior: null, Open());

        fault.Fired.Should().BeTrue();
        opened.Type.Should().Be(ExcursionTransitionType.ExcursionOpened);
        await using var db = Context(tenant);
        var excursion = await db.AlertExcursions.AsNoTracking().SingleAsync();
        excursion.Id.Should().Be(opened.ExcursionId!.Value);
        (await db.AlertTrackerState.AsNoTracking().SingleAsync()).ActiveExcursionId.Should().Be(excursion.Id);
    }

    [Fact]
    public async Task An_open_that_committed_is_reported_though_another_process_wrote_the_state_since()
    {
        var (tenant, rule) = await SeedRuleAsync();
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit, async () =>
        {
            var other = Other(tenant);
            var state = (await other.GetTrackerStateAsync(rule))!;
            state.State = TrackerPostState.Hysteresis;
            state.HysteresisStartedAt = Now.AddSeconds(30);
            state.UpdatedAt = Now.AddSeconds(30);
            await other.UpsertTrackerStateAsync(state);
        });

        var (opened, _) = await ApplyAsync(tenant, fault, rule, prior: null, Open());

        fault.Fired.Should().BeTrue();
        opened.Type.Should().Be(ExcursionTransitionType.ExcursionOpened, "the open committed, so it must be dispatched");
        await using var db = Context(tenant);
        opened.ExcursionId.Should().Be((await db.AlertExcursions.AsNoTracking().SingleAsync()).Id);
    }

    [Fact]
    public async Task A_close_that_committed_is_reported_though_another_process_opened_since()
    {
        var (tenant, rule, excursion, prior) = await SeedActiveAsync();
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit, async () =>
        {
            var other = Other(tenant);
            var theirs = await other.CreateExcursionAsync(rule, Now.AddSeconds(30), null, null);
            await other.UpsertTrackerStateAsync(new AlertTrackerState
            {
                AlertRuleId = rule,
                State = TrackerPostState.Active,
                ActiveExcursionId = theirs.Id,
                UpdatedAt = Now.AddSeconds(30),
            });
        });

        var (closed, _) = await ApplyAsync(tenant, fault, rule, prior, new TrackerDecision(
            ExcursionTransitionType.ExcursionClosed,
            ExcursionCloseReason.Manual,
            new TrackerPostState(TrackerPostState.Idle, HasExcursion: false, Now, HysteresisStartedAt: null)));

        fault.Fired.Should().BeTrue();
        closed.Should().Be(new ExcursionTransition(
            ExcursionTransitionType.ExcursionClosed, excursion, ExcursionCloseReason.Manual, Now));
        await using var db = Context(tenant);
        (await db.AlertExcursions.AsNoTracking().SingleAsync(e => e.Id == excursion)).EndedAt.Should().Be(Now);
    }

    [Fact]
    public async Task A_hysteresis_start_that_committed_is_reported_although_a_resume_landed_before_the_check()
    {
        var (tenant, rule, excursion, prior) = await SeedActiveAsync();
        var resumedAt = Now.AddMinutes(1);
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit, async () =>
        {
            var other = Other(tenant);
            await other.ClearHysteresisAsync(excursion, renotifyFrom: null);
            await other.UpsertTrackerStateAsync(new AlertTrackerState
            {
                AlertRuleId = rule,
                State = TrackerPostState.Active,
                ActiveExcursionId = excursion,
                UpdatedAt = resumedAt,
            });
        });

        var (transition, _) = await ApplyAsync(tenant, fault, rule, prior, new TrackerDecision(
            ExcursionTransitionType.HysteresisStarted,
            null,
            new TrackerPostState(TrackerPostState.Hysteresis, HasExcursion: true, Now, HysteresisStartedAt: Now)));

        fault.Fired.Should().BeTrue();
        transition.Should().Be(new ExcursionTransition(ExcursionTransitionType.HysteresisStarted, excursion));
        await using var db = Context(tenant);
        (await db.AlertExcursions.AsNoTracking().SingleAsync(e => e.Id == excursion)).HysteresisStartedAt
            .Should().BeNull("the resume stands");
        var state = await db.AlertTrackerState.AsNoTracking().SingleAsync(s => s.AlertRuleId == rule);
        (state.State, state.UpdatedAt).Should().Be((TrackerPostState.Active, resumedAt));
    }
}
