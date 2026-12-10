using System.Collections;
using System.Reflection;
using Nocturne.API.Services.Wrapped;
using Nocturne.Core.Models.Wrapped;

namespace Nocturne.API.Tests.Services.Wrapped;

[Trait("Category", "Unit")]
public class WrappedPublicSnapshotTests
{
    private static WrappedStory Story(params WrappedSlide[] slides) => WrappedTestStories.Story(slides);

    private static readonly WrappedSlide Cover = WrappedTestStories.Cover;
    private static readonly WrappedSlide Readings = WrappedTestStories.Readings;
    private static readonly WrappedSlide TimeZones = WrappedTestStories.TimeZones;
    private static readonly WrappedSlide Crew = WrappedTestStories.Crew;
    private static readonly WrappedSlide Coda = WrappedTestStories.Coda;

    [Fact]
    public void EverySlideKindHasARule()
    {
        Enum.GetValues<WrappedSlideKind>().Except(WrappedPublicSnapshot.Rules.Keys).Should().BeEmpty(
            "a slide kind with no rule is dropped from every public link; give it a rule deliberately");
    }

    [Fact]
    public void TheTimeZonesSlideIsNeverPublic() =>
        WrappedPublicSnapshot.RuleOf(WrappedSlideKind.TimeZones).Should().Be(PublicSlideRule.Drop);

    [Fact]
    public void TheStripDropsTheZoneTheTimeZonesSlideAndEveryName()
    {
        var stripped = WrappedPublicSnapshot.Strip(Story(Cover, Readings, TimeZones, Crew, Coda));

        stripped.TimeZone.Should().BeNull();
        stripped.Reason.Should().BeNull();
        stripped.Slides.Select(s => s.Kind).Should().Equal(
            WrappedSlideKind.Cover, WrappedSlideKind.Readings, WrappedSlideKind.Crew, WrappedSlideKind.Coda);

        var crew = stripped.Slides.Single(s => s.Kind == WrappedSlideKind.Crew).Crew!;
        crew.People.Should().BeEmpty();
        crew.Hero.Should().BeNull();
        crew.Total.Should().Be(3);
        crew.Alerts.Should().Be(41);
    }

    [Fact]
    public void AChapterLeftWithNoSlideLeavesTheCoverAndADroppedSlideLeavesTheCodaHeadlines()
    {
        var stripped = WrappedPublicSnapshot.Strip(Story(Cover, Readings, TimeZones, Crew, Coda));

        stripped.Slides[0].Cover!.Chapters.Should().Equal(WrappedChapter.Numbers, WrappedChapter.Crew);
        stripped.Slides[^1].Coda!.Headlines.Should().Equal(WrappedSlideKind.Crew);
    }

    [Fact]
    public void TheRuntimeIsCountedAgainOverWhatIsLeft()
    {
        var stripped = WrappedPublicSnapshot.Strip(Story(Cover, Readings, TimeZones, Crew, Coda));

        // Cover 10, readings 7, crew 8, a card each for Numbers and Crew; the coda is untimed.
        stripped.RuntimeSeconds.Should().BeApproximately(10 + 7 + 8 + 2 * WrappedCatalogue.ChapterCardSeconds, 1e-9);
    }

    [Fact]
    public void TheRuntimeOfAStoryWithNothingDroppedIsTheComposersRuntime()
    {
        var candidates = new[] { Cover, Readings, Crew, Coda }.Select(s => WrappedCandidate.Of(s));
        var composition = WrappedComposer.Compose(candidates, seed: 1);

        var stripped = WrappedPublicSnapshot.Strip(Story([.. composition.Picked.Select(c => c.Slide)]));

        stripped.RuntimeSeconds.Should().BeApproximately(composition.Seconds, 1e-9);
    }

    [Fact]
    public void TheDailyDataStays()
    {
        var story = Story(Cover, Readings, Coda);

        var stripped = WrappedPublicSnapshot.Strip(story);

        stripped.Dots.Should().Equal(story.Dots);
        stripped.Days.Should().Equal(story.Days);
    }

    [Fact]
    public void ACardCarriesItsStrippedSlideAndNoDots()
    {
        var card = WrappedPublicSnapshot.CardOf(
            WrappedPublicSnapshot.Strip(Story(Cover, Readings, Crew, Coda)), WrappedSlideKind.Crew)!;

        card.Slide.Crew!.People.Should().BeEmpty();
        card.Slide.Crew.Hero.Should().BeNull();
        card.Year.Should().Be(2026);
        card.Unit.Should().Be(WrappedUnit.Mmol);
        card.DayCount.Should().Be(337);
    }

