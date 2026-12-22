using Nocturne.Core.Models;

namespace Nocturne.API.Models.Responses;

/// <summary>How long a sensor, site, reservoir or pump battery lasts before the next one, on average.</summary>
public sealed class DeviceRenewalInterval
{
    /// <summary>What is changed.</summary>
    public LegacyConsumableKind Renewal { get; init; }

    /// <summary>
    /// The average elapsed days between one change and the next, not rounded. An interval longer than twice
    /// the median one is a pause in logging and is left out. Null when the range holds fewer than two
    /// changes, and for a caller limited to the last 24 hours.
    /// </summary>
    public double? AverageDays { get; init; }

    /// <summary>The number of intervals the average is over.</summary>
    public int IntervalCount { get; init; }
}
