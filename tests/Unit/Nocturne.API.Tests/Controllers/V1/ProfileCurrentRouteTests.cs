using System.Globalization;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Controllers.V1;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V1;

[Trait("Category", "Unit")]
public class ProfileCurrentRouteTests
{
    [Fact]
    public async Task GetCurrentProfile_WithNoProfile_AnswersTheJsonLiteralNull()
    {
        var projection = new Mock<IProfileProjectionService>();
        projection
            .Setup(p => p.GetCurrentProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((Profile?)null);

        var result = await NewController(projection.Object).GetCurrentProfile();

        var content = result.Should().BeOfType<ContentResult>().Which;
        content.Content.Should().Be("null");
        content.ContentType.Should().Be("application/json");
        content.StatusCode.Should().BeNull();
    }

    [Fact]
    public async Task GetCurrentProfile_WithAProfile_AnswersTheProfileObject()
    {
        var profile = new Profile { Id = "5f8d0c1e8a7b4c3d9e5f0001", DefaultProfile = "Day" };
        var projection = new Mock<IProfileProjectionService>();
        projection
            .Setup(p => p.GetCurrentProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(profile);

        var result = await NewController(projection.Object).GetCurrentProfile();

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(profile);
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 5, 400, TimeSpan.Zero);

    private static readonly Profile Day = new() { Id = "5f8d0c1e8a7b4c3d9e5f0001", DefaultProfile = "Day" };

    /// <summary>A profile read at <see cref="Now"/>, of a profile whose collection last changed at <paramref name="changedAt"/>.</summary>
    private static ProfileController Changed(DateTimeOffset changedAt, DateTimeOffset ifModifiedSince)
    {
        var projection = new Mock<IProfileProjectionService>();
        projection
            .Setup(p => p.GetCurrentProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Day);
        projection
            .Setup(p => p.GetProfileByIdAsync(Day.Id!, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Day);
        projection
            .Setup(p => p.GetProfilesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Day]);
        var collections = new Mock<ICollectionLastModifiedReader>();
        collections
            .Setup(c => c.LastModifiedAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(changedAt.UtcDateTime);

        var controller = NewController(projection.Object, collections.Object, new FakeTimeProvider(Now));
        controller.Request.Headers.IfModifiedSince = ifModifiedSince.ToString("R", CultureInfo.InvariantCulture);
        return controller;
    }

    [Fact]
    public async Task GetCurrentProfile_ConditionalOnTheLastModifiedItSent_AnswersNotModified()
    {
        var controller = Changed(Now.AddSeconds(-2).AddMilliseconds(300), ifModifiedSince: Now.AddSeconds(-2).AddMilliseconds(-400));

        var result = await controller.GetCurrentProfile();

        result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status304NotModified);
        controller.Response.Headers.LastModified.ToString().Should().Be("Tue, 01 Dec 2026 12:00:03 GMT");
    }

    [Fact]
    public async Task GetProfiles_ConditionalOnTheLastModifiedItSent_AnswersNotModified() =>
        (await Changed(Now.AddSeconds(-2), ifModifiedSince: Now.AddSeconds(-2)).GetProfiles())
            .Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status304NotModified);

    [Fact]
    public async Task GetProfile_ConditionalOnTheLastModifiedItSent_AnswersNotModified() =>
        (await Changed(Now.AddSeconds(-2), ifModifiedSince: Now.AddSeconds(-2)).GetProfile(Day.Id!))
            .Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status304NotModified);

    [Fact]
    public async Task GetCurrentProfile_InTheSecondOfItsLastChange_SendsNoLastModified_AndAnswersInFull()
    {
        // A write later in this second would carry the same whole-second Last-Modified as this read.
        var controller = Changed(Now.AddMilliseconds(-300), ifModifiedSince: Now.AddMilliseconds(-400));

        var result = await controller.GetCurrentProfile();

        result.Should().BeOfType<OkObjectResult>();
        controller.Response.Headers.LastModified.Should().BeEmpty(
            "a poller echoing it would be answered 304 over a write later in the same second");
    }

