using System.ComponentModel.DataAnnotations;
using Nocturne.API.Reports.Datasets;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Goals;

namespace Nocturne.API.Reports.Goals;

/// <summary>One goal of a preset set: a fact, its days and a value.</summary>
/// <param name="Value">In the fact's own unit.</param>
public sealed record GoalPreset(
    [property: Required] string Dataset,
    [property: Required] string Field,
    [property: Required] int Days,
    [property: Required] GoalComparison Comparison,
    [property: Required] double Value);

/// <summary>A set of goals a published consensus recommends, which the editor offers first.</summary>
/// <param name="Id">Stable; the frontend keys the set's words by it.</param>
/// <param name="Source">The consensus the set comes from, by name.</param>
public sealed record GoalPresetSet(
    [property: Required] string Id,
    [property: Required] string Source,
    [property: Required] IReadOnlyList<GoalPreset> Goals);

/// <summary>A fact a goal may name, and its goal in force.</summary>
/// <param name="Fact">The fact as the custom reports catalogue lists it, its field permitted or not by the caller's scopes.</param>
/// <param name="GoalInForceId">
/// The goal in force on the fact; null when it has none. A fact with one takes no new goal, only that goal's next step.
/// </param>
public sealed record GoalFact([property: Required] CustomReportFlagFact Fact, Guid? GoalInForceId)
{
    /// <summary><paramref name="fact"/> with the goal of <paramref name="goals"/> that is in force on it.</summary>
    public static GoalFact Of(CustomReportFlagFact fact, IReadOnlyList<Goal> goals) =>
        new(fact, GoalViews.ActiveOn(fact.Dataset, fact.Field.Name, goals)?.Id);
}

/// <summary>The facts a goal may name, and the consensus sets the editor offers first.</summary>
/// <param name="Facts">
/// Every period fact, each field permitted or not by the caller's scopes, with the scopes it needs and its goal in force.
/// </param>
/// <param name="HistoryLimited">The caller reads only the last 24 hours of the person, so can check no goal's progress.</param>
public sealed record GoalFactsResponse(
    [property: Required] IReadOnlyList<GoalPresetSet> Presets,
    [property: Required] IReadOnlyList<GoalFact> Facts,
    [property: Required] bool HistoryLimited);

/// <summary>The facts a goal may name, the consensus presets, and the checks a goal takes before it is saved.</summary>
public interface IGoalCatalogue
{
    /// <summary>Every period flag fact, as the custom reports catalogue lists them. A live fact is not a goal.</summary>
    IReadOnlyList<CustomReportFlagFact> Facts { get; }

    /// <summary><see cref="Facts"/>, each field permitted or not by <paramref name="granted"/>.</summary>
    IReadOnlyList<CustomReportFlagFact> FactsFor(IReadOnlySet<string> granted);

    /// <summary>The consensus preset sets, each naming its source.</summary>
    IReadOnlyList<GoalPresetSet> Presets { get; }

    /// <summary>
    /// What is wrong with a goal's fact and terms, keyed <c>dataset</c>, <c>field</c>, <c>days</c> or <c>value</c>; empty
    /// when it checks.
    /// </summary>
    IReadOnlyDictionary<string, string[]> Check(string dataset, string field, int days, GoalComparison comparison, double value);

    /// <summary>
    /// What is wrong with a fact and days a figure is asked for, keyed as <see cref="Check"/> keys it; empty when a goal
    /// may name them.
    /// </summary>
    IReadOnlyDictionary<string, string[]> CheckFigure(string dataset, string field, int days);
}

/// <inheritdoc cref="IGoalCatalogue"/>
internal sealed class GoalCatalogue(IReportDatasetRegistry registry, ReportSpecValidator validator) : IGoalCatalogue
{
    private const string Statistics = GlucoseStatisticsParameters.Name;

    /// <summary>
    /// The scopes a reader needs to judge the fact <paramref name="field"/> of <paramref name="dataset"/>
    /// (<see cref="FlagFacts.Scopes"/>), or null when the engine no longer has that fact. Known also for a goal whose
    /// terms the engine no longer checks.
    /// </summary>
    internal IReadOnlyList<string>? ScopesOf(string dataset, string field) =>
        registry.Find(dataset) is { } named && FlagFacts.Of(named).FirstOrDefault(f => f.Name == field) is { } fact
            ? FlagFacts.Scopes(named, fact)
            : null;

    /// <summary>The consensus judges 14 days of sensor data.</summary>
    internal const int PresetDays = 14;

    internal const string ConsensusId = "consensus-2019";
    internal const string OlderAdultsId = "consensus-2019-older-or-high-risk";

