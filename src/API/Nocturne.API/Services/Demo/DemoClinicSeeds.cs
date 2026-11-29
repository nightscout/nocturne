using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.Core.Contracts.Identity;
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
    /// The clinic team's rules: the suggested rules (<see cref="FlagRuleCatalogue.PresetRules"/>) a clinic reviewing two
    /// weeks of the consensus targets would start from. Time very low and below range warn; time very high and sensor
    /// wear only inform. No rule gives a hazard, which is kept for what a person needs now.
    /// </summary>
    public static readonly IReadOnlyList<FlagRuleDraft> TeamRules =
    [
        Preset("timeVeryLow", NotificationUrgency.Warn),
        Preset("timeBelow", NotificationUrgency.Warn),
        Preset("timeInRangePercent", NotificationUrgency.Warn),
        Preset("timeVeryHigh", NotificationUrgency.Info),
        Preset(GlucoseStatisticsDataset.CoverageField, NotificationUrgency.Info),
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

    private static FlagRuleDraft Preset(string field, NotificationUrgency level)
    {
        var preset = FlagRuleCatalogue.PresetRules.Single(p => p.Dataset == Statistics && p.Field == field);
        return new FlagRuleDraft(preset.Dataset, preset.Field, preset.Days, preset.Comparison, preset.Value, level);
    }
}
