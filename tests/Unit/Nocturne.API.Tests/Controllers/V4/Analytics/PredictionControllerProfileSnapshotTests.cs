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

    private PredictionController Controller() =>
        new(
            NullLogger<PredictionController>.Instance,
            new ConfigurationBuilder().Build(),
            _snapshots.Object)
        {
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };

    [Fact]
    public async Task NoInsulinSet_AnswersConflictWithTheCodeAndNoSnapshot()
    {
        _snapshots
            .Setup(s => s.BuildAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProfileSnapshotResponse?)null);

        var response = await Controller().GetProfileSnapshot();

        var problem = response.Result.ShouldBeProblem(StatusCodes.Status409Conflict, code: "no_insulin_set");
        problem.Detail.Should().Contain("insulin");
    }

    [Fact]
    public async Task ASnapshot_IsSent()
    {
        var snapshot = new ProfileSnapshotResponse { FetchedAtMills = 1 };
        _snapshots
            .Setup(s => s.BuildAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot);

        var response = await Controller().GetProfileSnapshot();

        response.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(snapshot);
    }
}
