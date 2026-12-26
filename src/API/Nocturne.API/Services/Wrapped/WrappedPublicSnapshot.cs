using Nocturne.Core.Models.Wrapped;

namespace Nocturne.API.Services.Wrapped;

/// <summary>What a slide kind becomes in a public year-in-review link.</summary>
public enum PublicSlideRule
{
    /// <summary>Served as composed.</summary>
    Keep,

    /// <summary>Served with what names a person, a place or a dropped slide removed.</summary>
    Strip,

    /// <summary>Never served.</summary>
    Drop,
}

/// <summary>
/// Turns the caller's composed story into what a public link may serve. Pure. A slide kind with no rule is
/// dropped, so a new slide never goes public by default; a guard test asks for a rule for every kind.
/// </summary>
/// <remarks>
/// The public story keeps its dots, its daily time in range by date and the traces of the chosen days, which the
/// consent text says. It loses the tenant's timezone (it names the home region), the time-zones slide (its zones name
/// places and its trips give travel dates), every name on the crew slide, and the regional route of the steps slide,
/// which takes a route of no region in its place.
/// </remarks>
public static class WrappedPublicSnapshot
{
    public static readonly IReadOnlyDictionary<WrappedSlideKind, PublicSlideRule> Rules =
        new Dictionary<WrappedSlideKind, PublicSlideRule>
        {
            // Lists the chapters, so a chapter left with no slide leaves it.
            [WrappedSlideKind.Cover] = PublicSlideRule.Strip,
            [WrappedSlideKind.Readings] = PublicSlideRule.Keep,
            [WrappedSlideKind.Kit] = PublicSlideRule.Keep,
            [WrappedSlideKind.Decisions] = PublicSlideRule.Keep,
            [WrappedSlideKind.Loop] = PublicSlideRule.Keep,
            [WrappedSlideKind.SharedWork] = PublicSlideRule.Keep,
            [WrappedSlideKind.BestDay] = PublicSlideRule.Keep,
            [WrappedSlideKind.LongestRun] = PublicSlideRule.Keep,
            [WrappedSlideKind.FullDays] = PublicSlideRule.Keep,
            [WrappedSlideKind.BestMonth] = PublicSlideRule.Keep,
            [WrappedSlideKind.GoldenHour] = PublicSlideRule.Keep,
            [WrappedSlideKind.Weekday] = PublicSlideRule.Keep,
            [WrappedSlideKind.TypicalDay] = PublicSlideRule.Keep,
            [WrappedSlideKind.Archetype] = PublicSlideRule.Keep,
            [WrappedSlideKind.SteadyMeals] = PublicSlideRule.Keep,
            [WrappedSlideKind.PreBolus] = PublicSlideRule.Keep,
            [WrappedSlideKind.Walks] = PublicSlideRule.Keep,
            [WrappedSlideKind.Favourite] = PublicSlideRule.Keep,
            [WrappedSlideKind.NeverSeen] = PublicSlideRule.Keep,
            [WrappedSlideKind.RepeatedDigits] = PublicSlideRule.Keep,
            [WrappedSlideKind.DateMatch] = PublicSlideRule.Keep,
            [WrappedSlideKind.ClockMatch] = PublicSlideRule.Keep,
            [WrappedSlideKind.NoonMidnight] = PublicSlideRule.Keep,
            [WrappedSlideKind.FiveInARow] = PublicSlideRule.Keep,
            [WrappedSlideKind.Milestone] = PublicSlideRule.Keep,
            [WrappedSlideKind.FlattestHour] = PublicSlideRule.Keep,
            [WrappedSlideKind.CarbNumber] = PublicSlideRule.Keep,
            [WrappedSlideKind.SignatureBolus] = PublicSlideRule.Keep,
            [WrappedSlideKind.Teacup] = PublicSlideRule.Keep,
            [WrappedSlideKind.Tower] = PublicSlideRule.Keep,
            // The route is picked from the person's region, so it names their country; the public one is not.
            [WrappedSlideKind.Steps] = PublicSlideRule.Strip,
            [WrappedSlideKind.TimeZones] = PublicSlideRule.Drop,
            [WrappedSlideKind.Heartbeats] = PublicSlideRule.Keep,
            [WrappedSlideKind.Compression] = PublicSlideRule.Keep,
            [WrappedSlideKind.BestNight] = PublicSlideRule.Keep,
            [WrappedSlideKind.SleptSteady] = PublicSlideRule.Keep,
            [WrappedSlideKind.BusyNight] = PublicSlideRule.Keep,
            [WrappedSlideKind.Growth] = PublicSlideRule.Keep,
            [WrappedSlideKind.ComingBack] = PublicSlideRule.Keep,
            // Counts only: the names of the people who help, and of the alert hero, go.
            [WrappedSlideKind.Crew] = PublicSlideRule.Strip,
            [WrappedSlideKind.Lineup] = PublicSlideRule.Keep,
            // Its headlines name slides, so a dropped slide leaves them.
            [WrappedSlideKind.Coda] = PublicSlideRule.Strip,
        };

