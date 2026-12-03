using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Wrapped;
using Nocturne.API.Services.Wrapped;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Wrapped;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Tests.Controllers.V4.Wrapped;

public class WrappedControllerTests
{
    private static WrappedController ControllerOver(IWrappedService service) =>
        new(service) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

    [Fact]
    public async Task TheStoryOfTheYearAskedForIsServed()
    {
        var story = new WrappedStory { Year = 2026, Slides = [new WrappedSlide { Kind = WrappedSlideKind.Cover }] };
        var service = new Mock<IWrappedService>();
        service.Setup(s => s.GetStoryAsync(2026, It.IsAny<WrappedCaller>(), It.IsAny<CancellationToken>())).ReturnsAsync(story);
        var controller = ControllerOver(service.Object);

        var result = await controller.GetStory(2026);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(story);
        controller.Response.Headers.CacheControl.ToString().Should().BeEmpty();
    }

    [Fact]
    public async Task AYearOutsideTheWindowIsATypedAnswerThatIsNotCached()
    {
        var service = new Mock<IWrappedService>();
        service.Setup(s => s.GetStoryAsync(2019, It.IsAny<WrappedCaller>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WrappedStory { Year = 2019, Reason = WrappedUnavailableReason.NotInWindow });
        var controller = ControllerOver(service.Object);

        var result = await controller.GetStory(2019);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WrappedStory>()
            .Which.Reason.Should().Be(WrappedUnavailableReason.NotInWindow);
        controller.Response.Headers.CacheControl.ToString().Should().Be("no-store");
    }

    [Fact]
    public async Task AvailabilityIsServed()
    {
        var availability = new WrappedAvailability(true, 2026, false, new DateOnly(2026, 12, 1), new DateOnly(2027, 1, 31), null);
        var service = new Mock<IWrappedService>();
        service.Setup(s => s.GetAvailabilityAsync(It.IsAny<WrappedCaller>(), It.IsAny<CancellationToken>())).ReturnsAsync(availability);

        var result = await ControllerOver(service.Object).GetAvailability();

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(availability);
    }

    [Theory]
    [InlineData(nameof(WrappedController.GetStory))]
    [InlineData(nameof(WrappedController.GetAvailability))]
    public void EveryActionIsARemoteQueryCachedOnlyByTheClient(string action)
    {
        var method = typeof(WrappedController).GetMethod(action)!;

        method.GetCustomAttribute<RemoteQueryAttribute>().Should().NotBeNull();
        method.GetCustomAttribute<ResponseCacheAttribute>()!.Location.Should().Be(ResponseCacheLocation.Client);
    }

    [Fact]
    public void TheControllerNeedsReportsRead()
    {
        typeof(WrappedController).GetCustomAttribute<RequireScopeAttribute>().Should().NotBeNull();
        typeof(WrappedController).GetCustomAttribute<RouteAttribute>()!.Template.Should().Be("api/v4/wrapped");
        typeof(WrappedController).GetCustomAttribute<ClientPropertyNameAttribute>().Should().NotBeNull();
        Scope.ReportsRead.Should().Be("reports.read");
    }
}
