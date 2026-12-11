using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Reports.Goals;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Models.Goals;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Demo;

/// <summary>
/// The saved views the demo clinic's persona holds and the flag rules its team holds, each chosen to pick out one of the
/// archetypes in <see cref="Nocturne.Core.Models.Demo.DemoClinic.People"/>, and the writes that give the persona its views.
/// </summary>
internal static class DemoClinicSeeds
{
    private const string Statistics = GlucoseStatisticsParameters.Name;

    private static readonly PeopleFilter LowInTheLastDay = new(
        PeopleFilterKind.Fact, Statistics, "timeBelow", 1, FlagRuleComparison.Above, 1, null, null, null, null);

    private static readonly PeopleFilter Flagged = new(
        PeopleFilterKind.Flagged, null, null, null, null, null, null, null, null, null);

    public static readonly IReadOnlyList<PeopleViewDraft> Views =
    [
        new("Needs a call", new PeopleQuery(null, [Flagged], new PeopleSort(PeopleSortColumn.Glucose, PeopleSortDirection.Ascending)),
            PeopleLens.Now, null),
        new("Low in the last day", new PeopleQuery(null, [LowInTheLastDay], new PeopleSort(PeopleSortColumn.Name, PeopleSortDirection.Ascending)),
            PeopleLens.Now, null),
        new("Two-week review", new PeopleQuery(null, null, new PeopleSort(PeopleSortColumn.TimeInRange, PeopleSortDirection.Ascending)),
            PeopleLens.Review, 14),
    ];

    /// <summary>
    /// The rate a glucose must rise faster than to flag, in mg/dL per minute: the 3 at which CGM clients show a double up
    /// arrow (<c>ReadingTrend.BucketOf</c> gives <c>RisingFast</c> from it). A single up arrow, 2, is a rate ordinary meals
    /// reach, so it would flag most of a clinic.
    /// </summary>
    public const double RisingRateMgdlPerMinute = 3;

    /// <summary>
    /// The clinic team's rules: the suggested rules (<see cref="FlagRuleCatalogue.PresetRules"/>) a clinic reviewing two
    /// weeks of the consensus targets would start from. Time very low and below range warn; time very high and sensor
    /// wear only inform. A glucose rising faster than <see cref="RisingRateMgdlPerMinute"/> warns, which only Rory's
    /// meals do (<c>DemoArchetypeTests</c> pins it). No rule gives a hazard, which is kept for what a person needs now.
    /// </summary>
    public static readonly IReadOnlyList<FlagRuleDraft> TeamRules =
    [
        Preset("timeVeryLow", NotificationUrgency.Warn),
        Preset("timeBelow", NotificationUrgency.Warn),
        Preset("timeInRangePercent", NotificationUrgency.Warn),
        Preset("timeVeryHigh", NotificationUrgency.Info),
        Preset(GlucoseStatisticsDataset.CoverageField, NotificationUrgency.Info),
        new(CurrentStatusParameters.Name, CurrentStatusDataset.GlucoseRate, null, FlagRuleComparison.Above, RisingRateMgdlPerMinute, NotificationUrgency.Warn),
    ];

    /// <summary>
    /// Gives <paramref name="subjectId"/> each seeded view whose name they do not hold, leaving the views they hold as
    /// they are, and deletes every personal flag rule they hold: the persona cannot write one, so any it holds is a seed
    /// of an earlier release.
    /// </summary>
    public static async Task SeedAsync(
        IPeopleViewRepository views, IFlagRuleRepository rules, Guid subjectId, CancellationToken ct)
    {
        var heldViews = await views.GetOfSubjectAsync(subjectId, ct);
        foreach (var view in Views.Where(v => !heldViews.Any(h => string.Equals(h.Name, v.Name, StringComparison.OrdinalIgnoreCase))))
            await views.CreateAsync(subjectId, view, ct);

        foreach (var rule in await rules.GetOfSubjectAsync(subjectId, ct))
            await rules.DeleteAsync(subjectId, rule.Id, ct);
    }

