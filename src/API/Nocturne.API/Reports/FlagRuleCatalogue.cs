using System.ComponentModel.DataAnnotations;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;

namespace Nocturne.API.Reports;

/// <summary>A suggested flag rule: a fact, its range and a value, which the editor offers first.</summary>
/// <param name="Dataset">The reports dataset that holds the fact.</param>
/// <param name="Field">The field of <paramref name="Dataset"/> that is the fact.</param>
/// <param name="Days">How many of the last days the fact is read over; null for a fact read as it is now.</param>
/// <param name="Comparison">Whether the rule flags a figure above or below <paramref name="Value"/>.</param>
/// <param name="Value">In the fact's unit.</param>
public sealed record FlagRulePreset(
    [property: Required] string Dataset,
    [property: Required] string Field,
    int? Days,
    [property: Required] FlagRuleComparison Comparison,
    [property: Required] double Value);

/// <summary>The facts a flag rule may name, and the checks a rule takes before it is saved.</summary>
public interface IFlagRuleCatalogue
{
    /// <summary>
    /// Every flag fact, as the custom reports catalogue lists them. A fact's scopes are per person, so each field is
    /// listed as permitted here; who a rule cannot be checked for is <see cref="CannotCheckCounts"/>.
    /// </summary>
    IReadOnlyList<CustomReportFlagFact> Facts { get; }

    /// <summary>The suggested rules, each a fact of <see cref="Facts"/>.</summary>
    IReadOnlyList<FlagRulePreset> Presets { get; }

    /// <summary>
    /// What is wrong with a fact compared with a value, a rule's or a filter's, keyed <c>dataset</c>, <c>field</c>,
    /// <c>days</c> or <c>value</c>, by the reports validator's rules; empty when it checks.
    /// </summary>
    IReadOnlyDictionary<string, string[]> Check(
        string dataset, string field, int? days, FlagRuleComparison comparison, double value);

    /// <summary>
    /// What is wrong with the fact of each fact filter of <paramref name="query"/>, as <see cref="Check"/> finds it, keyed
    /// <c>query.filters[i].</c> and its key; empty when they all check. A filter whose fields its validator refuses is
    /// left to it.
    /// </summary>
    IReadOnlyDictionary<string, string[]> CheckFacts(PeopleQuery query);

    /// <summary>
    /// For each of <paramref name="rules"/>, how many of <paramref name="people"/> it cannot be checked for: limited to
    /// 24 hours, or missing a scope the fact needs. Nothing of any person is read.
    /// </summary>
    IReadOnlyList<int> CannotCheckCounts(
        IReadOnlyList<FlagRule> rules, IReadOnlyList<GlucoseReadTenant> people, bool credentialLimitTo24Hours);

    /// <summary>
    /// How many of <paramref name="people"/> a fact compared with a value cannot be checked for, as
    /// <see cref="CannotCheckCounts"/> counts a rule's; all of them when the fact does not check.
    /// </summary>
    int CannotCheckCount(
        string dataset, string field, int? days, FlagRuleComparison comparison, double value,
        IReadOnlyList<GlucoseReadTenant> people, bool credentialLimitTo24Hours);
}

/// <inheritdoc cref="IFlagRuleCatalogue"/>
internal sealed class FlagRuleCatalogue(IReportDatasetRegistry registry, FlagFactEvaluator evaluator) : IFlagRuleCatalogue
{
    private const string Statistics = GlucoseStatisticsParameters.Name;
    private const string Status = CurrentStatusParameters.Name;
    private const int PresetDays = 14;

    private static readonly ClinicalTargets Adult = ClinicalTargets.ForPopulation(DiabetesPopulation.Type1Adult);

    private static readonly ClinicalTargets OlderOrHighRisk = ClinicalTargets.ForPopulation(DiabetesPopulation.Elderly);

    private static double Goal(double? goal) =>
        goal ?? throw new InvalidOperationException("A preset limit needs a population that sets the goal.");

