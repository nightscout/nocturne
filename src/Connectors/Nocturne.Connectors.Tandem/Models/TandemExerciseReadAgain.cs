namespace Nocturne.Connectors.Tandem.Models;

/// <summary>
/// How far a pump's stored exercises that have not ended were read from its log again, once, for the stop
/// a sync missed.
/// </summary>
/// <param name="Done">Whether every one of them was read.</param>
/// <param name="After">The last one read; it and those before it are not read again.</param>
/// <param name="On">The one a sync ran out of windows in, read on by the next sync from the day after.</param>
/// <param name="Failed">The exercise the last syncs left a window unanswered for, which is given up after enough of them in a row.</param>
public sealed record TandemExerciseReadAgain(
    bool Done, TandemExerciseReadAfter? After, TandemExerciseReadOn? On = null, TandemExerciseReadFailed? Failed = null)
{
    /// <summary>The vendor-state key it is kept under for a pump.</summary>
    public static string StateKey(string deviceAssignmentId) => $"exercise-read-again:{deviceAssignmentId}";
}

/// <summary>
/// An exercise the read again is done with. Exercises are read by their start and then by their id, so two
/// that start at the same time are told apart by the id.
/// </summary>
/// <param name="Start">When it started.</param>
/// <param name="Id">The exercise's id.</param>
public sealed record TandemExerciseReadAfter(DateTime Start, string Id)
{
    /// <summary>
    /// Whether the exercise <paramref name="id"/>, started at <paramref name="start"/>, is read after this one.
    /// </summary>
    public bool Precedes(DateTime start, string id) =>
        start > Start || (start == Start && string.CompareOrdinal(id, Id) > 0);
}

/// <summary>An exercise read from its start through <paramref name="Through"/>, a pump date, with no end found.</summary>
/// <param name="Id">The exercise's id.</param>
/// <param name="Through">The last day read.</param>
public sealed record TandemExerciseReadOn(string Id, DateTime Through);

/// <summary>The syncs in a row that left a window asked for an exercise unanswered.</summary>
/// <param name="Id">The exercise's id.</param>
/// <param name="Count">How many syncs.</param>
public sealed record TandemExerciseReadFailed(string Id, int Count);
