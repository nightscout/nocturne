using Nocturne.Core.Contracts.Health;
using Nocturne.Infrastructure.Data.Repositories.Health;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// An update of a heart rate or step count record writes what the request carries and keeps the
/// <c>type</c> it does not, since the v4 request cannot name one.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class HealthSeriesRepositoryUpdateTests : IDisposable
{
    private static readonly DateTime At = new(2026, 9, 1, 9, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;

    public HealthSeriesRepositoryUpdateTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenant, "a");
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task A_heart_rate_update_that_names_no_type_keeps_the_stored_one()
    {
        var id = Guid.CreateVersion7();
        await using (var db = _db.CreateContext(_tenant))
        {
            db.HeartRates.Add(new HeartRateEntity
            {
                Id = id,
                TenantId = _tenant,
                Timestamp = At,
                Bpm = 60,
                Type = "hr-bpm",
            });
            await db.SaveChangesAsync();
        }

        var repository = new HeartRateRepository(_db.CreateContext(_tenant).AsFactory(), TimeProvider.System);
        var updated = await repository.UpdateAsync(id.ToString(), new HeartRate { Timestamp = At, Bpm = 72 });

        updated!.Bpm.Should().Be(72);
        updated.Type.Should().Be("hr-bpm");
    }

    [Fact]
    public async Task A_count_takes_the_records_of_the_window_with_both_ends()
    {
        await using (var db = _db.CreateContext(_tenant))
        {
            db.HeartRates.AddRange(Enumerable.Range(0, 5).Select(i => new HeartRateEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = _tenant,
                Timestamp = At.AddMinutes(i),
                Bpm = 60,
            }));
            await db.SaveChangesAsync();
        }

        var repository = new HeartRateRepository(_db.CreateContext(_tenant).AsFactory(), TimeProvider.System);

        (await repository.CountInWindowAsync(At.AddMinutes(1), At.AddMinutes(3), HiddenSourceSpans.None)).Should().Be(3);
        (await repository.CountInWindowAsync(null, null, HiddenSourceSpans.None)).Should().Be(5);
    }

    [Fact]
    public async Task A_heart_rate_update_that_names_a_type_replaces_the_stored_one()
    {
        var id = Guid.CreateVersion7();
        await using (var db = _db.CreateContext(_tenant))
        {
            db.HeartRates.Add(new HeartRateEntity
            {
                Id = id,
                TenantId = _tenant,
                Timestamp = At,
                Bpm = 60,
                Type = "hr-bpm",
            });
            await db.SaveChangesAsync();
        }

        var repository = new HeartRateRepository(_db.CreateContext(_tenant).AsFactory(), TimeProvider.System);
        var updated = await repository.UpdateAsync(
            id.ToString(), new HeartRate { Timestamp = At, Bpm = 72, Type = "heartrate" });

        updated!.Type.Should().Be("heartrate");
    }

    [Fact]
    public async Task A_step_count_update_that_names_no_type_keeps_the_stored_one()
    {
        var id = Guid.CreateVersion7();
        await using (var db = _db.CreateContext(_tenant))
        {
            db.StepCounts.Add(new StepCountEntity
            {
                Id = id,
                TenantId = _tenant,
                Timestamp = At,
                Metric = 100,
                Source = StepCount.PossibleRunningTotalFlag,
                Type = StepCount.XDripStepsTotalType,
            });
            await db.SaveChangesAsync();
        }

        var repository = new StepCountRepository(_db.CreateContext(_tenant).AsFactory(), TimeProvider.System);
        var updated = await repository.UpdateAsync(
            id.ToString(), new StepCount { Timestamp = At, Metric = 900, Source = StepCount.PossibleRunningTotalFlag });

        updated!.Metric.Should().Be(900);
        updated.Type.Should().Be(StepCount.XDripStepsTotalType);
        updated.IsPossibleRunningTotal().Should().BeTrue();
    }

    [Fact]
    public async Task A_step_count_update_that_names_a_type_replaces_the_stored_one()
    {
        var id = Guid.CreateVersion7();
        await using (var db = _db.CreateContext(_tenant))
        {
            db.StepCounts.Add(new StepCountEntity
            {
                Id = id,
                TenantId = _tenant,
                Timestamp = At,
                Metric = 100,
                Type = StepCount.XDripStepsTotalType,
            });
            await db.SaveChangesAsync();
        }

        var repository = new StepCountRepository(_db.CreateContext(_tenant).AsFactory(), TimeProvider.System);
        var updated = await repository.UpdateAsync(id.ToString(), new StepCount { Timestamp = At, Metric = 900, Type = "steps" });

        updated!.Type.Should().Be("steps");
    }
}
