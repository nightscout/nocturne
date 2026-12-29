using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Controllers.V4.TenantAdmin;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4;

[Trait("Category", "Unit")]
public class CompressionLowControllerTests
{
    private readonly Mock<ICompressionLowService> _service = new();
    private readonly Mock<ICompressionLowDetectionService> _detection = new();
    private readonly CompressionLowController _sut;

    public CompressionLowControllerTests()
    {
        _sut = new CompressionLowController(_service.Object, _detection.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    private static List<CompressionLowBatchItem> Items(int count) =>
        Enumerable.Range(0, count).Select(_ => new CompressionLowBatchItem { Id = Guid.NewGuid() }).ToList();

    private async Task AssertRefusedUntouched(CompressionLowBatchRequest request)
    {
        (await _sut.ReviewSuggestions(request))
            .Should()
            .BeOfType<ObjectResult>()
            .Which.StatusCode.Should()
            .Be(StatusCodes.Status400BadRequest);

        _service.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(new[] { Scope.GlucoseRead }, false)]
    [InlineData(new[] { Scope.GlucoseReadWrite }, false)]
    [InlineData(new[] { Scope.GlucoseRead, Scope.TreatmentsRead }, true)]
    [InlineData(new[] { Scope.FullAccess }, true)]
    public async Task GetSuggestion_AsksForTreatmentsOnlyWhenTheCallerMayReadThem(string[] granted, bool withTreatments)
    {
        var id = Guid.NewGuid();
        _sut.HttpContext.Items["GrantedScopes"] = (IReadOnlySet<string>)new HashSet<string>(granted);
        _service
            .Setup(s => s.GetSuggestionWithEntriesAsync(id, withTreatments, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CompressionLowSuggestionWithEntries());

        (await _sut.GetSuggestion(id)).Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public Task ReviewSuggestions_RefusesAnEmptyBatch() =>
        AssertRefusedUntouched(new() { Action = CompressionLowBatchAction.Dismiss, Items = [] });

    [Fact]
    public Task ReviewSuggestions_RefusesABatchOverTheCeiling() =>
        AssertRefusedUntouched(new() { Action = CompressionLowBatchAction.Dismiss, Items = Items(201) });

    [Fact]
    public Task ReviewSuggestions_RefusesANullItem() =>
        AssertRefusedUntouched(new() { Action = CompressionLowBatchAction.Dismiss, Items = [.. Items(1), null!] });

    [Theory]
    [InlineData(null)]
    [InlineData(7)]
    public Task ReviewSuggestions_RefusesAMissingOrUnknownAction(int? action) =>
        AssertRefusedUntouched(new() { Action = (CompressionLowBatchAction?)action, Items = Items(1) });

    [Fact]
    public async Task ReviewSuggestions_AcceptsABatchAtTheCeiling()
    {
        var items = Items(200);

        (await _sut.ReviewSuggestions(new() { Action = CompressionLowBatchAction.Delete, Items = items }))
            .Should()
            .BeOfType<NoContentResult>();

        _service.Verify(s => s.ApplyBatchAsync(
            CompressionLowBatchAction.Delete, items, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(null, "9999-12-31", "9999-12-31")]
    [InlineData(null, "2025-01-01", "9999-12-31")]
    [InlineData(null, "0001-01-01", "0001-01-02")]
    [InlineData(null, "2024-01-01", "2025-01-01")]
    [InlineData("9999-12-31", null, null)]
    [InlineData("0001-01-01", null, null)]
    public async Task TriggerDetection_RefusesNightsItCannotCover(string? nightOf, string? startDate, string? endDate)
    {
        var answer = await _sut.TriggerDetection(new() { NightOf = nightOf, StartDate = startDate, EndDate = endDate });

        answer.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        _detection.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task TriggerDetection_RunsEveryNightOfALeapYear()
    {
        _detection.Setup(d => d.DetectForNightAsync(It.IsAny<DateOnly>(), It.IsAny<CancellationToken>())).ReturnsAsync(new NightDetectionResult());

        var answer = await _sut.TriggerDetection(new() { StartDate = "2024-01-01", EndDate = "2024-12-31" });

        answer.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<DetectionResult>()
            .Which.NightsProcessed.Should().Be(366);
        _detection.Verify(d => d.DetectForNightAsync(It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()), Times.Exactly(366));
    }

    [Fact]
    public async Task Detect_CountsTheNightsNotJudgedByReason_WithEverySettingTheyLacked()
    {
        NightDetectionResult Night(NightNotJudgedReason? why, int found = 0, params MissingTherapySetting[] missing) =>
            new() { SuggestionsCreated = found, NotJudged = why, MissingSettings = missing };
        _detection.SetupSequence(d => d.DetectForNightAsync(It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Night(NightNotJudgedReason.MissingSettings, 1, MissingTherapySetting.Sensitivity))
            .ReturnsAsync(Night(null, 2))
            .ReturnsAsync(Night(NightNotJudgedReason.TooFewReadings))
            .ReturnsAsync(Night(NightNotJudgedReason.MissingSettings, 0, MissingTherapySetting.Sensitivity, MissingTherapySetting.CarbRatio));

        var answer = await _sut.TriggerDetection(new TriggerDetectionRequest { StartDate = "2026-10-01", EndDate = "2026-10-04" });

        var result = answer.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<DetectionResult>().Subject;
        result.TotalSuggestionsCreated.Should().Be(3);
        result.NightsProcessed.Should().Be(4);
        result.NotJudged.Should().BeEquivalentTo(
            new[]
            {
                new NightsNotJudged(NightNotJudgedReason.TooFewReadings, 1, []),
                new NightsNotJudged(
                    NightNotJudgedReason.MissingSettings, 2, [MissingTherapySetting.CarbRatio, MissingTherapySetting.Sensitivity]),
            },
            o => o.WithStrictOrdering());
    }
}
