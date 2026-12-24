using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.API.Tests.Services.Analytics;

/// <summary><see cref="ExerciseTimeReader"/>: the Exercise spans, the marked adjustments and the overrides named like exercise.</summary>
[Trait("Category", "Unit")]
public class ExerciseTimeReaderTests
{
    private const long Hour = 3_600_000;
    private const long OpenEnd = 48 * Hour;

    private static StateSpan Override(string name, long start, long? end) => new()
    {
        Category = StateSpanCategory.Override,
        State = nameof(OverrideState.Custom),
        StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime,
        EndTimestamp = end is { } e ? DateTimeOffset.FromUnixTimeMilliseconds(e).UtcDateTime : null,
        Metadata = new() { ["name"] = name, ["multiplier"] = 0.7 },
    };

    private static Dictionary<StateSpanCategory, List<StateSpan>> Spans(params StateSpan[] spans) =>
        spans.GroupBy(s => s.Category).ToDictionary(g => g.Key, g => g.ToList());

    [Fact]
    public void AnOverrideNamedLikeExercise_IsExerciseWithNoMarksAtAll()
    {
        var intervals = ExerciseTimeReader.Intervals(
            Spans(Override("Running", 2 * Hour, 3 * Hour), Override("Basal Cut", 5 * Hour, 6 * Hour)), ExerciseMarks.None, OpenEnd);

        intervals.Should().Equal(new MillsInterval(2 * Hour, 3 * Hour));
    }

    [Fact]
    public void AnOpenKeywordOverride_EndsWhereTheNextOverrideStarts()
    {
        var intervals = ExerciseTimeReader.Intervals(
            Spans(Override("Running", 2 * Hour, null), Override("Basal Cut", 4 * Hour, 5 * Hour)), ExerciseMarks.None, OpenEnd);

        intervals.Should().Equal(new MillsInterval(2 * Hour, 4 * Hour));
    }

    [Fact]
    public async Task ReadAsync_WhenTheTenantNeverSaved_AppliesTheKeywordRuleAndReadsNoMarks()
    {
        var repository = new Mock<IExerciseAdjustmentRepository>();
        repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync((ExerciseMarks?)null);
        var spans = new Mock<IStateSpanRepository>();
        spans.Setup(s => s.GetByCategories(It.IsAny<IEnumerable<StateSpanCategory>>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Spans(Override("Gym", 2 * Hour, 3 * Hour)));

        var read = await new ExerciseTimeReader(spans.Object, repository.Object).ReadAsync(0, OpenEnd, CancellationToken.None);

        read.Intervals.Should().Equal(new MillsInterval(2 * Hour, 3 * Hour));
        read.MarksRead.Should().Be(0);
    }

    [Fact]
    public async Task ReadAsync_CountsTheOptOutsItApplies_AndLeavesTheOptedOutOverrideOut()
    {
        var gym = AdjustmentIdentity.Create(AdjustmentKind.Override, "Gym", null, null, null);
        var repository = new Mock<IExerciseAdjustmentRepository>();
        repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(ExerciseMarks.Of([], [gym]));
        var spans = new Mock<IStateSpanRepository>();
        spans.Setup(s => s.GetByCategories(It.IsAny<IEnumerable<StateSpanCategory>>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Spans(Override("Gym", 2 * Hour, 3 * Hour)));

        var read = await new ExerciseTimeReader(spans.Object, repository.Object).ReadAsync(0, OpenEnd, CancellationToken.None);

        read.Intervals.Should().BeEmpty();
        read.MarksRead.Should().Be(1);
    }

    [Fact]
    public void AnExerciseWithNoEnd_IsExerciseForADay_AndAnOverrideWithNoEndUntilTheEnd()
    {
        var exercise = new StateSpan { Category = StateSpanCategory.Exercise, StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(Hour).UtcDateTime };

        ExerciseTimeReader.Intervals(Spans(exercise), ExerciseMarks.None, OpenEnd).Should().Equal(new MillsInterval(Hour, 25 * Hour));
        ExerciseTimeReader.Intervals(Spans(Override("Running", Hour, null)), ExerciseMarks.None, OpenEnd)
            .Should().Equal(new MillsInterval(Hour, OpenEnd));
    }
}
