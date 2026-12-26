using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Controllers.V4.Treatments;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.API.Tests.Controllers.V4;

[Trait("Category", "Unit")]
public class NutritionControllerTests
{
    private readonly Mock<ICarbIntakeRepository> _repoMock = new();
    private readonly Mock<IBolusRepository> _bolusRepoMock = new();
    private readonly Mock<ITreatmentFoodRepository> _linesMock = new();
    private readonly Mock<IFoodRepository> _foodRepoMock = new();
    private readonly Mock<IMealReadService> _mealReadMock = new();

    public NutritionControllerTests() =>
        _linesMock.Setup(f => f.GetByCarbIntakeIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

    private NutritionController CreateController()
    {
        var controller = new NutritionController(
            _repoMock.Object,
            _bolusRepoMock.Object,
            new TreatmentFoodService(
                _repoMock.Object, _linesMock.Object, _foodRepoMock.Object, NullLogger<TreatmentFoodService>.Instance),
            _mealReadMock.Object);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
        return controller;
    }

    [Fact]
    public async Task GetMeals_PassesTheWindowAndFilterToTheService_AndReturnsItsEvents()
    {
        var from = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = from.AddDays(1);
        var events = new[] { new MealEvent { CorrelationId = Guid.NewGuid() } };
        _mealReadMock
            .Setup(m => m.GetMealsAsync(from, to, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(events);

        var result = await CreateController().GetMeals(from, to, true);

        ((OkObjectResult)result.Result!).Value.Should().BeEquivalentTo(events);
    }

    [Fact]
    public async Task GetMeals_WithoutAWindow_ReadsTodayUtc()
    {
        _mealReadMock
            .Setup(m => m.GetMealsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        await CreateController().GetMeals();

        _mealReadMock.Verify(m => m.GetMealsAsync(
            DateTime.UtcNow.Date, DateTime.UtcNow.Date.AddDays(1), null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddCarbIntakeFood_UnknownCarbIntake_ReturnsNotFoundWithoutWriting()
    {
        _repoMock.Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync((CarbIntake?)null);

        var result = await CreateController().AddCarbIntakeFood(
            Guid.NewGuid(), new CarbIntakeFoodRequest { Carbs = 10m });

        result.Result.Should().BeOfType<NotFoundResult>();
        _linesMock.Verify(f => f.CreateAsync(It.IsAny<TreatmentFood>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddCarbIntakeFood_UnknownCatalogFood_ReturnsBadRequestWithoutWriting()
    {
        var carbId = Guid.NewGuid();
        _repoMock.Setup(r => r.GetByIdAsync(carbId, It.IsAny<CancellationToken>())).ReturnsAsync(new CarbIntake { Id = carbId });
        _foodRepoMock
            .Setup(f => f.GetCatalogFoodAsync("missing", It.IsAny<CancellationToken>()))
            .ReturnsAsync((CatalogFoodPortion?)null);

        var result = await CreateController().AddCarbIntakeFood(
            carbId, new CarbIntakeFoodRequest { FoodId = "missing", Portions = 1m });

        result.Result.Should().BeOfType<BadRequestResult>();
        _linesMock.Verify(f => f.CreateAsync(It.IsAny<TreatmentFood>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(20)]
    public async Task AddCarbIntakeFood_CatalogFoodByPortions_StoresCarbsFromThePortionSize(int? carbs)
    {
        var carbId = Guid.NewGuid();
        var foodId = Guid.NewGuid();
        _repoMock.Setup(r => r.GetByIdAsync(carbId, It.IsAny<CancellationToken>())).ReturnsAsync(new CarbIntake { Id = carbId });
        _foodRepoMock
            .Setup(f => f.GetCatalogFoodAsync(foodId.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CatalogFoodPortion(foodId, 12.5));
        TreatmentFood? added = null;
        _linesMock
            .Setup(f => f.CreateAsync(It.IsAny<TreatmentFood>(), It.IsAny<CancellationToken>()))
            .Callback<TreatmentFood, CancellationToken>((e, _) => added = e)
            .ReturnsAsync((TreatmentFood e, CancellationToken _) => e);

        await CreateController().AddCarbIntakeFood(
            carbId, new CarbIntakeFoodRequest { FoodId = foodId.ToString(), Portions = 2m, Carbs = carbs });

        added.Should().NotBeNull();
        added!.FoodId.Should().Be(foodId);
        added.Portions.Should().Be(2m);
        added.Carbs.Should().Be(25.0m);
    }

    [Fact]
    public async Task AddCarbIntakeFood_CarbsOnlyEntryWithoutAFood_NeedsNoCatalogLookup()
    {
        var carbId = Guid.NewGuid();
        _repoMock.Setup(r => r.GetByIdAsync(carbId, It.IsAny<CancellationToken>())).ReturnsAsync(new CarbIntake { Id = carbId });
        TreatmentFood? added = null;
        _linesMock
            .Setup(f => f.CreateAsync(It.IsAny<TreatmentFood>(), It.IsAny<CancellationToken>()))
            .Callback<TreatmentFood, CancellationToken>((e, _) => added = e)
            .ReturnsAsync((TreatmentFood e, CancellationToken _) => e);

        await CreateController().AddCarbIntakeFood(carbId, new CarbIntakeFoodRequest { Carbs = 15m });

        added!.FoodId.Should().BeNull();
        added.Carbs.Should().Be(15m);
        _foodRepoMock.Verify(f => f.GetCatalogFoodAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(25, 2.5)]
    [InlineData(2.5, 0.25)]
    [InlineData(0.4, 0.04)]
    public async Task UpdateCarbIntakeFood_CarbsChangeOnACatalogFood_RecomputesPortionsFromTheExistingFood(double carbs, double portions)
    {
        var carbId = Guid.NewGuid();
        var foodId = Guid.NewGuid();
        var entryId = Guid.NewGuid();
        var existing = new TreatmentFood { Id = entryId, CarbIntakeId = carbId, FoodId = foodId, Portions = 1m, Carbs = 10m, TimeOffsetMinutes = 30 };
        _repoMock.Setup(r => r.GetByIdAsync(carbId, It.IsAny<CancellationToken>())).ReturnsAsync(new CarbIntake { Id = carbId });
        _linesMock
            .Setup(f => f.GetByCarbIntakeIdAsync(carbId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([existing]);
        _foodRepoMock
            .Setup(f => f.GetCatalogFoodAsync(foodId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CatalogFoodPortion(foodId, 10.0));
        TreatmentFood? updated = null;
        _linesMock
            .Setup(f => f.UpdateAsync(It.IsAny<TreatmentFood>(), It.IsAny<CancellationToken>()))
            .Callback<TreatmentFood, CancellationToken>((e, _) => updated = e)
            .ReturnsAsync((TreatmentFood e, CancellationToken _) => e);

        await CreateController().UpdateCarbIntakeFood(
            carbId, entryId, new CarbIntakeFoodRequest { Carbs = carbs.ToDecimal(), InputMode = CarbIntakeFoodInputMode.Carbs });

        updated!.Id.Should().Be(entryId);
        updated.Portions.Should().Be(portions.ToDecimal());
        updated.Carbs.Should().Be(carbs.ToDecimal());
        updated.TimeOffsetMinutes.Should().Be(30);
    }

    [Theory]
    [InlineData(null, 0, true)]
    [InlineData(12, 12, false)]
    [InlineData(0, 0, false)]
    public async Task UpdateCarbIntakeFood_KeepsUnknownCarbsUntilSomebodyGivesThem(int? given, int carbs, bool unknown)
    {
        var carbId = Guid.NewGuid();
        var existing = new TreatmentFood
        {
            Id = Guid.NewGuid(),
            CarbIntakeId = carbId,
            Portions = 1,
            CarbsUnknown = true,
            Note = "soup",
        };
        _repoMock.Setup(r => r.GetByIdAsync(carbId, It.IsAny<CancellationToken>())).ReturnsAsync(new CarbIntake { Id = carbId });
        _linesMock
            .Setup(f => f.GetByCarbIntakeIdAsync(carbId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([existing]);
        TreatmentFood? updated = null;
        _linesMock
            .Setup(f => f.UpdateAsync(It.IsAny<TreatmentFood>(), It.IsAny<CancellationToken>()))
            .Callback<TreatmentFood, CancellationToken>((e, _) => updated = e)
            .ReturnsAsync((TreatmentFood e, CancellationToken _) => e);

        await CreateController().UpdateCarbIntakeFood(
            carbId, existing.Id, new CarbIntakeFoodRequest { Carbs = given, TimeOffsetMinutes = 5 });

        (updated!.Carbs, updated.CarbsUnknown, updated.TimeOffsetMinutes, updated.Note)
            .Should().Be((carbs, unknown, 5, "soup"));
    }
}
