using System.Text.Json;
using Nocturne.Core.Contracts.V4;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Controllers.V1;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Models;
using Nocturne.Core.Contracts.Repositories;
using Xunit;

namespace Nocturne.API.Tests.Controllers;

/// <summary>
/// Unit tests for FoodController
/// Tests the controller logic with mocked dependencies
/// </summary>
[Trait("Category", "Unit")]
public class FoodControllerTests
{
    private readonly Mock<IFoodRepository> _mockFoodRepository;
    private readonly Mock<ILogger<FoodController>> _mockLogger;
    private readonly FoodController _controller;

    public FoodControllerTests()
    {
        _mockFoodRepository = new Mock<IFoodRepository>();
        _mockLogger = new Mock<ILogger<FoodController>>();
        _controller = new FoodController(
            _mockFoodRepository.Object,
            FoodServices.Over(_mockFoodRepository.Object),
            Mock.Of<IDocumentProcessingService>(),
            _mockLogger.Object
        );

        // Set up HttpContext for the controller
        var httpContext = new DefaultHttpContext();
        _controller.ControllerContext = new ControllerContext() { HttpContext = httpContext };
    }

    [Fact]
    public async Task GetFood_WhenFoodExists_ShouldReturnFood()
    {
        // Arrange
        var expectedFood = new List<Food>
        {
            new Food
            {
                Id = "507f1f77bcf86cd799439011",
                Type = "food",
                Category = "Dairy",
                Name = "Milk",
                Portion = 100,
                Unit = "ml",
                Carbs = 5,
            },
            new Food
            {
                Id = "507f1f77bcf86cd799439012",
                Type = "quickpick",
                Name = "Quick Meal",
                Foods = new List<QuickPickFood>
                {
                    new QuickPickFood
                    {
                        Name = "Quick Meal",
                        Carbs = 30,
                        Portion = 1,
                        Unit = "serving",
                        Portions = 1,
                    },
                },
            },
        };

        _mockFoodRepository
            .Setup(x => x.GetFoodAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedFood);

        // Act
        var result = await _controller.GetFood(CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        var okResult = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var food = okResult.Value.Should().BeOfType<Food[]>().Subject;
        food.Should().HaveCount(2);
        food[0].Name.Should().Be("Milk");
        food[0].Type.Should().Be("food");
        food[1].Type.Should().Be("quickpick");
    }

    [Fact]
    public async Task GetFood_WhenNoFoodExists_ShouldReturnEmptyArray()
    {
        // Arrange
        _mockFoodRepository
            .Setup(x => x.GetFoodAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Food>());

        // Act
        var result = await _controller.GetFood(CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        var okResult = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var food = okResult.Value.Should().BeOfType<Food[]>().Subject;
        food.Should().BeEmpty();
    }

    [Fact]
    public async Task GetFood_WhenServiceThrows_TheExceptionEscapes()
    {
        // Arrange
        _mockFoodRepository
            .Setup(x => x.GetFoodAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("Database error"));

        // Act
        var act = () => _controller.GetFood(CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<Exception>().WithMessage("Database error");
    }

    [Fact]
    public async Task GetFoodByType_WithRegularType_ShouldReturnRegularFoodOnly()
    {
        // Arrange
        var expectedFood = new List<Food>
        {
            new Food
            {
                Id = "507f1f77bcf86cd799439011",
                Type = "food",
                Name = "Regular Food",
            },
        };

        _mockFoodRepository
            .Setup(x => x.GetFoodByTypeAsync("food", It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedFood);
        // Act
        var result = await _controller.GetRegularFood(CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        var okResult = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var food = okResult.Value.Should().BeOfType<Food[]>().Subject;
        food.Should().HaveCount(1);
        food[0].Type.Should().Be("food");
    }

    [Fact]
    public async Task GetFoodByType_WithQuickpicksType_ShouldReturnQuickpicksOnly()
    {
        // Arrange
        var expectedFood = new List<Food>
        {
            new Food
            {
                Id = "507f1f77bcf86cd799439011",
                Type = "quickpick",
                Name = "Quick Food",
            },
        };

        _mockFoodRepository
            .Setup(x => x.GetFoodByTypeAsync("quickpick", It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedFood);
        // Act
        var result = await _controller.GetQuickPickFood(CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        var okResult = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var food = okResult.Value.Should().BeOfType<Food[]>().Subject;
        food.Should().HaveCount(1);
        food[0].Type.Should().Be("quickpick");
    }

    [Fact]
    public async Task GetFoodById_WhenFoodExists_ShouldReturnFood()
    {
        // Arrange
        var expectedFood = new Food
        {
            Id = "507f1f77bcf86cd799439011",
            Type = "food",
            Name = "Test Food",
        };

        _mockFoodRepository
            .Setup(x =>
                x.GetFoodByIdAsync("507f1f77bcf86cd799439011", It.IsAny<CancellationToken>())
            )
            .ReturnsAsync(expectedFood);

        // Act
        var result = await _controller.GetFoodById(
            "507f1f77bcf86cd799439011",
            CancellationToken.None
        );

        // Assert
        result.Should().NotBeNull();
        var okResult = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var food = okResult.Value.Should().BeOfType<Food>().Subject;
        food.Name.Should().Be("Test Food");
        food.Id.Should().Be("507f1f77bcf86cd799439011");
    }

    [Fact]
    public async Task GetFoodById_WhenFoodNotFound_ShouldReturnNotFound()
    {
        // Arrange
        _mockFoodRepository
            .Setup(x => x.GetFoodByIdAsync("nonexistent", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Food?)null);

        // Act
        var result = await _controller.GetFoodById("nonexistent", CancellationToken.None);

        // Assert
        result.Result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task CreateFood_WithValidFood_ShouldReturnCreatedFood()
    {
        // Arrange
        var newFood = new Food
        {
            Type = "food",
            Name = "New Food",
            Category = "Test",
            Carbs = 10,
        };

        var createdFood = new Food
        {
            Id = "507f1f77bcf86cd799439011",
            Type = "food",
            Name = "New Food",
            Category = "Test",
            Carbs = 10,
        };

        _mockFoodRepository
            .Setup(x => x.CreateFoodAsync(It.IsAny<List<Food>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Food> { createdFood });

        // Convert Food to JsonElement
        var jsonFood = JsonSerializer.SerializeToElement(newFood);

        // Act
        var result = await _controller.CreateFood(jsonFood, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        var okResult = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var food = okResult.Value.Should().BeOfType<Food[]>().Subject;
        food.Should().HaveCount(1);
        food[0].Name.Should().Be("New Food");
        food[0].Id.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task CreateFood_WithFoodArray_ShouldReturnCreatedFoodArray()
    {
        // Arrange
        var newFoods = new Food[]
        {
            new Food { Type = "food", Name = "Food 1" },
            new Food { Type = "food", Name = "Food 2" },
        };

        var createdFoods = new List<Food>
        {
            new Food
            {
                Id = "507f1f77bcf86cd799439011",
                Type = "food",
                Name = "Food 1",
            },
            new Food
            {
                Id = "507f1f77bcf86cd799439012",
                Type = "food",
                Name = "Food 2",
            },
        };

        _mockFoodRepository
            .Setup(x => x.CreateFoodAsync(It.IsAny<List<Food>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(createdFoods);

        // Convert Food array to JsonElement
        var jsonFoods = JsonSerializer.SerializeToElement(newFoods);

        // Act
        var result = await _controller.CreateFood(jsonFoods, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        var okResult = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var foods = okResult.Value.Should().BeOfType<Food[]>().Subject;
        foods.Should().HaveCount(2);
        foods[0].Name.Should().Be("Food 1");
        foods[1].Name.Should().Be("Food 2");
    }

    [Fact]
    public async Task UpdateFood_WhenFoodExists_ShouldReturnUpdatedFood()
    {
        // Arrange
        var updateFood = new Food
        {
            Type = "food",
            Name = "Updated Food",
            Carbs = 15,
        };

        var updatedFood = new Food
        {
            Id = "507f1f77bcf86cd799439011",
            Type = "food",
            Name = "Updated Food",
            Carbs = 15,
        };

        _mockFoodRepository
            .Setup(x =>
                x.UpdateFoodAsync(
                    "507f1f77bcf86cd799439011",
                    updateFood,
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(updatedFood);

        // Act
        var result = await _controller.UpdateFood(
            "507f1f77bcf86cd799439011",
            updateFood,
            CancellationToken.None
        );

        // Assert
        result.Should().NotBeNull();
        var okResult = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var food = okResult.Value.Should().BeOfType<Food>().Subject;
        food.Name.Should().Be("Updated Food");
        food.Carbs.Should().Be(15);
    }

    [Fact]
    public async Task UpdateFood_WhenFoodNotFound_ShouldReturnNotFound()
    {
        // Arrange
        var updateFood = new Food { Name = "Updated Food" };

        _mockFoodRepository
            .Setup(x => x.UpdateFoodAsync("nonexistent", updateFood, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Food?)null);

        // Act
        var result = await _controller.UpdateFood(
            "nonexistent",
            updateFood,
            CancellationToken.None
        );

        // Assert
        result.Result.Should().BeOfType<NotFoundResult>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteFood_AnswersAnEmptyObject_FoundOrNot(bool stored)
    {
        _mockFoodRepository
            .Setup(x => x.DeleteFoodAsync("507f1f77bcf86cd799439011", It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);

        var result = await _controller.DeleteFood("507f1f77bcf86cd799439011", CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        JsonSerializer.Serialize(ok.Value).Should().Be("{}");
        _mockFoodRepository.Verify(
            x => x.DeleteFoodAsync("507f1f77bcf86cd799439011", It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DeleteFood_WithAMalformedId_IsRefusedWithoutDeleting()
    {
        var result = await _controller.DeleteFood("bad", CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        _mockFoodRepository.Verify(
            x => x.DeleteFoodAsync(It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeleteFoodByFilter_WithNoFind_Returns400AndDeletesNothing()
    {
        var result = await _controller.DeleteFoodByFilter(CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        _mockFoodRepository.Verify(
            x => x.BulkDeleteFoodAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
    }

    [Fact]
    public async Task DeleteFoodByFilter_WithAFind_PassesTheQueryStringAndReturnsEmptyObject()
    {
        _controller.HttpContext.Request.QueryString = new QueryString("?find[name]=Milk");
        _mockFoodRepository
            .Setup(x => x.BulkDeleteFoodAsync("find[name]=Milk", It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        var result = await _controller.DeleteFoodByFilter(CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        _mockFoodRepository.Verify(
            x => x.BulkDeleteFoodAsync("find[name]=Milk", It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    [Theory]
    [InlineData("?find[colour]=red")]
    [InlineData("?find[name]=apple&find[colour]=red")]
    [InlineData("?find[name][$bogus]=apple")]
    [InlineData("?find[name][$exists]=maybe")]
    public async Task DeleteFoodByFilter_WithAFindItCannotApply_Returns400AndDeletesNothing(string queryString)
    {
        _controller.HttpContext.Request.QueryString = new QueryString(queryString);

        var result = await _controller.DeleteFoodByFilter(CancellationToken.None);

        var badRequest = result.Should().BeOfType<BadRequestObjectResult>().Subject;
        badRequest.Value.Should().BeOfType<string>().Which.Should().NotContain("(Parameter");
        _mockFoodRepository.Verify(
            x => x.BulkDeleteFoodAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
    }
}
