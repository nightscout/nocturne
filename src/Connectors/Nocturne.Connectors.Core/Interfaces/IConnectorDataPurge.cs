using Nocturne.Core.Contracts.Audit;

namespace Nocturne.Connectors.Core.Interfaces;

/// <summary>
///     Describes and removes the records a connector wrote that the source purge and the source filters of
///     discovery and the summary do not reach: those that carry no data source id, and sleep sessions.
/// </summary>
public interface IConnectorDataPurge
{
    /// <summary>The connector name the purge covers, matched without regard to case.</summary>
    string ConnectorName { get; }

    /// <summary>
    ///     Counts the current tenant's records the purge would delete, by data type: those from
    ///     <paramref name="since"/> on, or all of them when it is null.
    /// </summary>
    Task<IReadOnlyList<ConnectorRecordStats>> DescribeAsync(
        DateTime? since, DateTime last24Hours, CancellationToken ct);

    /// <summary>
    ///     Deletes the current tenant's records as the source purge does: attributed to
    ///     <paramref name="auditContext"/>, so no sync re-imports them, unless
    ///     <paramref name="allowReimport"/> releases them and resets the connector's sync position.
    ///     Returns the deleted counts by data type. <paramref name="from"/> leaves the records from before it, for a
    ///     purge of a part of the connector's records; a purge that cannot tell them throws.
    /// </summary>
    Task<IReadOnlyDictionary<string, long>> PurgeAsync(
        bool allowReimport, IAuditContext auditContext, DateTime? from, CancellationToken ct);
}

/// <summary>One data type's records of a connector, as counted by <see cref="IConnectorDataPurge.DescribeAsync"/>.</summary>
/// <remarks>A record dated ahead, such as a meal planned for later, is not the latest.</remarks>
public sealed record ConnectorRecordStats(
    string DataType, long Count, int CountLast24Hours, DateTime? Latest, DateTime? Oldest);
