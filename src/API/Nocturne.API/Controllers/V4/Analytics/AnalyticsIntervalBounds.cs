using Nocturne.API.Controllers.V4.Base;

namespace Nocturne.API.Controllers.V4.Analytics;

/// <summary>The sampling interval, in minutes, the analytics timeline and chart reads accept.</summary>
public static class AnalyticsIntervalBounds
{
    public const int MinMinutes = 1;
    public const int MaxMinutes = 60;

    /// <summary>The most steps a series is computed at: the longest range at the default interval of five minutes.</summary>
    public const int MaxSteps = V4ReadLimits.MaxDateSpanDays * 24 * 60 / 5;
}
