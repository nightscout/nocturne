using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// The portions of an entry times the food's carbs for one portion are the entry's carbs, also for a source that
/// describes a food in the size last logged.
/// </summary>
[Trait("Category", "Unit")]
public class ConnectorFoodLoggedSizeTests : IDisposable
{
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly ConnectorFoodEntryRepository _repository;

    public ConnectorFoodLoggedSizeTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(Guid.Parse("00000000-0000-0000-0000-000000000001"), "test");
        _context = _db.CreateContext();
        _repository = new ConnectorFoodEntryRepository(
            _context.AsFactory(), NullLogger<ConnectorFoodEntryRepository>.Instance, TimeProvider.System);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private static ConnectorFoodEntryImport Rice(
        string entryId, double size, double carbs, double servings = 1, string? unit = "g", double fat = 0,
        double protein = 0, double energy = 0, bool loggedSize = true, string name = "Rice") => new()
        {
            ConnectorSource = "glooko-connector",
            ExternalEntryId = entryId,
            ExternalFoodId = "rice",
            ConsumedAt = new DateTimeOffset(2026, 7, 20, 8, 0, 0, TimeSpan.Zero),
            Carbs = (carbs * servings).ToDecimal(),
            Servings = servings.ToDecimal(),
            Food = new ConnectorFoodImport
            {
                ExternalId = "rice",
                Name = name,
                Portion = size.ToDecimal(),
                Unit = unit,
                Carbs = carbs.ToDecimal(),
                Fat = fat.ToDecimal(),
                Protein = protein.ToDecimal(),
                Energy = energy.ToDecimal(),
                IsLoggedSize = loggedSize,
            },
        };

    private async Task<(double Portion, string Unit, double Carbs)> FoodAsync()
    {
        var food = await _context.Foods.AsNoTracking().SingleAsync();
        return (food.Portion, food.Unit, food.Carbs);
    }

    private async Task<decimal> PortionsAsync(string entryId) =>
        (await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync(e => e.ExternalEntryId == entryId)).Servings;

