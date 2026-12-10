namespace Nocturne.Core.Clinical.LoopAnalysis;

/// <summary>
/// The words that make an override's name an exercise name. This is the one place the list and the
/// rule are stated.
/// </summary>
/// <remarks>
/// A name matches when any whole word of it is in the list below. Words are what is left when
/// the name is split on every character that is not a letter or a digit, and they compare without
/// case, ordinally. So "Running late" matches, because "running" is a word of it and
/// the rule does not read what the rest of the name says; a person who does not want that names the
/// override differently or marks it "not exercise" in the picker. A word that only starts with a
/// keyword does not match: "runner", "gymnastics" and "walkway" are not exercise names.
/// The list is these base words and their common inflections: exercise, exercises, exercising,
/// workout, workouts, run, running, gym, walk, walks, walking, bike, bikes, biking, cycling,
/// swim, swims, swimming, sport, sports, jog, jogging, hike and hiking.
/// It applies to override names only (<see cref="ExerciseAdjustments.NamedLikeExercise"/>); a
/// temporary target's name never matches.
/// </remarks>
public static class ExerciseKeywords
{
    private static readonly HashSet<string> Words = new(StringComparer.OrdinalIgnoreCase)
    {
        "exercise", "exercises", "exercising",
        "workout", "workouts",
        "run", "running",
        "gym",
        "walk", "walks", "walking",
        "bike", "bikes", "biking",
        "cycling",
        "swim", "swims", "swimming",
        "sport", "sports",
        "jog", "jogging",
        "hike", "hiking",
    };

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> SpanWords =
        Words.GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>Whether a whole word of <paramref name="name"/> is one of the keywords.</summary>
    public static bool Matches(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        var start = -1;
        for (var i = 0; i <= name.Length; i++)
        {
            var inWord = i < name.Length && char.IsLetterOrDigit(name[i]);
            if (inWord && start < 0)
            {
                start = i;
            }
            else if (!inWord && start >= 0)
            {
                if (SpanWords.Contains(name.AsSpan(start, i - start)))
                    return true;
                start = -1;
            }
        }
        return false;
    }
}
