using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Models.Wrapped;

namespace Nocturne.API.Services.Wrapped;

/// <summary>Everything a story is composed from, computed.</summary>
/// <remarks>
/// <list type="bullet">
/// <item><description><paramref name="TimeZone"/>: IANA id of <see cref="WrappedOpening"/>'s zone.</description></item>
/// <item><description><paramref name="Therapy"/>: null when the caller may not read treatments.</description></item>
/// <item><description><paramref name="DailySteps"/>: one per day of the window, null for a day without a step record; null without steps.</description></item>
/// </list>
/// </remarks>
public sealed record WrappedStoryParts(
    WrappedOpening Opening,
    string TimeZone,
    WrappedUnit Unit,
    bool? Hour12,
    int Seed,
    WrappedGlucoseFacts Glucose,
    WrappedTherapyResults? Therapy,
    WrappedTowerPayload? Tower,
    WrappedStepsPayload? Steps,
    IReadOnlyList<int?>? DailySteps,
    WrappedTimeZonesPayload? TimeZones,
    WrappedHeartbeatsPayload? Heartbeats,
    WrappedCountPayload? Compression,
    WrappedCrewPayload? Crew,
    WrappedLineupPayload? Lineup,
    WrappedArchetypePayload? Archetype);

/// <summary>Turns the computed facts into the candidates the person qualifies for, composes them and maps the story.</summary>
public static class WrappedStoryBuilder
{
    /// <summary>The consensus target range every in-range fact is judged against.</summary>
    public const double RangeLowMgdl = 70;

    public const double RangeHighMgdl = 180;

    /// <summary>Headlines the coda carries.</summary>
    public const int MaxHeadlines = 3;

    public static WrappedStory Build(WrappedStoryParts parts)
    {
        var composition = WrappedComposer.Compose(Candidates(parts), parts.Seed);
        var chapters = composition.Picked
            .Select(c => c.Spec.Chapter)
            .Where(WrappedCatalogue.HasCard)
            .Distinct()
            .ToList();
        var headlines = composition.Picked
            .Where(c => !c.IsCore)
            .OrderBy(c => c.Priority)
            .ThenBy(c => WrappedSeed.Rank(parts.Seed, c.Key))
            .Select(c => c.Slide.Kind)
            .Distinct()
            .Take(MaxHeadlines)
            .ToList();
        var coda = new WrappedCodaPayload(
            parts.Archetype?.Archetype,
            (int)Math.Round(parts.Glucose.Summary?.TirPercent ?? 0, MidpointRounding.AwayFromZero),
            parts.Glucose.Readings.Count,
            headlines);

        var slides = composition.Picked.Select(c => c.Slide.Kind switch
        {
            WrappedSlideKind.Cover => With(c.Slide, cover: new WrappedCoverPayload(chapters)),
            WrappedSlideKind.Coda => With(c.Slide, coda: coda),
            _ => c.Slide,
        }).ToList();

        var opening = parts.Opening;
        return new WrappedStory
        {
            Year = opening.Year,
            From = opening.From,
            To = opening.To,
            TimeZone = parts.TimeZone,
            Unit = parts.Unit,
            Hour12 = parts.Hour12,
            RangeLowMgdl = RangeLowMgdl,
            RangeHighMgdl = RangeHighMgdl,
            Dots = [.. parts.Glucose.Dots.Select(d => new WrappedDot(d.Day, d.Minute, d.Mgdl))],
            Days = [.. parts.Glucose.Days.Select(d => new WrappedDay(
                d.Day, d.Date, d.TirPercent, d.Full, d.Coverage,
                parts.DailySteps is { } steps && d.Day < steps.Count ? steps[d.Day] : null))],
            Slides = slides,
            RuntimeSeconds = composition.Seconds,
        };
    }

