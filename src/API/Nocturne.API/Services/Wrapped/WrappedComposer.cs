using Nocturne.Core.Models.Wrapped;

namespace Nocturne.API.Services.Wrapped;

/// <summary>A slide the person qualifies for.</summary>
/// <param name="Spec">The catalogue row of the slide's kind.</param>
/// <param name="Priority">The spec's, unless the slide sets its own (the time-in-range growth slide).</param>
/// <param name="Key">Names the slide among its kind for the seeded tie-break: the kind, or the kind and its figure.</param>
/// <param name="Slide">The slide as it runs if picked.</param>
public sealed record WrappedCandidate(WrappedSlideSpec Spec, int Priority, string Key, WrappedSlide Slide)
{
    public static WrappedCandidate Of(WrappedSlide slide, int? priority = null, string? discriminator = null)
    {
        var spec = WrappedCatalogue.Of(slide.Kind);
        return new WrappedCandidate(
            spec,
            priority ?? spec.Priority,
            discriminator is null ? slide.Kind.ToString() : $"{slide.Kind}:{discriminator}",
            slide);
    }

    public bool IsCore => Priority == WrappedCatalogue.Core;
}

public enum WrappedDropReason
{
    Family,
    Runtime,
}

/// <param name="Picked">The story in order.</param>
/// <param name="Dropped">Candidates that did not make the story, and why.</param>
/// <param name="Seconds">The runtime the cap counts: cover, chapter cards and timed slides.</param>
public sealed record WrappedComposition(
    IReadOnlyList<WrappedCandidate> Picked,
    IReadOnlyList<(WrappedCandidate Candidate, WrappedDropReason Reason)> Dropped,
    double Seconds);

/// <summary>
/// Picks a person's story from the slides they qualify for, under the constants of <see cref="WrappedCatalogue"/>.
/// </summary>
/// <remarks>
/// Core slides always run. The rest fill in rounds: each round every chapter puts forward its next best slides
/// (<see cref="WrappedCatalogue.Weight"/>), skipping a family already at the cap, and the round's picks are taken
/// in rank order until the runtime cap. A tight runtime so trims depth evenly rather than dropping whole chapters.
/// A chapter's card counts towards the runtime when the chapter first opens. Rank is priority, then a hash of the
/// seed and the slide, so two people with the same data do not get the same picks and one person always gets the
/// same story. In the story, chapters keep their order and slides their catalogue order, except that two slides
/// that draw the same form are moved apart.
/// </remarks>
public static class WrappedComposer
{
    public static WrappedComposition Compose(IEnumerable<WrappedCandidate> candidates, int seed)
    {
        var eligible = candidates.OrderBy(c => WrappedCatalogue.IndexOf(c.Slide.Kind)).ToList();
        var ranks = eligible.ToDictionary<WrappedCandidate, WrappedCandidate, uint>(c => c, c => WrappedSeed.Rank(seed, c.Key), ReferenceEqualityComparer.Instance);
        int Rank(WrappedCandidate a, WrappedCandidate b)
        {
            var byPriority = a.Priority.CompareTo(b.Priority);
            if (byPriority != 0)
                return byPriority;
            var byHash = ranks[a].CompareTo(ranks[b]);
            return byHash != 0 ? byHash : string.CompareOrdinal(a.Key, b.Key);
        }

        var picked = new HashSet<WrappedCandidate>(ReferenceEqualityComparer.Instance);
        var dropped = new List<(WrappedCandidate, WrappedDropReason)>();
        var families = new Dictionary<string, int>(StringComparer.Ordinal);
        var opened = new HashSet<WrappedChapter>();
        var seconds = 0.0;

        int FamilyCount(WrappedCandidate c) => families.GetValueOrDefault(c.Spec.Family);

        void Take(WrappedCandidate c)
        {
            if (!c.IsCore && FamilyCount(c) >= WrappedCatalogue.FamilyCap)
            {
                dropped.Add((c, WrappedDropReason.Family));
                return;
            }
            var card = WrappedCatalogue.HasCard(c.Spec.Chapter) && !opened.Contains(c.Spec.Chapter)
                ? WrappedCatalogue.ChapterCardSeconds
                : 0;
            var cost = c.Spec.Untimed ? 0 : c.Spec.Seconds + card;
            if (!c.IsCore && seconds + cost > WrappedCatalogue.RuntimeCapSeconds)
            {
                dropped.Add((c, WrappedDropReason.Runtime));
                return;
            }
            picked.Add(c);
            families[c.Spec.Family] = FamilyCount(c) + 1;
            opened.Add(c.Spec.Chapter);
            seconds += cost;
        }

        foreach (var core in eligible.Where(c => c.IsCore))
            Take(core);

        var queues = WrappedCatalogue.Chapters
            .Select(chapter => new Queue<WrappedCandidate>(
                eligible.Where(c => c.Spec.Chapter == chapter && !c.IsCore).Order(Comparer<WrappedCandidate>.Create(Rank))))
            .ToList();
        while (queues.Any(q => q.Count > 0))
        {
            var round = new List<WrappedCandidate>();
            for (var i = 0; i < queues.Count; i++)
            {
                var room = WrappedCatalogue.Weight(WrappedCatalogue.Chapters[i]);
                while (room > 0 && queues[i].TryDequeue(out var c))
                {
                    if (FamilyCount(c) >= WrappedCatalogue.FamilyCap)
                    {
                        dropped.Add((c, WrappedDropReason.Family));
                        continue;
                    }
                    round.Add(c);
                    room--;
                }
            }
            round.Sort(Rank);
            foreach (var c in round)
                Take(c);
        }

        var story = new List<WrappedCandidate>();
        foreach (var chapter in WrappedCatalogue.Chapters)
            story.AddRange(Separated([.. eligible.Where(c => c.Spec.Chapter == chapter && picked.Contains(c))]));

        return new WrappedComposition(story, dropped, seconds);
    }

    /// <summary>
    /// <paramref name="run"/> with each slide that draws the same form as the one before it swapped with the next
    /// later slide that does not.
    /// </summary>
    private static List<WrappedCandidate> Separated(List<WrappedCandidate> run)
    {
        for (var i = 1; i < run.Count; i++)
        {
            var before = run[i - 1].Spec.Form;
            if (run[i].Spec.Form != before)
                continue;
            var j = run.FindIndex(i + 1, c => c.Spec.Form != before);
            if (j > 0)
                (run[i], run[j]) = (run[j], run[i]);
        }
        return run;
    }
}
