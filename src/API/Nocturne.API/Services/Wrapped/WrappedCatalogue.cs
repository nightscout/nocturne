using Nocturne.Core.Models.Wrapped;

namespace Nocturne.API.Services.Wrapped;

/// <summary>What the composer knows of a kind of slide.</summary>
/// <param name="Kind">The slide.</param>
/// <param name="Chapter">The chapter it runs in.</param>
/// <param name="Priority">Lower runs first; 0 is core and always runs.</param>
/// <param name="Family">Slides that make the same kind of point; at most <see cref="WrappedCatalogue.FamilyCap"/> of one run.</param>
/// <param name="Form">The chart the slide draws, to move two alike apart.</param>
/// <param name="Seconds">Time on screen, as the design prototype paces it.</param>
/// <param name="Untimed">Paced by the person rather than a timer, so outside the runtime cap.</param>
public sealed record WrappedSlideSpec(
    WrappedSlideKind Kind,
    WrappedChapter Chapter,
    int Priority,
    string Family,
    string Form,
    double Seconds,
    bool Untimed = false);

/// <summary>
/// Every kind of slide, in story order within its chapter, and the constants the composer works to. The one
/// table of slide priorities, families, forms and timings (<see cref="WrappedComposer"/>).
/// </summary>
public static class WrappedCatalogue
{
    /// <summary>Seconds of story, cover and chapter cards included, the coda not.</summary>
    public const double RuntimeCapSeconds = 180;

    public const int FamilyCap = 2;

    public const double ChapterCardSeconds = 3.2;

    /// <summary>Slides the Odd chapter puts forward each round; every other chapter puts forward one.</summary>
    public const int OddWeight = 2;

    /// <summary>The priority of the time-in-range growth slide; the other figures keep the catalogue's.</summary>
    public const int TimeInRangeGrowthPriority = 1;

    public const int Core = 0;

    /// <summary>The chapters in story order.</summary>
    public static readonly IReadOnlyList<WrappedChapter> Chapters = Enum.GetValues<WrappedChapter>();