    /// <summary>
    /// Each consensus range fact sits beside its own range twin, so a viewer sees both families side by side. Values are
    /// in each fact's unit: percent, or hours.
    /// </summary>
    /// <remarks>
    /// The limits are the consensus targets (Battelino et al., Diabetes Care 2019;42:1593). Time in range and time very
    /// high take the targets for older and high-risk adults, the widest the consensus sets, so a rule flags the people
    /// furthest from target rather than most of a clinic. Sensor wear takes the consensus's 70% of 14 days.
    /// </remarks>
    internal static readonly IReadOnlyList<FlagRulePreset> PresetRules =
    [
        new(Statistics, "timeVeryLow", PresetDays, FlagRuleComparison.Above, Goal(Adult.MaxTBRVeryLow)),
        new(Statistics, "timeBelow", PresetDays, FlagRuleComparison.Above, Goal(Adult.MaxTBR)),
        new(Statistics, "timeBelowOwnRange", PresetDays, FlagRuleComparison.Above, Goal(Adult.MaxTBR)),
        new(Statistics, "timeInRangePercent", PresetDays, FlagRuleComparison.Below, Goal(OlderOrHighRisk.TargetTIR)),
        new(Statistics, "timeAbove", PresetDays, FlagRuleComparison.Above, Goal(Adult.MaxTAR)),
        new(Statistics, "timeAboveOwnRange", PresetDays, FlagRuleComparison.Above, Goal(Adult.MaxTAR)),
        new(Statistics, "timeVeryHigh", PresetDays, FlagRuleComparison.Above, Goal(OlderOrHighRisk.MaxTARVeryHigh)),
        new(Statistics, GlucoseStatisticsDataset.CoverageField, PresetDays, FlagRuleComparison.Below, DataSufficiencyAssessment.MinimumCompleteness),
        new(Status, CurrentStatusDataset.SensorHoursLeft, null, FlagRuleComparison.Below, 24),
        new(Status, CurrentStatusDataset.SiteHoursLeft, null, FlagRuleComparison.Below, 24),
    ];

    private static readonly IReadOnlySet<string> AnyScope = new HashSet<string> { Scope.FullAccess };

    public IReadOnlyList<CustomReportFlagFact> Facts { get; } = ReportCatalogue.FlagFactEntries(registry, AnyScope);

    public IReadOnlyList<FlagRulePreset> Presets => PresetRules;

    public IReadOnlyDictionary<string, string[]> Check(
        string dataset, string field, int? days, FlagRuleComparison comparison, double value)
    {
        var (_, errors) = evaluator.CheckRule(dataset, field, days, comparison, value);
        return errors
            .GroupBy(e => KeyOf(e.Path))
            .ToDictionary(g => g.Key, g => g.Select(e => e.Message).Distinct().ToArray());
    }

    public IReadOnlyDictionary<string, string[]> CheckFacts(PeopleQuery query) =>
        query.AllFilters
            .Select((filter, i) => (Filter: filter, Index: i))
            .Where(f => f.Filter.Kind == PeopleFilterKind.Fact)
            .SelectMany(f => f.Filter is { Dataset: { } dataset, Field: { } field, Comparison: { } comparison, Value: { } value }
                ? Check(dataset, field, f.Filter.Days, comparison, value)
                    .Select(e => KeyValuePair.Create($"query.filters[{f.Index}].{e.Key}", e.Value))
                : [])
            .ToDictionary(e => e.Key, e => e.Value);

    public IReadOnlyList<int> CannotCheckCounts(
        IReadOnlyList<FlagRule> rules, IReadOnlyList<GlucoseReadTenant> people, bool credentialLimitTo24Hours) =>
        [.. rules.Select(rule => CannotCheckCount(
            rule.Dataset, rule.Field, rule.Days, rule.Comparison, rule.Value, people, credentialLimitTo24Hours))];

    public int CannotCheckCount(
        string dataset, string field, int? days, FlagRuleComparison comparison, double value,
        IReadOnlyList<GlucoseReadTenant> people, bool credentialLimitTo24Hours) =>
        evaluator.CheckRule(dataset, field, days, comparison, value).Condition is { } condition
            ? people.Count(person => FlagFactEvaluator.Uncheckable(person, condition, credentialLimitTo24Hours) is not null)
            : people.Count;

    /// <summary>The rule's key an error of the condition check names.</summary>
    private static string KeyOf(string path) => path switch
    {
        _ when path.StartsWith("dataset", StringComparison.Ordinal) => "dataset",
        "field" or "days" or "value" => path,
        _ => "field",
    };
}
