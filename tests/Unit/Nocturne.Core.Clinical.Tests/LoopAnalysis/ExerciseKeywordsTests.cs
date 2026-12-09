using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis;

[Trait("Category", "Unit")]
public class ExerciseKeywordsTests
{
    [Theory]
    [InlineData("exercise")]
    [InlineData("exercises")]
    [InlineData("exercising")]
    [InlineData("workout")]
    [InlineData("workouts")]
    [InlineData("run")]
    [InlineData("running")]
    [InlineData("gym")]
    [InlineData("walk")]
    [InlineData("walks")]
    [InlineData("walking")]
    [InlineData("bike")]
    [InlineData("bikes")]
    [InlineData("biking")]
    [InlineData("cycling")]
    [InlineData("swim")]
    [InlineData("swims")]
    [InlineData("swimming")]
    [InlineData("sport")]
    [InlineData("sports")]
    [InlineData("jog")]
    [InlineData("jogging")]
    [InlineData("hike")]
    [InlineData("hiking")]
    public void EveryKeyword_Matches(string keyword) => ExerciseKeywords.Matches(keyword).Should().BeTrue();

    [Theory]
    [InlineData("RUNNING")]
    [InlineData("Gym Session")]
    [InlineData("Morning-Run")]
    [InlineData("  swim  ")]
    [InlineData("Sport (hard)")]
    [InlineData("Long walk, easy")]
    [InlineData("5k_run")]
    [InlineData("Cycling")]
    public void AWholeWordInTheName_Matches_WhateverTheCaseAndSeparators(string name) =>
        ExerciseKeywords.Matches(name).Should().BeTrue();

    [Fact]
    public void RunningLate_Matches_BecauseRunningIsAWholeWordOfIt() =>
        ExerciseKeywords.Matches("Running late").Should().BeTrue();

    [Theory]
    [InlineData("runner")]
    [InlineData("gymnastics")]
    [InlineData("walkway")]
    [InlineData("bikeshed")]
    [InlineData("sporty")]
    [InlineData("rerun")]
    [InlineData("The runs")]
    [InlineData("Luteal cycle")]
    [InlineData("Cycle day 1")]
    [InlineData("Eating Soon")]
    [InlineData("Basal Cut")]
    [InlineData("run5")]
    public void AWordThatOnlyContainsAKeyword_OrNoKeywordAtAll_DoesNotMatch(string name) =>
        ExerciseKeywords.Matches(name).Should().BeFalse();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("--")]
    public void NoName_DoesNotMatch(string? name) => ExerciseKeywords.Matches(name).Should().BeFalse();

    [Fact]
    public void OnlyAnOverrideIsNamedLikeExercise()
    {
        ExerciseAdjustments.NamedLikeExercise(AdjustmentIdentity.Create(AdjustmentKind.Override, "Running", null, null, null)).Should().BeTrue();
        ExerciseAdjustments.NamedLikeExercise(AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, "Running", null, null, null)).Should().BeFalse();
        ExerciseAdjustments.NamedLikeExercise(AdjustmentIdentity.Create(AdjustmentKind.Override, null, 100, 110, 70)).Should().BeFalse();
    }

    [Fact]
    public void CountsAsExercise_IsTickedOrKeywordAndNotOptedOut()
    {
        var running = AdjustmentIdentity.Create(AdjustmentKind.Override, "Running", null, null, null);
        var cut = AdjustmentIdentity.Create(AdjustmentKind.Override, "Basal Cut", null, null, null);
        var target = AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, "Running", null, null, null);

        ExerciseAdjustments.CountsAsExercise(running, ExerciseMarks.None).Should().BeTrue();
        ExerciseAdjustments.CountsAsExercise(running, ExerciseMarks.Of([], [running])).Should().BeFalse();
        ExerciseAdjustments.CountsAsExercise(running, ExerciseMarks.Of([cut], [])).Should().BeTrue();
        ExerciseAdjustments.CountsAsExercise(cut, ExerciseMarks.None).Should().BeFalse();
        ExerciseAdjustments.CountsAsExercise(cut, ExerciseMarks.Of([cut], [])).Should().BeTrue();
        ExerciseAdjustments.CountsAsExercise(target, ExerciseMarks.None).Should().BeFalse();
        ExerciseAdjustments.CountsAsExercise(target, ExerciseMarks.Of([target], [])).Should().BeTrue();
    }
}
