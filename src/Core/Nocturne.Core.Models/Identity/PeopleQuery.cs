using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models.Identity;

/// <summary>
/// A slice of the people a viewer follows: a search of their names, filters that must all hold, and an order. The API
/// judges every part of it, so the slice is the same wherever it is read.
/// </summary>
/// <param name="Search">Kept are the people whose display name contains it, ignoring case and the spaces around it.</param>
/// <param name="Filters">Kept are the people every filter holds for.</param>
/// <param name="Sort">The order of the people the read keeps; the read's own order when left out (<see cref="HasDefaultOrder"/>).</param>
public sealed record PeopleQuery(string? Search, IReadOnlyList<PeopleFilter>? Filters, PeopleSort? Sort)
{
    public const int MaxSearchLength = 100;

    public const int MaxFilters = 10;

    public static readonly PeopleQuery Empty = new(null, null, null);

    /// <summary>The search to match, trimmed; null when there is none.</summary>
    [JsonIgnore]
    public string? Term => string.IsNullOrWhiteSpace(Search) ? null : Search.Trim();

    [JsonIgnore]
    public IReadOnlyList<PeopleFilter> AllFilters => Filters ?? [];

    /// <summary>
    /// Whether the read keeps its own order, flagged people first: with no sort, no fact filter and no flagged filter.
    /// Any of those orders the people by the sort alone, or by name when there is none.
    /// </summary>
    [JsonIgnore]
    public bool HasDefaultOrder =>
        Sort is null && !AllFilters.Any(f => f.Kind is PeopleFilterKind.Fact or PeopleFilterKind.Flagged);

    /// <summary>Whether the query sorts or filters by the people's goals, so a read of it judges them whether or not it was asked for goals.</summary>
    [JsonIgnore]
    public bool NeedsGoals =>
        Sort is { } sort && PeopleSort.GoalColumns.Contains(sort.Column)
        || AllFilters.Any(f => f.Kind is PeopleFilterKind.GoalNotMet or PeopleFilterKind.NoGoals);
}

/// <summary>The kinds of <see cref="PeopleFilter"/>. Each names the fields of the filter it reads.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PeopleFilterKind>))]
public enum PeopleFilterKind
{
    /// <summary>
    /// A flag fact compared with a value, as a flag rule compares it, without a level: <see cref="PeopleFilter.Dataset"/>,
    /// <see cref="PeopleFilter.Field"/>, <see cref="PeopleFilter.Days"/>, <see cref="PeopleFilter.Comparison"/> and
    /// <see cref="PeopleFilter.Value"/>. A person whose fact cannot be checked, or is still being checked, is not kept.
    /// </summary>
    Fact,

    /// <summary>At least <see cref="PeopleFilter.Years"/> old in whole years.</summary>
    AgeAtLeast,

    /// <summary>At most <see cref="PeopleFilter.Years"/> old in whole years.</summary>
    AgeAtMost,

    /// <summary>A therapy among <see cref="PeopleFilter.TherapyTypes"/>.</summary>
    Therapy,

    /// <summary>Flagged by the reasons the read gives.</summary>
    Flagged,

    /// <summary>Followed by the viewer directly, by a reason of their own on the person's site.</summary>
    SourceDirect,

    /// <summary>Followed by the viewer through the team <see cref="PeopleFilter.TeamId"/>.</summary>
    SourceTeam,

    /// <summary>In <see cref="PeopleFilter.GroupId"/>, a group the viewer is staff of.</summary>
    InGroup,

    /// <summary>
    /// With at least one goal in force judged not met. A person whose goals are still being read, or could not be, is not
    /// kept, nor is one whose reports the viewer may not read.
    /// </summary>
    GoalNotMet,

    /// <summary>With no goal in force. A person whose goals could not be read, or whose reports the viewer may not read, is not kept.</summary>
    NoGoals,
}