    private async Task ImportAsync(params ConnectorFoodEntryImport[] imports)
    {
        await _repository.UpsertAsync(imports);
        _context.ChangeTracker.Clear();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Another_size_counts_portions_of_the_first(bool oneBatch)
    {
        var monday = Rice("monday", 150, 60);
        var tuesday = Rice("tuesday", 100, 40, servings: 3);
        if (oneBatch)
        {
            await ImportAsync(monday, tuesday);
        }
        else
        {
            await ImportAsync(monday);
            await ImportAsync(tuesday);
        }

        (await FoodAsync()).Should().Be((150, "g", 60));
        (await PortionsAsync("monday")).Should().Be(1);
        (await PortionsAsync("tuesday")).Should().Be(2);
    }

    [Fact]
    public async Task A_part_of_a_portion_is_a_fraction()
    {
        await ImportAsync(Rice("monday", 150, 60), Rice("tuesday", 100, 40));

        (await PortionsAsync("tuesday")).Should().Be(0.6667m);
    }

    [Fact]
    public async Task A_line_whose_carbs_become_known_counts_the_portions_that_hold_them()
    {
        await ImportAsync(Rice("monday", 150, 60));
        var cup = Rice("tuesday", 1, 40, unit: "cup");
        (cup.Carbs, cup.Food!.Carbs) = (null, null);
        await ImportAsync(cup);
        var entry = await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync(e => e.ExternalEntryId == "tuesday");
        var meal = new CarbIntakeEntity { Id = Guid.CreateVersion7(), Timestamp = entry.ConsumedAt.UtcDateTime, Carbs = 45 };
        _context.CarbIntakes.Add(meal);
        await _context.SaveChangesAsync();
        await _repository.AcceptMatchAsync(entry.Id, new TreatmentFood
        {
            Id = entry.Id,
            CarbIntakeId = meal.Id,
            FoodId = entry.FoodId,
            Portions = entry.Servings,
            CarbsUnknown = true,
        });
        _context.ChangeTracker.Clear();

        await ImportAsync(Rice("tuesday", 1, 40, unit: "cup"));

        var line = await _context.TreatmentFoods.AsNoTracking().SingleAsync();
        (line.Carbs, line.CarbsUnknown, line.Portions).Should().Be((40m, false, 0.6667m));
    }

    [Fact]
    public async Task The_same_size_corrects_the_values_and_another_only_the_name()
    {
        await ImportAsync(Rice("monday", 150, 60));

        await ImportAsync(Rice("tuesday", 100, 40, name: "White rice"));
        (await FoodAsync()).Carbs.Should().Be(60);
        (await _context.Foods.AsNoTracking().SingleAsync()).Name.Should().Be("White rice");

        await ImportAsync(Rice("wednesday", 150, 50, unit: "G"));
        (await FoodAsync()).Carbs.Should().Be(50);
        (await PortionsAsync("wednesday")).Should().Be(1);
    }

    [Fact]
    public async Task A_correction_later_in_the_batch_counts_for_the_entries_before_it()
    {
        await ImportAsync(Rice("monday", 150, 120));

        await ImportAsync(Rice("tuesday", 100, 40), Rice("monday", 150, 60));

        (await PortionsAsync("tuesday")).Should().Be(0.6667m);
    }

    [Fact]
    public async Task An_entry_read_again_keeps_its_portions()
    {
        await ImportAsync(Rice("monday", 150, 60), Rice("tuesday", 100, 40));

        await ImportAsync(Rice("tuesday", 100, 40));

        (await PortionsAsync("tuesday")).Should().Be(0.6667m);
        (await FoodAsync()).Should().Be((150, "g", 60));
    }

    [Fact]
    public async Task The_carbs_compare_sizes_in_two_units()
    {
        await ImportAsync(Rice("monday", 150, 60), Rice("tuesday", 1, 30, unit: "cup"));

        (await PortionsAsync("tuesday")).Should().Be(0.5m);
    }

    [Fact]
    public async Task A_food_with_no_carbs_is_compared_by_what_it_holds_and_last_by_its_size()
    {
        await ImportAsync(Rice("a", 100, 0, energy: 800, fat: 10), Rice("b", 1, 0, unit: "piece", energy: 400, fat: 9));
        (await PortionsAsync("b")).Should().Be(0.5m);
        await ImportAsync(Rice("c", 1, 0, unit: "piece", fat: 5));
        (await PortionsAsync("c")).Should().Be(0.5m);
        await ImportAsync(Rice("d", 100, 0, protein: 20), Rice("e", 1, 0, unit: "piece", protein: 5));
        (await PortionsAsync("e")).Should().Be(0.25m);
        await ImportAsync(Rice("f", 25, 0), Rice("g", 1, 0, unit: "piece"));
        (await PortionsAsync("f")).Should().Be(0.25m);
        (await PortionsAsync("g")).Should().Be(1);
        await ImportAsync(Rice("h", 50, 0, unit: null));
        (await PortionsAsync("h")).Should().Be(0.5m, "no unit is grams");
    }

    [Fact]
    public async Task A_unit_cut_to_the_column_is_the_same_size()
    {
        var unit = new string('a', ColumnLengths.Food.Unit + 5);
        await ImportAsync(Rice("monday", 1, 60, unit: unit));

        await ImportAsync(Rice("tuesday", 1, 50, unit: unit));

        (await FoodAsync()).Carbs.Should().Be(50);
    }

    [Fact]
    public async Task A_stored_size_of_0_is_replaced()
    {
        await ImportAsync(Rice("monday", 0, 60));

        await ImportAsync(Rice("tuesday", 150, 40));

        (await FoodAsync()).Should().Be((150, "g", 40));
        (await PortionsAsync("tuesday")).Should().Be(1);
    }

    [Fact]
    public async Task A_source_that_always_names_one_size_can_change_it()
    {
        await ImportAsync(Rice("monday", 150, 60, loggedSize: false), Rice("tuesday", 100, 40, loggedSize: false));

        (await FoodAsync()).Should().Be((100, "g", 40));
        (await PortionsAsync("tuesday")).Should().Be(1);
    }
}
