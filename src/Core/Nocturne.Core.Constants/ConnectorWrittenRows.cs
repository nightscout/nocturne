namespace Nocturne.Core.Constants;

/// <summary>
/// How a stored record tells that a connector wrote it: a data source ending in
/// <see cref="DataSourceSuffix"/>, or a legacy id that starts with the prefix the connector builds its keys from
/// (its declared <c>LegacyIdPrefix</c>, which is its data source id when none is declared).
/// </summary>
/// <remarks>
/// A connector stores the halves of one meal under one correlation id and different legacy ids, so records
/// of one correlation id with different legacy ids are linked on purpose when a connector wrote any of them.
/// </remarks>
public static class ConnectorWrittenRows
{
    /// <summary>What every connector data source id ends with.</summary>
    public const string DataSourceSuffix = "-connector";

    /// <summary>
    /// The legacy id prefixes connectors declare, which differ from their data source ids. A connector that
    /// declares none keys its records by its data source id, which ends in <see cref="DataSourceSuffix"/>.
    /// </summary>
    public static readonly IReadOnlyList<string> DeclaredLegacyIdPrefixes =
        ["carelink", "dexcom", "eversense", "libre", "glooko", "mylife", "tandem", "tidepool", "twiist"];

    /// <summary>
    /// The SQL condition, over a table's data source and legacy id columns, that holds for a record a connector
    /// wrote. Both columns are plain snake_case identifiers.
    /// </summary>
    public static string SqlPredicate(string dataSourceColumn = "data_source", string legacyIdColumn = "legacy_id") =>
        $"(coalesce({dataSourceColumn} LIKE '%{DataSourceSuffix}', false) "
        + $"OR coalesce({legacyIdColumn} ~ '^([a-z0-9-]+{DataSourceSuffix}|{string.Join('|', DeclaredLegacyIdPrefixes)})_', false))";
}
