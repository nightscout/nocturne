using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// A batch of food entries reads what is stored for it with a fixed number of queries per
/// <see cref="ConnectorFoodEntryRepository.LookupChunk"/>, and a read by a long id list is planned for its values.
/// </summary>
[Trait("Category", "Integration")]
public class ConnectorFoodEntryBatchReadTests(ConnectorFoodEntryBatchReadTests.Database database)
    : IClassFixture<ConnectorFoodEntryBatchReadTests.Database>
{
    private const string Source = "myfitnesspal-connector";
    private const string PlanSetting = "SET LOCAL plan_cache_mode = force_custom_plan";

    private readonly StatementRecorder _statements = new();

    public sealed class Database() : MigratedDatabase("connector_food_batch_read");

    private static ConnectorFoodEntryImport[] Imports(int count, decimal carbs = 10) =>
    [
        .. Enumerable.Range(0, count).Select(i => new ConnectorFoodEntryImport
        {
            ConnectorSource = Source,
            ExternalEntryId = $"entry-{i}",
            ConsumedAt = new DateTimeOffset(2026, 7, 20, 8, 0, 0, TimeSpan.Zero),
            Carbs = carbs,
            Food = new ConnectorFoodImport { ExternalId = $"food-{i}", Name = $"food {i}", Carbs = carbs },
        }),
    ];

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(
        database.AppConnectionString, tenant, interceptors: [_statements], npgsql: TestContexts.Retrying);

    private static ConnectorFoodEntryRepository Repository(NocturneDbContext context) =>
        new(context.AsFactory(), NullLogger<ConnectorFoodEntryRepository>.Instance, time: TimeProvider.System);

    private async Task<int> ReadsOfAsync(Guid tenant, ConnectorFoodEntryImport[] imports)
    {
        await using var context = Context(tenant);
        _statements.Clear();
        await Repository(context).UpsertAsync(imports);
        return _statements.Count("SELECT");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_reads_of_a_batch_do_not_grow_with_its_imports(bool alreadyStored)
    {
        var tenant = await SeedTenantAsync();
        if (alreadyStored)
            await ReadsOfAsync(tenant, Imports(300));

        var few = await ReadsOfAsync(tenant, Imports(10, carbs: 20));
        var many = await ReadsOfAsync(tenant, Imports(300, carbs: 30));

        few.Should().Be(4, "the entries, the foods and the blocks of each are read once");
        many.Should().Be(few);
    }

    [Fact]
    public async Task A_batch_longer_than_a_chunk_reads_once_more_and_updates_every_stored_row()
    {
        var tenant = await SeedTenantAsync();
        var count = ConnectorFoodEntryRepository.LookupChunk + 1;
        await ReadsOfAsync(tenant, Imports(count));

        (await ReadsOfAsync(tenant, Imports(count, carbs: 25))).Should().Be(8);

        await using var context = Context(tenant);
        (await context.ConnectorFoodEntries.AsNoTracking().ToListAsync())
            .Should().HaveCount(count).And.OnlyContain(e => e.Carbs == 25 && e.FoodId != null);
        (await context.Foods.AsNoTracking().ToListAsync())
            .Should().HaveCount(count).And.OnlyContain(f => f.Carbs == 25);
    }

    [Fact]
    public async Task A_long_id_list_is_read_with_a_plan_for_its_values()
    {
        var tenant = await SeedTenantAsync();
        await using var context = Context(tenant);
        var repository = Repository(context);
        _statements.Clear();
        var upsert = await repository.UpsertAsync(Imports(20));
        _statements.All.Should().ContainSingle(sql => sql == PlanSetting);
        _statements.All.First().Should().Be(PlanSetting);

        await ShouldPlanAsync(() => repository.GetBySourceExternalIdsAsync(
            Source, [.. upsert.Entries.Select(e => e.ExternalEntryId)]));
        await ShouldPlanAsync(() => repository.GetByIdsAsync(upsert.Entries.Select(e => e.Id)));
        await ShouldPlanAsync(() => repository.SetResolutionAsync(
            [.. upsert.Entries.Select(e => e.Id)], ConnectorFoodEntryStatus.Standalone, null));

        async Task ShouldPlanAsync(Func<Task> read)
        {
            _statements.Clear();
            await read();
            _statements.All.First().Should().Be(PlanSetting);
        }
    }

    [Fact]
    public async Task Only_foods_with_no_carbs_that_are_in_no_meal_are_listed_on_their_own_in_the_order_eaten()
    {
        var tenant = await SeedTenantAsync();
        await using var context = Context(tenant);
        var repository = Repository(context);
        var from = new DateTimeOffset(2026, 7, 20, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(1);
        ConnectorFoodEntryImport Food(string id, decimal? carbs, DateTimeOffset at) => new()
        {
            ConnectorSource = Source,
            ExternalEntryId = id,
            Carbs = carbs,
            ConsumedAt = at,
            Food = new ConnectorFoodImport { Name = id, Carbs = carbs },
        };
        var ids = (await repository.UpsertAsync(
        [
            Food("dismissed", null, to),
            Food("zero", 0, from.AddHours(2)),
            Food("unknown", null, from),
            Food("measured", 0.5m, from.AddHours(1)),
            Food("linked", null, from.AddHours(3)),
            Food("unlinked", null, from.AddHours(3.5)),
            Food("withdrawn", null, from.AddHours(4)),
            Food("before", null, from.AddSeconds(-1)),
            Food("after", null, to.AddSeconds(1)),
        ])).Entries.ToDictionary(e => e.ExternalEntryId, e => e.Id);
        await repository.SetResolutionAsync([ids["dismissed"]], ConnectorFoodEntryStatus.Standalone, null);
        var meal = new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            Timestamp = from.UtcDateTime,
            Carbs = 48,
            DataSource = "loop",
        };
        context.CarbIntakes.Add(meal);
        await context.SaveChangesAsync();
        foreach (var id in new[] { ids["linked"], ids["unlinked"] })
            await repository.AcceptMatchAsync(id, new TreatmentFood { Id = id, CarbIntakeId = meal.Id, CarbsUnknown = true });
        await new TreatmentFoodRepository(context.AsFactory()).DeleteAsync(ids["unlinked"]);
        await repository.SetResolutionAsync([ids["withdrawn"]], ConnectorFoodEntryStatus.Deleted, null);

        var listed = await repository.GetUnlinkedWithoutCarbsAsync(from, to);

        listed.Select(e => (e.FoodName, e.Carbs)).Should().Equal(
            ("unknown", null), ("zero", 0m), ("unlinked", null), ("dismissed", null));

        meal.DeletedAt = DateTime.UtcNow;
        await context.SaveChangesAsync();
        (await repository.GetUnlinkedWithoutCarbsAsync(from, to)).Select(e => e.FoodName).Should().Contain("linked");
    }

    [Fact]
    public async Task The_links_of_foods_name_only_live_carb_intakes_that_still_hold_the_food()
    {
        var tenant = await SeedTenantAsync();
        await using var context = Context(tenant);
        var repository = Repository(context);
        var ids = (await repository.UpsertAsync(Imports(5))).Entries.ToDictionary(e => e.ExternalEntryId, e => e.Id);
        CarbIntakeEntity Intake(string? legacyId) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            Timestamp = DateTime.UtcNow,
            Carbs = 48,
            DataSource = "loop",
            LegacyId = legacyId,
        };
        CarbIntakeEntity[] intakes = [Intake("pump-meal"), Intake(null), Intake("gone"), Intake("unlinked")];
        context.CarbIntakes.AddRange(intakes);
        await context.SaveChangesAsync();
        for (var i = 0; i < intakes.Length; i++)
            await repository.AcceptMatchAsync(
                ids[$"entry-{i}"], new TreatmentFood { Id = ids[$"entry-{i}"], CarbIntakeId = intakes[i].Id });
        await new TreatmentFoodRepository(context.AsFactory()).DeleteAsync(ids["entry-3"]);
        intakes[2].DeletedAt = DateTime.UtcNow;
        await context.SaveChangesAsync();

        (await repository.GetLinkedCarbIntakesAsync(Source, [.. ids.Keys]))
            .Should().BeEquivalentTo(new Dictionary<string, string?> { ["entry-0"] = "pump-meal", ["entry-1"] = null });
        (await repository.GetLinkedCarbIntakesAsync("glooko-connector", [.. ids.Keys])).Should().BeEmpty();

        await repository.PurgeSourceAsync(Source, keepOut: false);
        (await repository.GetLinkedCarbIntakesAsync(Source, [.. ids.Keys])).Keys
            .Should().BeEquivalentTo(["entry-0", "entry-1"], "a purge leaves the food line in the meal");

        (await repository.UpsertAsync(Imports(5, carbs: 12))).Entries.Should().OnlyContain(e => e.Status == ConnectorFoodEntryStatus.Pending);
        (await repository.GetLinkedCarbIntakesAsync(Source, [.. ids.Keys])).Keys
            .Should().BeEquivalentTo(["entry-0", "entry-1"], "an entry with another amount waits for a match, and the meal still has its line");
    }

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"food-read-{tenant:N}", "connector-food-batch-read-test");
        return tenant;
    }
}
