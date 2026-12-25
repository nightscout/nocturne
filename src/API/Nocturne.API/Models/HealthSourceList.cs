using Nocturne.Core.Contracts.Health;

namespace Nocturne.API.Models;

/// <summary>The sources of steps or heart rate, and which of them a day with several shows.</summary>
public sealed class HealthSourceList
{
    /// <summary>The source a person chose, or null when Nocturne picks one. It can be a source with no records left.</summary>
    public string? Chosen { get; init; }

    /// <summary>
    /// The source a day shows when every source has records for it. Null when none has a record that counts. A day
    /// without records of this source shows the next one of <see cref="Sources"/>.
    /// </summary>
    public string? Preferred { get; init; }

    /// <summary>Every source with stored records, in the order a day prefers them (<see cref="HealthSourceOrder"/>).</summary>
    public required IReadOnlyList<HealthSourceItem> Sources { get; init; }
}

/// <summary>A source with stored records of steps or heart rate.</summary>
public sealed class HealthSourceItem
{
    /// <summary>The source as stored, or null for the records that name none.</summary>
    public string? DataSource { get; init; }

    /// <summary>When its newest record was observed.</summary>
    public DateTime Newest { get; init; }

    /// <summary>False when all its records may be running counters, which no total counts, so it never stands for a day.</summary>
    public bool Counts { get; init; }
}