    public static readonly IReadOnlyList<WrappedSlideSpec> Slides =
    [
        new(WrappedSlideKind.Cover, WrappedChapter.Cover, Core, "cover", "digits", 10),

        new(WrappedSlideKind.Readings, WrappedChapter.Numbers, Core, "count", "ring", 7),
        new(WrappedSlideKind.Kit, WrappedChapter.Numbers, 4, "count", "waffle", 7),
        new(WrappedSlideKind.Decisions, WrappedChapter.Numbers, 3, "count", "waffle", 7),
        new(WrappedSlideKind.Loop, WrappedChapter.Numbers, 2, "loop", "loop-day", 7),
        new(WrappedSlideKind.SharedWork, WrappedChapter.Numbers, 3, "loop", "columns", 8),

        new(WrappedSlideKind.BestDay, WrappedChapter.Moments, 1, "best", "trace", 9),
        new(WrappedSlideKind.LongestRun, WrappedChapter.Moments, 2, "best", "trace", 8),
        new(WrappedSlideKind.FullDays, WrappedChapter.Moments, 2, "calendar", "skyline", 9),
        new(WrappedSlideKind.BestMonth, WrappedChapter.Moments, 3, "period", "swarm", 7),

        new(WrappedSlideKind.GoldenHour, WrappedChapter.Rhythm, 3, "period", "clock", 7),
        new(WrappedSlideKind.Weekday, WrappedChapter.Rhythm, 3, "period", "swarm", 7),
        new(WrappedSlideKind.TypicalDay, WrappedChapter.Rhythm, 4, "typical", "trace", 8),
        new(WrappedSlideKind.Archetype, WrappedChapter.Rhythm, 1, "archetype", "scatter", 10),

        new(WrappedSlideKind.SteadyMeals, WrappedChapter.Meals, 2, "meals", "multiples", 8),
        new(WrappedSlideKind.PreBolus, WrappedChapter.Meals, 2, "meals", "strip", 8),
        new(WrappedSlideKind.Walks, WrappedChapter.Meals, 3, "meals", "curves", 8),

        new(WrappedSlideKind.Favourite, WrappedChapter.Odd, 2, "number", "histogram", 8),
        new(WrappedSlideKind.NeverSeen, WrappedChapter.Odd, 2, "number", "histogram", 8),
        new(WrappedSlideKind.RepeatedDigits, WrappedChapter.Odd, 2, "number", "histogram", 8),
        new(WrappedSlideKind.DateMatch, WrappedChapter.Odd, 2, "coincidence", "grid", 8),
        new(WrappedSlideKind.ClockMatch, WrappedChapter.Odd, 2, "coincidence", "clock", 8),
        new(WrappedSlideKind.NoonMidnight, WrappedChapter.Odd, 2, "coincidence", "scatter", 8),
        new(WrappedSlideKind.FiveInARow, WrappedChapter.Odd, 2, "coincidence", "dashes", 8),
        new(WrappedSlideKind.Milestone, WrappedChapter.Odd, 2, "moment", "digits", 8),
        new(WrappedSlideKind.FlattestHour, WrappedChapter.Odd, 3, "moment", "trace", 8),
        new(WrappedSlideKind.CarbNumber, WrappedChapter.Odd, 3, "habit", "histogram", 8),
        new(WrappedSlideKind.SignatureBolus, WrappedChapter.Odd, 3, "habit", "histogram", 8),
        new(WrappedSlideKind.Teacup, WrappedChapter.Odd, 2, "scale", "scale", 8),
        new(WrappedSlideKind.Tower, WrappedChapter.Odd, 3, "scale", "scale", 8),
        new(WrappedSlideKind.Steps, WrappedChapter.Odd, 2, "scale", "trail", 8),
        new(WrappedSlideKind.TimeZones, WrappedChapter.Odd, 2, "travel", "rows", 8),
        new(WrappedSlideKind.Heartbeats, WrappedChapter.Odd, 3, "scale", "scale", 8),

        new(WrappedSlideKind.Compression, WrappedChapter.Nights, 2, "night", "stars", 8),
        new(WrappedSlideKind.BestNight, WrappedChapter.Nights, 2, "night", "trace", 8),
        new(WrappedSlideKind.SleptSteady, WrappedChapter.Nights, 3, "night", "columns", 8),
        new(WrappedSlideKind.BusyNight, WrappedChapter.Nights, 3, "night", "loop-night", 8),

        new(WrappedSlideKind.Growth, WrappedChapter.Growth, 2, "growth", "waffle", 9),

        new(WrappedSlideKind.ComingBack, WrappedChapter.Back, 2, "back", "recoveries", 8),

        new(WrappedSlideKind.Crew, WrappedChapter.Crew, 2, "crew", "avatars", 8),
        new(WrappedSlideKind.Lineup, WrappedChapter.Crew, 3, "setup", "list", 8),

        new(WrappedSlideKind.Coda, WrappedChapter.Coda, Core, "coda", "card", 30, Untimed: true),
    ];

    private static readonly Dictionary<WrappedSlideKind, (WrappedSlideSpec Spec, int Index)> ByKind =
        Slides.Select((spec, index) => (spec, index)).ToDictionary(s => s.spec.Kind);

    public static WrappedSlideSpec Of(WrappedSlideKind kind) => ByKind[kind].Spec;

    /// <summary>The kind's place in story order.</summary>
    public static int IndexOf(WrappedSlideKind kind) => ByKind[kind].Index;

    /// <summary>Whether a chapter opens with a card: every chapter but the cover and the coda.</summary>
    public static bool HasCard(WrappedChapter chapter) => chapter is not (WrappedChapter.Cover or WrappedChapter.Coda);

    /// <summary>Slides the chapter puts forward each round.</summary>
    public static int Weight(WrappedChapter chapter) => chapter == WrappedChapter.Odd ? OddWeight : 1;
}
