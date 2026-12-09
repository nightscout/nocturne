using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.API.Services.Analytics;

/// <summary>What <see cref="ExerciseTimeReader.ReadAsync"/> read: the exercise time and how much it took to decide it.</summary>
/// <param name="Intervals">Where the tenant exercised, as <see cref="ExerciseTimeReader.Intervals"/> defines it.</param>
/// <param name="SpansRead">The exercise, temporary target and override spans read.</param>
/// <param name="MarksRead">The saved marks applied: the identities ticked and the ones opted out.</param>
internal sealed record ExerciseTimeRead(IReadOnlyList<MillsInterval> Intervals, int SpansRead, int MarksRead);

/// <summary>
/// The one definition of exercise time: the Exercise state spans, the temporary targets and
/// overrides the tenant marked as exercise, and the overrides named like exercise
/// (<see cref="ExerciseKeywords"/>) that it did not opt out. Loop Analysis builds its exercise mask from
/// <see cref="Intervals"/> over spans it has already read, and a report's day filter reads the same
/// through <see cref="ReadAsync"/>.
/// </summary>
internal sealed class ExerciseTimeReader(
    IStateSpanRepository stateSpanRepository,
    IExerciseAdjustmentRepository exerciseAdjustmentRepository)
{
    private static readonly StateSpanCategory[] Categories =
    [
        StateSpanCategory.Exercise,
        StateSpanCategory.TemporaryTarget,
        StateSpanCategory.Override,
    ];

    /// <summary>
    /// One read of the marks for every page a request computes, so it takes no caller's token: the
    /// panels of a custom report share it, and one panel cancelled must not fail the others.
    /// </summary>
    private readonly Lazy<Task<ExerciseMarks>> _marks = new(async () =>
        await exerciseAdjustmentRepository.GetAsync(CancellationToken.None) ?? ExerciseMarks.None);

    /// <summary>
    /// The tenant's marks, read once per request: none until it saves a choice, and none for a share,
    /// which the table is hidden from. A share therefore has the keyword rule with no opt-outs.
    /// </summary>
    public Task<ExerciseMarks> MarksAsync(CancellationToken ct) => _marks.Value.WaitAsync(ct);

    public async Task<ExerciseTimeRead> ReadAsync(long from, long to, CancellationToken ct)
    {
        var spansTask = stateSpanRepository.GetByCategories(Categories, from.ToUtcDateTime(), to.ToUtcDateTime(), ct);
        var marksTask = MarksAsync(ct);
        await Task.WhenAll(spansTask, marksTask);

        var spans = await spansTask;
        var marks = await marksTask;
        return new ExerciseTimeRead(Intervals(spans, marks, to), spans.Values.Sum(list => list.Count), marks.Count);
    }

    /// <summary>The spans of <paramref name="category"/> as intervals, one still open ending at <paramref name="openEnd"/>.</summary>
    internal static List<(StateSpan Span, MillsInterval Interval)> SpansOf(
        Dictionary<StateSpanCategory, List<StateSpan>> spans, StateSpanCategory category, long openEnd) =>
        spans.TryGetValue(category, out var list)
            ? [.. list.Select(s => (s, new MillsInterval(s.StartMills, s.EndMills ?? openEnd)))]
            : [];

    /// <summary>
    /// The Exercise spans and the adjustments that count as exercise
    /// (<see cref="ExerciseAdjustments.CountsAsExercise"/>) as <see cref="ExerciseAdjustments.Exercise"/> joins
    /// them. A span still open ends at <paramref name="openEnd"/>.
    /// </summary>
    internal static IReadOnlyList<MillsInterval> Intervals(
        Dictionary<StateSpanCategory, List<StateSpan>> spans, ExerciseMarks marks, long openEnd) =>
        ExerciseAdjustments.Exercise(
            [.. SpansOf(spans, StateSpanCategory.Exercise, openEnd).Select(s => s.Interval)],
            MarkedExercise(spans, marks, openEnd));

    /// <summary>
    /// The temporary target and override spans that count as exercise
    /// (<see cref="ExerciseAdjustments.CountsAsExercise"/>), an open one ended where the next of its
    /// category starts (<see cref="ExerciseAdjustments.ReadAll"/>). They stay in the temporary target and
    /// override masks too.
    /// </summary>
    private static List<MillsInterval> MarkedExercise(
        Dictionary<StateSpanCategory, List<StateSpan>> spans, ExerciseMarks marks, long openEnd) =>
    [
        .. ExerciseAdjustments.ReadAll(
                new[] { StateSpanCategory.TemporaryTarget, StateSpanCategory.Override }
                    .SelectMany(category => spans.GetValueOrDefault(category) ?? []),
                openEnd)
            .Where(reading => ExerciseAdjustments.CountsAsExercise(reading.Identity, marks))
            .Select(reading => reading.Interval),
    ];
}
