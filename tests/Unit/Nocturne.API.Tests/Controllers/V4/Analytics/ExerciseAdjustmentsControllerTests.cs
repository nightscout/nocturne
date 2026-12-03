using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Models.Responses;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.LoopAnalysis;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

/// <summary>Who may change which temporary targets and overrides Loop Analysis counts as exercise.</summary>
[Trait("Category", "Unit")]
public sealed class ExerciseAdjustmentsControllerTests
{
    private readonly Mock<IExerciseAdjustmentService> _service = new();

    private ExerciseAdjustmentsController Controller(bool clamped)
    {
        var context = new Mock<ICategoryReadContext>();
        context.SetupGet(c => c.IsHistoryClamped).Returns(clamped);
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton(context.Object).BuildServiceProvider(),
        };
        return new ExerciseAdjustmentsController(_service.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };
    }

    private static ExerciseAdjustmentsUpdate Marking(params AdjustmentIdentity[] marked) => new() { Marked = [.. marked] };

    [Fact]
    public async Task AHistoryClampedMember_CannotChangeTheChoice()
    {
        var result = await Controller(clamped: true).SaveExerciseAdjustments(
            Marking(AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, "Activity", null, null, null)), CancellationToken.None);

        result.Result.Should().BeOfType<ForbidResult>();
        _service.Verify(s => s.SaveAsync(It.IsAny<IReadOnlyList<AdjustmentIdentity>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnUnclampedMember_SavesTheChoice()
    {
        var saved = new ExerciseAdjustmentList { Saved = true, MarkedTemporaryTargets = 1 };
        _service.Setup(s => s.SaveAsync(It.IsAny<IReadOnlyList<AdjustmentIdentity>>(), It.IsAny<CancellationToken>())).ReturnsAsync(saved);

        var result = await Controller(clamped: false).SaveExerciseAdjustments(
            Marking(AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, "Activity", null, null, null)), CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(saved);
    }

    [Fact]
    public async Task TooManyMarks_OrALongName_AreRefused()
    {
        var many = Enumerable.Range(0, ExerciseAdjustmentsController.MaxMarked + 1)
            .Select(i => AdjustmentIdentity.Create(AdjustmentKind.Override, $"Preset {i}", null, null, null))
            .ToArray();
        var longName = new AdjustmentIdentity { Kind = AdjustmentKind.Override, Name = new string('a', AdjustmentIdentity.MaxNameLength + 1) };

        (await Controller(false).SaveExerciseAdjustments(Marking(many), CancellationToken.None)).Result
            .Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        (await Controller(false).SaveExerciseAdjustments(Marking(longName), CancellationToken.None)).Result
            .Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        _service.Verify(s => s.SaveAsync(It.IsAny<IReadOnlyList<AdjustmentIdentity>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void Writes_NeedTheMembersOwnSignIn_AndEveryActionNeedsReportsAndTreatmentsAndAnAccount()
    {
        var type = typeof(ExerciseAdjustmentsController);
        var scope = type.GetCustomAttribute<RequireScopeAttribute>()!;
        scope.RequiresAll.Should().BeTrue();
        scope.RequiredScopes.Should().BeEquivalentTo([Scope.ReportsRead, Scope.TreatmentsRead]);
        type.GetCustomAttribute<DenyNoAccountViewerAttribute>().Should().NotBeNull();
        type.GetMethod(nameof(ExerciseAdjustmentsController.SaveExerciseAdjustments))!
            .GetCustomAttribute<RequireInteractiveSessionAttribute>().Should().NotBeNull();
    }
}
