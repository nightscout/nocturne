using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary><see cref="IDataOverviewReader"/> over <see cref="DataOverviewTables"/> and the tables its totals are read from.</summary>
public sealed class DataOverviewReader(INocturneDbContextFactory contexts, ILogger<DataOverviewReader> logger) : IDataOverviewReader
{
    /// <inheritdoc/>
    public async Task<DataOverviewExtent> ReadExtentAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);

        long? first = null;
        long? last = null;
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in DataOverviewTables.All)
        {
            var (min, max) = await ReadBoundsAsync(table, table.Timestamps(db), ct);
            if (min is { } earliest && (first is null || earliest < first))
                first = earliest;
            if (max is { } latest && (last is null || latest > last))
                last = latest;

            if (table.Sources(db) is { } attributed)
                sources.UnionWith(await ReadSourcesAsync(table, attributed, ct));
        }

        return new DataOverviewExtent
        {
            MinMills = first,
            MaxMills = last,
            DataSources = [.. sources.OrderBy(s => s, StringComparer.OrdinalIgnoreCase)],
        };
    }

    /// <inheritdoc/>
    public async Task<IDataOverviewReads> OpenAsync(CancellationToken ct) => new Reads(await contexts.CreateAsync(ct), logger);

    private async Task<(long? Min, long? Max)> ReadBoundsAsync(
        IDataOverviewTable table, IQueryable<DateTime?> timestamps, CancellationToken ct)
    {
        try
        {
            var min = await timestamps.MinAsync(ct);
            var max = await timestamps.MaxAsync(ct);
            return (min?.ToMills(), max?.ToMills());
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogWarning(ex, "Failed to read the first and last time of {DataType}", table.CountsKey);
            return (null, null);
        }
    }

    private async Task<IReadOnlyList<string>> ReadSourcesAsync(
        IDataOverviewTable table, IQueryable<string> sources, CancellationToken ct)
    {
        try
        {
            return await sources.Distinct().ToListAsync(ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogWarning(ex, "Failed to read the data sources of {DataType}", table.CountsKey);
            return [];
        }
    }

    private sealed class Reads(NocturneDbContext db, ILogger logger) : IDataOverviewReads
    {
        public ValueTask DisposeAsync() => db.DisposeAsync();

        public async Task<IReadOnlyList<DataTypeDayCounts>> CountByDayAsync(
            DataOverviewPeriod period, OverviewDays days, CancellationToken ct)
        {
            var counts = new List<DataTypeDayCounts>();
            foreach (var table in DataOverviewTables.All)
            {
                if (table.TimestampsInRange(db, period.StartUtc, period.EndUtc, period.DataSources) is not { } timestamps)
                    continue;

                try
                {
                    counts.Add(new DataTypeDayCounts(table.CountsKey, await CountAsync(timestamps, days, ct)));
                }
                catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
                {
                    logger.LogWarning(ex, "Failed to count {DataType} by day", table.CountsKey);
                }
            }

            return counts;
        }

        public async Task<IReadOnlyList<OverviewReading>> ReadSensorAsync(DataOverviewPeriod period, CancellationToken ct) =>
            await ReadAsync(await SensorAsync(period, ct), ct);

        public Task<IReadOnlyList<OverviewReading>> ReadMeterAsync(DataOverviewPeriod period, CancellationToken ct) =>
            ReadAsync(Meter(period), ct);

        public async Task<IReadOnlyList<GlucoseDaySum>> SumSensorByDayAsync(
            DataOverviewPeriod period, OverviewDays days, CancellationToken ct) =>
            await SumByDayAsync(await SensorAsync(period, ct), days, ct);

        public Task<IReadOnlyList<GlucoseDaySum>> SumMeterByDayAsync(
            DataOverviewPeriod period, OverviewDays days, CancellationToken ct) =>
            SumByDayAsync(Meter(period), days, ct);

        public async Task<IReadOnlyList<OverviewBolus>> ReadBolusesAsync(
            DataOverviewPeriod period, bool algorithm, CancellationToken ct)
        {
            var boluses = Within(db.Boluses, period).Where(e => e.Insulin > 0);
            boluses = algorithm
                ? boluses.Where(e => e.BolusKind == nameof(BolusKind.Algorithm))
                : boluses.Where(e => e.BolusKind != nameof(BolusKind.Algorithm));
            var rows = await boluses
                .ExcludeDuplicates()
                .Select(e => new { e.Timestamp, e.Insulin, e.BolusType, e.ImmediateInsulin, e.Duration })
                .ToListAsync(ct);
            return
            [
                .. rows.Select(r => new OverviewBolus(
                    r.Timestamp, r.Insulin, Enum.TryParse<BolusType>(r.BolusType, out var type) ? type : null,
                    r.ImmediateInsulin, r.Duration)),
            ];
        }

        public async Task<IReadOnlyList<OverviewCarbs>> ReadCarbsAsync(DataOverviewPeriod period, CancellationToken ct) =>
            await Within(db.CarbIntakes, period)
                .Where(e => e.Carbs > 0)
                .ExcludeDuplicates()
                .Select(e => new OverviewCarbs(e.Timestamp, e.Carbs))
                .ToListAsync(ct);

        private async Task<IQueryable<GlucoseRow>> SensorAsync(DataOverviewPeriod period, CancellationToken ct)
        {
            var readings = Within(db.SensorGlucose, period).Where(e => e.Mgdl > 0 && e.Mgdl <= ValueLimits.GlucoseMgdl);
            if (period.DataSources is not { Length: > 0 })
                readings = readings.Where(e => !e.IsSecondaryStream);

            return readings
                .ExcludeDuplicates()
                .CountedInStatistics(await StatisticsExclusions.ReadAsync(db, ct))
                .Select(e => new GlucoseRow { Timestamp = e.Timestamp, Mgdl = e.Mgdl, OutsideSensorRange = e.OutsideSensorRange });
        }

        private IQueryable<GlucoseRow> Meter(DataOverviewPeriod period) =>
            Within(db.MeterGlucose, period)
                .Where(e => e.Mgdl > 0 && e.Mgdl <= ValueLimits.GlucoseMgdl)
                .Select(e => new GlucoseRow { Timestamp = e.Timestamp, Mgdl = e.Mgdl, OutsideSensorRange = null });

        private static IQueryable<T> Within<T>(IQueryable<T> rows, DataOverviewPeriod period)
            where T : V4TimeSeriesEntityBase
        {
            var (start, end, sources) = period;
            rows = rows.Where(e => e.Timestamp >= start && e.Timestamp < end);
            return sources is { Length: > 0 } ? rows.Where(e => sources.Contains(e.DataSource!)) : rows;
        }

        private static async Task<IReadOnlyList<DayCount>> CountAsync(
            IQueryable<DateTime> timestamps, OverviewDays days, CancellationToken ct)
        {
            if (days.InDatabase is not { } dayOf)
                return [.. (await timestamps.ToListAsync(ct)).GroupBy(days.InMemory).Select(g => new DayCount(g.Key, g.Count()))];

            var counts = await timestamps.GroupBy(dayOf).Select(g => new { Day = g.Key, Count = g.Count() }).ToListAsync(ct);
            return [.. counts.Select(c => new DayCount(DateOnly.FromDateTime(c.Day), c.Count))];
        }

        private static async Task<IReadOnlyList<OverviewReading>> ReadAsync(IQueryable<GlucoseRow> readings, CancellationToken ct) =>
        [
            .. (await readings.ToListAsync(ct)).Select(r =>
                new OverviewReading(r.Timestamp, r.Mgdl, SensorGlucoseWireFields.ParseRangeSide(r.OutsideSensorRange))),
        ];

        /// <summary>
        /// Sums <paramref name="readings"/> in the database where <paramref name="days"/> can name the days there, else here.
        /// </summary>
        private static async Task<IReadOnlyList<GlucoseDaySum>> SumByDayAsync(
            IQueryable<GlucoseRow> readings, OverviewDays days, CancellationToken ct)
        {
            if (days.InDatabase is not { } dayOf)
                return
                [
                    .. (await readings.ToListAsync(ct)).GroupBy(r => days.InMemory(r.Timestamp)).Select(g => new GlucoseDaySum(
                        g.Key, g.Sum(r => r.Mgdl), g.Count(),
                        g.Count(r => r.OutsideSensorRange == BelowRange), g.Count(r => r.OutsideSensorRange == AboveRange))),
                ];

            var reading = Expression.Parameter(typeof(GlucoseRow), "reading");
            var day = Expression.Lambda<Func<GlucoseRow, DateTime>>(
                ReplacingExpressionVisitor.Replace(
                    dayOf.Parameters[0], Expression.Property(reading, nameof(GlucoseRow.Timestamp)), dayOf.Body),
                reading);
            var sums = await readings.GroupBy(day)
                .Select(g => new
                {
                    Day = g.Key,
                    SumMgdl = g.Sum(r => r.Mgdl),
                    Count = g.Count(),
                    Below = g.Count(r => r.OutsideSensorRange == BelowRange),
                    Above = g.Count(r => r.OutsideSensorRange == AboveRange),
                })
                .ToListAsync(ct);
            return [.. sums.Select(s => new GlucoseDaySum(DateOnly.FromDateTime(s.Day), s.SumMgdl, s.Count, s.Below, s.Above))];
        }

        private const string BelowRange = nameof(SensorRangeSide.Below);
        private const string AboveRange = nameof(SensorRangeSide.Above);

        private sealed class GlucoseRow
        {
            public DateTime Timestamp { get; init; }
            public double Mgdl { get; init; }
            public string? OutsideSensorRange { get; init; }
        }
    }
}
