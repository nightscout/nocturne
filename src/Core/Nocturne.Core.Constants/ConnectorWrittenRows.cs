namespace Nocturne.Core.Constants;

/// <summary>
/// How a stored record tells that it is linked to its correlation id on purpose by the connector that wrote it,
/// and so is no batch damage: its legacy id starts with a prefix built through <c>ConnectorLegacyIds</c>
/// (Glooko, MyLife, Tandem and Tidepool pair a meal's halves that way), or the Nocturne Remote connector
/// wrote it through its V4 crawl, which keeps the remote's correlation id and each row's id as its legacy id
/// (<see cref="NocturneRemoteCrawledTables"/>).
/// </summary>
/// <remarks>
/// A data source ending in <c>-connector</c> is no sign: the Nightscout connector, and the Nocturne Remote
/// connector's device statuses, feed the legacy batch decomposers under such a source and keep Mongo ids as
/// legacy ids, so their batch-wide ids are damage. The Nocturne Remote data source counts only in the tables its
/// V4 crawl writes, not the snapshot tables, which come from its legacy batch path.
/// </remarks>
public static class ConnectorWrittenRows
{
    /// <summary>
    /// The legacy id prefixes connectors declare, which differ from their data source ids. A connector that
    /// declares none keys its records by its data source id, which ends in <c>-connector</c>.
    /// </summary>
    public static readonly IReadOnlyList<string> DeclaredLegacyIdPrefixes =
        ["carelink", "dexcom", "eversense", "libre", "glooko", "glookoxt", "mylife", "nocturneremote", "tandem", "tidepool", "twiist"];

    /// <summary>The tables the Nocturne Remote connector's V4 crawl writes.</summary>
    public static readonly IReadOnlyList<string> NocturneRemoteCrawledTables =
    [
        "sensor_glucose", "bg_checks", "boluses", "temp_basals", "carb_intakes", "bolus_calculations", "notes", "device_events",
    ];

    /// <summary>The SQL condition, over a legacy id column, that holds for a key built through <c>ConnectorLegacyIds</c>.</summary>
    public static string SqlKeyPrefixPredicate(string legacyIdColumn = "legacy_id") =>
        $"coalesce({legacyIdColumn} ~ '^([a-z0-9-]+-connector|{string.Join('|', DeclaredLegacyIdPrefixes)})_', false)";

    /// <summary>The SQL condition, over a data source column, that holds for a row of the Nocturne Remote connector's V4 crawl.</summary>
    public static string SqlRemoteDataSourcePredicate(string dataSourceColumn = "data_source") =>
        $"coalesce({dataSourceColumn} = '{DataSources.NocturneRemoteConnector}', false)";

    /// <summary>
    /// The SQL condition that holds for a row of <paramref name="table"/> linked on purpose. The Nocturne Remote
    /// data source counts only in <see cref="NocturneRemoteCrawledTables"/>.
    /// </summary>
    public static string SqlPredicate(string table, string dataSourceColumn = "data_source", string legacyIdColumn = "legacy_id") =>
        NocturneRemoteCrawledTables.Contains(table)
            ? $"({SqlKeyPrefixPredicate(legacyIdColumn)} OR {SqlRemoteDataSourcePredicate(dataSourceColumn)})"
            : SqlKeyPrefixPredicate(legacyIdColumn);
}
