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
        var card = WrappedPublicSnapshot.Card(Story(Cover, Readings, Crew, Coda), WrappedSlideKind.Crew)!;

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

        WrappedPublicSnapshot.Card(story, WrappedSlideKind.TimeZones).Should().BeNull();
        WrappedPublicSnapshot.Card(story, WrappedSlideKind.BestDay).Should().BeNull();
    }
}
