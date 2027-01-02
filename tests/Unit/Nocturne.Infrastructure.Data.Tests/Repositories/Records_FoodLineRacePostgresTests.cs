// Target project: tests/Unit/Nocturne.Infrastructure.Data.Tests (put in Repositories/)
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>Two overlapping writes of the one food line an upload made leave one line, not two.</summary>
[Trait("Category", "Integration")]
public class Records_FoodLineRacePostgresTests(Records_FoodLineRacePostgresTests.Database database)
    : IClassFixture<Records_FoodLineRacePostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("food_line_race");

    /// <summary>Runs the rival once, just before the first save that adds a food line.</summary>
    private sealed class BeforeTheLineIsSaved(Func<Task> rival) : SaveChangesInterceptor
    {
        private Func<Task>? _rival = rival;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<TreatmentFoodEntity>().Any(e => e.State == EntityState.Added)
                && Interlocked.Exchange(ref _rival, null) is { } write)
                await write();
            return result;
        }
    }

    private TreatmentFoodRepository Repository(Guid tenant, params IInterceptor[] interceptors) => new(
        new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, tenant, interceptors, _ => { })));

    [Fact]
    public async Task Two_overlapping_replaces_of_a_meals_food_line_leave_one_line()
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"food-{tenant:N}", "food-line-race-test");
        }

        var intake = Guid.CreateVersion7();
        await using (var db = TestContexts.Context(database.AppConnectionString, tenant))
        {
            db.CarbIntakes.Add(new CarbIntakeEntity
            {
                Id = intake, TenantId = tenant, Carbs = 40, LegacyId = "doc-1",
                Timestamp = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc),
            });
            await db.SaveChangesAsync();
        }

        TreatmentFood Line() => new() { CarbIntakeId = intake, Carbs = 40m, Note = "Pizza" };
        var rival = Repository(tenant);
        var write = Repository(tenant, new BeforeTheLineIsSaved(() => rival.ReplaceForCarbIntakesAsync([intake], [Line()])));

        await write.ReplaceForCarbIntakesAsync([intake], [Line()]);

        (await rival.GetByCarbIntakeIdAsync(intake)).Sum(line => line.Carbs).Should().Be(40m);
    }
}