    /// <summary>Every slide the facts qualify the person for, in no particular order.</summary>
    public static List<WrappedCandidate> Candidates(WrappedStoryParts parts)
    {
        var g = parts.Glucose;
        var t = parts.Therapy;
        var list = new List<WrappedCandidate>();

        void Add<T>(WrappedSlideKind kind, T? payload, Func<WrappedSlide, T, WrappedSlide> set) where T : class
        {
            if (payload is null)
                return;
            list.Add(WrappedCandidate.Of(set(Slide(kind), payload)));
        }

        list.Add(WrappedCandidate.Of(Slide(WrappedSlideKind.Cover) with { Cover = new WrappedCoverPayload([]) }));
        list.Add(WrappedCandidate.Of(Slide(WrappedSlideKind.Readings) with { Readings = new WrappedCountPayload(g.Readings.Count) }));
        list.Add(WrappedCandidate.Of(Slide(WrappedSlideKind.Coda) with { Coda = new WrappedCodaPayload(null, 0, g.Readings.Count, []) }));

        Add(WrappedSlideKind.Kit, t?.Kit is { } kit ? new WrappedKitPayload(kit.Sensors, kit.Sites) : null, (s, p) => s with { Kit = p });
        Add(WrappedSlideKind.Decisions, t?.Decisions is { } d ? new WrappedDecisionsPayload(d.Doses, d.Meals) : null, (s, p) => s with { Decisions = p });
        Add(WrappedSlideKind.Loop, t?.Loop is { } loop ? new WrappedLoopPayload(loop.Changes, loop.Unannounced) : null, (s, p) => s with { Loop = p });
        Add(WrappedSlideKind.SharedWork, t?.SharedWork is { } sw ? new WrappedSharedWorkPayload(sw.NightLoopPercent, sw.DayYouPercent, sw.HourlyLoopShare) : null, (s, p) => s with { SharedWork = p });

        Add(WrappedSlideKind.BestDay, g.BestDay is { } bd
            ? new WrappedBestDayPayload(bd.Date, bd.Day, bd.TirPercent, bd.Trace, Point(bd.Low), Point(bd.High)) : null, (s, p) => s with { BestDay = p });
        Add(WrappedSlideKind.LongestRun, g.LongestRun is { } lr
            ? new WrappedLongestRunPayload(lr.Hours, lr.Start, lr.End, lr.FirstDay, lr.Trace, lr.RunFrom, lr.RunTo) : null, (s, p) => s with { LongestRun = p });
        Add(WrappedSlideKind.FullDays, g.FullDays is { } fd ? new WrappedCountPayload(fd.Count) : null, (s, p) => s with { FullDays = p });
        Add(WrappedSlideKind.BestMonth, g.BestMonth is { } bm ? new WrappedBestMonthPayload(bm.Month, bm.TirPercent, bm.MonthTir) : null, (s, p) => s with { BestMonth = p });

        Add(WrappedSlideKind.GoldenHour, g.GoldenHour is { } gh ? new WrappedGoldenHourPayload(gh.Hour, gh.TirPercent) : null, (s, p) => s with { GoldenHour = p });
        Add(WrappedSlideKind.Weekday, g.Weekday is { } wd ? new WrappedWeekdayPayload(wd.Weekday, wd.TirPercent, wd.WeekdayTir) : null, (s, p) => s with { Weekday = p });
        Add(WrappedSlideKind.TypicalDay, g.TypicalDay is { } td ? new WrappedTypicalDayPayload(td.Date, td.Day, td.Trace) : null, (s, p) => s with { TypicalDay = p });
        Add(WrappedSlideKind.Archetype, parts.Archetype, (s, p) => s with { Archetype = p });

        Add(WrappedSlideKind.SteadyMeals, t?.SteadyMeals is { } sm ? new WrappedSteadyMealsPayload(sm.Count, sm.Percent, sm.Curves) : null, (s, p) => s with { SteadyMeals = p });
        Add(WrappedSlideKind.PreBolus, t?.PreBolus is { } pb ? new WrappedPreBolusPayload(pb.Count, pb.Percent, pb.TypicalMinutes, pb.LeadMinutes) : null, (s, p) => s with { PreBolus = p });
        Add(WrappedSlideKind.Walks, t?.Walks is { } w ? new WrappedWalksPayload(w.Count, w.Percent, w.SmallerRiseMgdl, w.WithWalk, w.Without) : null, (s, p) => s with { Walks = p });

        var (favourites, repeats, inRange) = (g.FavouriteHistogram, g.RepeatedDigitsHistogram, g.InRangeHistogram);
        Add(WrappedSlideKind.Favourite, g.Favourite is { } fav
            ? new WrappedFavouritePayload(fav.Value, fav.Times, favourites.From, favourites.Step, favourites.Counts)
            : null, (s, p) => s with { Favourite = p });
        Add(WrappedSlideKind.NeverSeen, g.NeverSeen is { } ns
            ? new WrappedNeverSeenPayload(ns.Value, ns.Seen, ns.Of, inRange.From, inRange.Step, inRange.Counts)
            : null, (s, p) => s with { NeverSeen = p });
        Add(WrappedSlideKind.RepeatedDigits, g.RepeatedDigits is { } rd
            ? new WrappedRepeatedDigitsPayload(rd.Values, rd.Counts, rd.Labels, rd.Times, repeats.From, repeats.Step, repeats.Counts)
            : null, (s, p) => s with { RepeatedDigits = p });
        Add(WrappedSlideKind.DateMatch, parts.Unit == WrappedUnit.Mmol && g.DateMatch is { } dm
            ? new WrappedDateMatchPayload(dm.Count, dm.Days, new WrappedDayValue(dm.Example.Day, dm.Example.Value)) : null, (s, p) => s with { DateMatch = p });
        Add(WrappedSlideKind.ClockMatch, g.ClockMatch is { } cm
            ? new WrappedClockMatchPayload(cm.Count, [.. cm.Matches.Select(Clock)], Clock(cm.Example)) : null, (s, p) => s with { ClockMatch = p });
        Add(WrappedSlideKind.NoonMidnight, g.NoonMidnight is { } nm
            ? new WrappedNoonMidnightPayload(nm.Count, [.. nm.Pairs.Select(x => new WrappedNoonMidnightPair(x.Day, x.MidnightMgdl, x.NoonMgdl))], nm.MatchedDays) : null,
            (s, p) => s with { NoonMidnight = p });
        Add(WrappedSlideKind.FiveInARow, g.FiveInARow is { } fr
            ? new WrappedFiveInARowPayload(fr.Count, [.. fr.Runs.Select(Run)], Run(fr.Example)) : null, (s, p) => s with { FiveInARow = p });
        Add(WrappedSlideKind.Milestone, g.Milestone is { } ms ? new WrappedMilestonePayload(ms.Nth, ms.At, ms.Mgdl, ms.OutsideSensorRange) : null, (s, p) => s with { Milestone = p });
        Add(WrappedSlideKind.FlattestHour, g.FlattestHour is { } fh
            ? new WrappedFlattestHourPayload(fh.Date, fh.Day, fh.StartMinute, fh.MovedMgdl, fh.Trace) : null, (s, p) => s with { FlattestHour = p });
        Add(WrappedSlideKind.CarbNumber, t?.CarbNumber is { } cn ? new WrappedCarbNumberPayload(cn.Grams, cn.Times, cn.Amounts, cn.Total) : null, (s, p) => s with { CarbNumber = p });
        Add(WrappedSlideKind.SignatureBolus, t?.SignatureBolus is { } sb ? new WrappedSignatureBolusPayload(sb.Units, sb.Times, sb.Sizes, sb.Total) : null, (s, p) => s with { SignatureBolus = p });
        Add(WrappedSlideKind.Teacup, t?.Teacup is { } tc ? new WrappedTeacupPayload(tc.Units, tc.Millilitres) : null, (s, p) => s with { Teacup = p });
        Add(WrappedSlideKind.Tower, parts.Tower, (s, p) => s with { Tower = p });
        Add(WrappedSlideKind.Steps, parts.Steps, (s, p) => s with { Steps = p });
        Add(WrappedSlideKind.TimeZones, parts.TimeZones, (s, p) => s with { TimeZones = p });
        Add(WrappedSlideKind.Heartbeats, parts.Heartbeats, (s, p) => s with { Heartbeats = p });

        Add(WrappedSlideKind.Compression, parts.Compression, (s, p) => s with { Compression = p });
        Add(WrappedSlideKind.BestNight, g.BestNight is { } bn ? new WrappedBestNightPayload(bn.Date, bn.Day, bn.TirPercent, bn.Trace) : null, (s, p) => s with { BestNight = p });
        Add(WrappedSlideKind.SleptSteady, g.SleptSteady is { } ss
            ? new WrappedSleptSteadyPayload(ss.Hour, ss.AsleepFromMinute, ss.AsleepToMinute) : null, (s, p) => s with { SleptSteady = p });
        Add(WrappedSlideKind.BusyNight, t?.BusyNight is { } bz
            ? new WrappedBusyNightPayload(bz.Date, bz.Trace, [.. bz.Changes.Select(c => new WrappedNightChange(c.Minute, c.Up))], bz.WakeMgdl) : null,
            (s, p) => s with { BusyNight = p });

        foreach (var growth in g.Growth)
        {
            var figure = Figure(growth.Figure);
            list.Add(WrappedCandidate.Of(
                Slide(WrappedSlideKind.Growth) with
                {
                    Growth = new WrappedGrowthPayload(
                        figure, growth.From, growth.To, growth.Better == GrowthDirection.Up ? WrappedDirection.Up : WrappedDirection.Down),
                },
                figure == WrappedGrowthFigure.TimeInRange ? WrappedCatalogue.TimeInRangeGrowthPriority : null,
                figure.ToString()));
        }

        Add(WrappedSlideKind.ComingBack, g.ComingBack is { } cb ? new WrappedComingBackPayload(cb.Lows, cb.MedianMinutes, cb.Recoveries) : null, (s, p) => s with { ComingBack = p });
        Add(WrappedSlideKind.Crew, parts.Crew, (s, p) => s with { Crew = p });
        Add(WrappedSlideKind.Lineup, parts.Lineup, (s, p) => s with { Lineup = p });
        return list;
    }

