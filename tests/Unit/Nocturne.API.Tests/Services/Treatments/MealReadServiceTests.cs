using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Platform;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Core.Contracts.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// Exercises <see cref="MealReadService"/> over the real carb intake and bolus repositories on an
/// in-memory SQLite database with directly seeded entities.
/// </summary>
[Trait("Category", "Unit")]
public class MealReadServiceTests : IDisposable
{
    private static readonly Guid TestTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;
    private readonly Mock<ITreatmentFoodService> _foodServiceMock = new();
    private readonly Mock<IDemoModeService> _demoModeMock = new();
    private readonly MealReadService _service;

    public MealReadServiceTests()
    {
        _db = TestDbContextFactory.CreateSqlite();

        _dbContext = _db.CreateContext(TestTenantId);
        _dbContext.Tenants.Add(new TenantEntity { Id = TestTenantId, Slug = "test" });
        _dbContext.SaveChanges();

        _demoModeMock.Setup(m => m.IsEnabled).Returns(false);
        _foodServiceMock
            .Setup(f => f.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<TreatmentFood>());

        var contexts = new TestNocturneDbContextFactory(_dbContext);
        var linker = Mock.Of<IDuplicateLinker>();
        var audit = new AuditContext();
        _service = new MealReadService(
            new CarbIntakeRepository(contexts, linker, audit, NullLogger<CarbIntakeRepository>.Instance),
            new BolusRepository(contexts, linker, audit, NullLogger<BolusRepository>.Instance),
            _foodServiceMock.Object,
            _connectorEntries.Object,
            new DemoReadScope(_demoModeMock.Object, new SettableTenantAccessor()),
            TimeProvider.System);
    }

    private readonly Mock<IConnectorFoodEntryRepository> _connectorEntries = MatchedTo();

    private static Mock<IConnectorFoodEntryRepository> MatchedTo(params ConnectorFoodEntry[] matched)
    {
        var entries = new Mock<IConnectorFoodEntryRepository>();
        entries
            .Setup(r => r.GetMatchedToAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(matched);
        return entries;
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _db.Dispose();
    }

    private async Task<MealEvent[]> GetMeals(DateTime from, DateTime to, bool? attributed = null) =>
        (await _service.GetMealsAsync(from, to, attributed)).ToArray();

    private CarbIntakeEntity SeedCarbIntake(
        DateTime timestamp,
        double carbs,
        Guid? correlationId = null,
        string? dataSource = "nocturne-web")
    {
        var entity = new CarbIntakeEntity
        {
            TenantId = TestTenantId,
            Id = Guid.CreateVersion7(),
            Timestamp = timestamp,
            Carbs = carbs,
            CorrelationId = correlationId,
            DataSource = dataSource,
        };
        _dbContext.CarbIntakes.Add(entity);
        _dbContext.SaveChanges();
        return entity;
    }

    private BolusEntity SeedBolus(
        DateTime timestamp,
        double insulin,
        Guid? correlationId = null,
        string? dataSource = "nocturne-web")
    {
        var entity = new BolusEntity
        {
            TenantId = TestTenantId,
            Id = Guid.CreateVersion7(),
            Timestamp = timestamp,
            Insulin = insulin,
            CorrelationId = correlationId,
            DataSource = dataSource,
            BolusKind = "Manual",
        };
        _dbContext.Boluses.Add(entity);
        _dbContext.SaveChanges();
        return entity;
    }

    [Fact]
    public async Task CarbIntakesCarryTheLabelOfTheirFoodLines()
    {
        var now = DateTime.UtcNow;
        var labelled = SeedCarbIntake(now.AddHours(-2), 20);
        var plain = SeedCarbIntake(now.AddHours(-1), 10);
        _foodServiceMock
            .Setup(f => f.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new TreatmentFood { CarbIntakeId = labelled.Id, FoodName = "Rice" },
                new TreatmentFood { CarbIntakeId = labelled.Id, Note = "taco" },
            ]);

        var events = await GetMeals(now.AddHours(-12), now);

        events.SelectMany(e => e.CarbIntakes).ToDictionary(c => c.Id, c => c.FoodType)
            .Should().Equal(new Dictionary<Guid, string?> { [labelled.Id] = "Rice, taco", [plain.Id] = null });
    }

