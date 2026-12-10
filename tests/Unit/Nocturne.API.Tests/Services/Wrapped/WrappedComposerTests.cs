using Nocturne.API.Services.Wrapped;
using Nocturne.Core.Models.Wrapped;

namespace Nocturne.API.Tests.Services.Wrapped;

public class WrappedComposerTests
{
    private static WrappedCandidate Candidate(WrappedSlideKind kind, int? priority = null, string? discriminator = null)
    {
        var spec = WrappedCatalogue.Of(kind);
        return WrappedCandidate.Of(
            new WrappedSlide { Kind = kind, Chapter = spec.Chapter, Seconds = spec.Seconds },
            priority,
            discriminator);
    }

    private static readonly WrappedSlideKind[] CoreKinds = [WrappedSlideKind.Cover, WrappedSlideKind.Readings, WrappedSlideKind.Coda];

    /// <summary>Every kind once, two growth figures, as a person with every source would qualify.</summary>
    private static List<WrappedCandidate> Everything() =>
    [
        .. WrappedCatalogue.Slides.Where(s => s.Kind != WrappedSlideKind.Growth).Select(s => Candidate(s.Kind)),
        Candidate(WrappedSlideKind.Growth, WrappedCatalogue.TimeInRangeGrowthPriority, "TimeInRange"),
        Candidate(WrappedSlideKind.Growth, null, "TimeAbove"),
    ];

    private static List<WrappedSlideKind> Kinds(WrappedComposition composition) =>
        [.. composition.Picked.Select(c => c.Slide.Kind)];

    [Fact]
    public void CoreSlidesAlwaysRun()
    {
        var composition = WrappedComposer.Compose(Everything(), seed: 7);

        Kinds(composition).Should().Contain(CoreKinds);
        composition.Picked[0].Slide.Kind.Should().Be(WrappedSlideKind.Cover);
        composition.Picked[^1].Slide.Kind.Should().Be(WrappedSlideKind.Coda);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(42)]
    [InlineData(-90210)]
    public void TheRuntimeStaysUnderTheCap(int seed)
    {
        var composition = WrappedComposer.Compose(Everything(), seed);

        composition.Seconds.Should().BeLessThanOrEqualTo(WrappedCatalogue.RuntimeCapSeconds);
        composition.Dropped.Should().Contain(d => d.Reason == WrappedDropReason.Runtime);
    }

    [Fact]
    public void TheRuntimeCountsCoverCardsAndSlidesButNotTheCoda()
    {
        var composition = WrappedComposer.Compose(CoreKinds.Select(k => Candidate(k)), seed: 1);

        var cover = WrappedCatalogue.Of(WrappedSlideKind.Cover).Seconds;
        var readings = WrappedCatalogue.Of(WrappedSlideKind.Readings).Seconds;
        composition.Seconds.Should().BeApproximately(cover + readings + WrappedCatalogue.ChapterCardSeconds, 1e-9);
        WrappedCatalogue.Of(WrappedSlideKind.Coda).Untimed.Should().BeTrue();
    }

    [Theory]
    [InlineData(3)]
    [InlineData(11)]
    public void NoFamilyRunsMoreThanTheCap(int seed)
    {
        var composition = WrappedComposer.Compose(Everything(), seed);

        composition.Picked.Where(c => !c.IsCore)
            .GroupBy(c => c.Spec.Family)
            .Should().OnlyContain(g => g.Count() <= WrappedCatalogue.FamilyCap);
    }

    [Fact]
    public void SixCoincidencesAndNumbersGiveTwoOfEach()
    {
        WrappedSlideKind[] odd =
        [
            WrappedSlideKind.Favourite, WrappedSlideKind.NeverSeen, WrappedSlideKind.RepeatedDigits,
            WrappedSlideKind.DateMatch, WrappedSlideKind.ClockMatch, WrappedSlideKind.NoonMidnight, WrappedSlideKind.FiveInARow,
        ];
        var composition = WrappedComposer.Compose([.. CoreKinds.Select(k => Candidate(k)), .. odd.Select(k => Candidate(k))], seed: 5);

        composition.Picked.Count(c => c.Spec.Family == "number").Should().Be(2);
        composition.Picked.Count(c => c.Spec.Family == "coincidence").Should().Be(2);
        composition.Dropped.Where(d => d.Reason == WrappedDropReason.Family).Should().HaveCount(3);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(99)]
    public void ATightRuntimeTrimsDepthBeforeItDropsAChapter(int seed)
    {
        var composition = WrappedComposer.Compose(Everything(), seed);

        var chapters = composition.Picked.Select(c => c.Spec.Chapter).Distinct();
        chapters.Should().BeEquivalentTo(WrappedCatalogue.Chapters);
        composition.Dropped.Should().Contain(d => d.Reason == WrappedDropReason.Runtime);
    }

