using Nocturne.Core.Contracts.Health;

namespace Nocturne.API.Models;

/// <summary>The sources of steps or heart rate, and which of them a day with several shows.</summary>
public sealed class HealthSourceList
{
    /// <summary>The source a person chose, or null when Nocturne picks one. It can be a source with no records left. The records that
    /// name no source cannot be chosen.</summary>
    public string? Chosen { get; init; }

    /// <summary>
    /// The sources whose newest record the caller sees, in the order a day prefers them (<see cref="HealthSourceOrder"/>).
    /// </summary>
    public required IReadOnlyList<HealthSourceItem> Sources { get; init; }

    /// <summary>
    /// Whether a source is left out of <see cref="Sources"/> because the caller sees only recent records. When false, a
    /// chosen source that is not listed has no records.
    /// </summary>
    public bool LeavesOutOlder { get; init; }
}

/// <summary>A source with stored records of steps or heart rate.</summary>
public sealed class HealthSourceItem
{
    /// <summary>
    /// The name a choice gives the source, or null for the records that name none. It is the data source as stored, and
    /// for records copied from another Nocturne instance also their source there, after a slash.
    /// </summary>
    public string? DataSource { get; init; }

    /// <summary>The source that copied records have on the instance they come from, or null for any others.</summary>
    public string? OriginSource => HealthSourceName.Parse(DataSource).Origin;

    /// <summary>When its newest record was observed.</summary>
    public DateTime Newest { get; init; }

    /// <summary>Whether this is the source that a person chose.</summary>
    public bool IsChosen { get; init; }

    /// <summary>
    /// Whether a day with records of every source shows this one. A day without its records shows the next source that
    /// <see cref="Counts"/>.
    /// </summary>
    public bool IsPreferred { get; init; }

    /// <summary>False when all its records may be running counters, which no total counts, so it never stands for a day.</summary>
    public bool Counts { get; init; }
}
