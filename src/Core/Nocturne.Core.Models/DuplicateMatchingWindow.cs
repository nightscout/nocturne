namespace Nocturne.Core.Models;

/// <summary>
/// How far apart two records may be and still be copies of one event, as two uploaders send them. The
/// deduplication linker matches records within it, and a pump-mode fold takes a suspend dated within it of a
/// suspension's start for a copy of the suspend that opened that suspension.
/// </summary>
public static class DuplicateMatchingWindow
{
    /// <summary>The window, either side of a record's time.</summary>
    public static readonly TimeSpan Width = TimeSpan.FromSeconds(30);

    /// <summary>How many grams two carb amounts within <see cref="Width"/> may differ by.</summary>
    public const double CarbsTolerance = 1.0;
}