    [Fact]
    public void EveryChapterGetsASlideBeforeAnyGetsASecond()
    {
        // Odd holds far more slides than the rest; round by round, every other chapter is served first.
        List<WrappedCandidate> candidates =
        [
            .. CoreKinds.Select(k => Candidate(k)),
            Candidate(WrappedSlideKind.BestDay),
            Candidate(WrappedSlideKind.LongestRun),
            Candidate(WrappedSlideKind.Archetype),
            Candidate(WrappedSlideKind.TypicalDay),
            Candidate(WrappedSlideKind.ComingBack),
            Candidate(WrappedSlideKind.Lineup),
            Candidate(WrappedSlideKind.Crew),
            Candidate(WrappedSlideKind.Compression),
            Candidate(WrappedSlideKind.BestNight),
            .. new[]
            {
                WrappedSlideKind.Favourite, WrappedSlideKind.DateMatch, WrappedSlideKind.Milestone, WrappedSlideKind.CarbNumber,
                WrappedSlideKind.Teacup, WrappedSlideKind.TimeZones, WrappedSlideKind.NeverSeen, WrappedSlideKind.ClockMatch,
                WrappedSlideKind.FlattestHour, WrappedSlideKind.SignatureBolus, WrappedSlideKind.Steps,
            }.Select(k => Candidate(k)),
        ];

        var picked = WrappedComposer.Compose(candidates, seed: 3).Picked;

        foreach (var chapter in new[] { WrappedChapter.Moments, WrappedChapter.Rhythm, WrappedChapter.Nights, WrappedChapter.Back, WrappedChapter.Crew })
            picked.Should().Contain(c => c.Spec.Chapter == chapter, $"{chapter} has a slide and must get one before Odd gets its fill");
    }

    [Fact]
    public void OddPutsForwardTwoSlidesARound()
    {
        // With room for the cover, readings and one round only, Odd contributes two and every other chapter one.
        var composition = WrappedComposer.Compose(Everything(), seed: 21);

        var counts = composition.Picked.Where(c => !c.IsCore).GroupBy(c => c.Spec.Chapter).ToDictionary(g => g.Key, g => g.Count());
        counts[WrappedChapter.Odd].Should().BeGreaterThanOrEqualTo(2);
        counts.Where(c => c.Key != WrappedChapter.Odd).Should().OnlyContain(c => c.Value <= counts[WrappedChapter.Odd]);
    }

    [Fact]
    public void OnePersonAlwaysGetsTheSameStory()
    {
        var first = Kinds(WrappedComposer.Compose(Everything(), seed: 1234));
        var second = Kinds(WrappedComposer.Compose(Everything(), seed: 1234));

        second.Should().Equal(first);
    }

    [Fact]
    public void DifferentSeedsPickDifferentStories()
    {
        var stories = Enumerable.Range(0, 40)
            .Select(seed => string.Join(',', Kinds(WrappedComposer.Compose(Everything(), seed))))
            .Distinct()
            .Count();

        stories.Should().BeGreaterThan(1);
    }

    [Fact]
    public void TheSeedHashIsStable()
    {
        var tenant = Guid.Parse("0190a7e1-0000-7000-8000-000000000001");
        var subject = Guid.Parse("0190a7e1-0000-7000-8000-000000000002");

        WrappedSeed.Of(tenant, subject, 2026).Should().Be(WrappedSeed.Of(tenant, subject, 2026));
        WrappedSeed.Of(tenant, subject, 2026).Should().NotBe(WrappedSeed.Of(tenant, subject, 2025));
        WrappedSeed.Hash("a").Should().Be(0xE40C292C);
    }

    [Fact]
    public void TwoSlidesThatDrawTheSameFormAreMovedApart()
    {
        // Catalogue order is best day (trace), longest run (trace), full days (skyline).
        List<WrappedCandidate> candidates =
        [
            .. CoreKinds.Select(k => Candidate(k)),
            Candidate(WrappedSlideKind.BestDay),
            Candidate(WrappedSlideKind.LongestRun),
            Candidate(WrappedSlideKind.FullDays),
        ];

        var moments = WrappedComposer.Compose(candidates, seed: 8).Picked
            .Where(c => c.Spec.Chapter == WrappedChapter.Moments)
            .Select(c => c.Slide.Kind);

        moments.Should().Equal(WrappedSlideKind.BestDay, WrappedSlideKind.FullDays, WrappedSlideKind.LongestRun);
    }

    [Fact]
    public void TheStoryRunsInChapterOrder()
    {
        var picked = WrappedComposer.Compose(Everything(), seed: 77).Picked;

        picked.Select(c => (int)c.Spec.Chapter).Should().BeInAscendingOrder();
    }

    [Fact]
    public void TheTimeInRangeGrowthOutranksTheOtherFigures()
    {
        var growth = Everything().Where(c => c.Slide.Kind == WrappedSlideKind.Growth).ToList();

        growth.Single(c => c.Key == "Growth:TimeInRange").Priority.Should().Be(1);
        growth.Single(c => c.Key == "Growth:TimeAbove").Priority.Should().Be(2);
    }
}
