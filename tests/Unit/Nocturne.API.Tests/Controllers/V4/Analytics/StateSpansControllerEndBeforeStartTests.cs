using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

/// <summary>
/// What a v4 state span write answers when the span would end before it starts. The store decides it for an
/// update, since only the store knows whether the end is one supersession gave.
/// </summary>
[Trait("Category", "Unit")]
public class StateSpansControllerEndBeforeStartTests
{
    private static readonly DateTime Ten = new(2026, 1, 3, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Eleven = Ten.AddHours(1);

    private readonly Mock<IStateSpanService> _service = new(MockBehavior.Strict);

    [Fact]
    public async Task Create_EndingBeforeItStarts_IsRefusedWithBothTimes_AndNothingIsWritten()
    {
        var result = await Controller().CreateStateSpan(Request(Eleven, Ten));

        ShouldNameBothTimes(result.Result);
        _service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Create_EndingAtItsOwnStart_IsWritten()
    {
        StateSpan? written = null;
        _service.Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<IReadOnlySet<StateSpanCategory>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .Callback((StateSpan span, IReadOnlySet<StateSpanCategory> _, WriteOrigin _, CancellationToken _) => written = span)
            .ReturnsAsync(new StateSpan { Id = "s1", Category = StateSpanCategory.Exercise });

        var result = await Controller().CreateStateSpan(Request(Ten, Ten));

        result.Result.Should().BeOfType<CreatedAtActionResult>();
        written!.StartTimestamp.Should().Be(Ten);
        written.EndTimestamp.Should().Be(Ten);
    }

    [Fact]
    public async Task Update_TheStoreRefuses_IsAnsweredWithBothTimes()
    {
        _service.Setup(s => s.GetStateSpanByIdAsync("s1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StateSpan
            {
                Id = "s1",
                Category = StateSpanCategory.Exercise,
                StartTimestamp = Ten.AddHours(-1),
                EndTimestamp = Ten,
            });
        _service.Setup(s => s.UpdateStateSpanAsync(
                "s1",
                It.Is<StateSpan>(span => span.StartTimestamp == Eleven && span.EndTimestamp == Ten),
                It.IsAny<IReadOnlySet<StateSpanCategory>>(),
                WriteOrigin.Live,
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StateSpanEndsBeforeStartException(Eleven, Ten));

        var result = await Controller().UpdateStateSpan("s1", new UpdateStateSpanRequest { StartMills = Mills(Eleven) });

        ShouldNameBothTimes(result.Result);
    }

    [Fact]
    public async Task Update_WithNoStart_KeepsTheStoredStart()
    {
        _service.Setup(s => s.GetStateSpanByIdAsync("s1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StateSpan { Id = "s1", Category = StateSpanCategory.Exercise, StartTimestamp = Ten });
        StateSpan? written = null;
        _service.Setup(s => s.UpdateStateSpanAsync("s1", It.IsAny<StateSpan>(), It.IsAny<IReadOnlySet<StateSpanCategory>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .Callback((string _, StateSpan span, IReadOnlySet<StateSpanCategory> _, WriteOrigin _, CancellationToken _) => written = span)
            .ReturnsAsync((string _, StateSpan span, IReadOnlySet<StateSpanCategory> _, WriteOrigin _, CancellationToken _) => span);

        var result = await Controller().UpdateStateSpan("s1", new UpdateStateSpanRequest { EndMills = Mills(Eleven) });

        result.Result.Should().BeOfType<OkObjectResult>();
        (written!.StartTimestamp, written.EndTimestamp).Should().Be((Ten, (DateTime?)Eleven));
    }

    private static void ShouldNameBothTimes(object? result)
    {
        var refused = result.Should().BeOfType<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var problem = refused.Value.Should().BeAssignableTo<ProblemDetails>().Subject;
        problem.Extensions["code"].Should().Be("state_span_ends_before_start");
        problem.Detail.Should().Contain("2026-01-03T10:00:00").And.Contain("2026-01-03T11:00:00");
    }

    private static CreateStateSpanRequest Request(DateTime start, DateTime end) => new()
    {
        Category = StateSpanCategory.Exercise,
        StartMills = Mills(start),
        EndMills = Mills(end),
    };

    private static long Mills(DateTime time) => new DateTimeOffset(time).ToUnixTimeMilliseconds();

    private StateSpansController Controller()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = true };
        httpContext.Items["GrantedScopes"] = (IReadOnlySet<string>)new HashSet<string> { Scope.TreatmentsReadWrite };
        return new StateSpansController(_service.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}
