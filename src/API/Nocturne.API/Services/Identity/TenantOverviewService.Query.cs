using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Identity;

/// <remarks>
/// A <see cref="PeopleQuery"/> is judged in two steps. <see cref="NarrowAsync"/> keeps the people whose search and
/// person facts hold before any figure is judged, so nothing of anyone else is read for the query. The fact filters are
/// then judged with the flag rules by one judging (<see cref="IViewerFlagRules"/>), and the flagged and goal filters on the
/// reasons and goals that gives (<see cref="KeptItemsAsync"/>).
/// </remarks>
public partial class TenantOverviewService
{
    /// <summary>The kept items of one read, in order, how many people wait on the rules or fact filters, and the teams whose rules it judged.</summary>
    /// <param name="Items">The kept items, in order.</param>
    /// <param name="Pending">As <see cref="TenantOverviewResponse.PeopleWithRulesPending"/>.</param>
    /// <param name="LeftOutPending">As <see cref="TenantOverviewResponse.PeopleLeftOutPending"/>.</param>
    /// <param name="RuleTeams">As <see cref="TenantOverviewResponse.RuleTeams"/>.</param>
    private sealed record KeptItems(
        List<TenantOverviewItem> Items, int Pending, int LeftOutPending, IReadOnlyList<TenantOverviewRuleTeam> RuleTeams);

    /// <summary>
    /// The items of the people of <paramref name="glucoseReadTenants"/> <paramref name="query"/> keeps, in its order
    /// (<see cref="PeopleOrder.Compare"/>). A person still being checked for a fact or goal filter is left out and counted.
    /// The read never waits on a figure (<see cref="IViewerFlagRuleRun"/>). The goals are judged when <paramref name="goals"/>
    /// asks for them or the query needs them (<see cref="PeopleQuery.NeedsGoals"/>).
    /// </summary>
    private async Task<KeptItems> KeptItemsAsync(
        Guid subjectId,
        IReadOnlyList<GlucoseReadTenant> glucoseReadTenants,
        OverviewRuleSet rules,
        PeopleQuery query,
        bool credentialLimitTo24Hours,
        bool goals,
        CancellationToken ct)
    {
        goals |= query.NeedsGoals;
        var people = await NarrowAsync(subjectId, glucoseReadTenants, query, credentialLimitTo24Hours, ct);
        var run = await BeginRulesAsync(subjectId, rules, query, people, credentialLimitTo24Hours, goals, ct);
        return await KeepAsync(people, run, query, credentialLimitTo24Hours, goals, ct);
    }

    /// <summary>
    /// The items of <paramref name="people"/>, judged by <paramref name="run"/>, that <paramref name="query"/> keeps, in
    /// its order, with each person's goals when <paramref name="goals"/> asks for them.
    /// </summary>
    private async Task<KeptItems> KeepAsync(
        IReadOnlyList<GlucoseReadTenant> people,
        IViewerFlagRuleRun? run,
        PeopleQuery query,
        bool credentialLimitTo24Hours,
        bool goals,
        CancellationToken ct)
    {
        var hasFactFilters = query.AllFilters.Any(f => f.Kind == PeopleFilterKind.Fact);
        List<BuiltItem> built;
        try
        {
            built = await BuildItemsAsync(people, run, hasFactFilters, credentialLimitTo24Hours, goals, ct);
        }
        finally
        {
            // The warms the judging found are worth starting even when the read itself fails or is cancelled.
            run?.Finish();
        }

        var flaggedOnly = query.AllFilters.Any(f => f.Kind == PeopleFilterKind.Flagged);
        var now = _time.GetUtcNow().UtcDateTime;
        var candidates = built
            .Where(b => b.MatchesFilters && (!flaggedOnly || PeopleOrder.IsFlagged(b.Item)))
            .ToList();
        var items = candidates
            .Where(b => HoldsGoalFilters(b.Item.Goals, query.AllFilters))
            .Select(b => b.Item)
            .ToList();
        items.Sort((a, b) => PeopleOrder.Compare(a, b, query, now));

        // A person who waits on a fact filter matches none, so they are no candidate and are counted once.
        var factsPending = hasFactFilters ? run?.PeopleWithRulesPending ?? 0 : 0;
        var goalsPending = query.AllFilters.Any(f => f.Kind == PeopleFilterKind.GoalNotMet)
            ? candidates.Count(b => b.Item.Goals?.State == TenantOverviewGoalsState.Pending)
            : 0;
        return new KeptItems(items, run?.PeopleWithRulesPending ?? 0, factsPending + goalsPending, run?.Teams ?? []);
    }

