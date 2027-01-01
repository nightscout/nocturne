using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V3;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Microsoft.Extensions.Logging;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>A v3 food search filters the documents it serves by the rules every other v3 search uses.</summary>
[Trait("Category", "Unit")]
public class V3FoodFilterTests
{
    private const string ExponentId = "1234567890e1234567890123";
    private const string DigitsId = "123456789012345678901234";

    private static readonly Food[] Pantry =
    [
        new()
        {
            Id = ExponentId, Name = "apple", Category = "Fruit", Carbs = 14, Fat = 0, Date = 1_766_000_000_000,
            CreatedAt = "2025-12-17T19:33:20.000Z",
        },
        new() { Id = DigitsId, Name = "007", Category = "Drink", Carbs = 0.5, Fat = 1, CreatedAt = "2026-01-01T00:00:00.000Z" },
        new()
        {
            Id = "5f8d0c1e8a7b4c3d9e5f0003", Name = "lunch", Type = "quickpick", Category = "a,b", Carbs = 99, Fat = 2, Hidden = true,
            CreatedAt = "2026-02-01T00:00:00.000Z",
            ExtensionData = new() { ["app"] = JsonSerializer.SerializeToElement("AAPS"), ["device"] = JsonSerializer.SerializeToElement("012") },
        },
    ];

    [Theory]
    [InlineData("category$in=Fruit|Drink", "007,apple")]
    [InlineData("category$in=Fruit", "apple")]
    [InlineData("category$in=Fruit,Drink", "")]
    [InlineData("category$in=a,b", "lunch")]
    [InlineData("category$nin=Fruit|Drink", "lunch")]
    [InlineData("category$nin=Fruit", "007,lunch")]
    [InlineData("carbs$in=0.5|14", "007,apple")]
    [InlineData("carbs$in=0.5,14", "")]
    [InlineData("carbs$in=14", "apple")]
    [InlineData("carbs$nin=99", "007,apple")]
    [InlineData("fat$eq=0", "apple")]
    [InlineData("fat$lt=1", "apple")]
    [InlineData("created_at$gt=2026-01-15T00:00:00Z", "lunch")]
    [InlineData("created_at$lte=2026-01-01T02:00:00%2B02:00", "007,apple")]
    [InlineData("created_at$in=2026-01-01T00:00:00Z", "007")]
    [InlineData("created_at$in=2026-01-01T00:00:00Z|2026-02-01T00:00:00Z", "007,lunch")]
    [InlineData("date$lte=2025-12-31", "apple")]
    [InlineData("type$eq=quickpick", "lunch")]
    [InlineData("type$in=quickpick", "lunch")]
    [InlineData("type$nin=quickpick", "007,apple")]
    [InlineData("type$ne=food", "lunch")]
    [InlineData("type$re=^quick", "lunch")]
    [InlineData("type$eq=food&type$ne=food", "")]
    [InlineData("category$eq=fruit", "")]
    [InlineData("category$eq=Fruit", "apple")]
    [InlineData("date$ne=1766000000000", "007,lunch")]
    [InlineData("date$nin=1766000000000", "007,lunch")]
    [InlineData("hidden$eq=true", "lunch")]
    [InlineData("app$eq=AAPS", "lunch")]
    [InlineData("app$ne=AAPS", "007,apple")]
    [InlineData("device$eq=012", "lunch")]
    [InlineData("device$eq=1234567890e1234567890123", "")]
    [InlineData("name$eq=007", "007")]
    [InlineData("name$eq='007'", "007")]
    [InlineData("name$eq=7", "")]
    [InlineData("_id$eq=" + ExponentId, "apple")]
    [InlineData("identifier$eq=" + ExponentId, "apple")]
    [InlineData("identifier$in=" + ExponentId, "apple")]
    [InlineData("identifier$ne=" + ExponentId, "007,lunch")]
    [InlineData("identifier$eq=" + DigitsId, "007")]
    [InlineData("identifier$in=" + DigitsId + "|" + ExponentId, "007,apple")]
    [InlineData("identifier$re=^1234567890", "007,apple")]
    [InlineData("identifier$eq=123456789012345678901235", "")]
    [InlineData("filter={\"carbs\":{\"$gt\":50}}", "lunch")]
    public async Task AFilterFindsTheFoodsItNames(string query, string expected)
    {
        (await NamesFor(query)).Should().Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task AFilterAppliesBeforeThePage() =>
        (await NamesFor("type$eq=food&skip=1&limit=1")).Should().Equal("apple");

    [Fact]
    public async Task AFilterThatIsNotJson_WritesNoLineBreakToTheLog()
    {
        var logger = new ListLogger<FoodController>();

        await NamesFor("filter=a%0Ab", logger);

        logger.Warnings.Should().ContainSingle().Which.Should().Contain("filter: a b");
    }

    private static async Task<string[]> NamesFor(string query, ILogger<FoodController>? logger = null)
    {
        var foods = new Mock<IFoodRepository>();
        foods
            .Setup(f => f.GetFoodWithAdvancedFilterAsync(
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Pantry);
        var controller = new FoodController(
            foods.Object, Mock.Of<IFoodService>(), Mock.Of<IDocumentProcessingService>(), logger ?? NullLogger<FoodController>.Instance)
        {
            ControllerContext = new() { HttpContext = new DefaultHttpContext { Request = { QueryString = new QueryString("?" + query) } } },
        };

        var result = await controller.GetFood();

        var body = JsonSerializer.SerializeToElement(result.Should().BeOfType<OkObjectResult>().Which.Value, JsonSerializerOptions.Web);
        return [.. body.GetProperty("result").EnumerateArray().Select(food => food.GetProperty("name").GetString()!)];
    }
}
