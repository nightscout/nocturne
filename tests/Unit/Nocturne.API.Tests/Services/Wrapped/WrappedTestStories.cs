using Nocturne.API.Services.Wrapped;
using Nocturne.Core.Models.Wrapped;

namespace Nocturne.API.Tests.Services.Wrapped;

/// <summary>A composed story of 2026 to 3 December, with the slides the public strip changes.</summary>
internal static class WrappedTestStories
{
    public static WrappedSlide Slide(WrappedSlideKind kind) =>
        new() { Kind = kind, Chapter = WrappedCatalogue.Of(kind).Chapter, Seconds = WrappedCatalogue.Of(kind).Seconds };

    public static WrappedStory Story(params WrappedSlide[] slides) => new()
    {
        Year = 2026,
        Final = false,
        From = new DateOnly(2026, 1, 1),
        To = new DateOnly(2026, 12, 3),
        TimeZone = "Australia/Sydney",
        Unit = WrappedUnit.Mmol,
        Hour12 = false,
        RangeLowMgdl = 70,
        RangeHighMgdl = 180,
        Dots = [new WrappedDot(0, 600, 110)],
        Days = [new WrappedDay(0, new DateOnly(2026, 1, 1), 80, false, 0.9, 1000)],
        Slides = slides,
        RuntimeSeconds = 999,
    };

    public static readonly WrappedSlide Cover = Slide(WrappedSlideKind.Cover) with
    {
        Cover = new WrappedCoverPayload([WrappedChapter.Numbers, WrappedChapter.Odd, WrappedChapter.Crew]),
    };

    public static readonly WrappedSlide Readings = Slide(WrappedSlideKind.Readings) with { Readings = new WrappedCountPayload(90000) };

    public static readonly WrappedSlide TimeZones = Slide(WrappedSlideKind.TimeZones) with
    {
        TimeZones = new WrappedTimeZonesPayload(
            2, "Australia/Sydney", [new WrappedZone("Australia/Sydney", 600), new WrappedZone("Europe/London", 0)],
            [new WrappedTrip("Europe/London", 120, 134)]),
    };

    public static readonly WrappedSlide Crew = Slide(WrappedSlideKind.Crew) with
    {
        Crew = new WrappedCrewPayload([new WrappedPerson("Alex Smith")], 3, 41, new WrappedAlertHero("Alex Smith", 30, 95)),
    };

    public static readonly WrappedSlide Coda = Slide(WrappedSlideKind.Coda) with
    {
        Coda = new WrappedCodaPayload(WrappedArchetype.NightOwl, 71, 90000, [WrappedSlideKind.TimeZones, WrappedSlideKind.Crew]),
    };

    /// <summary>Every slide above, in story order.</summary>
    public static WrappedStory Full() => Story(Cover, Readings, TimeZones, Crew, Coda);
}