    /// <summary>
    /// Whether every goal filter of <paramref name="filters"/> holds for <paramref name="goals"/>. A person with no goal in
    /// force is judged at once, so <see cref="PeopleFilterKind.NoGoals"/> never waits.
    /// </summary>
    private static bool HoldsGoalFilters(TenantOverviewGoals? goals, IReadOnlyList<PeopleFilter> filters)
    {
        var judged = goals is { State: TenantOverviewGoalsState.Judged } ? goals : null;
        return filters.All(f => f.Kind switch
        {
            PeopleFilterKind.GoalNotMet => PeopleOrder.GoalsNotMet(judged) > 0,
            PeopleFilterKind.NoGoals => judged is { Goals.Count: 0 },
            _ => true,
        });
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A fact judged on a kept read (every period fact) needs nothing of what the overview reads of a person itself, so
    /// each person is judged in a scope of their own with none of those reads (<see cref="CountWithoutLiveReadsAsync"/>).
    /// Only a fact the run judges on those reads (<see cref="IViewerFlagRuleRun.NeedsLiveReads"/>) builds each item.
    /// </remarks>
    public async Task<FactFilterCount> CountFactMatchesAsync(
        Guid subjectId,
        IReadOnlyList<GlucoseReadTenant> people,
        PeopleFilter fact,
        bool credentialLimitTo24Hours,
        CancellationToken ct)
    {
        var query = new PeopleQuery(null, [fact], null);
        var narrowed = await NarrowAsync(subjectId, people, query, credentialLimitTo24Hours, ct);
        var run = await BeginRulesAsync(subjectId, OverviewRuleSet.Fixed, query, narrowed, credentialLimitTo24Hours, goals: false, ct);
        if (run is null)
            return new FactFilterCount(0, 0);
        if (run.NeedsLiveReads)
        {
            var kept = await KeepAsync(narrowed, run, query, credentialLimitTo24Hours, goals: false, ct);
            return new FactFilterCount(kept.Items.Count, kept.Pending);
        }

        try
        {
            return new FactFilterCount(await CountWithoutLiveReadsAsync(narrowed, run, credentialLimitTo24Hours, ct), run.PeopleWithRulesPending);
        }
        finally
        {
            run.Finish();
        }
    }

    /// <summary>
    /// How many of <paramref name="people"/> every fact filter of <paramref name="run"/> matches, each judged in turn in
    /// a scope that reads as the caller for them, as <see cref="BuildItemsAsync"/> judges them, but with no live read. A
    /// person whose judging fails is not counted, as the overview keeps no one whose read failed.
    /// </summary>
    private async Task<int> CountWithoutLiveReadsAsync(
        IReadOnlyList<GlucoseReadTenant> people, IViewerFlagRuleRun run, bool credentialLimitTo24Hours, CancellationToken ct)
    {
        var matched = 0;
        foreach (var person in people)
        {
            var access = ItemAccess.Of(person, credentialLimitTo24Hours);
            var matches = await TryBuildAsync(
                person.Tenant,
                async () =>
                {
                    await using var scope = OpenTenantScope(person.Tenant, access.HistoryClamped);
                    var judged = await run.JudgeAsync(
                        person, scope.ServiceProvider, latest: null, activeTrackers: null, pump: null, onBoard: null, ct);
                    return judged.MatchesFilters;
                },
                () => false);
            if (matches)
                matched++;
        }
        return matched;
    }

    /// <summary>
    /// The people of <paramref name="people"/> the search and the person facts of <paramref name="query"/> keep, in
    /// their order: the search on the display name, where each comes from (<see cref="ITenantMembershipRepository.ListSourcesOfSubjectAsync"/>),
    /// the groups the subject is staff of, then age and therapy, read only for the people still kept
    /// (<see cref="HoldsRecordFactsAsync"/>).
    /// </summary>
    private async Task<IReadOnlyList<GlucoseReadTenant>> NarrowAsync(
        Guid subjectId,
        IReadOnlyList<GlucoseReadTenant> people,
        PeopleQuery query,
        bool credentialLimitTo24Hours,
        CancellationToken ct)
    {
        var filters = query.AllFilters;
        var now = _time.GetUtcNow().UtcDateTime;
        List<GlucoseReadTenant> kept = query.Term is { } term
            ? [.. people.Where(p => p.Tenant.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase))]
            : [.. people];

        var sourced = filters.Where(f => f.Kind is PeopleFilterKind.SourceDirect or PeopleFilterKind.SourceTeam).ToList();
        if (sourced.Count > 0 && kept.Count > 0)
        {
            var sources = await _members.ListSourcesOfSubjectAsync(subjectId, now, ct);
            kept = [.. kept.Where(p => sources.TryGetValue(p.Tenant.Id, out var source)
                && sourced.All(f => f.Kind == PeopleFilterKind.SourceDirect
                    ? source.Direct
                    : f.TeamId is { } team && source.Teams.Contains(team)))];
        }

        foreach (var groupId in filters.Where(f => f.Kind == PeopleFilterKind.InGroup).Select(f => f.GroupId).Distinct())
        {
            if (kept.Count == 0)
                break;
            var group = groupId is { } id ? await _teams.GetPeopleOfStaffGroupAsync(id, subjectId, now, ct) : null;
            kept = [.. kept.Where(p => group?.Contains(p.Tenant.Id) == true)];
        }

        var recorded = filters.Where(f => f.Kind is PeopleFilterKind.AgeAtLeast or PeopleFilterKind.AgeAtMost or PeopleFilterKind.Therapy).ToList();
        if (recorded.Count == 0)
            return kept;

        var holding = new List<GlucoseReadTenant>();
        foreach (var person in kept)
            if (await HoldsRecordFactsAsync(person, recorded, credentialLimitTo24Hours, now, ct))
                holding.Add(person);
        return holding;
    }

