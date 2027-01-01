using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// A history-clamped member records rows dated before the 24-hour window, which PostgreSQL would
/// otherwise refuse (42501) by checking an <c>INSERT … RETURNING</c> or <c>UPDATE … WHERE</c> against
/// the SELECT policies, and still cannot read them back or reach a row the clamp hides.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class HistoryClampedWriteTests(RlsCompletenessFixture fx) : IAsyncLifetime
{
    private ServiceProvider _provider = null!;
    private Guid _tenant;

    public async Task InitializeAsync()
    {
        _provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        _tenant = await TenantReaderData.SeedTenantAsync(fx, _provider);
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task ClampedMember_RecordsALabResultFromLastQuarter_ButDoesNotReadItBack()
    {
        await using var scope = ClampedScope();
        var repository = new LabHbA1cResultRepository(Factory(scope), time: TimeProvider.System);

        var created = await repository.CreateAsync(new LabHbA1cResult
        {
            MeasuredAt = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-90)),
            ValuePercent = 6.8,
        });

        (await repository.GetAllAsync()).Should().NotContain(r => r.Id == created.Id);
        (await OwnerCountAsync("lab_hba1c_results", created.Id)).Should().Be(1);
    }

    [Fact]
    public async Task ClampedMember_RecordsBackdatedRowsOfEveryKindInOneSave()
    {
        await using var scope = ClampedScope();
        await using var db = await Factory(scope).CreateAsync();
        var old = DateTime.UtcNow.AddDays(-3);
        var weight = new BodyWeightEntity
        {
            Id = Guid.CreateVersion7(),
            Mills = new DateTimeOffset(old).ToUnixTimeMilliseconds(),
            WeightKg = 70,
        };
        var meal = new CarbIntakeEntity { Id = Guid.CreateVersion7(), Timestamp = old, Carbs = 45 };
        var food = new TreatmentFoodEntity { Id = Guid.CreateVersion7(), CarbIntakeId = meal.Id, Portions = 1, Carbs = 45 };
        db.BodyWeights.Add(weight);
        db.CarbIntakes.Add(meal);
        db.TreatmentFoods.Add(food);

        await db.SaveChangesAsync();

        (await db.BodyWeights.AnyAsync(w => w.Id == weight.Id)).Should().BeFalse("the clamp still hides it from its writer");
        (await TenantReaderData.SettingAsync(db, "app.history_clamped")).Should().Be("true");
        (await OwnerCountAsync("body_weights", weight.Id)).Should().Be(1);
        (await OwnerCountAsync("treatment_foods", food.Id)).Should().Be(1);
    }

    [Fact]
    public async Task ClampedMember_RecordsLastWeeksSleepSession()
    {
        await using var scope = ClampedScope();
        var repository = new SleepSessionRepository(Factory(scope), time: TimeProvider.System);
        var start = DateTime.UtcNow.AddDays(-7);

        var created = await repository.UpsertSessionAsync(new SleepSession
        {
            StartTime = start,
            EndTime = start.AddHours(8),
            Type = SleepSessionType.Overnight,
            DetectionMethod = SleepDetectionMethod.Auto,
            Source = SleepSource.Fitbit,
            DurationMs = 28_800_000,
            TotalSleepMs = 25_200_000,
            Stages = [new SleepStageInterval { StartTime = start, EndTime = start.AddHours(1), Stage = SleepStageType.Light }],
            BiometricSamples = [new SleepBiometricSample { Timestamp = start, HeartRate = 58 }],
        });

        (await OwnerCountAsync("sleep_sessions", Guid.Parse(created.Id!))).Should().Be(1);
    }

    [Fact]
    public async Task ClampedMember_CompletesARunningTrackerAtATimeBeforeTheWindow()
    {
        var (_, running) = await SeedRunningTrackerAsync();
        await using var scope = ClampedScope();
        var repository = new TrackerRepository(Factory(scope), timeProvider: TimeProvider.System);
        (await repository.GetInstanceByIdAsync(running)).Should().NotBeNull("a running tracker is inside the window");

        var completed = await repository.CompleteInstanceAsync(
            running, CompletionReason.Completed, completedAt: DateTime.UtcNow.AddDays(-2));

        completed.Should().NotBeNull();
        completed!.CompletedAt.Should().BeCloseTo(DateTime.UtcNow.AddDays(-2), TimeSpan.FromMinutes(1));
        (await repository.GetInstanceByIdAsync(running)).Should().BeNull("a run that ended two days ago is outside the window");
    }

    [Fact]
    public async Task ClampedMember_ReplacesARunningTrackerWithABackdatedRun_InOneTransaction()
    {
        var (definition, running) = await SeedRunningTrackerAsync();
        await using var scope = ClampedScope();
        var repository = new TrackerRepository(Factory(scope), timeProvider: TimeProvider.System);
        var startedAt = DateTime.UtcNow.AddDays(-2);

        var started = await repository.ExecuteUnderDefinitionLockAsync(
            definition,
            async (tx, token) =>
            {
                (await tx.CompleteInstanceAsync(running, CompletionReason.Completed, completedAt: startedAt, cancellationToken: token))
                    .Should().NotBeNull();
                var next = await tx.StartInstanceAsync(definition, "member", startedAt: startedAt, cancellationToken: token);
                (await tx.GetInstanceByIdAsync(running, token)).Should().BeNull("the clamp is back once the write returns");
                return next;
            },
            standsWithoutCheck: _ => false);

        (await repository.GetActiveInstancesForDefinitionAsync(definition)).Should().ContainSingle()
            .Which.Id.Should().Be(started.Id);
    }

    [Fact]
    public async Task ClampedMember_TakesBackARunThatReplacedAHiddenOne_AndReopensIt()
    {
        var (definition, hidden) = await SeedRunningTrackerAsync();
        await using (var owner = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant))
        {
            await owner.TrackerInstances.Where(i => i.Id == hidden).ExecuteUpdateAsync(s => s
                .SetProperty(i => i.CompletedAt, DateTime.UtcNow.AddHours(-30))
                .SetProperty(i => i.CompleteTreatmentId, "copy"));
            owner.TrackerInstances.Add(new TrackerInstanceEntity
            {
                Id = Guid.CreateVersion7(),
                CreatedBy = "member",
                DefinitionId = definition,
                StartedAt = DateTime.UtcNow.AddHours(-30),
                StartTreatmentId = "copy",
            });
            await owner.SaveChangesAsync();
        }
        await using var scope = ClampedScope();
        var repository = new TrackerRepository(Factory(scope), timeProvider: TimeProvider.System);
        (await repository.GetInstanceByIdAsync(hidden)).Should().BeNull("it ended before the window");

        (await repository.GetCompletedByAsync(definition, "copy")).Should().ContainSingle("a start must know it");
        var revert = await repository.ExecuteUnderDefinitionLockAsync(
            definition, (tx, token) => tx.RevertStartAsync(definition, "copy", cancellationToken: token), attempt => attempt is null);

        revert!.Reopened.Should().ContainSingle().Which.Id.Should().Be(hidden);
        (await repository.GetActiveInstancesForDefinitionAsync(definition)).Should().ContainSingle().Which.Id.Should().Be(hidden);
    }

    [Fact]
    public async Task ClampedMember_CannotUpdateAHiddenRowByAttachingIt()
    {
        var hidden = await SeedBodyWeightAsync();

        await using var scope = ClampedScope();
        await using var db = await Factory(scope).CreateAsync();
        var stub = new BodyWeightEntity { Id = hidden, Mills = 1, WeightKg = 99, TenantId = _tenant };
        db.BodyWeights.Attach(stub);
        db.Entry(stub).Property(w => w.WeightKg).IsModified = true;

        var save = () => db.SaveChangesAsync();

        await save.Should().ThrowAsync<DbUpdateConcurrencyException>("an update keeps the clamp, so a hidden row is not found");
    }

    [Fact]
    public async Task ClampedMember_BackdatesADndWindowThatTruncatesAnOpenOne()
    {
        var open = await SeedDndWindowAsync(DateTime.UtcNow.AddDays(-5), clearedAt: null);
        await using var scope = ClampedScope();
        var repository = new DndWindowRepository(Factory(scope), time: TimeProvider.System);
        var startedAt = DateTime.UtcNow.AddDays(-2);

        var created = await repository.CreateAsync(new NewDndWindow(Guid.CreateVersion7(), DndScope.All, startedAt, null, "test"), default);

        created.Outcome.Should().Be(DndWindowCreateOutcome.Created, "truncating the open window is not a clash of ids");
        await using var owner = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);
        (await owner.DndWindows.SingleAsync(w => w.Id == open)).EndsAt.Should().BeCloseTo(startedAt, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task ClampedMember_RetriesTheClearOfAWindowClearedBeforeTheWindow_AndGetsItAsStored()
    {
        var clearedAt = DateTime.UtcNow.AddDays(-3);
        var cleared = await SeedDndWindowAsync(DateTime.UtcNow.AddDays(-5), clearedAt);
        var expired = await SeedDndWindowAsync(DateTime.UtcNow.AddDays(-5), clearedAt: null, endsAt: DateTime.UtcNow.AddDays(-4));
        await using var scope = ClampedScope();
        var repository = new DndWindowRepository(Factory(scope), time: TimeProvider.System);

        var retried = await repository.ClearAsync(cleared, default);

        retried.Should().NotBeNull();
        retried!.ClearedAt.Should().BeCloseTo(clearedAt, TimeSpan.FromMilliseconds(1), "the first clear is not rewritten");
        (await repository.ClearAsync(expired, default)).Should().BeNull("a hidden window that was never cleared is not cleared now");
        (await repository.ClearAsync(Guid.CreateVersion7(), default)).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALiftInsideALift_LeavesTheRestOfTheOuterLifted(bool outerJoinsATransaction)
    {
        await using var scope = ClampedScope();
        await using var db = await Factory(scope).CreateAsync();

        async Task<int> OuterAsync(CancellationToken token) =>
            await db.WriteWithHistoryClampLiftedAsync(
                async t =>
                {
                    (await db.WriteWithHistoryClampLiftedAsync(c => db.StepCounts.CountAsync(c), t)).Should().Be(2);
                    return await db.StepCounts.CountAsync(t);
                },
                token);

        var outer = outerJoinsATransaction
            ? await db.ExecuteInTransactionAsync(async token =>
            {
                var read = await OuterAsync(token);
                (await db.StepCounts.CountAsync(token)).Should().Be(1, "the clamp is back once the outer lift returns");
                return read;
            })
            : await OuterAsync(default);

        outer.Should().Be(2, "the step count from 30 hours ago is still read after the inner lift returns");
        (await db.StepCounts.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task AFailedSaveInsideALift_PutsBackTheSettingItFound()
    {
        var stored = await SeedBodyWeightAsync();
        await using var scope = ClampedScope();
        await using var db = await Factory(scope).CreateAsync();

        var outer = await db.ExecuteInTransactionAsync(async token =>
        {
            var read = await db.WriteWithHistoryClampLiftedAsync(
                async t =>
                {
                    db.BodyWeights.Add(new BodyWeightEntity
                    {
                        Id = stored,
                        Mills = DateTimeOffset.UtcNow.AddDays(-3).ToUnixTimeMilliseconds(),
                        WeightKg = 71,
                    });
                    var clash = () => db.WriteWithHistoryClampLiftedAsync(c => db.SaveChangesAsync(c), t);
                    await clash.Should().ThrowAsync<DbUpdateException>();
                    db.ChangeTracker.Clear();
                    return await db.StepCounts.CountAsync(t);
                },
                token);
            (await db.StepCounts.CountAsync(token)).Should().Be(1, "the clamp is back once the outer lift returns");
            return read;
        });

        outer.Should().Be(2, "the save rolled back to its savepoint and the outer lift still holds");
    }

    [Fact]
    public async Task AFailedLiftedSaveInAnUnliftedTransaction_LeavesTheRestOfItClamped()
    {
        var stored = await SeedBodyWeightAsync();
        await using var scope = ClampedScope();
        await using var db = await Factory(scope).CreateAsync();

        var after = await db.ExecuteInTransactionAsync(async token =>
        {
            db.BodyWeights.Add(new BodyWeightEntity
            {
                Id = stored,
                Mills = DateTimeOffset.UtcNow.AddDays(-3).ToUnixTimeMilliseconds(),
                WeightKg = 71,
            });
            var clash = () => db.WriteWithHistoryClampLiftedAsync(c => db.SaveChangesAsync(c), token);
            await clash.Should().ThrowAsync<DbUpdateException>();
            db.ChangeTracker.Clear();
            return await db.StepCounts.CountAsync(token);
        });

        after.Should().Be(1, "a lifted write that fails leaves the transaction clamped as it found it");
    }

    [Fact]
    public async Task AWriteThatAbortsTheTransaction_FailsWithItsOwnError_AndTheRollbackDiscardsTheLift()
    {
        await using var scope = ClampedScope();
        await using var db = await Factory(scope).CreateAsync();

        var aborted = () => db.ExecuteInTransactionAsync(token =>
            db.WriteWithHistoryClampLiftedAsync(t => db.Database.ExecuteSqlRawAsync("SELECT 1 / 0", t), token));

        (await aborted.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.DivisionByZero);
        (await db.StepCounts.CountAsync()).Should().Be(1);
    }

    private async Task<Guid> SeedBodyWeightAsync()
    {
        await using var owner = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);
        var weight = new BodyWeightEntity
        {
            Id = Guid.CreateVersion7(),
            Mills = DateTimeOffset.UtcNow.AddDays(-3).ToUnixTimeMilliseconds(),
            WeightKg = 70,
        };
        owner.BodyWeights.Add(weight);
        await owner.SaveChangesAsync();
        return weight.Id;
    }

    private async Task<Guid> SeedDndWindowAsync(DateTime startedAt, DateTime? clearedAt, DateTime? endsAt = null)
    {
        await using var owner = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);
        var window = new DndWindowEntity
        {
            Id = Guid.CreateVersion7(),
            Scope = DndScope.All,
            StartedAt = startedAt,
            EndsAt = endsAt,
            ClearedAt = clearedAt,
            CreatedAt = startedAt,
        };
        owner.DndWindows.Add(window);
        await owner.SaveChangesAsync();
        return window.Id;
    }

    private async Task<(Guid Definition, Guid Running)> SeedRunningTrackerAsync()
    {
        await using var owner = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);
        var definition = new TrackerDefinitionEntity { Id = Guid.CreateVersion7(), CreatedBy = "member", Name = "site" };
        var running = new TrackerInstanceEntity
        {
            Id = Guid.CreateVersion7(),
            CreatedBy = "member",
            DefinitionId = definition.Id,
            StartedAt = DateTime.UtcNow.AddDays(-5),
        };
        owner.TrackerDefinitions.Add(definition);
        owner.TrackerInstances.Add(running);
        await owner.SaveChangesAsync();
        return (definition.Id, running.Id);
    }

    private AsyncServiceScope ClampedScope()
    {
        var scope = _provider.CreateAsyncScope();
        TenantReaderData.Resolve(scope.ServiceProvider, _tenant);
        scope.ServiceProvider.GetRequiredService<ICategoryReadContext>().ClampMemberHistory();
        return scope;
    }

    private static INocturneDbContextFactory Factory(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>();

    private async Task<long> OwnerCountAsync(string table, Guid id)
    {
        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(_tenant);
        return await conn.ScalarAsync<long>($"SELECT count(*) FROM {table} WHERE id = @id", ("id", id));
    }
}
