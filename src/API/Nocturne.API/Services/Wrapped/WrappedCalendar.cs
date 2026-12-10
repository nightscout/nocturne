using Nocturne.Core.Models;

namespace Nocturne.API.Services.Wrapped;

/// <summary>
/// Where a local date falls in the Wrapped calendar: from 1 December the year to date is open, and from
/// 1 to 31 January the whole of the year before is, final. The rest of the year has no story.
/// </summary>
/// <param name="Year">The year the story covers, or while closed the year whose window opens next.</param>
/// <param name="Open">Whether a story of <paramref name="Year"/> can be read today.</param>
/// <param name="Final">The whole year is over, so the story no longer changes.</param>
/// <param name="From">1 January of <paramref name="Year"/>.</param>
/// <param name="To">The last local date covered, inclusive: today in December, 31 December once final.</param>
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
    /// The instants the story reads, <c>[from, to)</c>: from local midnight on 1 January to local midnight
    /// after <see cref="To"/>, or to <paramref name="nowUtc"/> while the year is still running.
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
    public const int FinalMonth = 1;

    public DateTime UtcNow => time.GetUtcNow().UtcDateTime;

    public DateOnly Today(TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone).DateTime);

    public WrappedOpening Now(TimeZoneInfo zone) => On(Today(zone));

    /// <summary>The opening on local date <paramref name="today"/>.</summary>
    public static WrappedOpening On(DateOnly today) => today.Month switch
    {
        OpensMonth => Of(today.Year, open: true, final: false, to: today),
        FinalMonth => Of(today.Year - 1, open: true, final: true, to: new DateOnly(today.Year - 1, 12, 31)),
        _ => Of(today.Year, open: false, final: false, to: new DateOnly(today.Year, 12, 31)),
    };

    private static WrappedOpening Of(int year, bool open, bool final, DateOnly to) =>
        new(year, open, final, new DateOnly(year, 1, 1), to, new DateOnly(year, OpensMonth, 1), new DateOnly(year + 1, FinalMonth, 31));
}
