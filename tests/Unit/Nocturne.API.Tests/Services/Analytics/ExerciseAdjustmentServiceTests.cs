using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Analytics;

/// <summary>The list the exercise picker shows: identities used, unused presets, and the saved choice.</summary>
[Trait("Category", "Unit")]
public class ExerciseAdjustmentServiceTests
{
    private const long Hour = 3_600_000;
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeMilliseconds(100 * Hour);

    private readonly Mock<IExerciseAdjustmentRepository> _repository = new();
    private readonly Mock<IStateSpanRepository> _spans = new();
    private readonly Mock<ITherapySettingsRepository> _therapy = new();
    private readonly List<StateSpan> _targets = [];
    private readonly List<StateSpan> _overrides = [];

    public ExerciseAdjustmentServiceTests()
    {
        _spans
            .Setup(r => r.GetByCategories(
                It.IsAny<IEnumerable<StateSpanCategory>>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new Dictionary<StateSpanCategory, List<StateSpan>>
            {
                [StateSpanCategory.TemporaryTarget] = [.. _targets],
                [StateSpanCategory.Override] = [.. _overrides],
            });
    }

    private ExerciseAdjustmentService Service() =>
        new(_repository.Object, _spans.Object, _therapy.Object, new FakeTimeProvider(Now));

    private static StateSpan Span(StateSpanCategory category, long start, long? end, Dictionary<string, object> metadata) => new()
    {
        Category = category,
        State = category == StateSpanCategory.TemporaryTarget ? nameof(TemporaryTargetState.Active) : nameof(OverrideState.Custom),
        StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime,
        EndTimestamp = end is { } e ? DateTimeOffset.FromUnixTimeMilliseconds(e).UtcDateTime : null,
        Metadata = metadata,
    };

    private static readonly AdjustmentIdentity Activity =
        AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, "Activity", null, null, null);

    [Fact]
    public async Task EachIdentity_IsListedWithItsUses_TotalTime_AndLastValues()
    {
        _targets.Add(Span(StateSpanCategory.TemporaryTarget, 0, Hour, new() { ["reason"] = "Activity", ["targetTop"] = 140.0, ["targetBottom"] = 140.0 }));
        _targets.Add(Span(StateSpanCategory.TemporaryTarget, 10 * Hour, 12 * Hour, new() { ["reason"] = "Activity", ["targetTop"] = 150.0, ["targetBottom"] = 150.0 }));
        _targets.Add(Span(StateSpanCategory.TemporaryTarget, 20 * Hour, 21 * Hour, new() { ["reason"] = "Custom", ["targetTop"] = 90.0, ["targetBottom"] = 90.0 }));
        _overrides.Add(Span(StateSpanCategory.Override, 99 * Hour, null, new() { ["name"] = "Running", ["multiplier"] = 0.6 }));

        var list = await Service().GetAsync(withUnusedPresets: true);

        list.Saved.Should().BeFalse();
        list.Adjustments.Should().HaveCount(3);
        var activity = list.Adjustments.Single(r => r.Identity.Equals(Activity));
        activity.Uses.Should().Be(2);
        activity.DurationMs.Should().Be(3 * Hour);
        activity.TargetLowMgdl.Should().Be(150);
        activity.Suggested.Should().BeTrue();
        activity.Marked.Should().BeFalse();

        var custom = list.Adjustments.Single(r => r.Identity.Name is null);
        custom.Identity.TargetLowMgdl.Should().Be(90);
        custom.Suggested.Should().BeFalse();

        var running = list.Adjustments.Single(r => r.Identity.Name == "Running");
        running.DurationMs.Should().Be(Hour, "an override still running counts to now");
        running.InsulinPercent.Should().Be(60);
        running.Suggested.Should().BeTrue();
    }

    [Fact]
    public async Task AnOpenTarget_ANewerTargetReplaced_RunsOnlyUntilTheNewerOneStarts()
    {
        _targets.Add(Span(StateSpanCategory.TemporaryTarget, 0, null, new() { ["reason"] = "Activity", ["targetTop"] = 140.0 }));
        _targets.Add(Span(StateSpanCategory.TemporaryTarget, 2 * Hour, 3 * Hour, new() { ["reason"] = "Eating Soon", ["targetTop"] = 90.0 }));
        _targets.Add(Span(StateSpanCategory.TemporaryTarget, 50 * Hour, null, new() { ["reason"] = "Activity", ["targetTop"] = 140.0 }));
        _targets.Add(Span(StateSpanCategory.TemporaryTarget, 60 * Hour, 61 * Hour, new() { ["reason"] = "Eating Soon", ["targetTop"] = 90.0 }));

        var list = await Service().GetAsync(withUnusedPresets: true);

        var activity = list.Adjustments.Single(r => r.Identity.Equals(Activity));
        activity.Uses.Should().Be(2);
        activity.DurationMs.Should().Be(2 * Hour + 10 * Hour, "neither open target runs to now once another target started");
        list.Adjustments.Single(r => r.Identity.Name == "Eating Soon").Uses.Should().Be(2);
    }

