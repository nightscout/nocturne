using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Health.GoogleHealth;
using Nocturne.API.Services.V4;
using Nocturne.Connectors.GoogleHealth.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Health;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Health.GoogleHealth;

[Trait("Category", "Unit")]
public sealed class GoogleHealthNutritionWriterTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Morning = new(2026, 9, 1, 7, 30, 0, TimeSpan.FromHours(10));

    private readonly SqliteConnection _connection = new("Data Source=:memory:;Foreign Keys=True");
    private NocturneDbContext _db = null!;
    private readonly Mock<IMealMatchingService> _matching = new();
    /// <summary>A person's request: the writer's own writes must still be the system's.</summary>
    private readonly AuditContext _audit = new() { SubjectId = Guid.CreateVersion7(), AuthType = nameof(AuthType.SessionCookie) };

    /// <summary>Two days after the meals unless a test moves it, so no log is imported as it was eaten.</summary>
    private readonly Clock _time = new() { Now = Morning.AddDays(2) };

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
        var tenantId = Guid.NewGuid();
        _db.Tenants.Add(new TenantEntity { Id = tenantId, Slug = "nutrition", DisplayName = "Synthetic", IsActive = true });
        await _db.SaveChangesAsync();
        _db.TenantId = tenantId;
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private GoogleHealthNutritionWriter Writer()
    {
        var factory = _db.AsFactory();
        var entries = SqliteConsumedIn.Wrap(
            new ConnectorFoodEntryRepository(factory, NullLogger<ConnectorFoodEntryRepository>.Instance, time: TimeProvider.System), _db);
        var tenant = new Mock<ITenantAccessor>();
        tenant.SetupGet(a => a.TenantId).Returns(() => _db.TenantId);
        var owners = new Mock<ITenantOwnerResolver>();
        owners.Setup(o => o.GetOwnerSubjectIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync("owner");
        return new GoogleHealthNutritionWriter(
            entries,
            new ConnectorFoodEntryService(entries, _matching.Object, TimeProvider.System, NullLogger<ConnectorFoodEntryService>.Instance),
            _matching.Object,
            Intakes(),
            new TreatmentFoodRepository(factory),
            owners.Object,
            tenant.Object,
            _audit,
            _time,
            NullLogger<GoogleHealthNutritionWriter>.Instance);
    }

    private static GoogleHealthNutritionLog Log(string id, DateTimeOffset eaten, string mealType, string food, decimal carbs) => new()
    {
        OriginalId = id,
        StartMills = eaten.ToUnixTimeMilliseconds(),
        EndMills = eaten.ToUnixTimeMilliseconds(),
        UtcOffsetMinutes = (int)eaten.Offset.TotalMinutes,
        MealType = mealType,
        FoodName = food,
        ServingAmount = 2,
        ServingUnit = "cup",
        EnergyKcal = 100,
        CarbsGrams = carbs,
        FatGrams = 3,
        ProteinGrams = 4,
        FiberGrams = 5,
        Nutrients =
        [
            new FoodNutrient { Nutrient = "PROTEIN", Amount = 4, Unit = "g" },
            new FoodNutrient { Nutrient = "DIETARY_FIBER", Amount = 5, Unit = "g" },
            new FoodNutrient { Nutrient = "SODIUM", Amount = 0.2m, Unit = "g" },
        ],
    };

    private static readonly GoogleHealthNutritionLog[] Day =
    [
        Log("a", Morning, "BREAKFAST", "Porridge", 40),
        Log("b", Morning.AddMinutes(10), "BREAKFAST", "Juice", 20),
        Log("c", Morning.AddHours(5), "LUNCH", "Sandwich", 35),
    ];

    private async Task<List<ConnectorFoodEntryEntity>> EntriesAsync() =>
        (await _db.ConnectorFoodEntries.AsNoTracking().ToListAsync()).OrderBy(e => e.ConsumedAt).ToList();

    private async Task<List<CarbIntakeEntity>> IntakesAsync() =>
        (await _db.CarbIntakes.AsNoTracking().Where(c => c.DeletedAt == null).ToListAsync()).OrderBy(c => c.Timestamp).ToList();

    private FoodLogCarbHolds Holds() => new(Intakes(), _audit);

    private CarbIntakeRepository Intakes() =>
        new(_db.AsFactory(), Mock.Of<IDuplicateLinker>(), _audit, NullLogger<CarbIntakeRepository>.Instance);

    /// <summary>A person attributes the carb entry to a bolus, sets its absorption time and corrects its carbs.</summary>
    private async Task PersonEditsAsync(Guid intakeId, Guid bolus, double carbs)
    {
        var intake = (await Intakes().GetByIdAsync(intakeId))!;
        (intake.CorrelationId, intake.AbsorptionTime, intake.Carbs) = (bolus, 180, carbs);
        _db.ChangeTracker.Clear();
        await Intakes().UpdateAsync(intakeId, intake, WriteOrigin.Live);
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task A_log_with_no_serving_has_no_serving_description()
    {
        var log = Log("a", Morning, "BREAKFAST", "Porridge", 40);
        log.ServingAmount = null;
        log.ServingUnit = null;

        await Writer().WriteAsync([log], asCarbs: false, toLoops: false, WriteOrigin.Backfill, default);

        (await EntriesAsync()).Should().ContainSingle().Which.ServingDescription.Should().BeNull();
    }

    [Fact]
    public async Task Free_text_cut_to_its_column_never_ends_on_half_a_surrogate_pair()
    {
        var log = Log("a", Morning, new string('m', ColumnLengths.ConnectorFoodEntry.MealName - 1) + "\U0001F600", new string('f', ColumnLengths.Food.Name - 1) + "\U0001F600", 40);
        log.ServingAmount = 2;
        log.ServingUnit = new string('u', ColumnLengths.ConnectorFoodEntry.ServingDescription - 3) + "\U0001F600";

        await Writer().WriteAsync([log], asCarbs: false, toLoops: false, WriteOrigin.Backfill, default);

        var entry = (await EntriesAsync()).Should().ContainSingle().Subject;
        entry.MealName.Should().Be(new string('m', ColumnLengths.ConnectorFoodEntry.MealName - 1));
        entry.ServingDescription.Should().Be("2 " + new string('u', ColumnLengths.ConnectorFoodEntry.ServingDescription - 3));
        (await _db.Foods.AsNoTracking().SingleAsync()).Name.Should().Be(new string('f', ColumnLengths.Food.Name - 1));
    }

    [Fact]
    public async Task By_default_each_log_is_a_pending_food_entry_with_every_nutrient_and_no_carbs()
    {
        var writer = Writer();

        await writer.WriteAsync(Day, asCarbs: false, toLoops: false, WriteOrigin.Backfill, default);
        await writer.WriteAsync(Day, asCarbs: false, toLoops: false, WriteOrigin.Backfill, default);

        var entries = await EntriesAsync();
        entries.Should().HaveCount(3).And.OnlyContain(e => e.Status == ConnectorFoodEntryStatus.Pending);
        entries[0].ConnectorSource.Should().Be(GoogleHealthNutritionWriter.Source);
        entries[0].MealName.Should().Be("Breakfast");
        entries[0].Carbs.Should().Be(40);
        entries[0].Fiber.Should().Be(5);
        entries[0].Servings.Should().Be(2);
        entries[0].ServingDescription.Should().Be("2 cup");
        entries[0].Energy.Should().Be(418.4m);
        entries[0].Nutrients.Should().Contain("SODIUM").And.Contain("DIETARY_FIBER");
        (await IntakesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task As_carbs_each_log_is_one_carb_entry_at_the_time_it_was_eaten_with_its_food_line()
    {
        var writer = Writer();

        await writer.WriteAsync(Day, asCarbs: true, toLoops: true, WriteOrigin.Backfill, default);
        await writer.WriteAsync(Day, asCarbs: true, toLoops: true, WriteOrigin.Backfill, default);

        var intakes = await IntakesAsync();
        var entries = await EntriesAsync();
        intakes.Select(c => (c.Carbs, c.Timestamp)).Should().Equal(
            (40d, Morning.UtcDateTime), (20d, Morning.AddMinutes(10).UtcDateTime), (35d, Morning.AddHours(5).UtcDateTime));
        intakes.Should().OnlyContain(c => c.DataSource == GoogleHealthNutritionWriter.Source);
        intakes.Select(c => c.SyncIdentifier).Should().Equal(entries.Select(e => FoodLogCarbs.Held(e.Id)));
        entries.Should().OnlyContain(e => e.Status == ConnectorFoodEntryStatus.Matched);
        entries.Select(e => e.MatchedCarbIntakeId).Should().Equal(intakes.Select(c => (Guid?)c.Id));
        var lines = await _db.TreatmentFoods.AsNoTracking().ToListAsync();
        lines.Select(l => (l.Id, l.CarbIntakeId, l.Carbs)).Should().BeEquivalentTo(
            entries.Select(e => (e.Id, e.MatchedCarbIntakeId!.Value, e.Carbs)));
    }

    [Fact]
    public async Task Two_snacks_hours_apart_are_two_carb_entries_and_a_later_snack_never_moves_an_earlier_one()
    {
        var writer = Writer();
        await writer.WriteAsync([Log("s1", Morning.AddHours(3), "SNACK", "Apple", 15)], asCarbs: true, toLoops: true, WriteOrigin.Live, default);

        await writer.WriteAsync([Log("s2", Morning.AddHours(13), "SNACK", "Biscuits", 30)], asCarbs: true, toLoops: true, WriteOrigin.Live, default);

        (await IntakesAsync()).Select(c => (c.Carbs, c.Timestamp)).Should().Equal(
            (15d, Morning.AddHours(3).UtcDateTime), (30d, Morning.AddHours(13).UtcDateTime));
    }

    [Fact]
    public async Task A_resync_keeps_what_a_person_set_on_the_carb_entry_and_the_food_lines_they_added()
    {
        var writer = Writer();
        await writer.WriteAsync(Day, asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        var porridge = (await IntakesAsync())[0];
        var bolus = Guid.CreateVersion7();
        await PersonEditsAsync(porridge.Id, bolus, carbs: 35);
        var added = new TreatmentFoodEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _db.TenantId,
            CarbIntakeId = porridge.Id,
            Portions = 1,
            Carbs = 5,
            Note = "Honey",
        };
        _db.TreatmentFoods.Add(added);
        await _db.SaveChangesAsync();

        await writer.WriteAsync(Day, asCarbs: true, toLoops: true, WriteOrigin.Live, default);

        var kept = await _db.CarbIntakes.AsNoTracking().SingleAsync(c => c.Id == porridge.Id);
        (kept.CorrelationId, kept.AbsorptionTime, kept.Carbs).Should().Be((bolus, 180, 35d));
        var porridgeEntry = (await EntriesAsync())[0];
        (await _db.TreatmentFoods.AsNoTracking().Where(l => l.CarbIntakeId == porridge.Id).Select(l => l.Id).ToListAsync())
            .Should().BeEquivalentTo([porridgeEntry.Id, added.Id]);
    }

    [Fact]
    public async Task A_resync_does_not_make_again_a_served_carb_entry_a_person_deleted()
    {
        _time.Now = Morning.AddMinutes(15);
        var writer = Writer();
        await writer.WriteAsync(Day, asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        var juice = (await IntakesAsync())[1];
        juice.SyncIdentifier.Should().EndWith(FoodLogCarbs.LiveSuffix);
        var row = await _db.CarbIntakes.SingleAsync(c => c.Id == juice.Id);
        row.DeletedAt = DateTime.UtcNow;
        _db.Entry(row).Property(NocturneDbContext.DeletedByUserProperty).CurrentValue = true;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        _time.Now = Morning.AddMinutes(30);

        await writer.WriteAsync(Day, asCarbs: true, toLoops: true, WriteOrigin.Live, default);

        (await IntakesAsync()).Select(c => c.Carbs).Should().Equal(40d, 35d);
    }

    [Fact]
    public async Task A_meal_type_changed_in_Google_renames_the_meal_and_keeps_one_carb_entry()
    {
        var writer = Writer();
        await writer.WriteAsync(Day, asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        var juice = (await IntakesAsync())[1];
        GoogleHealthNutritionLog[] moved = [Day[0], Log("b", Morning.AddMinutes(10), "SNACK", "Juice", 20), Day[2]];

        await writer.WriteAsync(moved, asCarbs: true, toLoops: true, WriteOrigin.Live, default);

        var entries = await EntriesAsync();
        entries.Select(e => e.MealName).Should().Equal("Breakfast", "Snack", "Lunch");
        (await IntakesAsync()).Should().HaveCount(3).And.ContainSingle(c => c.Id == juice.Id && c.Carbs == 20d);
    }

    /// <summary>Each log carries its own offset, so two meals on either side of a clock change keep their instants.</summary>
    [Fact]
    public async Task Each_carb_entry_is_at_the_instant_eaten_with_its_own_logs_offset()
    {
        var beforeChange = new DateTimeOffset(2026, 4, 5, 1, 30, 0, TimeSpan.FromHours(11));
        var afterChange = new DateTimeOffset(2026, 4, 5, 2, 30, 0, TimeSpan.FromHours(10));
        GoogleHealthNutritionLog[] night =
        [
            Log("x", beforeChange, "SNACK", "Toast", 15),
            Log("y", afterChange, "SNACK", "Milk", 12),
        ];

        await Writer().WriteAsync(night, asCarbs: true, toLoops: true, WriteOrigin.Backfill, default);

        (await IntakesAsync()).Select(c => (c.Timestamp, c.UtcOffset)).Should().Equal(
            (beforeChange.UtcDateTime, 660), (afterChange.UtcDateTime, 600));
    }

    [Fact]
    public async Task An_edit_in_Google_changes_what_no_person_changed_and_keeps_the_carbs_and_the_bolus_a_person_set()
    {
        var writer = Writer();
        await writer.WriteAsync(Day, asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        var porridge = (await IntakesAsync())[0];
        var bolus = Guid.CreateVersion7();
        await PersonEditsAsync(porridge.Id, bolus, carbs: 35);
        GoogleHealthNutritionLog[] edited = [Log("a", Morning.AddMinutes(5), "BREAKFAST", "Porridge", 50), .. Day[1..]];

        await writer.WriteAsync(edited, asCarbs: true, toLoops: true, WriteOrigin.Live, default);

        var kept = await _db.CarbIntakes.AsNoTracking().SingleAsync(c => c.Id == porridge.Id);
        (kept.CorrelationId, kept.AbsorptionTime, kept.Carbs, kept.Timestamp).Should().Be((bolus, 180, 35d, Morning.AddMinutes(5).UtcDateTime));
        (await _db.TreatmentFoods.AsNoTracking().SingleAsync(l => l.CarbIntakeId == porridge.Id)).Carbs.Should().Be(50);
    }

    [Fact]
    public async Task A_log_imported_within_30_minutes_of_the_meal_is_served_to_loops_and_a_later_one_is_held()
    {
        var writer = Writer();
        _time.Now = Morning.AddMinutes(25);

        await writer.WriteAsync(Day, asCarbs: true, toLoops: true, WriteOrigin.Live, default);

        var entries = await EntriesAsync();
        (await IntakesAsync()).Select(c => c.SyncIdentifier).Should().Equal(
            FoodLogCarbs.Live(entries[0].Id), FoodLogCarbs.Live(entries[1].Id), FoodLogCarbs.Held(entries[2].Id));
    }

    [Fact]
    public async Task A_log_dated_more_than_the_clock_skew_ahead_is_held_and_one_just_ahead_is_served()
    {
        var writer = Writer();
        _time.Now = Morning;

        await writer.WriteAsync(
            [Log("soon", Morning.AddMinutes(1), "SNACK", "Apple", 15), Log("later", Morning.AddMinutes(10), "SNACK", "Pear", 12)],
            asCarbs: true, toLoops: true, WriteOrigin.Live, default);

        var entries = await EntriesAsync();
        (await IntakesAsync()).Select(c => c.SyncIdentifier).Should().Equal(
            FoodLogCarbs.Live(entries[0].Id), FoodLogCarbs.Held(entries[1].Id));
    }

    [Fact]
    public async Task A_log_with_no_carbs_makes_no_carb_entry()
    {
        _time.Now = Morning.AddMinutes(5);

        await Writer().WriteAsync([Log("tea", Morning, "SNACK", "Tea", 0), Day[0]], asCarbs: true, toLoops: true, WriteOrigin.Live, default);

        (await IntakesAsync()).Select(c => c.Carbs).Should().Equal(40);
    }

    private static GoogleHealthNutritionLog Unmeasured(string id, DateTimeOffset eaten, string food) => new()
    {
        OriginalId = id,
        StartMills = eaten.ToUnixTimeMilliseconds(),
        EndMills = eaten.ToUnixTimeMilliseconds(),
        UtcOffsetMinutes = (int)eaten.Offset.TotalMinutes,
        MealType = "LUNCH",
        FoodName = food,
        Nutrients = [],
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_log_with_no_values_is_a_pending_entry_with_a_name_and_nothing_known(bool asCarbs)
    {
        await Writer().WriteAsync([Unmeasured("soup", Morning, "Soup")], asCarbs, toLoops: true, WriteOrigin.Live, default);

        var entry = (await EntriesAsync()).Single();
        (entry.FoodName, entry.Status).Should().Be(("Soup", ConnectorFoodEntryStatus.Pending));
        (entry.Carbs, entry.Protein, entry.Fat, entry.Energy).Should().Be((null, null, null, null));
        (await IntakesAsync()).Should().BeEmpty();
        (await _db.Foods.AsNoTracking().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_log_whose_carbs_become_known_gets_its_carb_entry_and_one_that_loses_them_loses_it()
    {
        var writer = Writer();
        Task Send(GoogleHealthNutritionLog log) => writer.WriteAsync([log], asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        await Send(Unmeasured("soup", Morning, "Soup"));

        await Send(Log("soup", Morning, "LUNCH", "Soup", 12));

        (await IntakesAsync()).Single().Carbs.Should().Be(12);
        (await _db.TreatmentFoods.AsNoTracking().SingleAsync()).Should().Match<TreatmentFoodEntity>(l => l.Carbs == 12 && !l.CarbsUnknown);

        await Send(Unmeasured("soup", Morning, "Soup"));

        (await IntakesAsync()).Should().BeEmpty();
        (await _db.TreatmentFoods.AsNoTracking().AnyAsync()).Should().BeFalse();
        (await EntriesAsync()).Single().Status.Should().Be(ConnectorFoodEntryStatus.Pending);
    }

    [Fact]
    public async Task A_served_carb_entry_whose_fat_was_stored_as_0_for_unknown_stays_served()
    {
        _time.Now = Morning.AddMinutes(5);
        var writer = Writer();
        var log = Unmeasured("toast", Morning, "Toast");
        log.CarbsGrams = 30;
        await writer.WriteAsync([log], asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        await _db.ConnectorFoodEntries.ExecuteUpdateAsync(
            s => s.SetProperty(e => e.Fat, 0m).SetProperty(e => e.Protein, 0m).SetProperty(e => e.Energy, 0m));
        await _db.CarbIntakes.ExecuteUpdateAsync(s => s.SetProperty(c => c.FatGrams, 0d).SetProperty(c => c.ProteinGrams, 0d));
        _db.ChangeTracker.Clear();
        var served = (await IntakesAsync()).Single().Id;

        await writer.WriteAsync([log], asCarbs: true, toLoops: true, WriteOrigin.Live, default);

        (await IntakesAsync()).Should().ContainSingle().Which.Id.Should().Be(served);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_log_whose_carbs_become_known_gets_its_own_carb_entry_only_when_no_other_holds_it(bool stillLinked)
    {
        var writer = Writer();
        await writer.WriteAsync([Unmeasured("soup", Morning, "Soup")], asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        var soup = (await EntriesAsync()).Single().Id;
        var pump = new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _db.TenantId,
            Timestamp = Morning.UtcDateTime,
            Carbs = 48,
            DataSource = "loop",
        };
        _db.CarbIntakes.Add(pump);
        if (stillLinked)
            _db.TreatmentFoods.Add(new TreatmentFoodEntity { Id = soup, TenantId = _db.TenantId, CarbIntakeId = pump.Id, CarbsUnknown = true });
        await _db.SaveChangesAsync();
        await _db.ConnectorFoodEntries.ExecuteUpdateAsync(s => s
            .SetProperty(e => e.Status, ConnectorFoodEntryStatus.Matched)
            .SetProperty(e => e.MatchedCarbIntakeId, pump.Id));
        _db.ChangeTracker.Clear();

        await writer.WriteAsync([Log("soup", Morning, "LUNCH", "Soup", 12)], asCarbs: true, toLoops: true, WriteOrigin.Live, default);

        (await IntakesAsync()).Select(c => c.Carbs).Should().BeEquivalentTo(stillLinked ? new[] { 48d } : [48d, 12d]);
        (await _db.TreatmentFoods.AsNoTracking().SingleAsync()).Carbs.Should().Be(12);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task A_log_that_waits_for_a_match_gets_no_carb_entry_while_a_meal_still_has_its_food(bool stillInTheMeal, int intakes)
    {
        var writer = Writer();
        await writer.WriteAsync([Unmeasured("soup", Morning, "Soup")], asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        var pump = new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _db.TenantId,
            Timestamp = Morning.UtcDateTime,
            Carbs = 48,
            DataSource = "loop",
        };
        _db.CarbIntakes.Add(pump);
        if (stillInTheMeal)
            _db.TreatmentFoods.Add(new TreatmentFoodEntity
            {
                Id = (await EntriesAsync()).Single().Id,
                TenantId = _db.TenantId,
                CarbIntakeId = pump.Id,
                CarbsUnknown = true,
            });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        await writer.WriteAsync([Log("soup", Morning, "LUNCH", "Soup", 12)], asCarbs: true, toLoops: true, WriteOrigin.Live, default);

        (await IntakesAsync()).Should().HaveCount(intakes);
    }

    [Fact]
    public async Task A_log_linked_to_the_carb_entry_of_another_log_never_changes_or_removes_it()
    {
        var writer = Writer();
        await writer.WriteAsync([Day[0], Unmeasured("soup", Morning.AddHours(1), "Soup")], asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        var porridge = (await IntakesAsync()).Single();
        var soup = (await EntriesAsync()).Single(e => e.FoodName == "Soup").Id;
        await _db.ConnectorFoodEntries.Where(e => e.Id == soup).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.Status, ConnectorFoodEntryStatus.Matched)
            .SetProperty(e => e.MatchedCarbIntakeId, porridge.Id));
        _db.ChangeTracker.Clear();

        await writer.WriteAsync([Log("soup", Morning.AddHours(1), "LUNCH", "Soup", 12)], asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        await writer.ReconcileAsync(Morning.AddMinutes(30), Morning.AddHours(2), new HashSet<string>(), default);

        (await IntakesAsync()).Should().ContainSingle().Which.Should().Match<CarbIntakeEntity>(c => c.Id == porridge.Id && c.Carbs == 40);
    }

    [Fact]
    public async Task A_log_imported_as_it_was_eaten_is_held_while_meals_are_not_sent_to_the_loop()
    {
        _time.Now = Morning.AddMinutes(5);

        await Writer().WriteAsync(Day[..1], asCarbs: true, toLoops: false, WriteOrigin.Live, default);

        var entry = (await EntriesAsync()).Single();
        (await IntakesAsync()).Select(c => (c.SyncIdentifier, c.Carbs)).Should().Equal((FoodLogCarbs.Held(entry.Id), 40d));
    }

    [Fact]
    public async Task Stopping_meals_to_the_loop_deletes_each_served_entry_for_loops_and_keeps_its_carbs_held()
    {
        var writer = Writer();
        _time.Now = Morning.AddMinutes(15);
        await writer.WriteAsync(Day[..2], asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        var served = await IntakesAsync();
        served.Should().OnlyContain(c => c.SyncIdentifier!.EndsWith(FoodLogCarbs.LiveSuffix));
        _db.ChangeTracker.Clear();

        (await writer.HoldServedAsync(default)).Should().Be(2);

        var gone = await _db.CarbIntakes.IgnoreQueryFilters().AsNoTracking()
            .Where(c => served.Select(s => s.Id).Contains(c.Id)).ToListAsync();
        gone.Should().HaveCount(2).And.OnlyContain(c => c.DeletedAt != null, "a loop that read them takes the deletes as removals");
        var entries = await EntriesAsync();
        var held = await IntakesAsync();
        held.Select(c => (c.SyncIdentifier, c.Carbs)).Should().Equal(
            (FoodLogCarbs.Held(entries[0].Id), 40d), (FoodLogCarbs.Held(entries[1].Id), 20d));
        entries.Select(e => e.MatchedCarbIntakeId).Should().Equal(held.Select(c => (Guid?)c.Id));
        (await _db.MutationAuditLog.AsNoTracking().Where(a => a.ActorSubjectId == _audit.SubjectId).ToListAsync())
            .Should().ContainSingle(a => a.Action == "bulk_delete", "the person who stopped sending meals is named once");

        _time.Now = Morning.AddMinutes(20);
        await writer.WriteAsync(Day[..2], asCarbs: true, toLoops: false, WriteOrigin.Live, default);

        (await IntakesAsync()).Select(c => c.Id).Should().Equal(held.Select(c => c.Id), "a resync keeps them held");
    }

    /// <summary>A sync that read the choice before a save in another process turned it off wrote a served entry.</summary>
    [Fact]
    public async Task Enforcing_the_saved_form_holds_a_served_entry_written_after_meals_stopped_going_to_the_loop()
    {
        var writer = Writer();
        _time.Now = Morning.AddMinutes(5);
        await writer.WriteAsync(Day[..1], asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        var served = (await IntakesAsync()).Single();

        await writer.EnforceFormAsync(asCarbs: true, toLoops: false, default);

        (await _db.CarbIntakes.IgnoreQueryFilters().AsNoTracking().SingleAsync(c => c.Id == served.Id)).DeletedAt.Should().NotBeNull();
        var entry = (await EntriesAsync()).Single();
        (await IntakesAsync()).Select(c => c.SyncIdentifier).Should().Equal(FoodLogCarbs.Held(entry.Id));
    }

    [Fact]
    public async Task Enforcing_the_saved_form_removes_carb_entries_written_after_meals_stopped_counting_as_carbs()
    {
        var writer = Writer();
        _time.Now = Morning.AddMinutes(5);
        await writer.WriteAsync(Day, asCarbs: true, toLoops: true, WriteOrigin.Live, default);

        await writer.EnforceFormAsync(asCarbs: false, toLoops: false, default);

        (await IntakesAsync()).Should().BeEmpty();
        (await EntriesAsync()).Should().OnlyContain(e => e.Status == ConnectorFoodEntryStatus.Pending && e.MatchedCarbIntakeId == null);
    }

    [Fact]
    public async Task Enforcing_the_form_already_kept_changes_nothing()
    {
        var writer = Writer();
        _time.Now = Morning.AddMinutes(5);
        await writer.WriteAsync(Day, asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        var served = await IntakesAsync();

        await writer.EnforceFormAsync(asCarbs: true, toLoops: true, default);
        (await IntakesAsync()).Select(c => (c.Id, c.SyncIdentifier)).Should().Equal(served.Select(c => (c.Id, c.SyncIdentifier)));

        await writer.EnforceFormAsync(asCarbs: true, toLoops: false, default);
        var held = await IntakesAsync();
        await writer.EnforceFormAsync(asCarbs: true, toLoops: false, default);

        (await IntakesAsync()).Select(c => c.Id).Should().Equal(held.Select(c => c.Id));
        (await _db.MutationAuditLog.AsNoTracking().Where(a => a.ActorSubjectId == _audit.SubjectId).ToListAsync())
            .Should().BeEmpty("the pass is the system's, not a person's removal");
    }

    [Fact]
    public async Task A_log_read_again_after_its_first_import_never_becomes_served()
    {
        var writer = Writer();
        await writer.WriteAsync(Day, asCarbs: false, toLoops: false, WriteOrigin.Live, default);
        await writer.SwitchAsync(asCarbs: true, default);
        _time.Now = Morning.AddMinutes(5);

        await writer.WriteAsync(Day, asCarbs: true, toLoops: true, WriteOrigin.Live, default);

        (await IntakesAsync()).Should().OnlyContain(c => c.SyncIdentifier!.EndsWith(FoodLogCarbs.HeldSuffix));
    }

    [Fact]
    public async Task A_served_log_changed_in_Google_is_deleted_for_loops_and_held_with_the_change_and_the_persons_link()
    {
        var writer = Writer();
        _time.Now = Morning.AddMinutes(5);
        await writer.WriteAsync(Day[..1], asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        var served = (await IntakesAsync()).Single();
        var bolus = Guid.CreateVersion7();
        await _db.CarbIntakes.Where(c => c.Id == served.Id).ExecuteUpdateAsync(set => set.SetProperty(c => c.CorrelationId, bolus));
        _time.Now = Morning.AddHours(1);

        await writer.WriteAsync([Log("a", Morning, "BREAKFAST", "Porridge", 55)], asCarbs: true, toLoops: true, WriteOrigin.Live, default);

        (await _db.CarbIntakes.IgnoreQueryFilters().AsNoTracking().SingleAsync(c => c.Id == served.Id)).DeletedAt.Should().NotBeNull();
        var held = (await IntakesAsync()).Single();
        var entry = (await EntriesAsync()).Single();
        (held.SyncIdentifier, held.Carbs, held.CorrelationId).Should().Be((FoodLogCarbs.Held(entry.Id), 55d, bolus));
        entry.MatchedCarbIntakeId.Should().Be(held.Id);
        (await _db.TreatmentFoods.AsNoTracking().SingleAsync()).Should().Match<TreatmentFoodEntity>(l => l.CarbIntakeId == held.Id && l.Carbs == 55);
    }

    [Fact]
    public async Task A_served_carb_entry_a_person_edited_is_held_on_the_next_read()
    {
        var writer = Writer();
        _time.Now = Morning.AddMinutes(5);
        await writer.WriteAsync(Day[..1], asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        var served = (await IntakesAsync()).Single();
        await _db.CarbIntakes.Where(c => c.Id == served.Id).ExecuteUpdateAsync(set => set.SetProperty(c => c.Carbs, 30d));

        await writer.WriteAsync(Day[..1], asCarbs: true, toLoops: true, WriteOrigin.Live, default);

        var held = (await IntakesAsync()).Single();
        (held.Id == served.Id, held.SyncIdentifier!.EndsWith(FoodLogCarbs.HeldSuffix), held.Carbs).Should().Be((false, true, 30d));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_held_copy_of_a_served_entry_a_person_edited_keeps_their_carbs_when_Google_changes_them(bool heldByTheEdit)
    {
        var writer = Writer();
        _time.Now = Morning.AddMinutes(5);
        await writer.WriteAsync(Day[..1], asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        var served = (await Intakes().GetByIdAsync((await IntakesAsync()).Single().Id))!;
        served.Carbs = 30;
        if (heldByTheEdit)
        {
            await Holds().HoldAsync((await Intakes().GetByIdAsync(served.Id))!, served, WriteOrigin.Live, default);
        }
        else
        {
            await Intakes().UpdateAsync(served.Id, served, WriteOrigin.Live);
        }

        _db.ChangeTracker.Clear();
        GoogleHealthNutritionLog[] changed = [Log("a", Morning.AddMinutes(5), "BREAKFAST", "Porridge", 55)];
        await writer.WriteAsync(changed, asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        await writer.WriteAsync(
            [Log("a", Morning.AddMinutes(9), "BREAKFAST", "Porridge", 60)], asCarbs: true, toLoops: true, WriteOrigin.Live, default);

        var held = (await IntakesAsync()).Single();
        (held.SyncIdentifier!.EndsWith(FoodLogCarbs.HeldSuffix), held.Carbs, held.Timestamp)
            .Should().Be((true, 30d, Morning.AddMinutes(9).UtcDateTime));
    }

    [Fact]
    public async Task A_served_carb_entry_held_for_a_persons_edit_is_written_again_when_meals_count_as_carbs_again()
    {
        var writer = Writer();
        _time.Now = Morning.AddMinutes(25);
        await writer.WriteAsync([Day[0]], asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        var served = (await Intakes().GetByIdAsync((await IntakesAsync()).Single().Id))!;
        var edited = FoodLogCarbHolds.CopyOf(served);
        edited.Carbs = 45;

        (await Holds().HoldAsync(served, edited, WriteOrigin.Live, default))!.Carbs.Should().Be(45);
        (await _db.CarbIntakes.IgnoreQueryFilters().AsNoTracking().Where(c => c.Id == served.Id)
                .Select(c => EF.Property<bool>(c, NocturneDbContext.DeletedByUserProperty)).SingleAsync())
            .Should().BeFalse("the person edited the entry and deleted nothing");

        await writer.SwitchAsync(asCarbs: false, default);
        await writer.WriteAsync([Day[0]], asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        (await IntakesAsync()).Should().ContainSingle();
    }

    /// <summary>
    /// A served entry a person edited, whose held copy they then deleted, and restored in the form loops read: the
    /// log is live again under one form, and deleted by a person under the other.
    /// </summary>
    private async Task<(Guid Restored, Guid Entry)> RestoredServedEntryAsync(GoogleHealthNutritionWriter writer)
    {
        _time.Now = Morning.AddMinutes(5);
        await writer.WriteAsync(Day[..1], asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        var served = (await Intakes().GetByIdAsync((await IntakesAsync()).Single().Id))!;
        var edited = FoodLogCarbHolds.CopyOf(served);
        edited.Carbs = 45;
        var held = (await Holds().HoldAsync(served, edited, WriteOrigin.Live, default))!;
        _db.ChangeTracker.Clear();
        await Intakes().DeleteAsync(held.Id, WriteOrigin.Live);
        _db.ChangeTracker.Clear();
        await _db.CarbIntakes.IgnoreQueryFilters().Where(c => c.Id == held.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => EF.Property<bool>(c, NocturneDbContext.DeletedByUserProperty), true));
        await Intakes().RestoreAsync(served.Id, WriteOrigin.Live);
        _db.ChangeTracker.Clear();
        (await IntakesAsync()).Select(c => c.Id).Should().Equal(served.Id);
        return (served.Id, (await EntriesAsync()).Single().Id);
    }

    /// <summary>A delete of another connector's data left it, and names the intake whose food line the entry had.</summary>
    [Fact]
    public async Task What_a_delete_left_of_a_matched_entry_follows_the_food_lines_to_the_held_copy()
    {
        _time.Now = Morning.AddMinutes(5);
        await Writer().WriteAsync(Day[..1], asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        var served = (await Intakes().GetByIdAsync((await IntakesAsync()).Single().Id))!;
        _db.ConnectorFoodEntries.Add(new ConnectorFoodEntryEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _db.TenantId,
            ConnectorSource = "myfitnesspal-connector",
            ExternalEntryId = "left",
            Status = ConnectorFoodEntryStatus.Deleted,
            MatchedCarbIntakeId = served.Id,
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var held = (await Holds().HoldAsync(served, FoodLogCarbHolds.CopyOf(served), WriteOrigin.Live, default))!;

        _db.ChangeTracker.Clear();
        (await _db.ConnectorFoodEntries.SingleAsync(e => e.ExternalEntryId == "left")).MatchedCarbIntakeId.Should().Be(held.Id);
    }

    [Fact]
    public async Task A_change_in_Google_of_a_restored_served_entry_is_held_though_a_person_deleted_the_held_copy_before()
    {
        var writer = Writer();
        var (restored, entry) = await RestoredServedEntryAsync(writer);

        await writer.WriteAsync([Log("a", Morning, "BREAKFAST", "Porridge", 50)], asCarbs: true, toLoops: true, WriteOrigin.Live, default);

        var held = (await IntakesAsync()).Should().ContainSingle().Subject;
        (held.Id == restored, held.SyncIdentifier, held.Carbs).Should().Be((false, FoodLogCarbs.Held(entry), 50d));
        (await EntriesAsync()).Single().MatchedCarbIntakeId.Should().Be(held.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_restored_served_entry_is_written_again_when_meals_count_as_carbs_again(bool edited)
    {
        var writer = Writer();
        var (restored, _) = await RestoredServedEntryAsync(writer);
        if (edited)
        {
            var served = (await Intakes().GetByIdAsync(restored))!;
            var edit = FoodLogCarbHolds.CopyOf(served);
            edit.Carbs = 50;
            await Holds().HoldAsync(served, edit, WriteOrigin.Live, default);
            _db.ChangeTracker.Clear();
        }

        await writer.SwitchAsync(asCarbs: false, default);
        await writer.WriteAsync(Day[..1], asCarbs: true, toLoops: true, WriteOrigin.Live, default);

        (await IntakesAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task Stopping_meals_to_the_loop_holds_a_restored_served_entry_though_a_person_deleted_the_held_copy_before()
    {
        var writer = Writer();
        var (_, entry) = await RestoredServedEntryAsync(writer);

        await writer.HoldServedAsync(default);

        (await IntakesAsync()).Select(c => (c.SyncIdentifier, c.Carbs)).Should().Equal((FoodLogCarbs.Held(entry), 40d));
    }

    [Fact]
    public async Task A_served_log_deleted_in_Google_deletes_its_carb_entry()
    {
        var writer = Writer();
        _time.Now = Morning.AddMinutes(5);
        await writer.WriteAsync(Day[..1], asCarbs: true, toLoops: true, WriteOrigin.Live, default);
        var served = (await IntakesAsync()).Single();

        await writer.ReconcileAsync(Morning.AddHours(-1), Morning.AddDays(1), new HashSet<string>(StringComparer.Ordinal), default);

        (await _db.CarbIntakes.IgnoreQueryFilters().AsNoTracking().SingleAsync(c => c.Id == served.Id)).DeletedAt.Should().NotBeNull();
        (await IntakesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_log_deleted_in_Google_is_withdrawn_and_its_carb_entry_removed()
    {
        var writer = Writer();
        await writer.WriteAsync(Day, asCarbs: true, toLoops: true, WriteOrigin.Backfill, default);
        var present = new HashSet<string>(
            Day.Where(l => l.OriginalId != "b").Select(GoogleHealthClient.NutritionKey),
            StringComparer.Ordinal);

        await writer.ReconcileAsync(Morning.AddHours(-1), Morning.AddDays(1), present, default);

        (await IntakesAsync()).Select(c => c.Carbs).Should().Equal(40d, 35d);
        (await _db.TreatmentFoods.AsNoTracking().CountAsync()).Should().Be(2);
        (await EntriesAsync()).Count(e => e.Status == ConnectorFoodEntryStatus.Deleted).Should().Be(1);
    }

    [Fact]
    public async Task A_dismissed_log_deleted_in_Google_stays_dismissed()
    {
        var writer = Writer();
        await writer.WriteAsync(Day, asCarbs: false, toLoops: false, WriteOrigin.Backfill, default);
        var juice = (await EntriesAsync())[1];
        await _db.ConnectorFoodEntries.Where(e => e.Id == juice.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(e => e.Status, ConnectorFoodEntryStatus.Standalone));

        await writer.ReconcileAsync(Morning.AddHours(-1), Morning.AddDays(1), new HashSet<string>(StringComparer.Ordinal), default);

        (await EntriesAsync()).Select(e => e.Status).Should().Equal(
            ConnectorFoodEntryStatus.Deleted, ConnectorFoodEntryStatus.Standalone, ConnectorFoodEntryStatus.Deleted);
    }

    [Fact]
    public async Task A_carb_entry_of_a_food_log_is_never_offered_as_the_meal_of_another_food_log()
    {
        var writer = Writer();
        await writer.WriteAsync(Day, asCarbs: true, toLoops: true, WriteOrigin.Backfill, default);
        var pump = new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _db.TenantId,
            Timestamp = Morning.UtcDateTime,
            Carbs = 40,
            DataSource = "loop",
        };
        _db.CarbIntakes.Add(pump);
        await _db.SaveChangesAsync();

        var candidates = await Intakes().GetMealCandidatesAsync(Morning.AddHours(-1).UtcDateTime, Morning.AddDays(1).UtcDateTime, demo: false);

        candidates.Select(c => c.Id).Should().Equal(pump.Id);
    }

    [Fact]
    public async Task Leaving_carbs_deletes_the_carb_entries_and_returns_the_logs_to_pending()
    {
        var writer = Writer();
        await writer.WriteAsync(Day, asCarbs: true, toLoops: true, WriteOrigin.Backfill, default);

        await writer.SwitchAsync(asCarbs: false, default);

        (await IntakesAsync()).Should().BeEmpty();
        (await _db.TreatmentFoods.AsNoTracking().CountAsync()).Should().Be(0);
        (await EntriesAsync()).Should().HaveCount(3).And.OnlyContain(e => e.Status == ConnectorFoodEntryStatus.Pending && e.MatchedCarbIntakeId == null);

        await writer.WriteAsync(Day, asCarbs: true, toLoops: true, WriteOrigin.Backfill, default);
        (await IntakesAsync()).Should().HaveCount(3);
    }

    [Fact]
    public async Task Leaving_carbs_records_one_removal_for_the_person_and_none_of_the_deletes_as_theirs()
    {
        var writer = Writer();
        await writer.WriteAsync(Day, asCarbs: true, toLoops: true, WriteOrigin.Backfill, default);

        await writer.SwitchAsync(asCarbs: false, default);

        var audit = await _db.MutationAuditLog.AsNoTracking().Where(a => a.EntityType == "CarbIntake").ToListAsync();
        audit.Should().HaveCount(2).And.OnlyContain(a => a.Action == "bulk_delete" && a.ChangesJson!.Contains("\"count\":3"));
        audit.Should().ContainSingle(a => a.ActorSubjectId == _audit.SubjectId, "only the switch is the person's");
        audit.Should().ContainSingle(a => a.ActorSubjectId == null, "the deletes are the system's");
        (await _db.CarbIntakes.IgnoreQueryFilters().AsNoTracking()
                .Select(c => EF.Property<bool>(c, NocturneDbContext.DeletedByUserProperty)).ToListAsync())
            .Should().OnlyContain(byUser => !byUser, "a switch back to carbs writes the entries again");
    }

    [Fact]
    public async Task Leaving_carbs_returns_a_log_to_pending_whose_carb_entry_a_person_deleted()
    {
        var writer = Writer();
        await writer.WriteAsync(Day, asCarbs: true, toLoops: true, WriteOrigin.Backfill, default);
        var juice = (await IntakesAsync())[1];
        await _db.CarbIntakes.Where(c => c.Id == juice.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.DeletedAt, DateTime.UtcNow));

        await writer.SwitchAsync(asCarbs: false, default);

        (await EntriesAsync()).Should().OnlyContain(e => e.Status == ConnectorFoodEntryStatus.Pending && e.MatchedCarbIntakeId == null);
    }

    [Fact]
    public async Task Purge_removes_every_entry_and_carb_entry_it_stored()
    {
        var writer = Writer();
        await writer.WriteAsync(Day, asCarbs: true, toLoops: true, WriteOrigin.Backfill, default);

        await writer.PurgeAsync(default);

        (await EntriesAsync()).Should().BeEmpty();
        (await IntakesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_delete_that_keeps_data_out_is_not_imported_again()
    {
        var writer = Writer();
        await writer.WriteAsync(Day, asCarbs: false, toLoops: false, WriteOrigin.Backfill, default);

        (await writer.DeleteAsync(allowReimport: false, default)).Should().Be(3);
        await writer.WriteAsync(Day, asCarbs: false, toLoops: false, WriteOrigin.Backfill, default);
        (await EntriesAsync()).Should().BeEmpty();

        await writer.DeleteAsync(allowReimport: true, default);
        await writer.WriteAsync(Day, asCarbs: false, toLoops: false, WriteOrigin.Backfill, default);
        (await EntriesAsync()).Should().HaveCount(3);
    }
}

/// <summary>
/// Answers <see cref="IConnectorFoodEntryRepository.GetBySourceConsumedInAsync"/> by filtering on the
/// client, because SQLite cannot compare <see cref="DateTimeOffset"/> columns; every other call goes to
/// the real repository.
/// </summary>
public class SqliteConsumedIn : DispatchProxy
{
    private IConnectorFoodEntryRepository _inner = null!;
    private NocturneDbContext _db = null!;

    public static IConnectorFoodEntryRepository Wrap(IConnectorFoodEntryRepository inner, NocturneDbContext db)
    {
        var proxy = Create<IConnectorFoodEntryRepository, SqliteConsumedIn>();
        var self = (SqliteConsumedIn)(object)proxy;
        self._inner = inner;
        self._db = db;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name != nameof(IConnectorFoodEntryRepository.GetBySourceConsumedInAsync))
            return method.Invoke(_inner, args);
        return ConsumedInAsync((string)args![0]!, (DateTimeOffset)args[1]!, (DateTimeOffset)args[2]!);
    }

    private async Task<IReadOnlyList<ConnectorFoodEntry>> ConsumedInAsync(string source, DateTimeOffset from, DateTimeOffset to)
    {
        var ids = (await _db.ConnectorFoodEntries.AsNoTracking()
                .Where(e => e.ConnectorSource == source && e.Status != ConnectorFoodEntryStatus.Deleted)
                .ToListAsync())
            .Where(e => e.ConsumedAt >= from && e.ConsumedAt < to)
            .Select(e => e.Id);
        return await _inner.GetByIdsAsync(ids);
    }
}
