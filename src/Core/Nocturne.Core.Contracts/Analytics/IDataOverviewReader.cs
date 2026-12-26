using System.Linq.Expressions;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.Analytics;

/// <summary>
/// The stored records behind the data overview, as the request's reader sees them: a public share reads only the
/// categories it was granted.
/// </summary>
public interface IDataOverviewReader
{
    /// <summary>
    /// The earliest and latest time, and the data sources, of every table the overview covers. A table that cannot be
    /// read is logged and left out.
    /// </summary>
    Task<DataOverviewExtent> ReadExtentAsync(CancellationToken ct);

    /// <summary>Opens the reads of one report, which share a database context and so run one after the other.</summary>
    Task<IDataOverviewReads> OpenAsync(CancellationToken ct);
}

/// <summary>
/// The reads of one report. Each takes the half-open UTC interval of <see cref="DataOverviewPeriod"/> and leaves out the
/// copies that deduplication marked. A failed read throws, except in <see cref="CountByDayAsync"/>.
/// </summary>
public interface IDataOverviewReads : IAsyncDisposable
{
    /// <summary>
    /// How many records of each type fall on each day, in the order the counts are served. A type that is not attributed
    /// to a data source is left out when the period names sources, and a table that cannot be read is logged and left out.
    /// </summary>
    Task<IReadOnlyList<DataTypeDayCounts>> CountByDayAsync(DataOverviewPeriod period, OverviewDays days, CancellationToken ct);

    /// <summary>
    /// The CGM readings statistics count, of one stream: with no source asked for, the canonical one, since two CGMs worn
    /// together are one person's glucose. The sources asked for are read as they are, because all of a source's readings
    /// may be of the secondary stream.
    /// </summary>
    Task<IReadOnlyList<OverviewReading>> ReadSensorAsync(DataOverviewPeriod period, CancellationToken ct);

    Task<IReadOnlyList<OverviewReading>> ReadMeterAsync(DataOverviewPeriod period, CancellationToken ct);

    /// <summary><see cref="ReadSensorAsync"/>, summed by day.</summary>
    Task<IReadOnlyList<GlucoseDaySum>> SumSensorByDayAsync(DataOverviewPeriod period, OverviewDays days, CancellationToken ct);

    /// <summary><see cref="ReadMeterAsync"/>, summed by day.</summary>
    Task<IReadOnlyList<GlucoseDaySum>> SumMeterByDayAsync(DataOverviewPeriod period, OverviewDays days, CancellationToken ct);

    /// <summary>The boluses of <see cref="BolusKind.Algorithm"/>, or every other one.</summary>
    Task<IReadOnlyList<OverviewBolus>> ReadBolusesAsync(DataOverviewPeriod period, bool algorithm, CancellationToken ct);

    Task<IReadOnlyList<OverviewCarbs>> ReadCarbsAsync(DataOverviewPeriod period, CancellationToken ct);
}

/// <param name="StartUtc">The first instant read.</param>
/// <param name="EndUtc">The first instant past the period.</param>
/// <param name="DataSources">The sources to read; null or empty reads every one.</param>
public readonly record struct DataOverviewPeriod(DateTime StartUtc, DateTime EndUtc, string[]? DataSources);

/// <summary>The caller's rule for the local day of a UTC time, so that a read can group by it.</summary>
/// <param name="InDatabase">The rule as a query expression, or null when it has none and rows are grouped after the read.</param>
/// <param name="InMemory">The same rule for one time.</param>
public sealed record OverviewDays(Expression<Func<DateTime, DateTime>>? InDatabase, Func<DateTime, DateOnly> InMemory);

/// <summary>What <see cref="IDataOverviewReader.ReadExtentAsync"/> reads.</summary>
public sealed class DataOverviewExtent
{
    public long? MinMills { get; init; }
    public long? MaxMills { get; init; }
    public string[] DataSources { get; init; } = [];
}

public sealed record DataTypeDayCounts(string DataType, IReadOnlyList<DayCount> Days);

public readonly record struct DayCount(DateOnly Day, int Count);

public readonly record struct OverviewReading(DateTime Timestamp, double Mgdl, SensorRangeSide? OutsideSensorRange);

/// <summary>
/// The readings of one day. <paramref name="Below"/> and <paramref name="Above"/> are how many of them were past the low
/// and the high end of the sensor's range.
/// </summary>
public sealed record GlucoseDaySum(DateOnly Day, double SumMgdl, int Count, int Below, int Above);

/// <summary>What a day's insulin total reads of a bolus. <paramref name="Type"/> is null when the stored one is not a type.</summary>
public sealed record OverviewBolus(
    DateTime Timestamp, double Insulin, BolusType? Type, double? ImmediateInsulin, double? Duration);

public readonly record struct OverviewCarbs(DateTime Timestamp, double Carbs);