    [Fact]
    public async Task AHypoTarget_IsNotTicked_ThoughItsTargetIsRaised()
    {
        _targets.Add(Span(StateSpanCategory.TemporaryTarget, 0, Hour, new() { ["reason"] = "Hypo", ["targetTop"] = 160.0, ["targetBottom"] = 160.0 }));

        var list = await Service().GetAsync(withUnusedPresets: true);

        list.Adjustments.Single().Suggested.Should().BeFalse();
    }

    [Fact]
    public async Task APresetThatNeverRan_IsListedWithNoUses_AndAPresetThatRanOnce_IsNotListedTwice()
    {
        _overrides.Add(Span(StateSpanCategory.Override, 0, Hour, new() { ["name"] = "Running", ["multiplier"] = 0.7 }));
        _therapy.Setup(t => t.GetNewestDocumentRowAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new TherapySettings
        {
            LoopSettings = new LoopProfileSettings
            {
                OverridePresets =
                [
                    new LoopOverridePreset { Name = "Running", InsulinNeedsScaleFactor = 0.7 },
                    new LoopOverridePreset { Name = "Swimming", InsulinNeedsScaleFactor = 0.5, TargetRange = new LoopTargetRange { MinValue = 150, MaxValue = 160 } },
                ],
            },
        });

        var list = await Service().GetAsync(withUnusedPresets: true);

        (await Service().GetAsync(withUnusedPresets: false)).Adjustments
            .Select(r => r.Identity.Name).Should().Equal(["Running"], "only the Loop settings name the other");
        list.Adjustments.Select(r => r.Identity.Name).Should().Equal("Running", "Swimming");
        var swimming = list.Adjustments[1];
        swimming.Uses.Should().Be(0);
        swimming.DurationMs.Should().Be(0);
        swimming.LastStartMills.Should().BeNull();
        swimming.InsulinPercent.Should().Be(50);
        swimming.TargetLowMgdl.Should().Be(150);
    }

    [Fact]
    public async Task ANullPresetInTheStoredList_IsPassedOver()
    {
        _therapy.Setup(t => t.GetNewestDocumentRowAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new TherapySettings
        {
            LoopSettings = new LoopProfileSettings { OverridePresets = [null!, new LoopOverridePreset { Name = "Swimming" }] },
        });

        var list = await Service().GetAsync(withUnusedPresets: true);

        list.Adjustments.Select(r => r.Identity.Name).Should().Equal("Swimming");
    }

    [Fact]
    public async Task TheSavedChoice_MarksItsRows_CountsThemByKind_AndKeepsAMarkWithNoUseLeft()
    {
        _targets.Add(Span(StateSpanCategory.TemporaryTarget, 0, Hour, new() { ["reason"] = "Activity", ["targetTop"] = 140.0 }));
        var gone = AdjustmentIdentity.Create(AdjustmentKind.Override, "Cycling", null, null, null);
        _repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(ExerciseMarks.Of([Activity, gone], []));

        var list = await Service().GetAsync(withUnusedPresets: true);

        list.Saved.Should().BeTrue();
        list.MarkedTemporaryTargets.Should().Be(1);
        list.MarkedOverrides.Should().Be(1);
        list.Adjustments.Should().OnlyContain(r => r.Marked);
        list.Adjustments.Single(r => r.Identity.Equals(gone)).Uses.Should().Be(0);
    }

    [Fact]
    public async Task ASavedEmptyChoice_IsSaved_WithNothingMarked()
    {
        _targets.Add(Span(StateSpanCategory.TemporaryTarget, 0, Hour, new() { ["reason"] = "Activity", ["targetTop"] = 140.0 }));
        _repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(ExerciseMarks.None);

        var list = await Service().GetAsync(withUnusedPresets: true);

        list.Saved.Should().BeTrue();
        list.Adjustments.Should().ContainSingle().Which.Marked.Should().BeFalse();
        list.RaisedTargetMgdl.Should().Be(ExerciseAdjustments.RaisedTargetMgdl);
    }

