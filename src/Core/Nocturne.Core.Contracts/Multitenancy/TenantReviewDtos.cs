using System.Text.Json.Serialization;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Identity;

namespace Nocturne.Core.Contracts.Multitenancy;

/// <summary>The periods, in days, the cross-tenant review is read for.</summary>
public static class TenantReviewPeriods
{
    public static readonly IReadOnlyList<int> Days = [14, 30, 90];

    public static bool IsSupported(int days) => Days.Contains(days);
}

/// <summary>
/// Period statistics of every person the caller may read glucose for. Both periods end where the
/// next begins: the previous one is the same length and ends at <paramref name="From"/>.
/// </summary>
/// <param name="From">Start of the period the figures cover, inclusive, UTC.</param>
/// <param name="To">End of the period, exclusive, UTC.</param>
/// <param name="PreviousFrom">Start of the period directly before it, inclusive, UTC.</param>
/// <param name="PreviousTo">End of the previous period, exclusive, UTC.</param>
/// <param name="People">
/// One entry per person the query keeps. Ordered by its sort when that is by name or a review column, with no
/// flagged person first; in the overview's order when it sorts by a Now or goal column, or filters by a fact, by flagged
/// or by goals with no sort (<see cref="PeopleQuery.HasDefaultOrder"/>); and in no meaningful order otherwise: join on
/// <see cref="TenantReviewPerson.TenantId"/>.
/// </param>
/// <param name="PeopleWithRulesPending">
/// As <see cref="TenantOverviewResponse.PeopleWithRulesPending"/>, for a query the overview's items were judged for;
/// zero otherwise.
/// </param>
/// <param name="Thresholds">
/// The band edges every person with figures was measured against, which name the columns; null when people in
/// different target groups were measured against different edges (each person's are in
/// <see cref="TenantReviewStatistics.Thresholds"/>). The default group's when no one has figures.
/// </param>
/// <param name="SufficientWear">As <see cref="TenantReviewThresholds.SufficientWear"/>, which no target group changes.</param>
public record TenantReviewResponse(
    DateTime From,
    DateTime To,
    DateTime PreviousFrom,
    DateTime PreviousTo,
    List<TenantReviewPerson> People,
    int PeopleWithRulesPending,
    TenantReviewThresholds? Thresholds,
    double SufficientWear)
{
    /// <summary>As <see cref="TenantOverviewResponse.PeopleLeftOutPending"/>.</summary>
    public int PeopleLeftOutPending { get; init; }
}

/// <summary>The glucose band edges of a review, in mg/dL, and the sensor wear its figures need.</summary>
/// <param name="VeryLow">Below it is very low.</param>
/// <param name="Low">Below it is below the target range.</param>
/// <param name="High">Above it is above the target range.</param>
/// <param name="VeryHigh">Above it is very high.</param>
/// <param name="SufficientWear">
/// The percent of the period a sensor must be worn for its figures to stand for it, as the 2019 international consensus
/// on time in range sets it; a period worn less has too little data.
/// </param>
public record TenantReviewThresholds(double VeryLow, double Low, double High, double VeryHigh, double SufficientWear)
{
    public const double ConsensusSufficientWear = 70;
}

/// <summary>One person's entry in a <see cref="TenantReviewResponse"/>.</summary>
/// <param name="TenantId">The site the figures are read from.</param>
/// <param name="Slug">The slug of that site.</param>
/// <param name="DisplayName">The name of that site.</param>
/// <param name="Unavailable">Why the caller has no figures for the person. Null when
/// <paramref name="Statistics"/> is set.</param>
/// <param name="Statistics">Null whenever <paramref name="Unavailable"/> is set.</param>
public record TenantReviewPerson(
    Guid TenantId,
    string Slug,
    string DisplayName,
    TenantReviewUnavailable? Unavailable,
    TenantReviewStatistics? Statistics);

