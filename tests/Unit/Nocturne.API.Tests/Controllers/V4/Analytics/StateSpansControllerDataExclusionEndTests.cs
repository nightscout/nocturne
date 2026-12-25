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

/// <summary>What a v4 state span write answers when it would leave a data exclusion with no end.</summary>
[Trait("Category", "Unit")]
public class StateSpansControllerDataExclusionEndTests
{
    private const long Ten = 1_767_434_400_000;
    private const long Eleven = Ten + 3_600_000;

    private readonly Mock<IStateSpanService> _service = new(MockBehavior.Strict);

    [Fact]
    public async Task Create_WithNoEnd_IsRefused_AndNothingIsWritten()
    {
        var result = await Controller().CreateStateSpan(
            new CreateStateSpanRequest { Category = StateSpanCategory.DataExclusion, StartMills = Ten });

        ShouldBeRefused(result.Result);
        _service.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(StateSpanCategory.DataExclusion, Eleven)]
    [InlineData(StateSpanCategory.Exercise, null)]
    public async Task Create_WithAnEnd_OrOfAnotherCategory_IsWritten(StateSpanCategory category, long? end)
    {
        _service.Setup(s => s.UpsertStateSpanAsync(
                It.Is<StateSpan>(span => span.Category == category && span.EndMills == end), It.IsAny<IReadOnlySet<StateSpanCategory>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StateSpan { Id = "s1", Category = category });

        var result = await Controller().CreateStateSpan(
            new CreateStateSpanRequest { Category = category, StartMills = Ten, EndMills = end });

        result.Result.Should().BeOfType<CreatedAtActionResult>();
    }

    /// <summary>The original id can name a stored data exclusion, which only the store sees.</summary>
    [Fact]
    public async Task Create_TheStoreRefuses_IsAnsweredWithTheCode()
    {
        _service.Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<IReadOnlySet<StateSpanCategory>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DataExclusionWithoutEndException());

        var result = await Controller().CreateStateSpan(
            new CreateStateSpanRequest { Category = StateSpanCategory.Exercise, StartMills = Ten, OriginalId = "k" });

        ShouldBeRefused(result.Result);
    }

    [Fact]
    public async Task Update_TheStoreRefuses_IsAnsweredWithTheCode()
    {
        _service.Setup(s => s.GetStateSpanByIdAsync("s1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StateSpan { Id = "s1", Category = StateSpanCategory.Exercise, StartTimestamp = Ten.ToUtcDateTime() });
        _service.Setup(s => s.UpdateStateSpanAsync(
                "s1",
                It.Is<StateSpan>(span => span.Category == StateSpanCategory.DataExclusion && span.EndTimestamp == null),
                It.IsAny<IReadOnlySet<StateSpanCategory>>(),
                WriteOrigin.Live,
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DataExclusionWithoutEndException());

        var result = await Controller().UpdateStateSpan(
            "s1", new UpdateStateSpanRequest { Category = StateSpanCategory.DataExclusion });

        ShouldBeRefused(result.Result);
    }

    private static void ShouldBeRefused(object? result)
    {
        var refused = result.Should().BeOfType<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        refused.Value.Should().BeAssignableTo<ProblemDetails>()
            .Which.Extensions["code"].Should().Be("state_span_data_exclusion_without_end");
    }

    private StateSpansController Controller()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = true };
        httpContext.Items["GrantedScopes"] =
            (IReadOnlySet<string>)new HashSet<string> { Scope.TreatmentsReadWrite, Scope.GlucoseReadWrite };
        return new StateSpansController(_service.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}