    /// <summary>
    /// Deletes every view <paramref name="subjectId"/> holds, then seeds them (<see cref="SeedAsync"/>), so an edited
    /// seed goes back to how it was seeded.
    /// </summary>
    public static async Task ReplaceAsync(
        IPeopleViewRepository views, IFlagRuleRepository rules, Guid subjectId, CancellationToken ct)
    {
        foreach (var view in await views.GetOfSubjectAsync(subjectId, ct))
            await views.DeleteAsync(subjectId, view.Id, ct);

        await SeedAsync(views, rules, subjectId, ct);
    }

    /// <summary>
    /// How far at the least the first event of a goal the seed wrote lies before the goal's <see cref="Goal.CreatedAt"/>:
    /// every row is dated two days back or more (<see cref="DemoGoal.SetDaysAgo"/>), and a goal a visitor proposes is
    /// dated when it is made, so a visitor's proposal with the terms of a row is never taken for that row.
    /// </summary>
    internal static readonly TimeSpan Backdated = TimeSpan.FromDays(1);

    /// <summary>
    /// The goals of each person of the clinic, keyed by <see cref="Nocturne.Core.Models.Demo.DemoClinicPerson.Key"/>, in
    /// the order they are written, so the goal pages show every state a goal can be in. Each value is chosen from what the
    /// person's archetype gives over the goal's days (<c>DemoArchetypeTests</c> pins each one). A person with no row has no
    /// goal. The daily judging (<see cref="GoalJudgingJob"/>) records each active goal's reached event, so
    /// the seed records only the one a next step replaces: Liam's first step.
    /// </summary>
    /// <remarks>
    /// Katie's 1-day mean glucose goal is never met, at any time of day the seed falls. She keeps in range
    /// (<see cref="Nocturne.Services.Demo.Services.DemoBehaviour.InRange"/>), so every step pulls a reading under her floor
    /// back up (<see cref="Nocturne.Services.Demo.Services.DemoArchetype.Settle"/>), and the mean of a day with enough readings to judge stays above 80 mg/dL.
    /// Her sensor goes quiet <see cref="Nocturne.Services.Demo.Services.DemoArchetype.SignalLostLag"/> before the seed, so
    /// the day holds less than <see cref="DataSufficiencyAssessment.MinimumCompleteness"/> percent of its readings from a
    /// fixed time after the seed, and the goal is judged on too little data from then until her last reading leaves the
    /// day, then has no data. Over a daily reset it is not met, then on too little data, then without data.
    /// </remarks>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<DemoGoal>> Goals = new Dictionary<string, IReadOnlyList<DemoGoal>>
    {
        ["sam"] =
        [
            Consensus(GoalCatalogue.ConsensusId, "timeInRangePercent", setDaysAgo: 21) with { ProposedByClinic = true, AgreedDaysAgo = 20 },
            Consensus(GoalCatalogue.ConsensusId, "cv", setDaysAgo: 21) with { ProposedByClinic = true, AgreedDaysAgo = 20 },
        ],
        ["tom"] = [Consensus(GoalCatalogue.OlderAdultsId, "timeInRangePercent", setDaysAgo: 7) with { DueInDays = 21 }],
        ["lena"] = [Consensus(GoalCatalogue.OlderAdultsId, "timeBelow", setDaysAgo: 35) with { DueInDays = -7 }],
        ["liam"] =
        [
            new("timeInRangePercent", GoalCatalogue.PresetDays, GoalComparison.AtLeast, 55, SetDaysAgo: 28) { ReachedDaysAgo = 14 },
            Consensus(GoalCatalogue.ConsensusId, "timeInRangePercent", setDaysAgo: 10) with { NextStep = true },
        ],
        ["rory"] = [Consensus(GoalCatalogue.ConsensusId, "timeAbove", setDaysAgo: 2) with { ProposedByClinic = true }],
        ["paula"] = [Consensus(GoalCatalogue.ConsensusId, "timeBelow", setDaysAgo: 12)],
        ["katie"] = [new("mean", 1, GoalComparison.AtMost, 80, SetDaysAgo: 5)],
        ["john"] = [Consensus(GoalCatalogue.ConsensusId, "timeInRangePercent", setDaysAgo: 15)],
    };

