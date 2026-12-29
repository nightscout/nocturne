using Nocturne.Core.Models.Authorization;
using Nocturne.API.Extensions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Controllers.V4.Treatments;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Treatments;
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
    private readonly Mock<ITreatmentFoodService> _foodServiceMock = new();
    private readonly Mock<IMealReadService> _mealReadMock = new();

    private NutritionController CreateController()
    {
        var controller = new NutritionController(
            _repoMock.Object,
            _bolusRepoMock.Object,
            _foodServiceMock.Object,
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetMeals_CarriesTheConnectorEntries_OnlyWithTheFoodScope(bool food)
    {
        _mealReadMock
            .Setup(m => m.GetMealsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new MealEvent { TotalCarbs = 30, Foods = [new TreatmentFood()], ConnectorEntries = [new ConnectorFoodEntry()] }]);
        var controller = CreateController();
        controller.HttpContext.SetGrantedScopes(Scope.Normalize(
            [Scope.TreatmentsRead, .. food ? new[] { Scope.FoodRead } : []]));

        var result = await controller.GetMeals();

        var meal = ((OkObjectResult)result.Result!).Value.Should().BeOfType<MealEvent[]>().Which.Single();
        meal.ConnectorEntries.Should().HaveCount(food ? 1 : 0);
        meal.TotalCarbs.Should().Be(30);
        meal.Foods.Should().ContainSingle("a food line is part of the treatment");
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
        _foodServiceMock.Verify(f => f.AddAsync(It.IsAny<TreatmentFood>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddCarbIntakeFood_ValuesThatGiveNoEntry_ReturnsBadRequestWithoutWriting()
    {
        var carbId = Guid.NewGuid();
        _repoMock.Setup(r => r.GetByIdAsync(carbId, It.IsAny<CancellationToken>())).ReturnsAsync(new CarbIntake { Id = carbId });

        var result = await CreateController().AddCarbIntakeFood(
            carbId, new CarbIntakeFoodRequest { FoodId = "missing", Portions = 1m });

        result.Result.Should().BeOfType<BadRequestResult>();
        _foodServiceMock.Verify(f => f.AddAsync(It.IsAny<TreatmentFood>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddCarbIntakeFood_StoresTheEntryTheServiceBuildsFromEveryValueSent()
    {
        var (carbId, recordId, built) = (Guid.NewGuid(), Guid.NewGuid(), new TreatmentFood { Carbs = 25m });
        _repoMock.Setup(r => r.GetByIdAsync(carbId, It.IsAny<CancellationToken>())).ReturnsAsync(new CarbIntake { Id = carbId });
        _foodServiceMock
            .Setup(f => f.BuildEntryAsync(
                carbId, new CarbIntakeFoodValues("food", 2m, 20m, 5, "soup", CarbIntakeFoodInputMode.Carbs), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(built);

        await CreateController().AddCarbIntakeFood(carbId, new CarbIntakeFoodRequest
        {
            RecordId = recordId, FoodId = "food", Portions = 2m, Carbs = 20m, TimeOffsetMinutes = 5, Note = "soup",
            InputMode = CarbIntakeFoodInputMode.Carbs,
        });

        built.Id.Should().Be(recordId);
        _foodServiceMock.Verify(f => f.AddAsync(built, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateCarbIntakeFood_BuildsFromTheStoredEntry_AndKeepsItsId(bool gives)
    {
        var carbId = Guid.NewGuid();
        var existing = new TreatmentFood { Id = Guid.NewGuid(), CarbIntakeId = carbId };
        var built = new TreatmentFood { Carbs = 12m };
        _foodServiceMock
            .Setup(f => f.GetByCarbIntakeIdAsync(carbId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TreatmentFoodBreakdown { CarbIntakeId = carbId, Foods = [existing] });
        _foodServiceMock
            .Setup(f => f.BuildEntryAsync(carbId, new CarbIntakeFoodValues(null, null, 12m, null, null, null), existing, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gives ? built : null);
        _foodServiceMock
            .Setup(f => f.UpdateAsync(It.IsAny<TreatmentFood>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TreatmentFood e, CancellationToken _) => e);

        var result = await CreateController().UpdateCarbIntakeFood(carbId, existing.Id, new CarbIntakeFoodRequest { Carbs = 12m });

        if (gives)
            result.Result.Should().BeOfType<OkObjectResult>();
        else
            result.Result.Should().BeOfType<BadRequestResult>();
        _foodServiceMock.Verify(
            f => f.UpdateAsync(It.Is<TreatmentFood>(e => e == built && e.Id == existing.Id), It.IsAny<CancellationToken>()),
            gives ? Times.Once : Times.Never);
    }
}
