namespace Nocturne.API.Services.Wrapped;

/// <summary>The bounds of the year-in-review reads and the story cache.</summary>
/// <remarks>
/// The story reads one calendar year in one request, which <c>V4ReadLimits.MaxAnalyticsSpanDays</c> (a report
/// range) does not allow; these bounds are the feature's own and widen nothing else.
/// </remarks>
public static class WrappedLimits
{
    /// <summary>The longest window a story reads: a leap year.</summary>
    public const int MaxReadSpanDays = 366;

    /// <summary>The span one database read of the readings covers; a year is read in pieces of it.</summary>
    public const int ReadPieceDays = 31;

    /// <summary>Rows one page of readings holds.</summary>
    public const int ReadPageRows = 50_000;

    /// <summary>
    /// The most readings a story holds: a sensor that reads each minute for <see cref="MaxReadSpanDays"/> days,
    /// with a day to spare. A read that passes it is cut there; the story counts what it holds.
    /// </summary>
    public const int MaxReadings = (MaxReadSpanDays + 1) * 24 * 60;

    /// <summary>Readings a window needs before availability says there is a story to tell (a week at five minutes).</summary>
    public const int MinimumReadings = 7 * 288;

    /// <summary>Days with readings over at least half the day a story needs.</summary>
    public const int MinimumDaysWithData = 7;

    /// <summary>How long a composed story is kept, per tenant, reader partition and the key's parts.</summary>
    public static readonly TimeSpan StoryLifetime = TimeSpan.FromHours(6);

    /// <summary>The first segment of every story cache key.</summary>
    public const string CacheFamily = "wrapped";
}