    private static WrappedSlide Slide(WrappedSlideKind kind)
    {
        var spec = WrappedCatalogue.Of(kind);
        return new WrappedSlide { Kind = kind, Chapter = spec.Chapter, Seconds = spec.Seconds };
    }

    private static WrappedSlide With(WrappedSlide slide, WrappedCoverPayload? cover = null, WrappedCodaPayload? coda = null) =>
        slide with { Cover = cover ?? slide.Cover, Coda = coda ?? slide.Coda };

    private static WrappedGlucosePoint Point(GlucosePoint p) => new(p.Mgdl, p.Minute, p.OutsideSensorRange);

    private static WrappedClockReading Clock(ClockMatchReading r) => new(r.Day, r.Minute, r.Value);

    private static WrappedSameValueRun Run(SameValueRun r) => new(r.Day, r.Minute, r.Value, r.Length);

    public static WrappedGrowthFigure Figure(GrowthFigure figure) => figure switch
    {
        GrowthFigure.TimeInRange => WrappedGrowthFigure.TimeInRange,
        GrowthFigure.TimeAbove => WrappedGrowthFigure.TimeAbove,
        GrowthFigure.TimeVeryHigh => WrappedGrowthFigure.TimeVeryHigh,
        GrowthFigure.TimeBelow => WrappedGrowthFigure.TimeBelow,
        GrowthFigure.Gmi => WrappedGrowthFigure.Gmi,
        GrowthFigure.Cv => WrappedGrowthFigure.Cv,
        _ => throw new ArgumentOutOfRangeException(nameof(figure), figure, null),
    };
}
