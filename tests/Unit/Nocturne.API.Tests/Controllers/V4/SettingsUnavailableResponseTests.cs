using System.Data.Common;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.API.Controllers.V4.TenantAdmin;
using Nocturne.API.Controllers.V4.Treatments;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Configuration;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4;

/// <summary>
/// A read that cannot reach the tenant's settings is temporary and retryable, so the endpoints
/// that refuse to answer without them say 503 rather than letting the refusal surface as an
/// unhandled 500.
/// </summary>
[Trait("Category", "Unit")]
public class SettingsUnavailableResponseTests
{
    [Fact]
    public async Task GetSuggestion_answers503WhenTheSettingsReadFailed()
    {
        var service = new Mock<ICompressionLowService>();
        service
            .Setup(s => s.GetSuggestionWithEntriesAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SettingsUnavailableException("UI settings", Mock.Of<DbException>()));

        var controller = new CompressionLowController(
            service.Object,
            Mock.Of<ICompressionLowDetectionService>()
        )
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        (await controller.GetSuggestion(Guid.NewGuid()))
            .Result.Should()
            .BeOfType<ObjectResult>()
            .Which.StatusCode.Should()
            .Be(StatusCodes.Status503ServiceUnavailable);
    }

    [Fact]
    public async Task GetSuggestions_answers503WhenTheSettingsReadFailedInTheStore()
    {
        var controller = NewMealMatchingController(settingsRead: Mock.Of<DbException>());

        var problem = (await controller.GetSuggestions(null, null)).Result.Should().BeOfType<ObjectResult>().Subject;

        problem.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Title.Should().Be("Settings Unavailable");
        problem.Value.As<ProblemDetails>().Detail.Should().Be(
            "Your matching settings could not be read just now, so no suggestions can be offered. Try again in a moment.");
    }

    [Fact]
    public async Task GetSuggestions_answers503WhenAStoredSettingsColumnIsUnreadable()
    {
        var controller = NewMealMatchingController(settingsRead: new JsonException("bad column"));

        (await controller.GetSuggestions(null, null))
            .Result.Should()
            .BeOfType<ObjectResult>()
            .Which.StatusCode.Should()
            .Be(StatusCodes.Status503ServiceUnavailable);
    }

    [Fact]
    public async Task GetSuggestions_letsAStoreFailureAfterTheSettingsReadReachTheErrorHandler()
    {
        var controller = NewMealMatchingController(suggestions: Mock.Of<DbException>());

        await controller
            .Invoking(c => c.GetSuggestions(null, null))
            .Should()
            .ThrowAsync<DbException>();
    }

    [Fact]
    public async Task GetSuggestions_doesNotTurnADefectInto503()
    {
        var controller = NewMealMatchingController(settingsRead: new InvalidOperationException("defect"));

        await controller
            .Invoking(c => c.GetSuggestions(null, null))
            .Should()
            .ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task GetSuggestions_doesNotTurnCancellationInto503()
    {
        var controller = NewMealMatchingController(settingsRead: new OperationCanceledException());

        await controller
            .Invoking(c => c.GetSuggestions(null, null))
            .Should()
            .ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task GetMyFitnessPalSettings_answers503WhenTheSettingsReadFailedInTheStore()
    {
        var controller = NewMyFitnessPalController(Mock.Of<DbException>());

        var problem = (await controller.GetMyFitnessPalSettings()).Result.Should().BeOfType<ObjectResult>().Subject;

        problem.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Title.Should().Be("Settings Unavailable");
        problem.Value.As<ProblemDetails>().Detail.Should().Be(
            "Settings could not be read and have not been changed. Try again.");
    }

    [Fact]
    public async Task GetMyFitnessPalSettings_doesNotTurnADefectInto503()
    {
        var controller = NewMyFitnessPalController(new InvalidOperationException("defect"));

        await controller
            .Invoking(c => c.GetMyFitnessPalSettings())
            .Should()
            .ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task GetMyFitnessPalSettings_doesNotTurnCancellationInto503()
    {
        var controller = NewMyFitnessPalController(new OperationCanceledException());

        await controller
            .Invoking(c => c.GetMyFitnessPalSettings())
            .Should()
            .ThrowAsync<OperationCanceledException>();
    }

    private static MealMatchingController NewMealMatchingController(
        Exception? settingsRead = null,
        Exception? suggestions = null)
    {
        var settingsService = new Mock<IMyFitnessPalMatchingSettingsService>();
        var settingsSetup = settingsService.Setup(s => s.GetSettingsAsync(It.IsAny<CancellationToken>()));
        if (settingsRead is null)
            settingsSetup.ReturnsAsync(new MyFitnessPalMatchingSettings());
        else
            settingsSetup.ThrowsAsync(settingsRead);

        var service = new Mock<IMealMatchingService>();
        var suggestionsSetup = service.Setup(s =>
            s.GetSuggestionsAsync(
                It.IsAny<MyFitnessPalMatchingSettings>(),
                It.IsAny<DateTimeOffset>(),
                It.IsAny<DateTimeOffset>(),
                It.IsAny<CancellationToken>()
            )
        );
        if (suggestions is null)
            suggestionsSetup.ReturnsAsync([]);
        else
            suggestionsSetup.ThrowsAsync(suggestions);

        return new MealMatchingController(
            service.Object,
            Mock.Of<IMealMatchLinker>(),
            Mock.Of<IConnectorFoodEntryRepository>(),
            Mock.Of<IInAppNotificationService>(),
            TimeProvider.System,
            settingsService.Object,
            NullLogger<MealMatchingController>.Instance
        )
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    private static MyFitnessPalSettingsController NewMyFitnessPalController(Exception readFails)
    {
        var service = new Mock<IMyFitnessPalMatchingSettingsService>();
        service
            .Setup(s => s.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(readFails);

        return new MyFitnessPalSettingsController(
            service.Object,
            NullLogger<MyFitnessPalSettingsController>.Instance
        )
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }
}
