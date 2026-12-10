namespace Nocturne.Core.Models.LoopAnalysis;

/// <summary>
/// What a tenant saved about which temporary targets and overrides count as exercise in Loop Analysis.
/// </summary>
/// <param name="Marked">The identities the tenant ticked.</param>
/// <param name="NotExercise">
/// The override identities the tenant opted out, which stay out of exercise even when their name
/// matches the exercise keywords.
/// </param>
public sealed record ExerciseMarks(IReadOnlySet<AdjustmentIdentity> Marked, IReadOnlySet<AdjustmentIdentity> NotExercise)
{
    /// <summary>A tenant that never saved a choice, and a share, which reads no marks row.</summary>
    public static readonly ExerciseMarks None = new(new HashSet<AdjustmentIdentity>(), new HashSet<AdjustmentIdentity>());

    /// <summary>The identities saved, which is how many marks a read applied.</summary>
    public int Count => Marked.Count + NotExercise.Count;

    /// <summary>The marks as saved from two lists, each reduced as <see cref="AdjustmentIdentity.NormalizedSet"/> does.</summary>
    public static ExerciseMarks Of(IEnumerable<AdjustmentIdentity?> marked, IEnumerable<AdjustmentIdentity?> notExercise) =>
        new(AdjustmentIdentity.NormalizedSet(marked).ToHashSet(), AdjustmentIdentity.NormalizedSet(notExercise).ToHashSet());
}
