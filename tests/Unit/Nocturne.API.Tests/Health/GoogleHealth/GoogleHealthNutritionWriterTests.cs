using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Health.GoogleHealth;
using Nocturne.Connectors.GoogleHealth.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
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
            new ConnectorFoodEntryRepository(factory, NullLogger<ConnectorFoodEntryRepository>.Instance), _db);
        var tenant = new Mock<ITenantAccessor>();
        tenant.SetupGet(a => a.TenantId).Returns(() => _db.TenantId);
        var owners = new Mock<ITenantOwnerResolver>();
        owners.Setup(o => o.GetOwnerSubjectIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync("owner");
        var audit = new TestAuditActor();
        return new GoogleHealthNutritionWriter(
            entries,
            new ConnectorFoodEntryService(entries, _matching.Object, TimeProvider.System, NullLogger<ConnectorFoodEntryService>.Instance),
            _matching.Object,
            new CarbIntakeRepository(factory, Mock.Of<IDuplicateLinker>(), audit, NullLogger<CarbIntakeRepository>.Instance),
            new TreatmentFoodRepository(factory),
            owners.Object,
            tenant.Object,
            audit,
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

    [Fact]
    public async Task By_default_each_log_is_a_pending_food_entry_with_every_nutrient_and_no_carbs()
    {
        var writer = Writer();

        await writer.WriteAsync(Day, asCarbs: false, WriteOrigin.Backfill, default);
        await writer.WriteAsync(Day, asCarbs: false, WriteOrigin.Backfill, default);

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
    public async Task As_carbs_each_meal_type_and_day_is_one_carb_entry_with_a_food_line_per_log()
    {
        var writer = Writer();

        await writer.WriteAsync(Day, asCarbs: true, WriteOrigin.Backfill, default);
        await writer.WriteAsync(Day, asCarbs: true, WriteOrigin.Backfill, default);

        var intakes = await IntakesAsync();
        intakes.Select(c => (c.Carbs, c.SyncIdentifier)).Should().Equal(
            (60d, "googlehealth-meal:2026-09-01:BREAKFAST"),
            (35d, "googlehealth-meal:2026-09-01:LUNCH"));
        intakes.Should().OnlyContain(c => c.DataSource == GoogleHealthNutritionWriter.Source);
        var lines = await _db.TreatmentFoods.AsNoTracking().ToListAsync();
        lines.Should().HaveCount(3);
        lines.Where(l => l.CarbIntakeId == intakes[0].Id).Select(l => l.Carbs).Should().BeEquivalentTo([40m, 20m]);
        (await EntriesAsync()).Should().OnlyContain(e => e.Status == ConnectorFoodEntryStatus.Matched && e.MatchedCarbIntakeId != null);
    }

    [Fact]
    public async Task A_log_deleted_in_Google_is_withdrawn_and_its_meal_recomputed()
    {
        var writer = Writer();
        await writer.WriteAsync(Day, asCarbs: true, WriteOrigin.Backfill, default);
        var present = new HashSet<string>(
            Day.Where(l => l.OriginalId != "b").Select(GoogleHealthClient.NutritionKey),
            StringComparer.Ordinal);

        await writer.ReconcileAsync(Morning.AddHours(-1), Morning.AddDays(1), present, default);

        (await IntakesAsync()).Select(c => c.Carbs).Should().Equal(40d, 35d);
        (await _db.TreatmentFoods.AsNoTracking().CountAsync()).Should().Be(2);
        (await EntriesAsync()).Count(e => e.Status == ConnectorFoodEntryStatus.Deleted).Should().Be(1);
    }

    [Fact]
    public async Task Leaving_carbs_deletes_the_carb_entries_and_returns_the_logs_to_pending()
    {
        var writer = Writer();
        await writer.WriteAsync(Day, asCarbs: true, WriteOrigin.Backfill, default);

        await writer.SwitchAsync(asCarbs: false, default);

        (await IntakesAsync()).Should().BeEmpty();
        (await _db.TreatmentFoods.AsNoTracking().CountAsync()).Should().Be(0);
        (await EntriesAsync()).Should().HaveCount(3).And.OnlyContain(e => e.Status == ConnectorFoodEntryStatus.Pending && e.MatchedCarbIntakeId == null);

        await writer.WriteAsync(Day, asCarbs: true, WriteOrigin.Backfill, default);
        (await IntakesAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task Purge_removes_every_entry_and_carb_entry_it_stored()
    {
        var writer = Writer();
        await writer.WriteAsync(Day, asCarbs: true, WriteOrigin.Backfill, default);

        await writer.PurgeAsync(default);

        (await EntriesAsync()).Should().BeEmpty();
        (await IntakesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_delete_that_keeps_data_out_is_not_imported_again()
    {
        var writer = Writer();
        await writer.WriteAsync(Day, asCarbs: false, WriteOrigin.Backfill, default);

        (await writer.DeleteAsync(allowReimport: false, default)).Should().Be(3);
        await writer.WriteAsync(Day, asCarbs: false, WriteOrigin.Backfill, default);
        (await EntriesAsync()).Should().BeEmpty();

        await writer.DeleteAsync(allowReimport: true, default);
        await writer.WriteAsync(Day, asCarbs: false, WriteOrigin.Backfill, default);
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
