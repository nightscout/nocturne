using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Tests.Services.Glucose;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

public class PredictionControllerProfileSnapshotTests
{
    private readonly Mock<IProfileSnapshotService> _snapshots = new();

    private PredictionController Controller(IPredictionService? predictions = null, bool share = false) =>
        new(
            NullLogger<PredictionController>.Instance,
            new ConfigurationBuilder().Build(),
            _snapshots.Object,
            Mock.Of<ICategoryReadContext>(c => c.IsShare == share),
            predictions)
        {
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };

    [Fact]
    public async Task NoInsulinSet_AnswersConflictWithTheCodeAndNoSnapshot()
    {
        _snapshots
            .Setup(s => s.BuildAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProfileSnapshotBuild.Refused(MissingTherapySetting.InsulinActionTime));

        var response = await Controller().GetProfileSnapshot();

        var problem = response.Result.ShouldBeProblem(StatusCodes.Status409Conflict, code: "no_insulin_set");
        problem.Detail.Should().Contain("insulin action time");
    }

    [Fact]
    public async Task NoSensitivitySet_AnswersConflictWithItsOwnCodeAndNoSnapshot()
    {
        _snapshots
            .Setup(s => s.BuildAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProfileSnapshotBuild.Refused(MissingTherapySetting.Sensitivity));

        var response = await Controller().GetProfileSnapshot();

        var problem = response.Result.ShouldBeProblem(StatusCodes.Status409Conflict, code: "no_sensitivity_set");
        problem.Detail.Should().Contain("sensitivity");
    }

    [Theory]
    [InlineData(MissingTherapySetting.InsulinActionTime, "no_insulin_set", "insulin action time")]
    [InlineData(MissingTherapySetting.Sensitivity, "no_sensitivity_set", "sensitivity")]
    [InlineData(MissingTherapySetting.Targets, "no_targets_set", "target range")]
    public async Task AForecastRefusedForAMissingSetting_AnswersNotFoundWithThatSettingsCode(
        MissingTherapySetting missing, string code, string named)
    {
        var predictions = new Mock<IPredictionService>();
        predictions
            .Setup(p => p.GetPredictionsAsync(It.IsAny<string?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<Nocturne.Core.Models.V4.SensorGlucose?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NoForecastException(missing, "no forecast"));

        var response = await Controller(predictions.Object).GetPredictions();

        var problem = response.Result.ShouldBeProblem(StatusCodes.Status404NotFound, code: code);
        problem.Title.Should().Be("Not Found");
        problem.Detail.Should().Contain(named);
        problem.Extensions["missingSetting"].Should().Be(EnumWireNames<MissingTherapySetting>.Of(missing));
    }

    [Fact]
    public async Task ASourceWithNoForecast_AnswersNotFoundWithAFixedDetailNotTheExceptionText()
    {
        var predictions = new Mock<IPredictionService>();
        predictions
            .Setup(p => p.GetPredictionsAsync(It.IsAny<string?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<Nocturne.Core.Models.V4.SensorGlucose?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NoForecastToGiveException("oref could not calculate IOB, so there is no forecast"));

        var response = await Controller(predictions.Object).GetPredictions();

        var problem = response.Result.ShouldBeProblem(StatusCodes.Status404NotFound);
        problem.Title.Should().Be("Not Found");
        problem.Detail.Should().Be("The prediction source has no forecast to give.");
    }

    [Fact]
    public async Task TheStatus_NamesTheSettingWhoseAbsenceTurnsTheForecastOff()
    {
        var predictions = new Mock<IPredictionService>();
        predictions.Setup(p => p.MissingSettingAsync(It.IsAny<CancellationToken>())).ReturnsAsync(MissingTherapySetting.Sensitivity);

        var response = await Controller(predictions.Object).GetStatus();

        var status = response.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<PredictionStatusResponse>().Subject;
        status.Available.Should().BeTrue();
        status.MissingSetting.Should().Be(MissingTherapySetting.Sensitivity);
    }

    [Fact]
    public async Task AShare_IsNotToldWhichSettingTurnsTheForecastOff()
    {
        var predictions = new Mock<IPredictionService>();
        predictions.Setup(p => p.MissingSettingAsync(It.IsAny<CancellationToken>())).ReturnsAsync(MissingTherapySetting.InsulinActionTime);
        predictions
            .Setup(p => p.GetPredictionsAsync(It.IsAny<string?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<Nocturne.Core.Models.V4.SensorGlucose?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NoForecastException(MissingTherapySetting.InsulinActionTime, "no forecast"));

        var status = await Controller(predictions.Object, share: true).GetStatus();
        var forecast = await Controller(predictions.Object, share: true).GetPredictions();

        status.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<PredictionStatusResponse>()
            .Which.MissingSetting.Should().BeNull();
        predictions.Verify(p => p.MissingSettingAsync(It.IsAny<CancellationToken>()), Times.Never);
        forecast.Result.ShouldBeProblem(StatusCodes.Status404NotFound).Extensions.Should().NotContainKey("missingSetting");
    }

    [Fact]
    public async Task TheStatus_NamesNoSetting_WhenNoneIsMissing()
    {
        var predictions = new Mock<IPredictionService>();
        predictions.Setup(p => p.MissingSettingAsync(It.IsAny<CancellationToken>())).ReturnsAsync((MissingTherapySetting?)null);

        var response = await Controller(predictions.Object).GetStatus();

        response.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<PredictionStatusResponse>()
            .Which.MissingSetting.Should().BeNull();
    }

    [Fact]
    public async Task TheStatus_NamesNoSetting_WhenPredictionIsNotSetUp()
    {
        var response = await Controller().GetStatus();

        var status = response.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<PredictionStatusResponse>().Subject;
        status.Available.Should().BeFalse();
        status.MissingSetting.Should().BeNull();
    }

    [Fact]
    public async Task TheStatus_NamesNoSetting_WhenTheSettingsCannotBeRead()
    {
        var predictions = new Mock<IPredictionService>();
        predictions.Setup(p => p.MissingSettingAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Npgsql.NpgsqlException("connection refused"));

        var response = await Controller(predictions.Object).GetStatus();

        var status = response.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<PredictionStatusResponse>().Subject;
        status.Available.Should().BeTrue();
        status.MissingSetting.Should().BeNull();
    }

    [Fact]
    public async Task AForecastWithNoCarbRatio_IsSentWithNoCobCurveOrFigure()
    {
        var context = new DefaultHttpContext();
        context.Items["GrantedScopes"] = new HashSet<string> { Scope.GlucoseRead, Scope.TreatmentsRead };
        var controller = Controller(PredictionServiceTests.Forecasting(carbRatio: null));
        controller.ControllerContext = new ControllerContext { HttpContext = context };

        var response = await controller.GetPredictions();

        var forecast = response.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<GlucosePredictionResponse>().Subject;
        forecast.Predictions.IobOnly.Should().NotBeEmpty();
        forecast.Predictions.ZeroTemp.Should().NotBeEmpty();
        forecast.Predictions.Cob.Should().BeNull();
        forecast.Cob.Should().BeNull();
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