    [Fact]
    public async Task Save_StoresTheChoice_AndReturnsTheListAfterIt()
    {
        ExerciseMarks? stored = null;
        _repository.Setup(r => r.SaveAsync(It.IsAny<ExerciseMarks>(), It.IsAny<CancellationToken>()))
            .Callback((ExerciseMarks marks, CancellationToken _) => stored = marks)
            .Returns(Task.CompletedTask);
        _repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => stored);

        var list = await Service().SaveAsync(ExerciseMarks.Of([Activity], []), withUnusedPresets: true);

        stored!.Marked.Should().BeEquivalentTo([Activity]);
        list.Saved.Should().BeTrue();
        list.MarkedTemporaryTargets.Should().Be(1);
    }

    [Fact]
    public async Task AnOverrideNamedLikeExercise_CountsWithNothingSaved_AndAPlainOneDoesNot()
    {
        _overrides.Add(Span(StateSpanCategory.Override, 0, Hour, new() { ["name"] = "Running", ["multiplier"] = 0.6 }));
        _overrides.Add(Span(StateSpanCategory.Override, 2 * Hour, 3 * Hour, new() { ["name"] = "Basal Cut", ["multiplier"] = 0.6 }));
        _targets.Add(Span(StateSpanCategory.TemporaryTarget, 4 * Hour, 5 * Hour, new() { ["reason"] = "Running", ["targetTop"] = 90.0 }));

        var list = await Service().GetAsync(withUnusedPresets: true);

        var running = list.Adjustments.Single(r => r.Identity is { Kind: AdjustmentKind.Override, Name: "Running" });
        (running.NamedLikeExercise, running.Marked, running.NotExercise, running.CountsAsExercise).Should().Be((true, false, false, true));
        var plain = list.Adjustments.Single(r => r.Identity.Name == "Basal Cut");
        (plain.NamedLikeExercise, plain.CountsAsExercise).Should().Be((false, false));
        var target = list.Adjustments.Single(r => r.Identity.Kind == AdjustmentKind.TemporaryTarget);
        (target.NamedLikeExercise, target.CountsAsExercise).Should().Be((false, false));
    }

    [Fact]
    public async Task ANotExerciseMark_TakesAKeywordOverrideOutOfExercise_AndIsListedWithNoUseLeft()
    {
        _overrides.Add(Span(StateSpanCategory.Override, 0, Hour, new() { ["name"] = "Running", ["multiplier"] = 0.6 }));
        var gone = AdjustmentIdentity.Create(AdjustmentKind.Override, "Gym", null, null, null);
        var running = AdjustmentIdentity.Create(AdjustmentKind.Override, "Running", null, null, null);
        _repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(ExerciseMarks.Of([], [running, gone]));

        var list = await Service().GetAsync(withUnusedPresets: true);

        list.Adjustments.Should().OnlyContain(r => r.NotExercise && r.NamedLikeExercise && !r.CountsAsExercise && !r.Marked);
        list.Adjustments.Select(r => r.Identity).Should().BeEquivalentTo([running, gone]);
        list.MarkedOverrides.Should().Be(0);
    }

    [Fact]
    public async Task ATickedRow_CountsWhateverItsName()
    {
        _overrides.Add(Span(StateSpanCategory.Override, 0, Hour, new() { ["name"] = "Basal Cut", ["multiplier"] = 0.6 }));
        var cut = AdjustmentIdentity.Create(AdjustmentKind.Override, "Basal Cut", null, null, null);
        _repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(ExerciseMarks.Of([cut], []));

        var row = (await Service().GetAsync(withUnusedPresets: true)).Adjustments.Should().ContainSingle().Subject;

        (row.Marked, row.NamedLikeExercise, row.CountsAsExercise).Should().Be((true, false, true));
    }

    [Fact]
    public void TheMarkedCounts_AreByKind()
    {
        var list = ExerciseAdjustmentService.List(
            [],
            [],
            ExerciseMarks.Of(
            [
                Activity,
                AdjustmentIdentity.Create(AdjustmentKind.Override, "Cycling", null, null, null),
                AdjustmentIdentity.Create(AdjustmentKind.Override, "Gym", null, null, null),
            ], []));

        list.MarkedTemporaryTargets.Should().Be(1);
        list.MarkedOverrides.Should().Be(2);
    }
}
