using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Wrapped;
using Nocturne.API.Tests.Services.Profiles;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Models.Configuration;
using System.Reflection;
using static Nocturne.API.Tests.Controllers.V4.Profiles.UISettingsControllerHarness;

namespace Nocturne.API.Tests.Controllers.V4.Profiles;

/// <summary>
/// Unit coverage for <c>GET ui-settings/{section}</c> and the demo-mode aggregate on
/// <see cref="UISettingsController"/>. Every <see cref="UISettingsSections"/> entry must be
/// addressable, and demo mode must inherit whatever it does not fixture itself.
/// </summary>
[Trait("Category", "Unit")]
public class UISettingsControllerSectionTests
{
    /// <summary>
    /// A client that saves the whole document writes a defaults document served for a read that
    /// failed straight back over every section the tenant owns.
    /// The read refuses instead, and 503 is the retryable way to say so.
    /// </summary>
    [Theory]
    [MemberData(nameof(UnreadableStore))]
    public async Task GetUISettings_refusesToServeDefaultsWhenTheReadFails(Exception failure)
    {
        var controller = NewController(Failing(failure));

        AssertUnavailable((await controller.GetUISettings()).Result);
    }

    [Theory]
    [MemberData(nameof(UnreadableStore))]
    public async Task GetSectionSettings_refusesTheSectionWhenTheReadFails(Exception failure)
    {
        var controller = NewController(Failing(failure));

        AssertUnavailable((await controller.GetSectionSettings("dataQuality")).Result);
    }

    [Fact]
    public async Task GetSectionSettings_readsOnlyItsSection()
    {
        var service = new Mock<IUISettingsService>();
        service
            .Setup(s => s.GetSectionAsync<object>("dataQuality", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DataQualitySettings());

        var result = await NewController(service.Object).GetSectionSettings("dataQuality");

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<DataQualitySettings>();
        service.Verify(s => s.GetSettingsAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetSectionSettings_fillsTheConnectorCatalogIntoTheServicesSection()
    {
        var service = new Mock<IUISettingsService>();
        service
            .Setup(s => s.GetSectionAsync<object>("services", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServicesSettings());

        var result = await NewController(service.Object).GetSectionSettings("services");

        var services = result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<ServicesSettings>().Subject;
        services.AvailableServices.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task AReadThatFailsForAnotherReasonIsNotAnsweredAsUnavailable()
    {
        var controller = NewController(Failing(new InvalidOperationException("defect")));

        await controller.Invoking(c => c.GetUISettings()).Should().ThrowAsync<InvalidOperationException>();
        await controller.Invoking(c => c.GetSectionSettings("dataQuality")).Should().ThrowAsync<InvalidOperationException>();
    }

    public static TheoryData<Exception> UnreadableStore => new()
    {
        new StoreOutage(),
        new JsonException("a stored column does not read"),
    };

    private static void AssertUnavailable(IActionResult? result)
    {
        var answer = result.Should().BeOfType<ObjectResult>().Subject;
        answer.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        answer.Value.Should().BeOfType<ProblemDetails>().Which.Title.Should().Be("Settings Unavailable");
    }

    private static IUISettingsService Failing(Exception failure)
    {
        var service = new Mock<IUISettingsService>();
        service.Setup(s => s.GetSettingsAsync(It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        service.Setup(s => s.GetSectionAsync<object>(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        return service.Object;
    }

    [Fact]
    public async Task GetSectionSettings_servesEverySectionTheAggregateOwns()
    {
        var controller = NewController();
        await controller.SaveUISettings(new UISettingsConfiguration());

        foreach (var section in UISettingsSections.All)
        {
            var result = await controller.GetSectionSettings(section.Name);

            result
                .Result.Should()
                .BeOfType<OkObjectResult>($"section {section.Name} should be addressable")
                .Which.Value.Should()
                .BeAssignableTo(section.Type);
        }
    }

    [Fact]
    public async Task GetSectionSettings_servesThePersistedDataQualitySection()
    {
        var controller = NewController();
        var settings = new UISettingsConfiguration();
        settings.DataQuality.SleepSchedule.BedtimeHour = 1;
        settings.DataQuality.SleepSchedule.Timezone = "Pacific/Auckland";
        settings.DataQuality.CompressionLowDetection.Enabled = false;
        await controller.SaveUISettings(settings);

        var dataQuality = OkValue<DataQualitySettings>(
            (await controller.GetSectionSettings("dataQuality")).Result
        );

        dataQuality.SleepSchedule.BedtimeHour.Should().Be(1);
        dataQuality.SleepSchedule.Timezone.Should().Be("Pacific/Auckland");
        dataQuality.CompressionLowDetection.Enabled.Should().BeFalse();
    }

    [Theory]
    [InlineData("Devices")]
    [InlineData("DEVICES")]
    [InlineData("dataquality")]
    [InlineData("DATAQUALITY")]
    [InlineData("DataQuality")]
    public async Task GetSectionSettings_matchesSectionNamesWithoutRegardToCase(string section)
    {
        var controller = NewController();

        var result = await controller.GetSectionSettings(section);

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task GetSectionSettings_reports404_forASectionTheAggregateDoesNotOwn()
    {
        var controller = NewController();

        var result = await controller.GetSectionSettings("therapy");

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task GetSectionSettings_quotesALongUnknownSectionCutToTheBound()
    {
        var controller = NewController();

        var result = await controller.GetSectionSettings(new string('s', 500));

        var problem = result.Result.Should().BeOfType<ObjectResult>().Subject.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Be($"Unknown settings section: {new string('s', 61)}...");
    }

    [Fact]
    public async Task GetUISettings_inDemoMode_inheritsEverySectionItDoesNotFixture()
    {
        var controller = NewController(demoMode: true);

        var settings = OkValue<UISettingsConfiguration>((await controller.GetUISettings()).Result);

        settings.Features.Widgets.Should().BeEquivalentTo(new FeatureSettings().Widgets);
        settings.Features.Display.Should().BeEquivalentTo(new DisplaySettings());
        settings.Algorithm.Should().BeEquivalentTo(new AlgorithmSettings());
        settings.Notifications.Should().BeEquivalentTo(new NotificationSettings());
        settings.DataQuality.Should().BeEquivalentTo(new DataQualitySettings());
        settings.Services!.SyncSettings.Should().BeEquivalentTo(new SyncSettings());
    }

    [Fact]
    public async Task GetUISettings_inDemoMode_keepsItsSampleDevicesServicesAndPlugins()
    {
        var controller = NewController(demoMode: true);

        var settings = OkValue<UISettingsConfiguration>((await controller.GetUISettings()).Result);

        settings.Devices!.ConnectedDevices.Should().NotBeEmpty();
        settings.Services!.ConnectedServices.Should().NotBeEmpty();
        settings.Features.Plugins.Should().ContainKey("delta");
    }

    [Fact]
    public void ASavedChoiceOfTheHealthSourcesClearsTheYearInReview() =>
        typeof(UISettingsController).GetCustomAttribute<ClearsTenantCacheAttribute>()!.Families
            .Should().Contain(WrappedLimits.CacheFamily);
}
