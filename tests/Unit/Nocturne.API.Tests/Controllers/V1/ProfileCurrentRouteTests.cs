using System.Globalization;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Controllers.V1;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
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

    [Theory]
    [InlineData("?count=2", "4,3")]
    [InlineData("?count=2&sort[startDate]=1", "0,1")]
    public async Task GetProfileHistory_ServesThePageAtTheEndTheSortNames(string query, string ids)
    {
        var newestFirst = Enumerable.Range(0, 5).Reverse()
            .Select(i => new Profile { Id = i.ToString(CultureInfo.InvariantCulture) })
            .ToList();
        var projection = new Mock<IProfileProjectionService>();
        projection
            .Setup(p => p.GetProfilesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int count, int _, bool _, CancellationToken _) => newestFirst.Take(count).ToList());
        var controller = NewController(projection.Object);
        controller.Request.QueryString = new QueryString(query);

        var result = (await controller.GetProfileHistory(count: 2)).Result;

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<Profile[]>()
            .Which.Select(p => p.Id).Should().Equal(ids.Split(','));
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 5, 400, TimeSpan.Zero);

    private static readonly Profile Day = new() { Id = "5f8d0c1e8a7b4c3d9e5f0001", DefaultProfile = "Day" };

    /// <summary>A profile read at <see cref="Now"/>, of a profile whose collection last changed at <paramref name="changedAt"/>.</summary>
    private static ProfileController Changed(
        DateTimeOffset changedAt, DateTimeOffset ifModifiedSince, ProfileChange? change = null)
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
            .Setup(c => c.ProfileChangeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(change ?? new ProfileChange(changedAt.UtcDateTime));

        var controller = NewController(projection.Object, collections.Object, new FakeTimeProvider(Now));
        controller.Request.Headers.IfModifiedSince = ifModifiedSince.ToString("R", CultureInfo.InvariantCulture);
        return controller;
    }

    [Fact]
    public async Task GetCurrentProfile_ConditionalOnTheLastModifiedItSent_AnswersNotModified()
    {
        var controller = Changed(Now.AddSeconds(-5).AddMilliseconds(300), ifModifiedSince: Now.AddSeconds(-5).AddMilliseconds(-400));

        var result = await controller.GetCurrentProfile();

        result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status304NotModified);
        controller.Response.Headers.LastModified.ToString().Should().Be("Tue, 01 Dec 2026 12:00:00 GMT");
        controller.Response.Headers.CacheControl.ToString().Should().Be("private, no-cache");
    }

    [Fact]
    public async Task GetProfiles_ConditionalOnTheLastModifiedItSent_AnswersNotModified() =>
        (await Changed(Now.AddSeconds(-5), ifModifiedSince: Now.AddSeconds(-5)).GetProfiles())
            .Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status304NotModified);

    [Fact]
    public async Task GetProfile_ConditionalOnTheLastModifiedItSent_AnswersNotModified() =>
        (await Changed(Now.AddSeconds(-5), ifModifiedSince: Now.AddSeconds(-5)).GetProfile(Day.Id!))
            .Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status304NotModified);

    [Theory]
    [InlineData(-300)]
    [InlineData(-2400)]
    public async Task GetCurrentProfile_WhileAWriteOfTheSameSecondMayStillCommit_SendsNoLastModified_AndAnswersInFull(int changedMs)
    {
        var controller = Changed(Now.AddMilliseconds(changedMs), ifModifiedSince: Now);

        var result = await controller.GetCurrentProfile();

        result.Should().BeOfType<OkObjectResult>();
        controller.Response.Headers.LastModified.Should().BeEmpty(
            "a poller echoing it would be answered 304 over another write of the same second");
        controller.Response.Headers.CacheControl.ToString().Should().Be("private, no-cache");
    }

    [Fact]
    public async Task EveryProfileRead_OfAShare_SendsNoLastModified_AndAnswersInFull()
    {
        foreach (var read in new Func<ProfileController, Task<ActionResult?>>[]
        {
            async c => await c.GetCurrentProfile() as ActionResult,
            async c => (await c.GetProfiles()).Result,
            async c => (await c.GetProfile(Day.Id!)).Result,
        })
        {
            var controller = Changed(Now.AddHours(-1), ifModifiedSince: Now, new ProfileChange(null, Unreadable: true));

            (await read(controller)).Should().BeOfType<OkObjectResult>();
            controller.Response.Headers.LastModified.Should().BeEmpty();
            controller.Response.Headers.CacheControl.ToString().Should().Be("private, no-cache");
        }
    }

    [Theory]
    [InlineData(false, -10, 200)]
    [InlineData(false, -5, 304)]
    [InlineData(true, -10, 200)]
    [InlineData(true, -5, 304)]
    public async Task GetCurrentProfile_NewerThanTheCollection_IsModifiedWhenItCameIntoForceOrWasWritten(
        bool written, int since, int status)
    {
        var projection = new Mock<IProfileProjectionService>();
        projection.Setup(p => p.GetCurrentProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Profile
            {
                Id = Day.Id,
                Mills = Now.AddSeconds(written ? -3600 : -5).ToUnixTimeMilliseconds(),
                SrvModified = Now.AddSeconds(written ? -5 : -3600).ToUnixTimeMilliseconds(),
            });
        var collections = new Mock<ICollectionLastModifiedReader>();
        collections.Setup(c => c.ProfileChangeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProfileChange(Now.AddHours(-1).UtcDateTime));
        var controller = NewController(projection.Object, collections.Object, new FakeTimeProvider(Now));
        controller.Request.Headers.IfModifiedSince = Now.AddSeconds(since).ToString("R", CultureInfo.InvariantCulture);

        (await controller.GetCurrentProfile()).Should().BeAssignableTo<IStatusCodeActionResult>()
            .Which.StatusCode.Should().Be(status);
    }

    [Fact]
    public async Task GetProfiles_NothingStoredAndNothingEverWritten_IsModifiedADayAgo()
    {
        var projection = NothingStoredProjecting();
        projection.Setup(p => p.GetProjectedProfileAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Profile?)null);
        var controller = NewController(projection.Object, time: new FakeTimeProvider(Now));

        (await controller.GetProfiles()).Result.Should().BeOfType<OkObjectResult>();

        controller.Response.Headers.LastModified.ToString().Should().Be("Mon, 30 Nov 2026 12:00:05 GMT");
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

    /// <summary>A find can match an older document than the newest ones, so it reads past the count.</summary>
    [Theory]
    [InlineData("?count=3", 3, 3)]
    [InlineData("?count=3&find[defaultProfile]=Day", 1_000, 3)]
    [InlineData("?count=3&find[defaultProfile][$near]=Day", 1_000, 0)]
    public async Task TheHistory_ReadsOnlyThePageUnlessAFindFiltersIt(string query, int read, int served)
    {
        var asked = 0;
        var projection = NothingStoredProjecting();
        projection.Setup(p => p.GetProfilesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((int count, int _, bool _, CancellationToken _) => asked = count)
            .ReturnsAsync((int count, int _, bool _, CancellationToken _) =>
                Enumerable.Range(0, Math.Min(count, 20)).Select(_ => new Profile { DefaultProfile = "Day" }).ToArray());
        var controller = NewController(projection.Object);
        controller.ControllerContext.HttpContext ??= new Microsoft.AspNetCore.Http.DefaultHttpContext();
        controller.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString(query);

        var result = await controller.GetProfileHistory(3);

        asked.Should().Be(read);
        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<Profile[]>().Which.Should().HaveCount(served);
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
        collections.Setup(c => c.ProfileChangeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProfileChange(stamp.UtcDateTime));
        var seen = NewController(projection.Object, collections.Object, new FakeTimeProvider(Now));
        seen.Request.Headers.IfModifiedSince = stamp.ToString("R", CultureInfo.InvariantCulture);
        (await seen.GetCurrentProfile()).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status304NotModified);

        collections.Setup(c => c.ProfileChangeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProfileChange(stamp.AddSeconds(10).UtcDateTime));
        var changed = NewController(projection.Object, collections.Object, new FakeTimeProvider(Now));
        changed.Request.Headers.IfModifiedSince = stamp.ToString("R", CultureInfo.InvariantCulture);

        (await changed.GetCurrentProfile()).Should().BeOfType<OkObjectResult>();
    }

    private static ProfileController NewController(
        IProfileProjectionService projection, ICollectionLastModifiedReader? collections = null, TimeProvider? time = null) =>
        new(projection, Mock.Of<IProfileWriteService>(), Mock.Of<IDocumentProcessingService>(), NullLogger<ProfileController>.Instance,
            collections ?? Mock.Of<ICollectionLastModifiedReader>(), time ?? TimeProvider.System)
        {
            ControllerContext = new ControllerContext { HttpContext = Uploader() },
        };

    private static DefaultHttpContext Uploader()
    {
        var context = new DefaultHttpContext();
        context.SetGrantedScopes(Scope.Normalize([Scope.TherapyReadWrite]));
        return context;
    }
}
