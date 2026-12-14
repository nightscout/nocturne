using Nocturne.Core.Models;

namespace Nocturne.API.Services.Wrapped;

/// <summary>
/// The dates a Wrapped year covers, both inclusive: 1 December of the year before to 30 November. The period ends
/// the day before its story opens, so a story never changes while it can be read.
/// </summary>
public static class WrappedPeriod
{
    /// <summary>The first local date of the period of <paramref name="year"/>: 1 December of the year before.</summary>
    public static DateOnly FirstDay(int year) => new(year - 1, WrappedCalendar.OpensMonth, 1);

    /// <summary>The last local date of the period of <paramref name="year"/>: 30 November.</summary>
    public static DateOnly LastDay(int year) => new DateOnly(year, WrappedCalendar.OpensMonth, 1).AddDays(-1);
}

/// <summary>
/// Where a local date falls in the Wrapped calendar: from 1 December to 31 January the story of the
/// <see cref="WrappedPeriod"/> that ended on 30 November can be read. The rest of the year has no story.
/// </summary>
/// <param name="Year">The year the story covers, or while closed the year whose window opens next.</param>
/// <param name="Open">Whether a story of <paramref name="Year"/> can be read today.</param>
/// <param name="Final">The period is over, so the story no longer changes. True whenever the story is open.</param>
/// <param name="From">The first local date covered (<see cref="WrappedPeriod.FirstDay"/>).</param>
/// <param name="To">The last local date covered, inclusive (<see cref="WrappedPeriod.LastDay"/>).</param>
/// <param name="OpensOn">1 December of <paramref name="Year"/>.</param>
/// <param name="ClosesOn">31 January after <paramref name="Year"/>, the last day the story can be read.</param>
public sealed record WrappedOpening(
    int Year,
    bool Open,
    bool Final,
    DateOnly From,
    DateOnly To,
    DateOnly OpensOn,
    DateOnly ClosesOn)
{
    /// <summary>
    /// The instants the story reads, <c>[from, to)</c>: from local midnight on <see cref="From"/> to local midnight
    /// after <see cref="To"/>, or to <paramref name="nowUtc"/> while the period is still running.
    /// </summary>
    public (DateTime FromUtc, DateTime ToUtc) Instants(TimeZoneInfo zone, DateTime nowUtc)
    {
        var from = TimeZoneHelper.ConvertTimeToUtc(From.ToDateTime(TimeOnly.MinValue), zone);
        var end = TimeZoneHelper.ConvertTimeToUtc(To.AddDays(1).ToDateTime(TimeOnly.MinValue), zone);
        return (from, Final || end <= nowUtc ? end : nowUtc);
    }
}

/// <summary>The Wrapped calendar in the tenant's zone, read off <see cref="TimeProvider"/>.</summary>
public sealed class WrappedCalendar(TimeProvider time)
{
    public const int OpensMonth = 12;
    public const int ClosesMonth = 1;

    public DateTime UtcNow => time.GetUtcNow().UtcDateTime;

    public DateOnly Today(TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone).DateTime);

    public WrappedOpening Now(TimeZoneInfo zone) => On(Today(zone));

    /// <summary>The opening on local date <paramref name="today"/>.</summary>
    public static WrappedOpening On(DateOnly today) => today.Month switch
    {
        OpensMonth => Of(today.Year, open: true),
        ClosesMonth => Of(today.Year - 1, open: true),
        _ => Of(today.Year, open: false),
    };

    private static WrappedOpening Of(int year, bool open) =>
        new(year, open, open, WrappedPeriod.FirstDay(year), WrappedPeriod.LastDay(year),
            new DateOnly(year, OpensMonth, 1), new DateOnly(year + 1, ClosesMonth, 31));
}
