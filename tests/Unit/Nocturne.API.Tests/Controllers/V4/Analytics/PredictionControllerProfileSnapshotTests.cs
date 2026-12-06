using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Tests.TestDoubles;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

public class PredictionControllerProfileSnapshotTests
{
    private readonly Mock<IProfileSnapshotService> _snapshots = new();

    private PredictionController Controller(IPredictionService? predictions = null) =>
        new(
            NullLogger<PredictionController>.Instance,
            new ConfigurationBuilder().Build(),
            _snapshots.Object,
            predictions)
        {
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };

    [Fact]
    public async Task NoInsulinSet_AnswersConflictWithTheCodeAndNoSnapshot()
    {
        _snapshots
            .Setup(s => s.BuildAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProfileSnapshotBuild.Refused(ProfileSnapshotRefusal.NoInsulinSet));

        var response = await Controller().GetProfileSnapshot();

        var problem = response.Result.ShouldBeProblem(StatusCodes.Status409Conflict, code: "no_insulin_set");
        problem.Detail.Should().Contain("insulin");
    }

    [Fact]
    public async Task NoCarbRatioSet_AnswersConflictWithItsOwnCodeAndNoSnapshot()
    {
        _snapshots
            .Setup(s => s.BuildAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProfileSnapshotBuild.Refused(ProfileSnapshotRefusal.NoCarbRatioSet));

        var response = await Controller().GetProfileSnapshot();

        var problem = response.Result.ShouldBeProblem(StatusCodes.Status409Conflict, code: "no_carb_ratio_set");
        problem.Detail.Should().Contain("carb ratio");
    }

    [Fact]
    public async Task AForecastWithNoCarbRatio_IsRefusedWithItsOwnCode()
    {
        var predictions = new Mock<IPredictionService>();
        predictions
            .Setup(p => p.GetPredictionsAsync(It.IsAny<string?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NoCarbRatioSetException());

        var response = await Controller(predictions.Object).GetPredictions();

        var problem = response.Result.ShouldBeProblem(StatusCodes.Status404NotFound, code: "no_carb_ratio_set");
        problem.Title.Should().Be("Not Found");
        problem.Detail.Should().Contain("carb ratio");
    }

    [Fact]
    public async Task ASnapshot_IsSent()
    {
        var snapshot = new ProfileSnapshotResponse { FetchedAtMills = 1 };
        _snapshots
            .Setup(s => s.BuildAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProfileSnapshotBuild.Built(snapshot));

        var response = await Controller().GetProfileSnapshot();

        response.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(snapshot);
    }
}