    internal static readonly IReadOnlyList<GoalPresetSet> PresetSets =
    [
        new(ConsensusId, "International consensus on time in range, 2019",
        [
            new(Statistics, "timeInRangePercent", PresetDays, GoalComparison.AtLeast, 70),
            new(Statistics, "timeBelow", PresetDays, GoalComparison.AtMost, 4),
            new(Statistics, "timeAbove", PresetDays, GoalComparison.AtMost, 25),
            new(Statistics, "cv", PresetDays, GoalComparison.AtMost, 36),
        ]),
        new(OlderAdultsId, "International consensus on time in range, 2019: older or high-risk adults",
        [
            new(Statistics, "timeInRangePercent", PresetDays, GoalComparison.AtLeast, 50),
            new(Statistics, "timeBelow", PresetDays, GoalComparison.AtMost, 1),
        ]),
    ];

    private static readonly IReadOnlySet<string> AnyScope = new HashSet<string> { Scope.FullAccess };

    /// <summary>
    /// The top of each period fact's pin bar, in the fact's own unit. A percent runs to 100 unless a lower top shows its
    /// goals better: time below range to 10, time very low to 5, time very high to 25, CV to 60. A glucose figure is in
    /// mg/dL: mean and median to 250, SD and CONGA to 100, MAGE to 200. GMI runs to 12%, insulin and basal per day to
    /// 100 U, carbs per day to 300 g, the carb ratio to 30 g/U. GRI runs to its own top of 100; LBGI to 10, HBGI to 20 and
    /// ADRR to 60, past where each is read as high risk. Time low runs to 2 hours a day and time high to 12, low episodes
    /// to 3 a day and high episodes to 5, manual boluses to 10 a day. Days with data run to the longest window a goal
    /// reads (<see cref="GoalLimits.MaxDays"/>), readings per day to a sensor that reads every 5 minutes. Device alarms per day run to 10 and warnings to 20; steps per day to 20,000 and overnight sleep to 12 hours.
    /// Meter checks run to 12 a day, Nocturne alerts to 20, compression lows to 2, and mean heart rate to 120 bpm.
    /// </summary>
    internal static readonly IReadOnlyDictionary<(string Dataset, string Field), double> ScaleMaxes =
        new Dictionary<(string, string), double>
        {
            [(Statistics, "timeInRangePercent")] = 100,
            [(Statistics, "timeBelow")] = 10,
            [(Statistics, "timeVeryLow")] = 5,
            [(Statistics, "timeAbove")] = 100,
            [(Statistics, "timeVeryHigh")] = 25,
            [(Statistics, "timeInOwnRange")] = 100,
            [(Statistics, "timeBelowOwnRange")] = 10,
            [(Statistics, "timeAboveOwnRange")] = 100,
            [(Statistics, "mean")] = 250,
            [(Statistics, "sd")] = 100,
            [(Statistics, "cv")] = 60,
            [(Statistics, "gmi")] = 12,
            [(Statistics, GlucoseStatisticsDataset.CoverageField)] = 100,
            [(Statistics, "tdd")] = 100,
            [(Statistics, "basalPercent")] = 100,
            [(Statistics, "carbsPerDay")] = 300,
            [(Statistics, "gri")] = 100,
            [(Statistics, "highMinutesPerDay")] = 720,
            [(Statistics, "highEpisodesPerDay")] = 5,
            [(Statistics, "lowMinutesPerDay")] = 120,
            [(Statistics, "lowEpisodesPerDay")] = 3,
            [(Statistics, "median")] = 250,
            [(Statistics, "lbgi")] = 10,
            [(Statistics, "hbgi")] = 20,
            [(Statistics, "mage")] = 200,
            [(Statistics, "conga")] = 100,
            [(Statistics, "adrr")] = 60,
            [(Statistics, "basalPerDay")] = 100,
            [(Statistics, "bolusesPerDay")] = 10,
            [(Statistics, "icr")] = 30,
            [(Statistics, "daysWithData")] = GoalLimits.MaxDays,
            [(Statistics, "readingsPerDay")] = 288,
            [(AidUseParameters.Name, "aidActivePercent")] = 100,
            [(AidUseParameters.Name, "aidRunningPercent")] = 100,
            [(AidUseParameters.Name, AidUseDataset.CoverageField)] = 100,
            [(SystemEventsParameters.Name, "alarmsPerDay")] = 10,
            [(SystemEventsParameters.Name, "warningsPerDay")] = 20,
            [(StepsParameters.Name, "stepsPerDay")] = 20_000,
            [(StepsParameters.Name, StepsDataset.CoverageField)] = 100,
            [(SleepParameters.Name, "overnightSleep")] = 12,
            [(SleepParameters.Name, SleepDataset.CoverageField)] = 100,
            [(MeterGlucoseParameters.Name, "checksPerDay")] = 12,
            [(AlertInstancesParameters.Name, "alertsPerDay")] = 20,
            [(CompressionLowsParameters.Name, "compressionLowsPerDay")] = 2,
            [(HeartRateParameters.Name, "meanHeartRate")] = 120,
            [(HeartRateParameters.Name, HeartRateDataset.CoverageField)] = 100,
            [(MealHabitsParameters.Name, MealHabitsDataset.CoverageField)] = 100,
            [(MealHabitsParameters.Name, MealHabitsDataset.SteadyField)] = 100,
            [(MealHabitsParameters.Name, MealHabitsDataset.PreBolusField)] = 100,
            [(MealHabitsParameters.Name, MealHabitsDataset.WalkField)] = 100,
        };

