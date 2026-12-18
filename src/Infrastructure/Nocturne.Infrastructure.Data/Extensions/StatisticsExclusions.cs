using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The live <see cref="StateSpanCategory.DataExclusion"/> spans whose readings a statistics read leaves out
/// (<see cref="SensorGlucoseQueryExtensions.CountedInStatistics"/>), read before the readings.
/// </summary>
/// <remarks>
/// A span covers <c>[start, end)</c>, as <c>IntervalSet.Contains</c> reads it for posted readings, and an open
/// span covers everything after its start. The spans are read under the caller's row level security, which
/// shows them to a public share that may read the readings
/// (<see cref="Core.Models.Authorization.ShareDataCategories.PartlySharedTables"/>), so a share's statistics
/// are the owner's. A reader limited to recent history sees every span that reaches into its window.
/// <para>
/// On PostgreSQL a reading is under a span when more spans have started by its time than have ended, each
/// count a binary search of the sorted bounds (<c>width_bucket</c>). A lookup of the spans per reading walks
/// every earlier span of the tenant: the bound that would stop it is arithmetic on the reading's time, which
/// is not leakproof, so row level security keeps it out of the index condition, and a year of readings costs
/// seconds. SQLite has no <c>width_bucket</c> and looks the spans up per reading.
/// </para>
/// </remarks>
public sealed class StatisticsExclusions
{
    private const string DataExclusion = nameof(StateSpanCategory.DataExclusion);

    private readonly IQueryable<StateSpanEntity>? _spans;
    private readonly DateTime[] _starts = [];
    private readonly DateTime[] _ends = [];

    private StatisticsExclusions(IQueryable<StateSpanEntity> spans) => _spans = spans;

    private StatisticsExclusions(DateTime[] starts, DateTime[] ends) => (_starts, _ends) = (starts, ends);

    /// <summary>The spans <paramref name="db"/>'s reader sees.</summary>
    public static async Task<StatisticsExclusions> ReadAsync(NocturneDbContext db, CancellationToken ct)
    {
        var live = Live(db.StateSpans);
        if (!db.Database.IsNpgsql())
            return new(live);

        var spans = await live.Select(s => new { s.StartTimestamp, s.EndTimestamp }).ToListAsync(ct);
        return new(
            [.. spans.Select(s => s.StartTimestamp).Order()],
            [.. spans.Where(s => s.EndTimestamp != null).Select(s => s.EndTimestamp!.Value).Order()]);
    }

    /// <summary>The spans of <paramref name="spans"/>, looked up per reading.</summary>
    internal static StatisticsExclusions Over(IQueryable<StateSpanEntity> spans) => new(Live(spans));

    internal IQueryable<SensorGlucoseEntity> Apply(IQueryable<SensorGlucoseEntity> query)
    {
        if (_spans is { } spans)
            return query.Where(e => !spans.Any(s =>
                s.StartTimestamp <= e.Timestamp && (s.EndTimestamp == null || s.EndTimestamp > e.Timestamp)));
        if (_starts.Length == 0)
            return query;

        var (starts, ends) = (_starts, _ends);
        return query.Where(e => AtOrBefore(e.Timestamp, starts) <= AtOrBefore(e.Timestamp, ends));
    }

    /// <summary>
    /// The spans that cover some time. A span that ends before it starts covers none, and counted would cancel
    /// another span's start.
    /// </summary>
    internal static IQueryable<StateSpanEntity> Live(IQueryable<StateSpanEntity> spans) =>
        spans.ExcludeDuplicates().Where(s => s.Category == DataExclusion
            && (s.EndTimestamp == null || s.EndTimestamp > s.StartTimestamp));

    /// <summary>How many of the ascending <paramref name="bounds"/> are at or before <paramref name="timestamp"/> (<c>width_bucket</c>).</summary>
    public static int AtOrBefore(DateTime timestamp, DateTime[] bounds) =>
        throw new InvalidOperationException($"{nameof(StatisticsExclusions)}.{nameof(AtOrBefore)} runs only inside a database query.");

    internal static void Register(ModelBuilder modelBuilder) =>
        modelBuilder.HasDbFunction(typeof(StatisticsExclusions).GetMethod(nameof(AtOrBefore))!)
            .HasTranslation(args => new SqlFunctionExpression(
                "width_bucket",
                args,
                nullable: true,
                argumentsPropagateNullability: [true, true],
                typeof(int),
                typeMapping: null));
}