    /// <summary>
    /// Whether every age and therapy filter of <paramref name="filters"/> holds for <paramref name="person"/>, read once
    /// for them all in the person's scope (<see cref="IPatientRecordRepository.GetFactsAsync"/>). The record is
    /// therapy's to read, and the devices devices'; a caller without a scope a filter needs there is not read, and kept
    /// by none. Neither is a person whose record does not say, or whose read failed.
    /// </summary>
    private async Task<bool> HoldsRecordFactsAsync(
        GlucoseReadTenant person,
        IReadOnlyList<PeopleFilter> filters,
        bool credentialLimitTo24Hours,
        DateTime now,
        CancellationToken ct)
    {
        var withTherapy = filters.Any(f => f.Kind == PeopleFilterKind.Therapy);
        if (!Scope.Satisfies(person.AllowedScopes, Scope.TherapyRead)
            || (withTherapy && !Scope.Satisfies(person.AllowedScopes, Scope.DevicesRead)))
            return false;

        var access = ItemAccess.Of(person, credentialLimitTo24Hours);
        var facts = await TryBuildAsync<PatientFacts?>(
            person.Tenant,
            async () =>
            {
                await using var scope = OpenTenantScope(person.Tenant, access.HistoryClamped);
                return await scope.ServiceProvider.GetRequiredService<IPatientRecordRepository>().GetFactsAsync(withTherapy, ct);
            },
            () => null);
        if (facts is null)
            return false;

        var age = facts.DateOfBirth is { } born ? PatientAge.InYears(born, DateOnly.FromDateTime(now)) : (int?)null;
        var therapy = facts.Therapy;
        return filters.All(f => f.Kind switch
        {
            PeopleFilterKind.AgeAtLeast => age >= f.Years,
            PeopleFilterKind.AgeAtMost => age <= f.Years,
            PeopleFilterKind.Therapy => therapy is { } type && f.TherapyTypes?.Contains(type) == true,
            _ => false,
        });
    }
}

