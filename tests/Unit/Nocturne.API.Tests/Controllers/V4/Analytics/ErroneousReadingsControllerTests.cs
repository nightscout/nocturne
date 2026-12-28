using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Attributes;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Analytics;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

public class ErroneousReadingsControllerTests
{
    private readonly Mock<IErroneousReadingsService> _service = new();
    private readonly Mock<IDataExclusionService> _exclusions = new();
    private readonly FakeTimeProvider _now = new(new DateTimeOffset(2026, 2, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly ErroneousReadingsController _controller;

    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = new(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc);

    public ErroneousReadingsControllerTests()
    {
        _controller = new ErroneousReadingsController(_service.Object, _exclusions.Object, _now)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    [Fact]
    public async Task AValidRange_ReturnsTheServicesReport()
    {
        var report = new ErroneousReadingsReport();
        _service.Setup(s => s.GetAsync(Start, End, It.IsAny<ErroneousReadingsCategories>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(report);

        var result = await _controller.GetErroneousReadings(Start, End);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(report);
    }

    [Fact]
    public void TheWholeReport_RefusesAShare()
    {
        typeof(ErroneousReadingsController).GetCustomAttribute<AuthorizeAttribute>().Should().NotBeNull();
        typeof(ErroneousReadingsController).GetMethods()
            .Where(m => m.GetCustomAttribute<AllowAnonymousAttribute>() is not null).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(BadRanges))]
    public async Task ABadRange_ReturnsBadRequestWithoutReading(DateTime from, DateTime to, string detail)
    {
        var result = await _controller.GetErroneousReadings(from, to);

        var problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(400);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be(detail);
        _service.Verify(s => s.GetAsync(
            It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<ErroneousReadingsCategories>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    public static TheoryData<DateTime, DateTime, string> BadRanges() => new()
    {
        { default, default, "startDate and endDate must be later than 0001-01-01." },
        { End, Start, "endDate must be after startDate." },
        {
            Start,
            Start.AddDays(V4ReadLimits.MaxDateSpanDays).Add(V4ReadLimits.DaylightSavingMargin).AddMilliseconds(1),
            $"Date range must not exceed {V4ReadLimits.MaxDateSpanDays} days."
        },
    };

    [Fact]
    public async Task A_mark_is_written_as_a_persons_mark_over_the_period()
    {
        var span = new StateSpan { Id = "m" };
        _exclusions.Setup(e => e.MarkAsync(DataExclusionState.UserMarked, 1_000, 2_000, "erroneous-readings", WriteOrigin.Live, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(span);

        var result = await _controller.CreateMark(new DataExclusionMarkRequest { StartMills = 1_000, EndMills = 2_000 });

        var created = result.Result.Should().BeOfType<ObjectResult>().Subject;
        created.StatusCode.Should().Be(201);
        created.Value.Should().BeSameAs(span);
    }

    [Fact]
    public async Task A_period_that_does_not_end_after_it_starts_is_refused_unwritten()
    {
        var request = new DataExclusionMarkRequest { StartMills = 2_000, EndMills = 2_000 };

        (await _controller.CreateMark(request)).Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        (await _controller.UpdateMark("m", request)).Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        _exclusions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_period_that_ends_after_now_is_refused_unwritten_past_a_little_clock_skew()
    {
        var now = _now.GetUtcNow().ToUnixTimeMilliseconds();
        var future = new DataExclusionMarkRequest { StartMills = now - 60_000, EndMills = now + 6 * 60_000 };

        (await _controller.CreateMark(future)).Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        (await _controller.UpdateMark("m", future)).Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        _exclusions.VerifyNoOtherCalls();

        var skewed = new DataExclusionMarkRequest { StartMills = now - 60_000, EndMills = now + 5 * 60_000 };
        await _controller.CreateMark(skewed);
        _exclusions.Verify(e => e.MarkAsync(
            DataExclusionState.UserMarked, skewed.StartMills, skewed.EndMills, "erroneous-readings", WriteOrigin.Live, null, It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task An_edit_answers_with_the_moved_mark()
    {
        var moved = new StateSpan { Id = "m", Category = StateSpanCategory.DataExclusion };
        _exclusions.Setup(e => e.UpdateMarkAsync("m", 1_000, 2_000, WriteOrigin.Live, It.IsAny<CancellationToken>())).ReturnsAsync(moved);

        (await _controller.UpdateMark("m", new DataExclusionMarkRequest { StartMills = 1_000, EndMills = 2_000 }))
            .Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(moved);
    }

    [Fact]
    public async Task An_edit_or_delete_of_no_mark_is_not_found()
    {
        (await _controller.UpdateMark("m", new DataExclusionMarkRequest { StartMills = 1_000, EndMills = 2_000 }))
            .Result.Should().BeOfType<NotFoundResult>();
        (await _controller.DeleteMark("m")).Should().BeOfType<NotFoundResult>();

        _exclusions.Setup(e => e.DeleteMarkAsync("m", WriteOrigin.Live, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        (await _controller.DeleteMark("m")).Should().BeOfType<NoContentResult>();
    }

    [Fact]
    public async Task An_open_period_takes_an_end_and_is_removed_and_one_that_is_not_open_is_not_found()
    {
        var request = new EndDataExclusionRequest { EndMills = 2_000 };
        (await _controller.EndOpenExclusion("m", request)).Result.Should().BeOfType<NotFoundResult>();
        (await _controller.DeleteOpenExclusion("m")).Should().BeOfType<NotFoundResult>();

        var ended = new StateSpan { Id = "m", Category = StateSpanCategory.DataExclusion };
        _exclusions.Setup(e => e.EndOpenAsync("m", 2_000, WriteOrigin.Live, It.IsAny<CancellationToken>())).ReturnsAsync(ended);
        _exclusions.Setup(e => e.DeleteOpenAsync("m", WriteOrigin.Live, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        (await _controller.EndOpenExclusion("m", request)).Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(ended);
        (await _controller.DeleteOpenExclusion("m")).Should().BeOfType<NoContentResult>();
    }

    [Fact]
    public async Task An_end_that_is_missing_or_after_now_is_refused_unwritten()
    {
        var future = _now.GetUtcNow().AddMinutes(6).ToUnixTimeMilliseconds();

        Detail((await _controller.EndOpenExclusion("m", new EndDataExclusionRequest())).Result)
            .Should().Be("The end of the period must be after its start.");
        Detail((await _controller.EndOpenExclusion("m", new EndDataExclusionRequest { EndMills = future })).Result)
            .Should().Be("The period must not end after the current time.");
        _exclusions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_end_that_is_not_after_the_stored_start_is_a_bad_request()
    {
        _exclusions.Setup(e => e.EndOpenAsync("m", 2_000, WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StateSpanEndsBeforeStartException(End, Start));

        Detail((await _controller.EndOpenExclusion("m", new EndDataExclusionRequest { EndMills = 2_000 })).Result)
            .Should().Be("The end of the period must be after its start.");
    }

    [Fact]
    public async Task A_history_clamped_caller_sets_an_end_only_in_the_window_it_sees()
    {
        _controller.HttpContext.RequestServices = new ServiceCollection()
            .AddSingleton(Mock.Of<ICategoryReadContext>(c => c.IsHistoryClamped))
            .BuildServiceProvider();
        _controller.ProblemDetailsFactory = new EchoingProblemDetailsFactory();
        var hidden = _now.GetUtcNow().AddHours(-24).ToUnixTimeMilliseconds();
        var seen = _now.GetUtcNow().AddHours(-23).ToUnixTimeMilliseconds();

        Detail((await _controller.EndOpenExclusion("m", new EndDataExclusionRequest { EndMills = hidden })).Result)
            .Should().StartWith("You can see the last 24 hours only.");
        Detail((await _controller.UpdateMark("m", new DataExclusionMarkRequest { StartMills = 1_000, EndMills = hidden })).Result)
            .Should().StartWith("You can see the last 24 hours only.");
        _exclusions.VerifyNoOtherCalls();

        await _controller.EndOpenExclusion("m", new EndDataExclusionRequest { EndMills = seen });
        _exclusions.Verify(e => e.EndOpenAsync("m", seen, WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
    }

    private static string? Detail(ActionResult? result)
    {
        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(400);
        return problem.Value.Should().BeOfType<ProblemDetails>().Subject.Detail;
    }

    [Fact]
    public async Task A_day_is_the_services_day_for_the_callers_categories()
    {
        var day = new ErroneousReadingsDay { Date = "2026-01-02" };
        _service.Setup(s => s.GetDayAsync(new DateOnly(2026, 1, 2), It.IsAny<ErroneousReadingsCategories>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(day);

        var result = await _controller.GetErroneousReadingsDay(new DateOnly(2026, 1, 2));

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(day);
    }

    [Theory]
    [InlineData(nameof(ErroneousReadingsController.CreateMark))]
    [InlineData(nameof(ErroneousReadingsController.UpdateMark))]
    [InlineData(nameof(ErroneousReadingsController.DeleteMark))]
    [InlineData(nameof(ErroneousReadingsController.EndOpenExclusion))]
    [InlineData(nameof(ErroneousReadingsController.DeleteOpenExclusion))]
    public void Each_exclusion_write_needs_glucose_write(string action) =>
        typeof(ErroneousReadingsController).GetMethod(action)!.GetCustomAttribute<RequireScopeAttribute>()!.RequiredScopes
            .Should().Equal(Scope.GlucoseReadWrite);
}