    [Fact]
    public async Task A_meal_carries_the_connector_food_entries_matched_to_its_carb_entries_in_the_order_eaten()
    {
        var now = DateTime.UtcNow;
        var carbs = SeedCarbIntake(now.AddHours(-1), 30);
        var unmatched = SeedCarbIntake(now.AddHours(-3), 10);
        ConnectorFoodEntry Entry(string id, int minutesAgo) => new()
        {
            Id = Guid.CreateVersion7(),
            ConnectorSource = "google-health",
            ExternalEntryId = id,
            ConsumedAt = now.AddMinutes(-minutesAgo),
            MatchedCarbIntakeId = carbs.Id,
        };
        var later = Entry("b", 55);
        var earlier = Entry("a", 60);
        _connectorEntries
            .Setup(r => r.GetMatchedToAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([later, earlier]);

        var events = await GetMeals(now.AddHours(-12), now);

        events.Single(e => e.CarbIntakes.Any(c => c.Id == carbs.Id)).ConnectorEntries!.Select(e => e.ExternalEntryId)
            .Should().Equal("a", "b");
        events.Single(e => e.CarbIntakes.Any(c => c.Id == unmatched.Id)).ConnectorEntries.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_total_is_a_minimum_only_when_the_carbs_of_a_food_of_the_meal_are_unknown(bool unknown)
    {
        var now = DateTime.UtcNow;
        var carbs = SeedCarbIntake(now.AddHours(-1), 48);
        _foodServiceMock
            .Setup(f => f.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new TreatmentFood { CarbIntakeId = carbs.Id, Carbs = 20 },
                new TreatmentFood { CarbIntakeId = carbs.Id, Carbs = 0, CarbsUnknown = unknown },
            ]);

        var meal = (await GetMeals(now.AddHours(-12), now)).Single();

        meal.TotalCarbsIsMinimum.Should().Be(unknown);
        (meal.TotalCarbs, meal.AttributedCarbs, meal.UnspecifiedCarbs).Should().Be((48, 20, 28));
    }

    [Theory]
    [InlineData(1e300)]
    [InlineData(double.PositiveInfinity)]
    public async Task An_amount_nobody_eats_is_unknown_and_the_total_a_minimum(double carbs)
    {
        var now = DateTime.UtcNow;
        var correlation = Guid.NewGuid();
        SeedCarbIntake(now.AddHours(-1), 48, correlation);
        SeedCarbIntake(now.AddHours(-1), carbs, correlation);

        var meal = (await GetMeals(now.AddHours(-12), now)).Single();

        (meal.TotalCarbs, meal.TotalCarbsIsMinimum, meal.ExcessCarbs).Should().Be((48, true, 0));
    }

    [Fact]
    public async Task EmptyDatabase_ReturnsEmptyArray()
    {
        var from = DateTime.UtcNow.AddHours(-12);
        var to = DateTime.UtcNow.AddHours(12);

        var body = await GetMeals(from, to);

        body.Should().BeEmpty();
    }

    [Fact]
    public async Task MultipleCarbsAndBolusesSameCorrelation_CollapsesIntoOneEvent()
    {
        var cid = Guid.NewGuid();
        var now = DateTime.UtcNow;
        SeedCarbIntake(now.AddMinutes(-5), 30.0, cid);
        SeedCarbIntake(now.AddMinutes(-4), 15.0, cid);
        SeedBolus(now.AddMinutes(-5), 2.0, cid);
        SeedBolus(now.AddMinutes(-3), 1.5, cid);

        var body = await GetMeals(now.AddHours(-1), now.AddHours(1));

        body.Should().HaveCount(1);
        var evt = body[0];
        evt.CorrelationId.Should().Be(cid);
        evt.CarbIntakes.Should().HaveCount(2);
        evt.Boluses.Should().HaveCount(2);
        evt.TotalCarbs.Should().Be(45.0);
        evt.TotalInsulin.Should().Be(3.5);
        evt.IsAttributed.Should().BeFalse();
        evt.AttributedCarbs.Should().Be(0.0);
        evt.UnspecifiedCarbs.Should().Be(45.0);
    }

    [Fact]
    public async Task ARunningExtendedBolus_CountsWithWhatItHasGiven_AndIsListedWhole()
    {
        var at = DateTime.UtcNow.AddHours(-1);
        var group = Guid.CreateVersion7();
        _dbContext.CarbIntakes.Add(new CarbIntakeEntity { Id = Guid.CreateVersion7(), TenantId = TestTenantId, Timestamp = at, Carbs = 60, CorrelationId = group });
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestTenantId,
            Timestamp = at,
            CorrelationId = group,
            Insulin = 6,
            ImmediateInsulin = 2,
            BolusType = "Dual",
            Duration = 240,
        });
        await _dbContext.SaveChangesAsync();

