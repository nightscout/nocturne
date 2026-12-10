using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Tests.Services.Alerts.Engines;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// A tracker transition's excursion write and tracker-state upsert commit together. A failure in
/// the upsert must not leave an excursion row that no tracker state points at. The excursion is
/// announced only once it is committed.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ExcursionTransitionAtomicityTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0003-000000000001");
    private static readonly Guid RuleId = Guid.Parse("00000000-0000-0000-0003-0000000000aa");

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);

    public ExcursionTransitionAtomicityTests()
    {
        using var seed = _db.CreateContext();
        seed.AlertRules.Add(new AlertRuleEntity
        {
            Id = RuleId,
            TenantId = TenantId,
            Name = "low",
            ConditionParams = """{"schema_version":2,"operator":"<","value":70}""",
        });
        seed.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private sealed class FailingUpsertRepository(NocturneDbContext context) : AlertTrackerRepository(DbUnitOfWork.Own(context))
    {
        public override Task UpsertTrackerStateAsync(AlertTrackerState state, CancellationToken ct = default) =>
            throw new InvalidOperationException("upsert failed");
    }

    [NativeFact]
    public async Task A_failed_upsert_rolls_back_the_excursion_it_opened()
    {
        await using var context = _db.CreateContext();
        var tracker = EngineTestHarness.BuildRustTracker(
            new FakeTimeProvider(new DateTimeOffset(2026, 1, 5, 12, 0, 0, TimeSpan.Zero)),
            new FailingUpsertRepository(context));

        var act = () => tracker.ProcessEvaluationAsync(RuleId, conditionMet: true, null, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        await using var check = _db.CreateContext();
        (await check.AlertExcursions.CountAsync()).Should().Be(0);
        (await check.AlertTrackerState.CountAsync()).Should().Be(0);
    }

    [NativeFact]
    public async Task A_transition_commits_its_excursion_and_state()
    {
        await using var context = _db.CreateContext();
        var tracker = EngineTestHarness.BuildRustTracker(
            new FakeTimeProvider(new DateTimeOffset(2026, 1, 5, 12, 0, 0, TimeSpan.Zero)),
            new AlertTrackerRepository(DbUnitOfWork.Own(context)));

        var opened = await tracker.ProcessEvaluationAsync(RuleId, conditionMet: true, null, CancellationToken.None);

        await using var check = _db.CreateContext();
        var excursion = await check.AlertExcursions.SingleAsync();
        excursion.Id.Should().Be(opened.ExcursionId!.Value);
        (await check.AlertTrackerState.SingleAsync()).ActiveExcursionId.Should().Be(excursion.Id);
    }

    private static readonly DateTimeOffset Now = new(2026, 1, 5, 12, 0, 0, TimeSpan.Zero);

    [NativeFact]
    public async Task A_transition_is_announced_once_its_transaction_commits()
    {
        await using var context = _db.CreateContext();
        var changes = new ReadAtPublishRecordChanges<int>(async () =>
        {
            await using var check = _db.CreateContext();
            return await check.AlertExcursions.CountAsync();
        });
        var tracker = EngineTestHarness.BuildRustTracker(
            new FakeTimeProvider(Now), new AlertTrackerRepository(context.AsFactory(), changes));

        await tracker.ProcessEvaluationAsync(RuleId, conditionMet: true, null, CancellationToken.None);

        var published = changes.Published.Should().ContainSingle().Subject;
        published.Types.Should().Equal(typeof(AlertExcursion));
        published.Read.Should().Be(1, "the excursion is committed before it is announced");
    }

    [Fact]
    public async Task A_transaction_that_rolls_back_announces_no_excursion()
    {
        await using var context = _db.CreateContext();
        var changes = new RecordingRecordChanges();
        var repository = new AlertTrackerRepository(context.AsFactory(), changes);

        var open = () => repository.ExecuteInTransactionAsync<bool>(async (tx, ct) =>
        {
            await tx.CreateExcursionAsync(RuleId, Now.UtcDateTime, null, null, ct);
            throw new InvalidOperationException("refused");
        });

        await open.Should().ThrowAsync<InvalidOperationException>();
        changes.Batches.Should().BeEmpty();
    }

    [Fact]
    public async Task An_excursion_opened_or_closed_outside_a_transaction_is_announced_after_its_save()
    {
        await using var context = _db.CreateContext();
        var changes = new ReadAtPublishRecordChanges<bool>(async () =>
        {
            await using var check = _db.CreateContext();
            return await check.AlertExcursions.AnyAsync(e => e.EndedAt == null);
        });
        var repository = new AlertTrackerRepository(context.AsFactory(), changes);

        var opened = await repository.CreateExcursionAsync(RuleId, Now.UtcDateTime, null, null);
        await repository.CloseExcursionAsync(opened.Id, Now.UtcDateTime.AddMinutes(5));

        changes.ReadsAtEachPublishOf(typeof(AlertExcursion)).Should().Equal(true, false);
    }

    [NativeFact]
    public async Task A_transition_leaves_what_else_the_context_tracks()
    {
        await using var context = _db.CreateContext();
        var rule = await context.AlertRules.SingleAsync(r => r.Id == RuleId);
        rule.Name = "renamed";

        await TrackerOver(context).ProcessEvaluationAsync(RuleId, conditionMet: true, null, CancellationToken.None);
        await context.SaveChangesAsync();

        await using var check = _db.CreateContext();
        (await check.AlertRules.SingleAsync(r => r.Id == RuleId)).Name.Should().Be("renamed");
    }

    /// <summary>
    /// Another process opens an excursion for the rule after this one read the idle state and
    /// before it got the rule's transition lock.
    /// </summary>
    private sealed class ConcurrentOpenRepository(NocturneDbContext context, Guid excursionId)
        : AlertTrackerRepository(DbUnitOfWork.Own(context))
    {
        private readonly NocturneDbContext _context = context;

        public override async Task LockRuleAsync(Guid alertRuleId, CancellationToken ct = default)
        {
            _context.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = excursionId, TenantId = TenantId, AlertRuleId = alertRuleId, StartedAt = Now.UtcDateTime,
            });
            var state = await _context.AlertTrackerState.SingleAsync(s => s.AlertRuleId == alertRuleId, ct);
            state.State = "active";
            state.ActiveExcursionId = excursionId;
            state.UpdatedAt = Now.UtcDateTime;
            await _context.SaveChangesAsync(ct);
        }
    }

    [NativeFact]
    public async Task A_transition_decided_from_a_state_another_process_changed_writes_nothing()
    {
        var theirs = Guid.Parse("00000000-0000-0000-0003-0000000000e2");
        await using (var seed = _db.CreateContext())
        {
            seed.AlertTrackerState.Add(new AlertTrackerStateEntity
            {
                AlertRuleId = RuleId, TenantId = TenantId, State = "idle", UpdatedAt = Now.UtcDateTime.AddMinutes(-5),
            });
            await seed.SaveChangesAsync();
        }
        await using var context = _db.CreateContext();
        var tracker = EngineTestHarness.BuildRustTracker(
            new FakeTimeProvider(Now), new ConcurrentOpenRepository(context, theirs));

        var transition = await tracker.ProcessEvaluationAsync(RuleId, conditionMet: true, null, CancellationToken.None);

        transition.Type.Should().Be(ExcursionTransitionType.None, "the other process opened and dispatched it");
        await using var check = _db.CreateContext();
        (await check.AlertExcursions.SingleAsync()).Id.Should().Be(theirs);
        (await check.AlertTrackerState.SingleAsync()).ActiveExcursionId.Should().Be(theirs);
    }

    private sealed class TransientFault : Exception;

    private sealed class RetryOnTransientFault(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 3, maxRetryDelay: TimeSpan.FromMilliseconds(1))
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TransientFault;
    }

    /// <summary>
    /// Fails the first commit, either before it reaches the store or after it lands. After it
    /// lands, <paramref name="concurrentWrite"/> first runs, as another process writing the rule's
    /// state once the lock is released.
    /// </summary>
    private sealed class FirstCommitFault(bool afterCommit, Func<Task>? concurrentWrite = null) : DbTransactionInterceptor
    {
        private int _remaining = 1;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (!afterCommit && Interlocked.Decrement(ref _remaining) == 0)
                throw new TransientFault();
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (afterCommit && Interlocked.Decrement(ref _remaining) == 0)
                return FailAfterAsync();
            return Task.CompletedTask;
        }

        private async Task FailAfterAsync()
        {
            if (concurrentWrite is not null)
                await concurrentWrite();
            throw new TransientFault();
        }
    }

    private NocturneDbContext RetryingContext(bool faultAfterCommit, Func<Task>? concurrentWrite = null) =>
        new(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseSqlite(_db.Connection, o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)))
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .AddInterceptors(new FirstCommitFault(faultAfterCommit, concurrentWrite))
            .Options) { TenantId = TenantId };

    private static ExcursionTracker TrackerOver(NocturneDbContext context) =>
        EngineTestHarness.BuildRustTracker(new FakeTimeProvider(Now), new AlertTrackerRepository(DbUnitOfWork.Own(context)));

    [NativeFact]
    public async Task A_retried_open_commits_one_excursion_and_the_state_pointing_at_it()
    {
        await using var context = RetryingContext(faultAfterCommit: false);

        var opened = await TrackerOver(context).ProcessEvaluationAsync(RuleId, conditionMet: true, null, CancellationToken.None);

        opened.Type.Should().Be(ExcursionTransitionType.ExcursionOpened);
        await using var check = _db.CreateContext();
        var excursion = await check.AlertExcursions.SingleAsync();
        excursion.Id.Should().Be(opened.ExcursionId!.Value);
        var state = await check.AlertTrackerState.SingleAsync();
        state.State.Should().Be("active");
        state.ActiveExcursionId.Should().Be(excursion.Id);
    }

    [NativeFact]
    public async Task An_open_whose_commit_landed_but_reported_failure_is_not_written_twice()
    {
        await using var context = RetryingContext(faultAfterCommit: true);

        var opened = await TrackerOver(context).ProcessEvaluationAsync(RuleId, conditionMet: true, null, CancellationToken.None);

        opened.Type.Should().Be(ExcursionTransitionType.ExcursionOpened);
        await using var check = _db.CreateContext();
        var excursion = await check.AlertExcursions.SingleAsync();
        excursion.Id.Should().Be(opened.ExcursionId!.Value);
        (await check.AlertTrackerState.SingleAsync()).ActiveExcursionId.Should().Be(excursion.Id);
    }

    [NativeFact]
    public async Task An_open_whose_commit_landed_is_reported_though_another_process_wrote_the_state_since()
    {
        async Task EnterHysteresis()
        {
            await using var other = _db.CreateContext();
            var state = await other.AlertTrackerState.SingleAsync(s => s.AlertRuleId == RuleId);
            state.State = "hysteresis";
            state.HysteresisStartedAt = Now.UtcDateTime.AddSeconds(30);
            state.UpdatedAt = Now.UtcDateTime.AddSeconds(30);
            await other.SaveChangesAsync();
        }
        await using var context = RetryingContext(faultAfterCommit: true, EnterHysteresis);

        var opened = await TrackerOver(context).ProcessEvaluationAsync(RuleId, conditionMet: true, null, CancellationToken.None);

        opened.Type.Should().Be(ExcursionTransitionType.ExcursionOpened, "the open committed, so it must be dispatched");
        await using var check = _db.CreateContext();
        opened.ExcursionId.Should().Be((await check.AlertExcursions.SingleAsync()).Id);
    }

    [NativeFact]
    public async Task A_close_whose_commit_landed_is_reported_though_another_process_opened_since()
    {
        var excursionId = Guid.Parse("00000000-0000-0000-0003-0000000000e1");
        var theirs = Guid.Parse("00000000-0000-0000-0003-0000000000e2");
        await using (var seed = _db.CreateContext())
        {
            seed.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = excursionId, TenantId = TenantId, AlertRuleId = RuleId, StartedAt = Now.UtcDateTime.AddHours(-1),
            });
            seed.AlertTrackerState.Add(new AlertTrackerStateEntity
            {
                AlertRuleId = RuleId, TenantId = TenantId, State = "active",
                ActiveExcursionId = excursionId, UpdatedAt = Now.UtcDateTime.AddMinutes(-5),
            });
            await seed.SaveChangesAsync();
        }
        async Task OpenAnother()
        {
            await using var other = _db.CreateContext();
            other.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = theirs, TenantId = TenantId, AlertRuleId = RuleId, StartedAt = Now.UtcDateTime.AddSeconds(30),
            });
            var state = await other.AlertTrackerState.SingleAsync(s => s.AlertRuleId == RuleId);
            state.State = "active";
            state.ActiveExcursionId = theirs;
            state.UpdatedAt = Now.UtcDateTime.AddSeconds(30);
            await other.SaveChangesAsync();
        }
        await using var context = RetryingContext(faultAfterCommit: true, OpenAnother);

        var closed = await TrackerOver(context).ForceCloseAsync(
            RuleId, ExcursionCloseReason.Manual, CancellationToken.None);

        closed.Should().Be(new ExcursionTransition(
            ExcursionTransitionType.ExcursionClosed, excursionId, ExcursionCloseReason.Manual, Now.UtcDateTime));
    }

    [NativeFact]
    public async Task A_retried_close_ends_the_excursion_and_idles_the_state()
    {
        var excursionId = Guid.Parse("00000000-0000-0000-0003-0000000000e1");
        await using (var seed = _db.CreateContext())
        {
            seed.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = excursionId, TenantId = TenantId, AlertRuleId = RuleId, StartedAt = Now.UtcDateTime.AddHours(-1),
            });
            seed.AlertTrackerState.Add(new AlertTrackerStateEntity
            {
                AlertRuleId = RuleId, TenantId = TenantId, State = "active",
                ActiveExcursionId = excursionId, UpdatedAt = Now.UtcDateTime.AddMinutes(-5),
            });
            await seed.SaveChangesAsync();
        }
        await using var context = RetryingContext(faultAfterCommit: false);

        var closed = await TrackerOver(context).ForceCloseAsync(
            RuleId, ExcursionCloseReason.AutoResolve, CancellationToken.None);

        closed.Type.Should().Be(ExcursionTransitionType.ExcursionClosed);
        await using var check = _db.CreateContext();
        (await check.AlertExcursions.SingleAsync()).EndedAt.Should().Be(Now.UtcDateTime);
        var state = await check.AlertTrackerState.SingleAsync();
        state.State.Should().Be("idle");
        state.ActiveExcursionId.Should().BeNull();
    }
}
