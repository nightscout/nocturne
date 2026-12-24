using Nocturne.Core.Models.Connectors;

namespace Nocturne.Core.Models;

/// <summary>
/// Statistics for a data source's data in the database, with per-type breakdowns.
/// The breakdowns hold every type; the named totals hold sensor glucose, the treatment types and state spans.
/// </summary>
/// <param name="LastOtherTime">The latest time among the types with no named total.</param>
/// <seealso cref="Entry"/>
/// <seealso cref="Treatment"/>
/// <seealso cref="StateSpan"/>
public record DataSourceStats(
    string DataSource,
    long TotalEntries,
    int EntriesLast24Hours,
    DateTime? LastEntryTime,
    DateTime? FirstEntryTime,
    long TotalTreatments,
    int TreatmentsLast24Hours,
    DateTime? LastTreatmentTime,
    DateTime? FirstTreatmentTime,
    long TotalStateSpans,
    int StateSpansLast24Hours,
    DateTime? LastStateSpanTime,
    DateTime? FirstStateSpanTime,
    Dictionary<string, long> TypeBreakdown,
    Dictionary<string, int> TypeBreakdownLast24Hours,
    DateTime? LastOtherTime = null
)
{
    /// <summary>The statistics of a data source with no rows.</summary>
    public static DataSourceStats Empty(string dataSource) =>
        new(dataSource, 0, 0, null, null, 0, 0, null, null, 0, 0, null, null, [], []);

    /// <summary>
    /// Total items across all tables (legacy + V4) from this data source.
    /// Uses TypeBreakdown which already combines legacy and V4 counts.
    /// </summary>
    public long TotalItems => TypeBreakdown.Count > 0
        ? TypeBreakdown.Values.Sum()
        : TotalEntries + TotalTreatments + TotalStateSpans;

    /// <summary>Whether a glucose reading, of a sensor or a meter, or a treatment has ever arrived.</summary>
    public bool HasGlucoseOrTreatment =>
        TotalEntries > 0 || TotalTreatments > 0 || TypeBreakdown.GetValueOrDefault(SourceDataTypes.ManualBG) > 0;

    /// <summary>
    /// Total items in the last 24 hours across all tables (legacy + V4)
    /// </summary>
    public int ItemsLast24Hours => TypeBreakdownLast24Hours.Count > 0
        ? TypeBreakdownLast24Hours.Values.Sum()
        : EntriesLast24Hours + TreatmentsLast24Hours + StateSpansLast24Hours;

    /// <summary>
    /// Most recent item time of any type
    /// </summary>
    public DateTime? LastItemTime
    {
        get
        {
            var times = new[] { LastEntryTime, LastTreatmentTime, LastStateSpanTime, LastOtherTime }
                .Where(t => t.HasValue)
                .ToArray();

            return times.Length > 0 ? times.Max() : null;
        }
    }
};