        var meal = (await _service.GetMealsAsync(at.AddHours(-1), at.AddHours(2), null)).Should().ContainSingle().Subject;

        meal.TotalInsulin.Should().BeApproximately(3, 0.02);
        meal.Boluses.Should().ContainSingle().Which.Insulin.Should().Be(6);
    }

    [Fact]
    public async Task OrphanCarbIntakes_EachBecomesSeparateEvent()
    {
        // No CorrelationId on either carb — they must NOT collapse into a single
        // event (the trap of GroupBy(c => c.CorrelationId) collapsing all nulls).
        var now = DateTime.UtcNow;
        SeedCarbIntake(now.AddMinutes(-10), 20.0, correlationId: null);
        SeedCarbIntake(now.AddMinutes(-5), 30.0, correlationId: null);

        var body = await GetMeals(now.AddHours(-1), now.AddHours(1));

        body.Should().HaveCount(2);
        body.Should().OnlyContain(e => e.Boluses.Length == 0);
        body.Should().OnlyContain(e => e.CarbIntakes.Length == 1);
        body.Sum(e => e.TotalCarbs).Should().Be(50.0);
    }

    [Fact]
    public async Task OrphanCarbsHaveEmptyBoluses()
    {
        var now = DateTime.UtcNow;
        SeedCarbIntake(now.AddMinutes(-5), 25.0, correlationId: null);

        var body = await GetMeals(now.AddHours(-1), now.AddHours(1));

        body.Should().HaveCount(1);
        body[0].Boluses.Should().BeEmpty();
        body[0].TotalInsulin.Should().Be(0.0);
        body[0].CarbIntakes.Should().HaveCount(1);
    }

    [Fact]
    public async Task OrphanCarbHasNullCorrelationId()
    {
        var now = DateTime.UtcNow;
        SeedCarbIntake(now.AddMinutes(-5), 25.0, correlationId: null);

        var body = await GetMeals(now.AddHours(-1), now.AddHours(1));

        body.Should().ContainSingle().Which.CorrelationId.Should().BeNull();
    }

    [Fact]
    public async Task CorrelatedAndOrphan_EmitsBothEventTypes()
    {
        var now = DateTime.UtcNow;
        var cid = Guid.NewGuid();
        SeedCarbIntake(now.AddMinutes(-10), 30.0, cid);
        SeedBolus(now.AddMinutes(-10), 2.5, cid);
        SeedCarbIntake(now.AddMinutes(-5), 20.0, correlationId: null);

        var body = await GetMeals(now.AddHours(-1), now.AddHours(1));

        body.Should().HaveCount(2);
        body.Should().ContainSingle(e => e.CorrelationId == cid && e.Boluses.Length == 1 && e.TotalCarbs == 30.0);
        body.Should().ContainSingle(e => e.CorrelationId == null && e.Boluses.Length == 0 && e.TotalCarbs == 20.0);
    }

    [Fact]
    public async Task EventTimestamp_IsEarliestInGroup()
    {
        var now = DateTime.UtcNow;
        var cid = Guid.NewGuid();
        var earliestBolusTs = now.AddMinutes(-20);
        var laterCarbTs = now.AddMinutes(-10);
        SeedCarbIntake(laterCarbTs, 40.0, cid);
        SeedBolus(now.AddMinutes(-15), 1.0, cid);
        SeedBolus(earliestBolusTs, 3.0, cid);

        var body = await GetMeals(now.AddHours(-1), now.AddHours(1));

        body.Should().HaveCount(1);
        body[0].Timestamp.Should().Be(RecordTime.AtMillisecond(earliestBolusTs));
    }

    [Fact]
    public async Task WithFoodAttribution_PopulatesFoodsAndAttributedCarbs()
    {
        var cid = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var carb = SeedCarbIntake(now.AddMinutes(-5), 50.0, cid);

        var food = new TreatmentFood
        {
            Id = Guid.NewGuid(),
            CarbIntakeId = carb.Id,
            Carbs = 20.0m,
            Portions = 1m,
        };
        _foodServiceMock
            .Setup(f => f.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { food });

        var body = await GetMeals(now.AddHours(-1), now.AddHours(1));

        body.Should().HaveCount(1);
        var evt = body[0];
        evt.Foods.Should().HaveCount(1);
        evt.AttributedCarbs.Should().Be(20.0);
        evt.UnspecifiedCarbs.Should().Be(30.0);
        evt.IsAttributed.Should().BeTrue();
    }

    [Fact]
    public async Task AttributedFilter_OnlyReturnsMatching()
    {
        var now = DateTime.UtcNow;
        var cidAttr = Guid.NewGuid();
        var cidUnattr = Guid.NewGuid();
        var carbAttr = SeedCarbIntake(now.AddMinutes(-10), 30.0, cidAttr);
        SeedCarbIntake(now.AddMinutes(-5), 20.0, cidUnattr);

        _foodServiceMock
            .Setup(f => f.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new TreatmentFood
                {
                    Id = Guid.NewGuid(),
                    CarbIntakeId = carbAttr.Id,
                    Carbs = 15.0m,
                    Portions = 1m,
                },
            });

        var body = await GetMeals(now.AddHours(-1), now.AddHours(1), attributed: true);

        body.Should().HaveCount(1);
        body[0].CorrelationId.Should().Be(cidAttr);
        body[0].IsAttributed.Should().BeTrue();
    }

    [Fact]
    public async Task AFoodOfZeroCarbs_AttributesItsMeal()
    {
        var now = DateTime.UtcNow;
        var carb = SeedCarbIntake(now.AddMinutes(-10), 20.0);
        _foodServiceMock
            .Setup(f => f.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TreatmentFood { Id = Guid.NewGuid(), CarbIntakeId = carb.Id, Carbs = 0m, Portions = 1m }]);

        var attributed = await GetMeals(now.AddHours(-1), now.AddHours(1), attributed: true);
        var unattributed = await GetMeals(now.AddHours(-1), now.AddHours(1), attributed: false);

        var meal = attributed.Should().ContainSingle().Subject;
        (meal.IsAttributed, meal.AttributedCarbs, meal.UnspecifiedCarbs).Should().Be((true, 0d, 20d));
        unattributed.Should().BeEmpty();
    }

    [Fact]
    public async Task ResultsSortedByTimestampDescending()
    {
        var now = DateTime.UtcNow;
        var cidEarly = Guid.NewGuid();
        var cidLate = Guid.NewGuid();
        SeedCarbIntake(now.AddMinutes(-30), 10.0, cidEarly);
        SeedCarbIntake(now.AddMinutes(-5), 10.0, cidLate);

        var body = await GetMeals(now.AddHours(-1), now.AddHours(1));

        body.Should().HaveCount(2);
        body[0].CorrelationId.Should().Be(cidLate);
        body[1].CorrelationId.Should().Be(cidEarly);
    }

    [Fact]
    public async Task OutsideRange_Excluded()
    {
        var now = DateTime.UtcNow;
        SeedCarbIntake(now.AddDays(-5), 40.0);

        var body = await GetMeals(now.AddHours(-1), now.AddHours(1));

        body.Should().BeEmpty();
    }

    [Fact]
    public async Task DemoModeOff_LeavesDemoRecordsOut()
    {
        var now = DateTime.UtcNow;
        SeedCarbIntake(now.AddMinutes(-5), 20.0, dataSource: DataSources.DemoService);
        var real = SeedCarbIntake(now.AddMinutes(-4), 30.0, dataSource: "nocturne-web");

        var body = await GetMeals(now.AddHours(-1), now.AddHours(1));

        body.Should().ContainSingle().Which.CarbIntakes.Single().Id.Should().Be(real.Id);
    }

    [Fact]
    public async Task DemoModeOn_ReturnsOnlyDemoRecords()
    {
        _demoModeMock.Setup(m => m.IsEnabled).Returns(true);
        var now = DateTime.UtcNow;
        var demo = SeedCarbIntake(now.AddMinutes(-5), 20.0, dataSource: DataSources.DemoService);
        SeedCarbIntake(now.AddMinutes(-4), 30.0, dataSource: "nocturne-web");

        var body = await GetMeals(now.AddHours(-1), now.AddHours(1));

        body.Should().ContainSingle().Which.CarbIntakes.Single().Id.Should().Be(demo.Id);
    }

    [Fact]
    public async Task IntakeWithNoCarbs_IsNotAMeal()
    {
        var now = DateTime.UtcNow;
        SeedCarbIntake(now.AddMinutes(-5), 0.0);

        var body = await GetMeals(now.AddHours(-1), now.AddHours(1));

        body.Should().BeEmpty();
    }

    [Fact]
    public async Task BolusOfAnotherCorrelation_IsNotAttached()
    {
        var now = DateTime.UtcNow;
        var cid = Guid.NewGuid();
        SeedCarbIntake(now.AddMinutes(-5), 30.0, cid);
        SeedBolus(now.AddMinutes(-5), 2.0, cid);
        SeedBolus(now.AddMinutes(-5), 9.0, Guid.NewGuid());
        SeedBolus(now.AddMinutes(-5), 8.0, correlationId: null);

        var body = await GetMeals(now.AddHours(-1), now.AddHours(1));

        body.Should().ContainSingle().Which.TotalInsulin.Should().Be(2.0);
    }

    [Fact]
    public async Task FoodsAreReadOnceForEveryIntakeInTheWindow()
    {
        var now = DateTime.UtcNow;
        var a = SeedCarbIntake(now.AddMinutes(-10), 30.0, Guid.NewGuid());
        var b = SeedCarbIntake(now.AddMinutes(-5), 20.0);

        await GetMeals(now.AddHours(-1), now.AddHours(1));

        _foodServiceMock.Verify(
            f => f.GetByCarbIntakeIdsAsync(
                It.Is<IEnumerable<Guid>>(ids => ids.OrderBy(i => i).SequenceEqual(new[] { a.Id, b.Id }.OrderBy(i => i))),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task AttributedFalse_KeepsOnlyUnattributedEvents()
    {
        var now = DateTime.UtcNow;
        var attributed = SeedCarbIntake(now.AddMinutes(-10), 30.0, Guid.NewGuid());
        var plain = SeedCarbIntake(now.AddMinutes(-5), 20.0, Guid.NewGuid());
        _foodServiceMock
            .Setup(f => f.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new TreatmentFood { Id = Guid.NewGuid(), CarbIntakeId = attributed.Id, Carbs = 10m, Portions = 1m } });

        var body = await GetMeals(now.AddHours(-1), now.AddHours(1), attributed: false);

        body.Should().ContainSingle().Which.CarbIntakes.Single().Id.Should().Be(plain.Id);
    }

    [Fact]
    public async Task IntakesExactlyAtTheWindowBounds_AreBothReturned()
    {
        var from = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc);
        var to = from.AddHours(4);
        var atFrom = SeedCarbIntake(from, 10.0);
        var atTo = SeedCarbIntake(to, 20.0);
        SeedCarbIntake(from.AddMilliseconds(-1), 30.0);
        SeedCarbIntake(to.AddMilliseconds(1), 40.0);

        var body = await GetMeals(from, to);

        body.SelectMany(e => e.CarbIntakes).Select(c => c.Id)
            .Should().BeEquivalentTo(new[] { atFrom.Id, atTo.Id });
    }

    private async Task<(MealEvent Meal, Guid Shown, Guid[] Copies)> ReadCopiesAsync(
        string source, Action<CarbIntakeEntity>? shown = null, bool shownIsInTheMeal = true, int copyWithFoods = -1)
    {
        var at = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var (meal, elsewhere) = (Guid.NewGuid(), Guid.NewGuid());
        CarbIntakeEntity[] carbs = [.. Enumerable.Range(0, 2).Select(_ => SeedCarbIntake(at, 45, meal, source)), SeedCarbIntake(at, 45, shownIsInTheMeal ? meal : elsewhere, source)];
        BolusEntity[] doses = [.. Enumerable.Range(0, 2).Select(_ => SeedBolus(at, 2, meal, source)), SeedBolus(at, 2, shownIsInTheMeal ? meal : elsewhere, source)];
        SeedCarbIntake(at, 10, meal, source);
        SeedBolus(at, 0.5, meal, source);
        shown?.Invoke(carbs[2]);
        Guid[] copies = [.. carbs[..2].Select(c => c.Id).Order()];
        if (copyWithFoods >= 0)
            _dbContext.TreatmentFoods.Add(new TreatmentFoodEntity { Id = Guid.CreateVersion7(), TenantId = TestTenantId, CarbIntakeId = copies[copyWithFoods], Carbs = 45 });
        await DuplicateGroups.LinkAsync(_dbContext, RecordType.CarbIntake, carbs[2].Id, carbs[0].Id, carbs[1].Id);
        await DuplicateGroups.LinkAsync(_dbContext, RecordType.Bolus, doses[2].Id, doses[0].Id, doses[1].Id);

        var read = (await GetMeals(at.AddHours(-1), at.AddHours(1))).Single(m => m.CorrelationId == meal);
        read.Boluses.Any(b => b.Id == doses[2].Id).Should().Be(shownIsInTheMeal);
        return (read, carbs[2].Id, copies);
    }

    /// <summary>A meal has its shown record, or one copy where that is in another meal.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetMeals_AnEventItsSourceHoldsSeveralTimes_CountsOnce(bool shownIsInTheMeal)
    {
        var (meal, shown, _) = await ReadCopiesAsync(DataSources.TidepoolConnector, shownIsInTheMeal: shownIsInTheMeal);

        (meal.TotalCarbs, meal.TotalInsulin).Should().Be((55, 2.5));
        meal.CarbIntakes.Any(c => c.Id == shown).Should().Be(shownIsInTheMeal);
    }

    /// <summary>A copy with foods stays beside it, since both hold something that a person can have entered.</summary>
    [Theory]
    [InlineData(-1, 60)]
    [InlineData(1, 105)]
    public async Task GetMeals_AShownRecordThatAPersonChanged_StandsForItsCopiesWithoutFoods(int copyWithFoods, double total)
    {
        var (meal, _, _) = await ReadCopiesAsync(DataSources.TidepoolConnector, shown =>
        {
            shown.Carbs = 50;
            shown.EditedFields = [nameof(CarbIntake.Carbs)];
        }, copyWithFoods: copyWithFoods);

        meal.TotalCarbs.Should().Be(total);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    public async Task GetMeals_ACopyWithFoods_TakesThePlaceOfTheOthers(int copy, bool shownIsInTheMeal)
    {
        var (meal, _, copies) = await ReadCopiesAsync(DataSources.TidepoolConnector, shownIsInTheMeal: shownIsInTheMeal, copyWithFoods: copy);

        meal.TotalCarbs.Should().Be(55);
        meal.CarbIntakes.Select(c => c.Id).Should().Contain(copies[copy]);
    }

    [Fact]
    public async Task GetMeals_AChangedRecordInNoMeal_DoesNotStandForTheCopiesOfOtherFoods()
    {
        var at = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var changed = SeedCarbIntake(at, 50, null, DataSources.TidepoolConnector);
        changed.EditedFields = [nameof(CarbIntake.Carbs)];
        var copy = SeedCarbIntake(at.AddHours(3), 20, null, DataSources.TidepoolConnector);
        await DuplicateGroups.LinkAsync(_dbContext, RecordType.CarbIntake, SeedCarbIntake(at.AddHours(3), 20, null, "nocturne-web").Id, copy.Id);

        (await GetMeals(at.AddHours(-1), at.AddHours(4))).SelectMany(m => m.CarbIntakes).Select(c => c.Id)
            .Should().Contain([changed.Id, copy.Id]);
    }

    [Fact]
    public async Task GetMeals_ASourceThatHoldsEachEventOnce_KeepsEveryRecord()
    {
        var (meal, _, _) = await ReadCopiesAsync("nocturne-web");

        (meal.TotalCarbs, meal.TotalInsulin).Should().Be((145, 6.5));
    }
}
