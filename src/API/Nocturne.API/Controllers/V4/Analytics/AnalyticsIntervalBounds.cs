namespace Nocturne.API.Controllers.V4.Analytics;

/// <summary>The sampling interval, in minutes, the analytics timeline and chart reads accept.</summary>
public static class AnalyticsIntervalBounds
{
    public const int MinMinutes = 1;
    public const int MaxMinutes = 60;
}
