using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Controllers.V4.Treatments;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4;

/// <summary>
/// The foods without carbs are read for the instants asked for, in UTC because Npgsql refuses any other
/// offset, and a range over the limit is refused.
/// </summary>
[Trait("Category", "Unit")]
public class MealMatchingControllerFoodsWithoutCarbsTests
{
    private static readonly DateTimeOffset From = new(2026, 7, 20, 0, 0, 0, TimeSpan.FromHours(10));

    private readonly Mock<IConnectorFoodEntryRepository> _entries = new();

    private MealMatchingController Controller() => new(
        Mock.Of<IMealMatchingService>(), Mock.Of<IMealMatchLinker>(), _entries.Object,
        Mock.Of<IInAppNotificationService>(), TimeProvider.System,
        Mock.Of<IMyFitnessPalMatchingSettingsService>(), Mock.Of<ILogger<MealMatchingController>>())
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
    };

    [Fact]
    public async Task GetFoodsWithoutCarbs_ReadsTheRangeInUtc()
    {
        var soup = new ConnectorFoodEntry { FoodName = "soup" };
        _entries
            .Setup(r => r.GetUnlinkedWithoutCarbsAsync(
                It.Is<DateTimeOffset>(d => d == From && d.Offset == TimeSpan.Zero),
                It.Is<DateTimeOffset>(d => d == From.AddDays(1) && d.Offset == TimeSpan.Zero),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([soup]);

        var result = await Controller().GetFoodsWithoutCarbs(From, From.AddDays(1));

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<ConnectorFoodEntry[]>().Which.Should().Equal(soup);
    }

    [Fact]
    public async Task GetFoodsWithoutCarbs_RefusesARangeOverTheLimit()
    {
        var result = await Controller().GetFoodsWithoutCarbs(From, From.AddYears(30));

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        _entries.VerifyNoOtherCalls();
    }
}