    /// <summary>The top of <paramref name="condition"/>'s pin bar: its entry in <see cref="ScaleMaxes"/>, else 100 for a percent.</summary>
    internal static double? ScaleMaxOf(FlagFactCondition condition) =>
        ScaleMaxes.TryGetValue((condition.Dataset.Name, condition.Field.Name), out var max) ? max
        : condition.Field.Unit == "%" ? 100 : null;

    public IReadOnlyList<CustomReportFlagFact> Facts { get; } = PeriodFacts(registry, AnyScope);

    public IReadOnlyList<CustomReportFlagFact> FactsFor(IReadOnlySet<string> granted) => PeriodFacts(registry, granted);

    private static IReadOnlyList<CustomReportFlagFact> PeriodFacts(IReportDatasetRegistry registry, IReadOnlySet<string> granted) =>
        [.. ReportCatalogue.FlagFactEntries(registry, granted)
            .Where(f => f.Kind == EnumWireNames<ReportFlagFactKind>.Of(ReportFlagFactKind.Period))];

    public IReadOnlyList<GoalPresetSet> Presets => PresetSets;

    /// <summary>
    /// The goal's fact as the reports engine checks it, or what is wrong with it keyed <c>dataset</c>, <c>field</c>,
    /// <c>days</c> or <c>value</c>: a period fact only, over <see cref="GoalLimits.MinDays"/> to
    /// <see cref="GoalLimits.MaxDays"/> days, and a value no fact can hold refused (below zero, or over 100 for a percent).
    /// </summary>
    public IReadOnlyDictionary<string, string[]> Check(string dataset, string field, int days, GoalComparison comparison, double value) =>
        CheckFact(dataset, field, days, comparison, value).Errors;

    public IReadOnlyDictionary<string, string[]> CheckFigure(string dataset, string field, int days) =>
        Check(dataset, field, days, GoalComparison.AtLeast, 0);

    internal (FlagFactCondition? Condition, IReadOnlyDictionary<string, string[]> Errors) CheckFact(
        string dataset, string field, int days, GoalComparison comparison, double value)
    {
        var errors = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        void Error(string key, string message)
        {
            if (!errors.TryGetValue(key, out var list))
                errors[key] = list = [];
            if (!list.Contains(message))
                list.Add(message);
        }

        if (registry.Find(dataset) is { } named
            && FlagFacts.Of(named).FirstOrDefault(f => f.Name == field) is { FlagFact.Kind: ReportFlagFactKind.Live } live)
        {
            return (null, new Dictionary<string, string[]>
            {
                ["field"] = [$"{live.Label} is a value as it is now. A goal needs a figure over a period."],
            });
        }

        if (days is < GoalLimits.MinDays or > GoalLimits.MaxDays)
            Error("days", $"Send the last N days as a whole number, {GoalLimits.MinDays} to {GoalLimits.MaxDays}.");

        var (condition, found) = FlagFactEvaluator.CheckRule(registry, validator, dataset, field, days, EngineComparison(comparison), value);
        foreach (var error in found)
            Error(KeyOf(error.Path), error.Message);

        if (condition is not null)
        {
            if (value < 0)
                Error("value", $"Send a value of {condition.Field.Label} of 0 or more.");
            else if (condition.Field.Unit == "%" && value > 100)
                Error("value", $"Send a value of {condition.Field.Label} from 0 to 100.");
        }

        return errors.Count == 0
            ? (condition, new Dictionary<string, string[]>())
            : (null, errors.ToDictionary(e => e.Key, e => e.Value.ToArray()));
    }

    /// <summary>The engine's comparison for a goal's: both include the value.</summary>
    internal static FlagComparison EngineComparison(GoalComparison comparison) => comparison switch
    {
        GoalComparison.AtLeast => FlagComparison.AtLeast,
        GoalComparison.AtMost => FlagComparison.AtMost,
        _ => throw new ArgumentOutOfRangeException(nameof(comparison), comparison, null),
    };

    /// <summary>The goal's key an error of the condition check names.</summary>
    private static string KeyOf(string path) => path switch
    {
        _ when path.StartsWith("dataset", StringComparison.Ordinal) => "dataset",
        "field" or "days" or "value" => path,
        _ => "field",
    };
}