    [Fact]
    public void ThereIsNoCardOfADroppedKindOrOfASlideTheStoryLacks()
    {
        var story = Story(Cover, Readings, TimeZones, Coda);

        WrappedPublicSnapshot.CardOf(WrappedPublicSnapshot.Strip(story), WrappedSlideKind.TimeZones).Should().BeNull();
        WrappedPublicSnapshot.CardOf(story, WrappedSlideKind.TimeZones).Should().BeNull();
        WrappedPublicSnapshot.CardOf(WrappedPublicSnapshot.Strip(story), WrappedSlideKind.BestDay).Should().BeNull();
    }

    [Theory]
    [InlineData(3_000, WrappedRoute.LisbonToBerlin)]
    [InlineData(1_300, WrappedRoute.CaminoFrances)]
    [InlineData(10, WrappedRoute.Marathon)]
    public void TheStepsSlideTakesARouteOfNoRegion(int km, WrappedRoute expected)
    {
        var steps = new WrappedSlide
        {
            Kind = WrappedSlideKind.Steps,
            Chapter = WrappedChapter.Odd,
            Steps = new WrappedStepsPayload(km * 1_300L, km, WrappedRoute.SydneyToMelbourne, 878, []),
        };

        var stripped = WrappedPublicSnapshot.Strip(Story(Cover, steps, Coda)).Slides.Single(s => s.Kind == WrappedSlideKind.Steps).Steps!;

        stripped.Route.Should().Be(expected);
        stripped.RouteKm.Should().Be(WrappedOtherFacts.RouteKm[expected]);
        stripped.Km.Should().Be(km);
        WrappedOtherFacts.RoutesFor("ZZ").Should().Contain(stripped.Route, "a route of no region is one any region gets");
    }

    /// <summary>The strings a kept slide may carry, as a path from the slide: what is named is a product, not a person or place.</summary>
    private static readonly HashSet<string> AllowedStrings = ["Lineup.Devices[].Name"];

    [Fact]
    public void NoKeptSlideOrDailyDataCarriesAStringButTheOnesAllowed()
    {
        var found = new List<string>();
        var slideProperties = typeof(WrappedSlide).GetProperties().ToDictionary(p => p.Name);
        foreach (var kind in WrappedPublicSnapshot.Rules.Where(r => r.Value == PublicSlideRule.Keep).Select(r => r.Key))
        {
            slideProperties.Should().ContainKey(kind.ToString(), "a slide's payload is the property named after its kind");
            StringsIn(slideProperties[kind.ToString()].PropertyType, kind.ToString(), found, []);
        }
        StringsIn(typeof(WrappedDay), nameof(WrappedDay), found, []);
        StringsIn(typeof(WrappedDot), nameof(WrappedDot), found, []);

        found.Except(AllowedStrings).Should().BeEmpty(
            "a string in a slide served as composed can name a person or a place; strip the slide or allow the field deliberately");
    }

    [Fact]
    public void TheStringGuardSeesAStringInAPayload()
    {
        var found = new List<string>();

        StringsIn(typeof(WrappedTimeZonesPayload), "TimeZones", found, []);

        found.Should().Contain(["TimeZones.Home", "TimeZones.Zones[].Zone", "TimeZones.Trips[].Zone"]);
    }

    private static void StringsIn(Type type, string path, List<string> found, HashSet<Type> seen)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string))
        {
            found.Add(path);
            return;
        }
        if (type.IsPrimitive || type.IsEnum || type == typeof(decimal) || type == typeof(DateOnly) || type == typeof(TimeOnly)
            || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan) || type == typeof(Guid))
            return;
        if (type.IsArray)
        {
            StringsIn(type.GetElementType()!, path + "[]", found, seen);
            return;
        }
        if (typeof(IEnumerable).IsAssignableFrom(type))
        {
            foreach (var argument in type.GetGenericArguments())
                StringsIn(argument, path + "[]", found, seen);
            return;
        }
        if (!seen.Add(type))
            return;
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length == 0 && property.Name != "EqualityContract")
                StringsIn(property.PropertyType, $"{path}.{property.Name}", found, seen);
        }
        seen.Remove(type);
    }
}