/// <summary>
/// The order of a read's people. In the query's own order (<see cref="PeopleQuery.HasDefaultOrder"/>) it is
/// <see cref="TenantOverviewService.CompareForDisplay"/>, flagged people first. A sort orders everyone by its column
/// alone: a person with no value in it comes after those with one, either way, and ties of a review column go by
/// <see cref="ReviewTieBreaks"/>, then every tie by display name, then slug. A fact or flagged filter with no sort, or a
/// sort the read has no figures for, orders everyone by name.
/// </summary>
internal static class PeopleOrder
{
    /// <summary>Whether a person has a reason for attention, as the Flagged list holds them.</summary>
    public static bool IsFlagged(TenantOverviewItem item) => item.Attention.Count > 0;

    /// <summary>How many of a person's goals are judged not met; null when none was judged.</summary>
    public static int? GoalsNotMet(TenantOverviewGoals? goals) => goals is { Judged: > 0 } ? goals.Judged - goals.Met : null;

    /// <summary>
    /// Whether the review read needs the overview's items to judge <paramref name="query"/>: for a fact filter, the
    /// flagged filter, a goal filter, or a sort by a Now or goal column, all of which turn on the overview's figures or
    /// reasons.
    /// </summary>
    public static bool NeedsItems(PeopleQuery query) =>
        query.NeedsGoals
        || query.Sort is { } sort && PeopleSort.NowColumns.Contains(sort.Column)
        || query.AllFilters.Any(f => f.Kind is PeopleFilterKind.Fact or PeopleFilterKind.Flagged);

    /// <summary>Whether the review read orders its people by <paramref name="sort"/> itself (<see cref="CompareReview"/>).</summary>
    public static bool OrdersReview(PeopleSort sort) =>
        sort.Column == PeopleSortColumn.Name || PeopleSort.ReviewColumns.Contains(sort.Column);

    /// <summary>The overview's order of two items by <paramref name="query"/>, at <paramref name="now"/>.</summary>
    public static int Compare(TenantOverviewItem a, TenantOverviewItem b, PeopleQuery query, DateTime now)
    {
        if (query.HasDefaultOrder)
            return TenantOverviewService.CompareForDisplay(a, b);

        if (query.Sort is not { } sort || PeopleSort.ReviewColumns.Contains(sort.Column))
            return ByName(a.DisplayName, a.Slug, b.DisplayName, b.Slug, descending: false);

        return By(
            (a.DisplayName, a.Slug, ItemKey(a, sort.Column, now)),
            (b.DisplayName, b.Slug, ItemKey(b, sort.Column, now)),
            sort,
            ties: 0);
    }

    /// <summary>The review read's order of two people by <paramref name="sort"/>, by name or a review column.</summary>
    public static int CompareReview(TenantReviewPerson a, TenantReviewPerson b, PeopleSort sort) =>
        By(
            (a.DisplayName, a.Slug, ReviewKey(a, sort.Column)),
            (b.DisplayName, b.Slug, ReviewKey(b, sort.Column)),
            sort,
            ties: sort.Column == PeopleSortColumn.Name ? 0 : ReviewTieBreaks(a, b));

    private static readonly (PeopleSortColumn Column, bool Descending)[] TieBreakColumns =
    [
        (PeopleSortColumn.TimeInRange, false),
        (PeopleSortColumn.TimeBelow, true),
        (PeopleSortColumn.TimeAbove, true),
    ];