    private static readonly Profile Projected = new() { Id = "5f8d0c1e8a7b4c3d9e5f00aa", DefaultProfile = "Default" };

    private static Mock<IProfileProjectionService> NothingStoredProjecting()
    {
        var projection = new Mock<IProfileProjectionService>();
        projection.Setup(p => p.GetCurrentProfileAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Profile?)null);
        projection.Setup(p => p.GetProfilesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        projection.Setup(p => p.GetProjectedProfileAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Projected);
        return projection;
    }

    [Fact]
    public async Task GetCurrentProfile_NothingStoredButSchedules_AnswersTheProjectedDocument()
    {
        var result = await NewController(NothingStoredProjecting().Object).GetCurrentProfile();

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(Projected);
    }

    [Fact]
    public async Task GetCurrentProfile_AStoredDocumentExists_NeverAsksForTheProjection()
    {
        var stored = new Profile { Id = "5f8d0c1e8a7b4c3d9e5f0001", DefaultProfile = "Day" };
        var projection = NothingStoredProjecting();
        projection.Setup(p => p.GetCurrentProfileAsync(It.IsAny<CancellationToken>())).ReturnsAsync(stored);

        var result = await NewController(projection.Object).GetCurrentProfile();

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(stored);
        projection.Verify(p => p.GetProjectedProfileAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetProfiles_NothingStoredButSchedules_AnswersTheProjectedDocumentAlone()
    {
        var result = await NewController(NothingStoredProjecting().Object).GetProfiles();

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeEquivalentTo(new[] { Projected });
    }

    [Fact]
    public async Task GetProfiles_AStoredDocumentExists_NeverAsksForTheProjection()
    {
        var stored = new Profile { Id = "5f8d0c1e8a7b4c3d9e5f0001", DefaultProfile = "Day" };
        var projection = NothingStoredProjecting();
        projection.Setup(p => p.GetProfilesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([stored]);

        var result = await NewController(projection.Object).GetProfiles();

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeEquivalentTo(new[] { stored });
        projection.Verify(p => p.GetProjectedProfileAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TheHistoryAndTheSpecRead_DoNotServeTheProjection()
    {
        var projection = NothingStoredProjecting();
        var controller = NewController(projection.Object);

        (await controller.GetProfileHistory()).Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeEquivalentTo(Array.Empty<Profile>());
        (await controller.GetProfile(Projected.Id!)).Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeEquivalentTo(Array.Empty<Profile>());

        projection.Verify(p => p.GetProjectedProfileAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetCurrentProfile_AScheduleChangedAfterTheProjectionWasRead_IsNotAnsweredNotModified()
    {
        var projection = NothingStoredProjecting();
        var collections = new Mock<ICollectionLastModifiedReader>();
        var stamp = Now.AddSeconds(-30);
        collections.Setup(c => c.LastModifiedAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(stamp.UtcDateTime);
        var seen = NewController(projection.Object, collections.Object, new FakeTimeProvider(Now));
        seen.Request.Headers.IfModifiedSince = stamp.ToString("R", CultureInfo.InvariantCulture);
        (await seen.GetCurrentProfile()).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status304NotModified);

        collections.Setup(c => c.LastModifiedAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(stamp.AddSeconds(10).UtcDateTime);
        var changed = NewController(projection.Object, collections.Object, new FakeTimeProvider(Now));
        changed.Request.Headers.IfModifiedSince = stamp.ToString("R", CultureInfo.InvariantCulture);

        (await changed.GetCurrentProfile()).Should().BeOfType<OkObjectResult>();
    }

    private static ProfileController NewController(
        IProfileProjectionService projection, ICollectionLastModifiedReader? collections = null, TimeProvider? time = null) =>
        new(projection, Mock.Of<IProfileWriteService>(), Mock.Of<IDocumentProcessingService>(), NullLogger<ProfileController>.Instance,
            collections ?? Mock.Of<ICollectionLastModifiedReader>(), time ?? TimeProvider.System)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
}
