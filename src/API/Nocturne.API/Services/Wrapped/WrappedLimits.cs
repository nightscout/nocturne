namespace Nocturne.API.Services.Wrapped;

/// <summary>The bounds of the year-in-review reads and the story cache.</summary>
/// <remarks>
/// The story reads one year (<see cref="WrappedPeriod"/>) in one request, which <c>V4ReadLimits.MaxAnalyticsSpanDays</c> (a report
/// range) does not allow; these bounds are the feature's own and widen nothing else.
/// </remarks>
public static class WrappedLimits
{
    /// <summary>The longest window a story reads: a year that holds 29 February.</summary>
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

    /// <summary>How long a composed story is kept, per tenant, reader partition and the key's parts.</summary>
    public static readonly TimeSpan StoryLifetime = TimeSpan.FromHours(1);

    /// <summary>How long whether a tenant's window has enough data is kept, per local date and zone.</summary>
    public static readonly TimeSpan AvailabilityLifetime = TimeSpan.FromHours(1);

    /// <summary>
    /// The reads a story runs at once. Each holds a pooled connection, and a story on 1 December is opened by many
    /// people at the same time.
    /// </summary>
    public const int MaxConcurrentReads = 4;

    /// <summary>The first segment of every story cache key.</summary>
    public const string CacheFamily = "wrapped";
}
