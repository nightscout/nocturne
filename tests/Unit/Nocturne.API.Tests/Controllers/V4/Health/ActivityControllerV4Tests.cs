using Nocturne.API.Authorization;
using Nocturne.API.Services.Health;
using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Controllers.V4.Health;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Mappers;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Health;

/// <summary>
/// Controller-level tests for the per-category write-scope gate on the v4 merged activity endpoint.
/// </summary>
[Trait("Category", "Unit")]
public class ActivityControllerV4Tests
{
    private readonly Mock<IActivityService> _service = new();
    private readonly Mock<IActivityDecomposer> _decomposer = new();
    private readonly ActivityController _controller;

    public ActivityControllerV4Tests()
    {
        _controller = new ActivityController(_service.Object, _decomposer.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        _decomposer.Setup(d => d.RequiredWriteScope(It.IsAny<Activity>()))
            .Returns(Scope.TreatmentsReadWrite);
        _service.Setup(s => s.CountActivitiesByCategoryAsync(
                It.IsAny<IReadOnlySet<string>>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, long>());
        _service.Setup(s => s.GetStoredActivitiesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
    }

    private void GrantScopes(params string[] scopes) =>
        _controller.HttpContext.Items["GrantedScopes"] = (IReadOnlySet<string>)new HashSet<string>(scopes);

    [Fact]
    public async Task GetActivities_LimitAtWindow_ReachesServiceUnchanged()
    {
        await _controller.GetActivities(V4ReadLimits.MaxMergedPageWindow, 0, null, null, CancellationToken.None);

        VerifyFetched(count: V4ReadLimits.MaxMergedPageWindow, skip: 0);
    }

    [Fact]
    public async Task GetActivities_LimitAboveWindow_IsClampedToWindow()
    {
        await _controller.GetActivities(V4ReadLimits.MaxMergedPageWindow + 1, 0, null, null, CancellationToken.None);

        VerifyFetched(count: V4ReadLimits.MaxMergedPageWindow, skip: 0);
    }

    [Fact]
    public async Task GetActivities_OffsetInsideWindow_LeavesOnlyTheRemainder()
    {
        await _controller.GetActivities(V4ReadLimits.MaxMergedPageWindow, 1, null, null, CancellationToken.None);

        VerifyFetched(count: V4ReadLimits.MaxMergedPageWindow - 1, skip: 1);
    }

    [Fact]
    public async Task GetActivities_OffsetAtWindow_LeavesNothing()
    {
        await _controller.GetActivities(V4ReadLimits.MaxMergedPageWindow, V4ReadLimits.MaxMergedPageWindow, null, null, CancellationToken.None);

        VerifyFetched(count: 0, skip: V4ReadLimits.MaxMergedPageWindow);
    }

    [Fact]
    public async Task GetActivities_OffsetPastWindow_LeavesNothingRatherThanReopeningIt()
    {
        const int past = V4ReadLimits.MaxMergedPageWindow * 10;

        await _controller.GetActivities(V4ReadLimits.MaxMergedPageWindow, past, null, null, CancellationToken.None);

        VerifyFetched(count: 0, skip: past);
    }

    [Fact]
    public async Task GetActivities_NegativeOffset_IsNormalizedToZero()
    {
        await _controller.GetActivities(100, -1, null, null, CancellationToken.None);

        VerifyFetched(count: 100, skip: 0);
    }

    private void VerifyFetched(int count, int skip) =>
        _service.Verify(x => x.GetShownActivitiesAsync(It.IsAny<IReadOnlySet<string>>(), count, skip, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Once);

    [Fact]
    public async Task GetActivities_Window_ReachesTheReadAndTheCount()
    {
        var from = new DateTime(2026, 1, 3, 8, 0, 0, DateTimeKind.Utc);
        var to = from.AddHours(6);

        await _controller.GetActivities(100, 0, from, to, CancellationToken.None);

        _service.Verify(x => x.GetShownActivitiesAsync(It.IsAny<IReadOnlySet<string>>(), 100, 0, from, to, It.IsAny<CancellationToken>()), Times.Once);
        _service.Verify(x => x.CountActivitiesByCategoryAsync(
            It.IsAny<IReadOnlySet<string>>(), from, to, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetActivities_WindowWiderThanTheDateSpanLimit_IsRefusedWithoutReading()
    {
        var from = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = from.AddDays(V4ReadLimits.MaxDateSpanDays + 2);

        var result = await _controller.GetActivities(100, 0, from, to, CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        _service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CreateActivities_SleepRecordWithoutSleepScope_ReturnsForbidden()
    {
        GrantScopes(Scope.GlucoseReadWrite);
        _decomposer.Setup(d => d.RequiredWriteScope(It.IsAny<Activity>())).Returns(Scope.SleepReadWrite);

        var result = await _controller.CreateActivities(
            [new UpsertActivityRequest { Type = "sleep", Mills = 1700000000000 }], CancellationToken.None);

        result.Result.Should().BeOfType<ScopeForbiddenResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        _service.Verify(
            x => x.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// The payload here is a regular activity, which needs only treatments.readwrite. Only the
    /// record being edited is a sleep session, so the gate has to look at both.
    /// </summary>
    [Fact]
    public async Task UpdateActivity_ExistingRecordIsSleep_WithoutSleepScope_ReturnsForbidden()
    {
        const string id = "sleep-session-1";
        GrantScopes(Scope.TreatmentsReadWrite);
        _service.Setup(x => x.GetStoredActivitiesAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Activity { Id = id, Type = "sleep" }]);
        _decomposer.Setup(d => d.RequiredWriteScope(It.Is<Activity>(a => a.Type == "sleep")))
            .Returns(Scope.SleepReadWrite);

        var result = await _controller.UpdateActivity(
            id,
            new UpsertActivityRequest { Type = "exercise", Mills = 1700000000000 },
            CancellationToken.None);

        result.Result.Should().BeOfType<ScopeForbiddenResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        _service.Verify(
            x => x.UpdateActivityAsync(It.IsAny<string>(), It.IsAny<Activity>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// A state span is written over by its record id, whatever its source. A created activity names none, so it can only
    /// add a row.
    /// </summary>
    [Fact]
    public async Task CreateActivities_ARequestThatNamesARecord_IsCreatedUnderNoIdAndNoSource()
    {
        GrantScopes(Scope.TreatmentsReadWrite);
        List<Activity> created = [];
        _service.Setup(s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Activity> a, WriteOrigin _, CancellationToken _) => new BulkWrite<Activity>(created = [.. a], 0));
        var request = System.Text.Json.JsonSerializer.Deserialize<UpsertActivityRequest>(
            """{"_id":"theirs","id":"theirs","identifier":"theirs","originalId":"theirs","dataSource":"theirs","type":"exercise","mills":1700000000000}""",
            System.Text.Json.JsonSerializerOptions.Web)!;

        await _controller.CreateActivities([request], CancellationToken.None);

        var activity = created.Should().ContainSingle().Subject;
        (activity.Id, activity.UpstreamIdentifier, activity.DataSource).Should().Be((null, null, null));
        ActivityStateSpanMapper.ToStateSpan(activity).OriginalId.Should().BeNull();
    }

    [Theory]
    [InlineData("sleep", true)]
    [InlineData("exercise", false)]
    public async Task CreateActivities_SleepOnlyKey_WritesSleepAndNothingElse(string type, bool allowed)
    {
        var granted = new[] { Scope.SleepReadWrite };
        var attribute = typeof(ActivityController).GetMethod(nameof(ActivityController.CreateActivities))!
            .GetCustomAttribute<Nocturne.API.Attributes.RequireScopeAttribute>()!;
        attribute.RequiredScopes.Should().Contain(Scope.SleepReadWrite);
        GrantScopes(granted);
        _decomposer.Setup(d => d.RequiredWriteScope(It.IsAny<Activity>()))
            .Returns((Activity a) => a.Type == "sleep" ? Scope.SleepReadWrite : Scope.TreatmentsReadWrite);
        _service.Setup(s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Activity> a, WriteOrigin _, CancellationToken _) => new BulkWrite<Activity>(a.ToList(), 0));

        var result = await _controller.CreateActivities(
            [new UpsertActivityRequest { Type = type, Mills = 1700000000000 }],
            CancellationToken.None);

        result.Result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode
            .Should().Be(allowed ? StatusCodes.Status201Created : StatusCodes.Status403Forbidden);
        _service.Verify(
            s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()),
            allowed ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task DeleteActivity_ExistingRecordIsSleep_WithoutSleepScope_ReturnsForbidden()
    {
        const string id = "sleep-session-1";
        GrantScopes(Scope.GlucoseReadWrite);
        _service.Setup(x => x.GetStoredActivitiesAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Activity { Id = id, Type = "sleep" }]);
        _decomposer.Setup(d => d.RequiredWriteScope(It.IsAny<Activity>())).Returns(Scope.SleepReadWrite);

        var result = await _controller.DeleteActivity(id, CancellationToken.None);

        result.Should().BeOfType<ScopeForbiddenResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        _service.Verify(x => x.DeleteActivityAsync(It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateActivity_WithTheScope_WritesAsALiveWrite()
    {
        const string id = "exercise-1";
        GrantScopes(Scope.TreatmentsReadWrite);
        _service.Setup(x => x.GetStoredActivitiesAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Activity { Id = id, Type = "exercise" }]);
        _decomposer.Setup(d => d.RequiredWriteScope(It.IsAny<Activity>())).Returns(Scope.TreatmentsReadWrite);
        _service.Setup(x => x.UpdateActivityAsync(id, It.IsAny<Activity>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, Activity a, WriteOrigin _, CancellationToken _) => a);

        var result = await _controller.UpdateActivity(
            id,
            new UpsertActivityRequest { Type = "exercise", Mills = 1700000000000 },
            CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        _service.Verify(x => x.UpdateActivityAsync(id, It.IsAny<Activity>(), WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
    }

    private Task<Activity> UpdatedWith(UpsertActivityRequest request, params Activity[] stored) =>
        UpdatedWith("record-1", request, stored);

    private async Task<Activity> UpdatedWith(string id, UpsertActivityRequest request, params Activity[] stored)
    {
        GrantScopes(Scope.TreatmentsReadWrite);
        _service.Setup(x => x.GetStoredActivitiesAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync([.. stored]);
        Activity? sent = null;
        _service.Setup(x => x.UpdateActivityAsync(id, It.IsAny<Activity>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .Callback((string _, Activity a, WriteOrigin _, CancellationToken _) => sent = a)
            .ReturnsAsync((string _, Activity a, WriteOrigin _, CancellationToken _) => a);

        await _controller.UpdateActivity(id, request, CancellationToken.None);

        return sent!;
    }

    [Fact]
    public async Task UpdateActivity_WithNoTime_KeepsTheStoredTimeAndOffset()
    {
        var sent = await UpdatedWith(
            new UpsertActivityRequest { Type = "exercise", Notes = "slower" },
            new Activity { Type = "exercise", Mills = 1700000000000, UtcOffset = 600 });

        (sent.Mills, sent.UtcOffset, sent.Notes).Should().Be((1700000000000L, (int?)600, "slower"));
    }

    [Fact]
    public async Task UpdateActivity_WithATime_MovesTheRecord()
    {
        var sent = await UpdatedWith(
            new UpsertActivityRequest { Type = "exercise", Mills = 1700000600000 },
            new Activity { Type = "exercise", Mills = 1700000000000, UtcOffset = 600 });

        (sent.Mills, sent.UtcOffset).Should().Be((1700000600000L, (int?)null));
    }

    [Theory]
    [InlineData("exercise", 1700000000000)]
    [InlineData("sleep", 1700050000000)]
    public async Task UpdateActivity_WithNoTime_TakesTheTimeOfTheRecordItsTypeIsStoredAs(string type, long kept)
    {
        var sent = await UpdatedWith(
            new UpsertActivityRequest { Type = type },
            new Activity { Type = "exercise", Mills = 1700000000000 },
            new Activity { Type = "sleep", Mills = 1700050000000 });

        sent.Mills.Should().Be(kept);
    }

    [Theory]
    [InlineData("exercise")]
    [InlineData("sleep")]
    public async Task UpdateActivity_WithNoTime_ByASessionsOwnGuid_TakesTheTimeOfTheSession(string type)
    {
        const string key = "0198c1de-7a10-7c3e-9b5f-3d2a6c4e8f01";

        var sent = await UpdatedWith(
            key.ToUpperInvariant(),
            new UpsertActivityRequest { Type = type },
            new Activity { Id = key, Type = "exercise", Mills = 1700000000000 },
            new Activity { Id = key, Type = "sleep", Mills = 1700050000000 });

        sent.Mills.Should().Be(1700050000000);
    }

    [Theory]
    [InlineData("sleep", 0, true, true)]
    [InlineData("sleep", 0, false, false)]
    [InlineData("sleep", 1700000000000, true, false)]
    [InlineData("exercise", 0, true, false)]
    public async Task UpdateActivity_OfNothingTheCallerCanRead_IsRefusedOnlyForAClampedSleepUpdateWithNoTime(
        string type, long mills, bool clamped, bool refused)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMvcCore();
        services.AddSingleton(Mock.Of<ICategoryReadContext>(c => c.IsHistoryClamped == clamped));
        _controller.HttpContext.RequestServices = services.BuildServiceProvider();
        GrantScopes(Scope.TreatmentsReadWrite);

        var result = await _controller.UpdateActivity(
            "record-1", new UpsertActivityRequest { Type = type, Mills = mills }, CancellationToken.None);

        if (refused)
            result.Result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<ProblemDetails>()
                .Which.Should().Match<ProblemDetails>(p => p.Status == 400 && p.Detail == TimestampRule.Message);
        else
            result.Result.Should().BeOfType<NotFoundResult>("the service double holds nothing");
        _service.Verify(
            x => x.UpdateActivityAsync("record-1", It.IsAny<Activity>(), WriteOrigin.Live, It.IsAny<CancellationToken>()),
            refused ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task UpdateActivity_WithNoTime_OfARecordOfAnotherType_KeepsItsTime()
    {
        var sent = await UpdatedWith(
            new UpsertActivityRequest { Type = "exercise" },
            new Activity { Type = "sleep", Mills = 1700050000000 });

        sent.Mills.Should().Be(1700050000000);
    }

    [Fact]
    public async Task UpdateActivity_WithNoTime_OfNothingStored_IsPassedOnUndated()
    {
        (await UpdatedWith(new UpsertActivityRequest { Type = "sleep" })).Mills.Should().Be(0);
    }

    [Fact]
    public async Task DeleteActivity_ExistingRecordIsSleep_WithSleepScope_Proceeds()
    {
        const string id = "sleep-session-1";
        GrantScopes(Scope.SleepReadWrite);
        _service.Setup(x => x.GetStoredActivitiesAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Activity { Id = id, Type = "sleep" }]);
        _decomposer.Setup(d => d.RequiredWriteScope(It.IsAny<Activity>())).Returns(Scope.SleepReadWrite);
        _service.Setup(x => x.DeleteActivityAsync(id, WriteOrigin.Live, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var result = await _controller.DeleteActivity(id, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        _service.Verify(x => x.DeleteActivityAsync(id, WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
    }
}
