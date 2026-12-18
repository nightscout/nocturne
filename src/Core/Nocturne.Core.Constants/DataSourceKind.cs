using System.Text.Json.Serialization;

namespace Nocturne.Core.Constants;

/// <summary>
/// What a data source with no brand name is. One member per source, not per family, because the web
/// words each one apart ("MongoDB import", "CSV import"). The words are the web's, so they can be
/// translated.
/// </summary>
/// <seealso cref="DataSourceNames.Kinds"/>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DataSourceKind
{
    /// <inheritdoc cref="DataSources.ManualEntry"/>
    ManualEntry,

    /// <inheritdoc cref="DataSources.Careportal"/>
    Careportal,

    /// <inheritdoc cref="DataSources.ApiClient"/>
    ApiClient,

    /// <inheritdoc cref="DataSources.MongoDbImport"/>
    MongoDbImport,

    /// <inheritdoc cref="DataSources.NightscoutApiImport"/>
    NightscoutApiImport,

    /// <inheritdoc cref="DataSources.CsvImport"/>
    CsvImport,

    /// <inheritdoc cref="DataSources.TidepoolImport"/>
    TidepoolImport,

    /// <inheritdoc cref="DataSources.System"/>
    System,

    /// <inheritdoc cref="DataSources.WebSocket"/>
    WebSocket,

    /// <inheritdoc cref="DataSources.Tracker"/>
    Tracker,

    /// <inheritdoc cref="DataSources.SensorSessionInference"/>
    SensorSessionInference,

    /// <inheritdoc cref="DataSources.DemoService"/>
    Demo,

    /// <inheritdoc cref="DataSources.Testing"/>
    Testing,

    /// <inheritdoc cref="DataSources.Unknown"/>
    Unknown,
}
