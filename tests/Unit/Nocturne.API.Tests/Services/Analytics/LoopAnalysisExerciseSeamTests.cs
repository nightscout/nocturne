using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.API.Tests.Services.Analytics;

/// <summary>
/// <see cref="LoopAnalysisMaskSources.Exercise"/>, which the exercise mask, the exercise start anchor and
/// the Settings evidence exercise rejection all read: the Exercise spans and the marked temporary targets
/// and overrides.
/// </summary>
[Trait("Category", "Unit")]
public class LoopAnalysisExerciseSeamTests
{
    private const long Hour = 3_600_000;
    private const long OpenEnd = 48 * Hour;

    private static StateSpan Span(StateSpanCategory category, long start, long end, Dictionary<string, object>? metadata = null, string? state = null) => new()
    {
        Category = category,
        State = state ?? (category == StateSpanCategory.TemporaryTarget ? nameof(TemporaryTargetState.Active) : nameof(OverrideState.Custom)),
        StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime,
        EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(end).UtcDateTime,
        Metadata = metadata,
    };

    private static Dictionary<StateSpanCategory, List<StateSpan>> Spans() => new()
    {
        [StateSpanCategory.Exercise] = [Span(StateSpanCategory.Exercise, 1 * Hour, 2 * Hour)],
        [StateSpanCategory.TemporaryTarget] =
        [
            Span(StateSpanCategory.TemporaryTarget, 5 * Hour, 6 * Hour, new() { ["reason"] = "Activity", ["targetTop"] = 140.0, ["targetBottom"] = 140.0 }),
            Span(StateSpanCategory.TemporaryTarget, 8 * Hour, 9 * Hour, new() { ["reason"] = "Eating Soon", ["targetTop"] = 80.0, ["targetBottom"] = 80.0 }),
            Span(StateSpanCategory.TemporaryTarget, 10 * Hour, 11 * Hour, new() { ["reason"] = "Activity", ["targetTop"] = 140.0 },
                nameof(TemporaryTargetState.Cancelled)),
        ],
        [StateSpanCategory.Override] =
        [
            Span(StateSpanCategory.Override, 12 * Hour, 13 * Hour, new() { ["name"] = "Running", ["multiplier"] = 0.7 }),
            Span(StateSpanCategory.Override, 1 * Hour + 1_800_000, 3 * Hour, new() { ["name"] = "Running", ["multiplier"] = 0.7 }),
        ],
    };

    private static async Task<LoopAnalysisMaskSources> SourcesAsync(params AdjustmentIdentity[] marked) =>
        LoopAnalysisService.MaskSources(
            Spans(),
            marked.ToHashSet(),
            [],
            await DeviceDateClockDoubles.Utc().ResolveAsync(CancellationToken.None),
            [],
            [],
            OpenEnd);

    [Fact]
    public async Task WithNothingMarked_ExerciseIsTheExerciseSpansAlone()
    {
        var sources = await SourcesAsync();

        sources.Exercise.Should().Equal(new MillsInterval(1 * Hour, 2 * Hour));
    }

    [Fact]
    public async Task MarkedTargetsAndOverrides_JoinTheExerciseSpans_AndStayInTheirOwnMasks()
    {
        var sources = await SourcesAsync(
            AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, "Activity", null, null, null),
            AdjustmentIdentity.Create(AdjustmentKind.Override, "Running", null, null, null));

        sources.Exercise.Should().Equal(
            new MillsInterval(1 * Hour, 3 * Hour),
            new MillsInterval(5 * Hour, 6 * Hour),
            new MillsInterval(12 * Hour, 13 * Hour));
        sources.TemporaryTargets.Should().Equal(new MillsInterval(5 * Hour, 6 * Hour), new MillsInterval(8 * Hour, 9 * Hour));
        sources.Overrides.Should().HaveCount(2);
    }

    [Fact]
    public async Task AnUnmarkedIdentity_IsNotExercise()
    {
        var sources = await SourcesAsync(AdjustmentIdentity.Create(AdjustmentKind.Override, "Swimming", null, null, null));

        sources.Exercise.Should().Equal(new MillsInterval(1 * Hour, 2 * Hour));
    }

    [Fact]
    public async Task TheExerciseStartAnchor_FindsAMarkedTargetsStart()
    {
        var sources = await SourcesAsync(AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, "Activity", null, null, null));

        EventAnchors.Starts(sources.Exercise, EventAnchorKind.ExerciseStart).Select(a => a.Mills)
            .Should().Equal(1 * Hour, 5 * Hour);
    }

    [Fact]
    public async Task TheMarksAreReadOnceForTheRequest_WithoutTheFirstCallersToken()
    {
        var repository = new Mock<IExerciseAdjustmentRepository>();
        var read = new TaskCompletionSource<IReadOnlyList<AdjustmentIdentity>?>();
        repository.Setup(r => r.GetMarkedAsync(It.IsAny<CancellationToken>())).Returns(read.Task);
        var service = new LoopAnalysisService(
            glucoseRepository: null!,
            bolusRepository: null!,
            carbIntakeRepository: null!,
            tempBasalRepository: null!,
            apsSnapshotRepository: null!,
            pumpSnapshotRepository: null!,
            stateSpanRepository: null!,
            patientDeviceRepository: null!,
            targetRangeScheduleRepository: null!,
            therapyTimelineResolver: null!,
            therapySettingsResolver: null!,
            activeProfileResolver: null!,
            basalSeriesBuilder: null!,
            basalSegmentService: null!,
            iobCalculator: null!,
            cobCalculator: null!,
            therapySettingsRepository: null!,
            aidSystemMetrics: null!,
            deviceDates: null!,
            deviceEventRepository: null!,
            treatmentFoodRepository: null!,
            sleepSessionRepository: null!,
            exerciseTime: new ExerciseTimeReader(null!, repository.Object));

        using var cancelled = new CancellationTokenSource();
        var first = service.GetAppliedExerciseAsync(cancelled.Token);
        var second = service.GetAppliedExerciseAsync(CancellationToken.None);
        await cancelled.CancelAsync();
        read.SetResult(
        [
            AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, "Activity", null, null, null),
            AdjustmentIdentity.Create(AdjustmentKind.Override, "Running", null, null, null),
        ]);

        await FluentActions.Awaiting(() => first).Should().ThrowAsync<OperationCanceledException>();
        (await second).Should().BeEquivalentTo(new AppliedExerciseAdjustments { MarkedTemporaryTargets = 1, MarkedOverrides = 1 });
        repository.Verify(r => r.GetMarkedAsync(CancellationToken.None), Times.Once);
        repository.VerifyNoOtherCalls();
    }
}