    /// <summary>
    /// Writes what the site of the person <paramref name="personKey"/> lacks of their goals (<see cref="Goals"/>) through
    /// <paramref name="goals"/>, dated back from <paramref name="now"/>: each set by <paramref name="ownerId"/>, or
    /// proposed by <paramref name="personaId"/> and accepted by the owner when the row says so. A row already written
    /// (<see cref="SeededOf"/>) is only taken on as far as the row goes: accepted, or its reached event recorded. Goals
    /// that are no row of the seed are left as they are. So a second call writes nothing, and a call after a seed that
    /// stopped part-way writes the rest. A row the repository refuses, as when a goal of an earlier seed holds its fact,
    /// cannot be seeded on this site: it is logged and left, with any next step of it, and the other rows are written.
    /// </summary>
    /// <returns>Whether it wrote anything.</returns>
    /// <exception cref="InvalidOperationException">The repository refused the reached event of a row.</exception>
    public static async Task<bool> SeedGoalsAsync(
        IGoalRepository goals, string personKey, Guid ownerId, Guid personaId, DateTime now, ILogger logger, CancellationToken ct)
    {
        if (!Goals.TryGetValue(personKey, out var seeds))
            return false;

        var seeded = SeededOf(seeds, await goals.GetAllAsync(ct), ownerId, personaId);
        var wrote = false;
        Guid? previous = null;
        for (var i = 0; i < seeds.Count; i++)
        {
            var seed = seeds[i];
            var goal = seeded[i];
            if (goal is null)
            {
                if (seed.NextStep && previous is null)
                    continue;

                var draft = new GoalDraft(
                    Statistics, seed.Field, seed.Days, seed.Comparison, seed.Value,
                    seed.DueInDays is { } due ? DateOnly.FromDateTime(now).AddDays(due) : null,
                    seed.NextStep ? previous : null);
                goal = Written(
                    await goals.CreateAsync(
                        draft, AuthorOf(seed, ownerId, personaId), !seed.ProposedByClinic, now.AddDays(-seed.SetDaysAgo), ct),
                    seed, personKey, logger);
                if (goal is null)
                {
                    previous = null;
                    continue;
                }

                wrote = true;
            }

            if (seed.AgreedDaysAgo is { } agreed && goal.State == GoalState.Proposed)
            {
                goal = Written(await goals.AcceptAsync(goal.Id, ownerId, now.AddDays(-agreed), ct), seed, personKey, logger);
                if (goal is null)
                {
                    previous = null;
                    continue;
                }

                wrote = true;
            }

            // The judging job records a reached event on any active goal it finds met, so one it records first refuses
            // this one; refused, the goal would be reached on the job's date, not the seed's.
            if (seed.ReachedDaysAgo is { } reached && goal.ReachedAt is null)
            {
                if (!await goals.RecordReachedAsync(goal.Id, now.AddDays(-reached), ct))
                    throw new InvalidOperationException("The reached event of a seeded demo goal was refused.");
                wrote = true;
            }

            previous = goal.Id;
        }

        return wrote;
    }

    /// <summary>
    /// Puts the goals of the person <paramref name="personKey"/>'s site back to the seed: removes every proposal that is
    /// no row of it (<see cref="SeededOf"/>, <see cref="IGoalRepository.RemoveProposalsAsync"/>), then writes what it
    /// lacks (<see cref="SeedGoalsAsync"/>). The persona a visitor acts as can only propose, so what a visitor leaves is
    /// proposals, and the rows of the seed keep their record.
    /// </summary>
    /// <returns>Whether it removed or wrote anything.</returns>
    public static async Task<bool> ResetGoalsAsync(
        IGoalRepository goals, string personKey, Guid ownerId, Guid personaId, DateTime now, ILogger logger, CancellationToken ct)
    {
        var all = await goals.GetAllAsync(ct);
        var seeded = SeededOf(Goals.GetValueOrDefault(personKey) ?? [], all, ownerId, personaId)
            .OfType<Goal>().Select(g => g.Id).ToHashSet();
        var removed = await goals.RemoveProposalsAsync([.. all.Where(g => !seeded.Contains(g.Id)).Select(g => g.Id)], now, ct);
        return await SeedGoalsAsync(goals, personKey, ownerId, personaId, now, logger, ct) || removed > 0;
    }