    /// <summary>
    /// The order of two people a review column ties: time in range ascending, then time below range descending, then
    /// time above range descending, each with no value last.
    /// </summary>
    private static int ReviewTieBreaks(TenantReviewPerson a, TenantReviewPerson b)
    {
        foreach (var (column, descending) in TieBreakColumns)
        {
            var order = ByKey(ReviewKey(a, column), ReviewKey(b, column), descending);
            if (order != 0)
                return order;
        }

        return 0;
    }

    private static int By(
        (string Name, string Slug, double? Key) a,
        (string Name, string Slug, double? Key) b,
        PeopleSort sort,
        int ties)
    {
        var descending = sort.Direction == PeopleSortDirection.Descending;
        if (sort.Column == PeopleSortColumn.Name)
            return ByName(a.Name, a.Slug, b.Name, b.Slug, descending);

        var byKey = ByKey(a.Key, b.Key, descending);
        if (byKey != 0)
            return byKey;
        return ties != 0 ? ties : ByName(a.Name, a.Slug, b.Name, b.Slug, descending: false);
    }

    /// <summary>The order of two values, with no value last either way.</summary>
    private static int ByKey(double? a, double? b, bool descending)
    {
        if (a == b)
            return 0;
        if (a is not { } first)
            return 1;
        if (b is not { } second)
            return -1;
        return descending ? second.CompareTo(first) : first.CompareTo(second);
    }

    /// <summary>By display name ignoring case, then by slug, which breaks the tie of two people of one name.</summary>
    private static int ByName(string aName, string aSlug, string bName, string bSlug, bool descending)
    {
        var named = StringComparer.OrdinalIgnoreCase.Compare(aName, bName);
        if (named != 0)
            return descending ? -named : named;
        return StringComparer.OrdinalIgnoreCase.Compare(aSlug, bSlug);
    }

    private static double? ItemKey(TenantOverviewItem item, PeopleSortColumn column, DateTime now) => column switch
    {
        PeopleSortColumn.Glucose => item.Latest?.Mgdl,
        PeopleSortColumn.ReadingAge => item.LastReadingAt is { } at ? (now - at).TotalSeconds : null,
        PeopleSortColumn.Alerts => item.ActiveAlertCount,
        PeopleSortColumn.Reservoir => item.Devices?.ReservoirUnits,
        PeopleSortColumn.PumpBattery => item.Devices?.PumpBatteryPercent,
        PeopleSortColumn.Iob => item.Therapy is { IobKnown: true } therapy ? therapy.Iob : null,
        PeopleSortColumn.Cob => item.Therapy is { CobKnown: true } therapy ? therapy.Cob : null,
        PeopleSortColumn.GoalsMet => item.Goals is { Judged: > 0 } goals ? goals.Met : null,
        PeopleSortColumn.GoalsNotMet => GoalsNotMet(item.Goals),
        _ => null,
    };

    private static double? ReviewKey(TenantReviewPerson person, PeopleSortColumn column) => column switch
    {
        PeopleSortColumn.TimeInRange => person.Statistics?.TimeInRange?.Target,
        PeopleSortColumn.TimeInRangeChange => person.Statistics?.TimeInRangeChange,
        PeopleSortColumn.Gmi => person.Statistics?.Gmi,
        PeopleSortColumn.Cv => person.Statistics?.CoefficientOfVariation,
        PeopleSortColumn.Wear => person.Statistics?.CgmActivePercent,
        PeopleSortColumn.TimeBelow => person.Statistics?.TimeBelowRange,
        PeopleSortColumn.TimeVeryLow => person.Statistics?.TimeVeryLow,
        PeopleSortColumn.TimeAbove => person.Statistics?.TimeAboveRange,
        PeopleSortColumn.TimeVeryHigh => person.Statistics?.TimeVeryHigh,
        PeopleSortColumn.Gri => person.Statistics?.Gri,
        _ => null,
    };
}