    public static PublicSlideRule RuleOf(WrappedSlideKind kind) =>
        Rules.TryGetValue(kind, out var rule) ? rule : PublicSlideRule.Drop;

    /// <summary>
    /// <paramref name="story"/> as a public link serves it: no timezone, no reason, only the slides the rules let
    /// through, each stripped, and the runtime counted again over what is left.
    /// </summary>
    public static WrappedStory Strip(WrappedStory story)
    {
        var kept = story.Slides.Where(s => RuleOf(s.Kind) != PublicSlideRule.Drop).ToList();
        var kinds = kept.Select(s => s.Kind).ToHashSet();
        var chapters = kept.Select(s => s.Chapter).ToHashSet();

        return new WrappedStory
        {
            Year = story.Year,
            From = story.From,
            To = story.To,
            TimeZone = null,
            Unit = story.Unit,
            Hour12 = story.Hour12,
            RangeLowMgdl = story.RangeLowMgdl,
            RangeHighMgdl = story.RangeHighMgdl,
            Dots = story.Dots,
            Days = story.Days,
            Slides = [.. kept.Select(s => StripSlide(s, kinds, chapters))],
            RuntimeSeconds = Runtime(kept),
            Reason = null,
        };
    }

    /// <summary>
    /// The card of the <paramref name="kind"/> slide of <paramref name="stripped"/>, a story <see cref="Strip"/>
    /// returned, or null when it has no such slide or the kind is never served.
    /// </summary>
    public static WrappedPublicCard? CardOf(WrappedStory stripped, WrappedSlideKind kind)
    {
        if (RuleOf(kind) == PublicSlideRule.Drop)
            return null;
        if (stripped.Slides.FirstOrDefault(s => s.Kind == kind) is not { } slide)
            return null;
        return new WrappedPublicCard
        {
            Year = stripped.Year,
            Unit = stripped.Unit,
            Hour12 = stripped.Hour12,
            RangeLowMgdl = stripped.RangeLowMgdl,
            RangeHighMgdl = stripped.RangeHighMgdl,
            DayCount = stripped.To.DayNumber - stripped.From.DayNumber + 1,
            Slide = slide,
        };
    }

    private static WrappedSlide StripSlide(
        WrappedSlide slide, IReadOnlySet<WrappedSlideKind> kinds, IReadOnlySet<WrappedChapter> chapters) => slide.Kind switch
        {
            WrappedSlideKind.Cover when slide.Cover is { } cover =>
                slide with { Cover = new WrappedCoverPayload([.. cover.Chapters.Where(chapters.Contains)]) },
            WrappedSlideKind.Crew when slide.Crew is { } crew =>
                slide with { Crew = crew with { People = [], Hero = null } },
            WrappedSlideKind.Steps when slide.Steps is { } steps => slide with { Steps = WorldSteps(steps) },
            WrappedSlideKind.Coda when slide.Coda is { } coda =>
                slide with { Coda = coda with { Headlines = [.. coda.Headlines.Where(kinds.Contains)] } },
            _ => slide,
        };

    private static WrappedStepsPayload WorldSteps(WrappedStepsPayload steps)
    {
        var route = WrappedOtherFacts.WorldRoute(steps.Km);
        return steps with { Route = route, RouteKm = WrappedOtherFacts.RouteKm[route] };
    }

    /// <summary>
    /// The runtime of <paramref name="slides"/> as <see cref="WrappedComposer"/> counts it: every timed slide, and a
    /// card for each chapter that opens with one.
    /// </summary>
    private static double Runtime(IReadOnlyList<WrappedSlide> slides) =>
        slides.Where(s => !WrappedCatalogue.Of(s.Kind).Untimed).Sum(s => WrappedCatalogue.Of(s.Kind).Seconds)
        + WrappedCatalogue.ChapterCardSeconds * slides.Select(s => s.Chapter).Where(WrappedCatalogue.HasCard).Distinct().Count();
}