    /// <summary>
    /// The goal of <paramref name="all"/> (oldest first) each row of <paramref name="seeds"/> was written as, in the rows'
    /// order; null for a row that is not written. A row is the oldest goal no earlier row took with its fact, comparison,
    /// value and days, set or proposed by its author, and following the goal of the row before it when it is a next
    /// step, or no goal when it is not, and that the seed wrote (<see cref="Backdated"/>). A goal whose author is gone
    /// also counts: a world reset retires the owner and the persona before it wipes the site, so one that stops between
    /// the two leaves goals that name no one.
    /// </summary>
    internal static IReadOnlyList<Goal?> SeededOf(
        IReadOnlyList<DemoGoal> seeds, IReadOnlyList<Goal> all, Guid ownerId, Guid personaId)
    {
        var taken = new HashSet<Guid>();
        var seeded = new Goal?[seeds.Count];
        Guid? previous = null;
        for (var i = 0; i < seeds.Count; i++)
        {
            var seed = seeds[i];
            var author = AuthorOf(seed, ownerId, personaId);
            var follows = seed.NextStep ? previous : null;
            seeded[i] = seed.NextStep && previous is null
                ? null
                : all.FirstOrDefault(g => !taken.Contains(g.Id)
                    && g.Dataset == Statistics && g.Field == seed.Field && g.Days == seed.Days
                    && g.Comparison == seed.Comparison && g.Value.Equals(seed.Value)
                    && (g.ProposedBy == author || g.ProposedBy is null) && g.PreviousGoalId == follows
                    && g.Events.Count > 0 && g.Events[0].At <= g.CreatedAt - Backdated);
            if (seeded[i] is { } goal)
                taken.Add(goal.Id);
            previous = seeded[i]?.Id;
        }

        return seeded;
    }

    private static Guid AuthorOf(DemoGoal seed, Guid ownerId, Guid personaId) => seed.ProposedByClinic ? personaId : ownerId;

    /// <summary>The goal <paramref name="write"/> wrote; null, and logged, when the repository refused it.</summary>
    private static Goal? Written(GoalWrite write, DemoGoal seed, string personKey, ILogger logger)
    {
        if (write is { Change: GoalChange.Changed, Goal: { } goal })
            return goal;

        logger.LogWarning(
            "The {Field} goal of demo clinic person {Person} was refused ({Change}); leaving it unseeded on this site",
            seed.Field, personKey, write.Change);
        return null;
    }

    private static DemoGoal Consensus(string setId, string field, int setDaysAgo)
    {
        var preset = GoalCatalogue.PresetSets.Single(s => s.Id == setId).Goals.Single(g => g.Field == field);
        return new DemoGoal(preset.Field, preset.Days, preset.Comparison, preset.Value, setDaysAgo);
    }

    private static FlagRuleDraft Preset(string field, NotificationUrgency level)
    {
        var preset = FlagRuleCatalogue.PresetRules.Single(p => p.Dataset == Statistics && p.Field == field);
        return new FlagRuleDraft(preset.Dataset, preset.Field, preset.Days, preset.Comparison, preset.Value, level);
    }
}

/// <summary>One seeded goal of a demo clinic person (<see cref="DemoClinicSeeds.Goals"/>), on a glucose statistics fact.</summary>
/// <param name="Field">The glucose statistics fact the goal measures.</param>
/// <param name="Days">The days of readings the fact is measured over.</param>
/// <param name="Comparison">Whether the fact has to be at least or at most <paramref name="Value"/>.</param>
/// <param name="Value">The figure the fact is compared with.</param>
/// <param name="SetDaysAgo">The days before the seed the goal was set or proposed.</param>
internal sealed record DemoGoal(string Field, int Days, GoalComparison Comparison, double Value, int SetDaysAgo)
{
    /// <summary>The clinic persona proposed it; it waits for the owner unless <see cref="AgreedDaysAgo"/> is given.</summary>
    public bool ProposedByClinic { get; init; }

    /// <summary>The days before the seed the owner accepted the clinic's proposal.</summary>
    public int? AgreedDaysAgo { get; init; }

    /// <summary>The days from the seed's date to the goal's due date; negative for a date that has passed.</summary>
    public int? DueInDays { get; init; }

    /// <summary>The days before the seed the goal was first met, for a goal a next step replaces.</summary>
    public int? ReachedDaysAgo { get; init; }

    /// <summary>It is the next step of the goal seeded before it.</summary>
    public bool NextStep { get; init; }
}