/// <summary>
/// A person's figures for the period, as <c>GET /api/v4/statistics/period-comparison</c> states
/// them. Every figure is null when the period holds no glucose readings.
/// </summary>
/// <param name="TimeInRange">Time in each range.</param>
/// <param name="Gmi">Glucose management indicator, a percentage.</param>
/// <param name="CoefficientOfVariation">Coefficient of variation, a percentage.</param>
/// <param name="CgmActivePercent">Percentage of the period the sensor was worn.</param>
/// <param name="Reliability">Whether the period holds enough data for its figures to be reliable.</param>
/// <param name="TimeInRangeChange">Percentage of time in range less that of the previous period, in
/// points. Null when the previous period has no data or its figures are not reliable.</param>
/// <param name="TargetGroup">
/// The population whose consensus targets the figures were judged against, the person's choice; null for the default
/// group (<see cref="TargetGroups.Default"/>), which a roster does not name.
/// </param>
/// <param name="Thresholds">The band edges of the person's target group, which the band figures were measured against.</param>
/// <param name="TimeBelowRange">Percentage of time below the target range, very low included.</param>
/// <param name="TimeVeryLow">Percentage of time very low.</param>
/// <param name="TimeAboveRange">Percentage of time above the target range, very high included.</param>
/// <param name="TimeVeryHigh">Percentage of time very high.</param>
/// <remarks>The four band figures are rounded the same way, so a band never reads lower than the band it holds.</remarks>
/// <param name="Gri">Glycemia Risk Index, 0 to 100.</param>
/// <param name="HourlyProfile">The glucose percentiles of each hour of the day.</param>
/// <param name="LowWear">The sensor was worn for less of the period than <see cref="TenantReviewThresholds.SufficientWear"/>.</param>
public record TenantReviewStatistics(
    TimeInRangePercentages? TimeInRange,
    double? Gmi,
    double? CoefficientOfVariation,
    double? CgmActivePercent,
    StatisticReliability? Reliability,
    double? TimeInRangeChange,
    DiabetesPopulation? TargetGroup,
    TenantReviewThresholds Thresholds,
    double? TimeBelowRange = null,
    double? TimeVeryLow = null,
    double? TimeAboveRange = null,
    double? TimeVeryHigh = null,
    double? Gri = null,
    TenantReviewHourlyProfile? HourlyProfile = null,
    bool LowWear = false);

/// <summary>
/// The glucose percentiles of each hour of the day on the person's own clock, in whole mg/dL, as five lists of 24
/// with midnight first. An hour holds null in every list when it has too few readings for the hourly patterns
/// report to rank it.
/// </summary>
/// <param name="P5">The 5th percentile of each hour.</param>
/// <param name="P25">The 25th percentile of each hour.</param>
/// <param name="P50">The median of each hour.</param>
/// <param name="P75">The 75th percentile of each hour.</param>
/// <param name="P95">The 95th percentile of each hour.</param>
/// <param name="LowestMedianHour">The hour whose median is lowest, the earliest of a tie; null when no hour has one.</param>
/// <param name="HighestP95Hour">The hour whose 95th percentile is highest, the earliest of a tie; null when no hour has one.</param>
/// <param name="LowP5Hours">The hours whose 5th percentile, as stated, is below <see cref="TenantReviewThresholds.Low"/>.</param>
/// <param name="LowMedianHours">The hours whose median, as stated, is below <see cref="TenantReviewThresholds.Low"/>.</param>
public record TenantReviewHourlyProfile(
    IReadOnlyList<int?> P5,
    IReadOnlyList<int?> P25,
    IReadOnlyList<int?> P50,
    IReadOnlyList<int?> P75,
    IReadOnlyList<int?> P95,
    int? LowestMedianHour,
    int? HighestP95Hour,
    IReadOnlyList<int> LowP5Hours,
    IReadOnlyList<int> LowMedianHours);

/// <summary>Why the caller has no figures for a person.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TenantReviewUnavailable>))]
public enum TenantReviewUnavailable
{
    /// <summary>The membership or the credential limits the caller to the last 24 hours.</summary>
    HistoryLimited,

    /// <summary>The caller may not read reports there.</summary>
    NoReportAccess,

    /// <summary>The figures could not be built.</summary>
    Failed,
}