/// <summary>
/// One filter of a <see cref="PeopleQuery"/>. <see cref="Kind"/> says which of the other fields it reads; every other
/// field is left out.
/// </summary>
/// <param name="Value">For a fact, in the fact's unit: a glucose value in mg/dL.</param>
/// <param name="Days">For a period fact, the last N days it covers; left out for a fact as it is now.</param>
public sealed record PeopleFilter(
    [property: Required] PeopleFilterKind Kind,
    string? Dataset,
    string? Field,
    int? Days,
    FlagRuleComparison? Comparison,
    double? Value,
    int? Years,
    IReadOnlyList<TherapyType>? TherapyTypes,
    Guid? TeamId,
    Guid? GroupId) : IFlagFactFields
{
    public const int MaxYears = 120;
}

/// <summary>The columns a <see cref="PeopleQuery"/> sorts by, each of the Now lens or of the Review lens (<see cref="PeopleSort"/>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PeopleSortColumn>))]
public enum PeopleSortColumn
{
    Name,

    Glucose,

    /// <summary>The time since the newest reading.</summary>
    ReadingAge,

    /// <summary>How many alerts are active.</summary>
    Alerts,

    Reservoir,

    PumpBattery,

    /// <summary>The percent of the review period in the target range.</summary>
    TimeInRange,

    /// <summary>Time in range less that of the period before, in points.</summary>
    TimeInRangeChange,

    Gmi,

    Cv,

    /// <summary>The percent of the review period the sensor was worn.</summary>
    Wear,

    /// <summary>The percent of the review period below the target range, very low included.</summary>
    TimeBelow,

    /// <summary>The percent of the review period very low.</summary>
    TimeVeryLow,

    /// <summary>The percent of the review period above the target range, very high included.</summary>
    TimeAbove,

    /// <summary>The percent of the review period very high.</summary>
    TimeVeryHigh,

    /// <summary>The Glycemia Risk Index of the review period.</summary>
    Gri,

    /// <summary>Insulin on board now.</summary>
    Iob,

    /// <summary>Carbs on board now.</summary>
    Cob,

    /// <summary>How many of the person's goals in force are met. A person with no judged goal has no value.</summary>
    GoalsMet,

    /// <summary>How many of the person's goals in force are judged not met. A person with no judged goal has no value.</summary>
    GoalsNotMet,
}

[JsonConverter(typeof(JsonStringEnumConverter<PeopleSortDirection>))]
public enum PeopleSortDirection
{
    Ascending,

    Descending,
}

/// <summary>
/// An order of people by one column. A person with no value in it comes last, either way. Ties of a Review column go by
/// time in range ascending, then time below range descending, then time above range descending, then by name; ties of any
/// other column go by name.
/// </summary>
public sealed record PeopleSort(
    [property: Required] PeopleSortColumn Column,
    [property: Required] PeopleSortDirection Direction)
{
    /// <summary>The columns of the Review lens that only the review read has the figures of.</summary>
    public static readonly IReadOnlySet<PeopleSortColumn> ReviewColumns = new HashSet<PeopleSortColumn>
    {
        PeopleSortColumn.TimeInRange,
        PeopleSortColumn.TimeInRangeChange,
        PeopleSortColumn.Gmi,
        PeopleSortColumn.Cv,
        PeopleSortColumn.Wear,
        PeopleSortColumn.TimeBelow,
        PeopleSortColumn.TimeVeryLow,
        PeopleSortColumn.TimeAbove,
        PeopleSortColumn.TimeVeryHigh,
        PeopleSortColumn.Gri,
    };

    /// <summary>The columns of the Now lens.</summary>
    public static readonly IReadOnlySet<PeopleSortColumn> NowColumns = new HashSet<PeopleSortColumn>
    {
        PeopleSortColumn.Glucose,
        PeopleSortColumn.ReadingAge,
        PeopleSortColumn.Alerts,
        PeopleSortColumn.Reservoir,
        PeopleSortColumn.PumpBattery,
        PeopleSortColumn.Iob,
        PeopleSortColumn.Cob,
    };

    /// <summary>
    /// The columns of the Review lens the overview read has the figures of: a goal is judged over its own days, not the
    /// review period.
    /// </summary>
    public static readonly IReadOnlySet<PeopleSortColumn> GoalColumns = new HashSet<PeopleSortColumn>
    {
        PeopleSortColumn.GoalsMet,
        PeopleSortColumn.GoalsNotMet,
    };
}
