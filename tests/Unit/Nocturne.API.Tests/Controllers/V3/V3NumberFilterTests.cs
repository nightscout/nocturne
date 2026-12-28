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
using Nocturne.Core.Models.Queries;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// Nightscout 15.0.9 reads a filter value as a number when <c>parseFloat</c> and <c>isFinite</c> do
/// (<c>lib/api3/shared/stringTools.js</c>), so <c>1.5</c> is a number and <c>1,5</c> a string on any server. Here the value
/// of a text field stays text.
/// </summary>
[Trait("Category", "Unit")]
public class V3NumberFilterTests
{
    [Theory]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    public async Task AValueWithADecimalPointIsANumber(string culture)
    {
        using var _ = new CultureScope(culture);

        var carbs = await CarbsOperand("1.5");

        carbs.ValueKind.Should().Be(JsonValueKind.Number);
        carbs.GetDouble().Should().Be(1.5);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    public async Task AValueWithADecimalCommaIsAString(string culture)
    {
        using var _ = new CultureScope(culture);

        var carbs = await CarbsOperand("1,5");

        carbs.ValueKind.Should().Be(JsonValueKind.String);
        carbs.GetString().Should().Be("1,5");
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1e999")]
    public async Task AValueThatIsNotFiniteIsRefused(string value)
    {
        using var _ = new CultureScope("de-DE");

        var search = () => FindSentFor(value);

        await search.Should().ThrowAsync<V3InvalidRequestException>("the filter answers it with a 400");
    }

    [Theory]
    [InlineData("carbs$eq", "1.5", "half")]
    [InlineData("carbs$ne", "1.5", "ten")]
    [InlineData("carbs$gt", "1.25", "half,ten")]
    [InlineData("carbs$gt", "9.5", "ten")]
    [InlineData("carbs$lt", "9.5", "half")]
    [InlineData("carbs$in", "0.5|1.5", "half")]
    [InlineData("carbs$nin", "0.5|1.5", "ten")]
    [InlineData("carbs$re", @"^1\.5$", "half")]
    [InlineData("carbs$eq", "1,5", "")]
    [InlineData("carbs$ne", "1,5", "half,ten")]
    public async Task AFoodIsComparedByItsNumbersOnAServerThatWritesADecimalComma(string filter, string value, string expected)
    {
        using var _ = new CultureScope("de-DE");
        var foods = new Mock<IFoodRepository>();
        foods
            .Setup(f => f.GetFoodWithAdvancedFilterAsync(
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Food { Id = "1", Name = "half", Carbs = 1.5 }, new Food { Id = "2", Name = "ten", Carbs = 10.5 }]);
        var controller = new FoodController(
            foods.Object, Mock.Of<IFoodService>(), Mock.Of<IDocumentProcessingService>(), NullLogger<FoodController>.Instance)
        {
            ControllerContext = Context(filter, value),
        };

        var result = await controller.GetFood();

        var body = JsonSerializer.SerializeToElement(result.Should().BeOfType<OkObjectResult>().Which.Value, JsonSerializerOptions.Web);
        body.GetProperty("result").EnumerateArray().Select(food => food.GetProperty("name").GetString())
            .Should().Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>An id of digits and one <c>e</c> parses as an infinite number, and one of digits as a number that has lost some.</summary>
    [Theory]
    [InlineData("_id", "1234567890e1234567890123")]
    [InlineData("identifier", "123456789012345678901234")]
    [InlineData("notes", "007")]
    [InlineData("notes", "NaN")]
    [InlineData("notes", "true")]
    [InlineData("notes", "1.50")]
    public async Task AValueOfATextFieldStaysText(string field, string value)
    {
        var find = JsonSerializer.Deserialize<JsonElement>((await FindSentFor(value, field + "$gte"))!);

        find.GetProperty(field).GetProperty("$gte").GetString().Should().Be(value);
    }

    private static async Task<JsonElement> CarbsOperand(string value)
    {
        var find = await FindSentFor(value);
        return JsonSerializer.Deserialize<JsonElement>(find!).GetProperty("carbs").GetProperty("$gte");
    }

    private static async Task<string?> FindSentFor(string value, string filter = "carbs$gte")
    {
        string? find = null;
        var treatments = new Mock<ITreatmentService>();
        treatments
            .Setup(s => s.QueryTreatmentsAsync(It.IsAny<TreatmentQuery>(), It.IsAny<CancellationToken>()))
            .Callback<TreatmentQuery, CancellationToken>((query, _) => find = query.Find)
            .ReturnsAsync([]);
        var controller = new TreatmentsController(
            Mock.Of<IDocumentProcessingService>(), treatments.Object, NullLogger<TreatmentsController>.Instance)
        {
            ControllerContext = Context(filter, value),
        };

        await controller.GetTreatments();

        return find;
    }

    private static ControllerContext Context(string filter, string value) => new()
    {
        HttpContext = new DefaultHttpContext { Request = { QueryString = QueryString.Create(filter, value) } },
    };
}
