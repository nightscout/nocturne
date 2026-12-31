using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Constants;

namespace Nocturne.Connectors.NocturneRemote.Configurations;

[ConnectorRegistration(
    "NocturneRemote",
    ServiceNames.NocturneRemoteConnector,
    "NOCTURNE_REMOTE",
    "ConnectSource.NocturneRemote",
    DataSources.NocturneRemoteConnector,
    "nocturne",
    ConnectorCategory.Sync,
    "Import data from a remote Nocturne instance",
    "Nocturne Remote",
    Manufacturer = null, Relay = true,
    LegacyEnvironmentPrefix = "NOCTURNEREMOTE",
    LegacyIdPrefix = "nocturneremote",
    SupportsHistoricalSync = true,
    SupportsManualSync = true,
    SupportedDataTypes = [
        SyncDataType.Glucose,
        SyncDataType.ManualBG,
        SyncDataType.Boluses,
        SyncDataType.TempBasals,
        SyncDataType.BasalInjections,
        SyncDataType.CarbIntake,
        SyncDataType.BolusCalculations,
        SyncDataType.Notes,
        SyncDataType.DeviceEvents,
        SyncDataType.StateSpans,
        SyncDataType.Profiles,
        SyncDataType.DeviceStatus,
        SyncDataType.Activity,
        SyncDataType.Food,
        SyncDataType.HeartRate,
        SyncDataType.Sleep,
        SyncDataType.PatientInsulins,
        SyncDataType.PatientDevices
    ]
)]
public class NocturneRemoteConnectorConfiguration : BaseConnectorConfiguration
{
    public NocturneRemoteConnectorConfiguration()
    {
        ConnectSource = ConnectSource.NocturneRemote;
    }

    /// <summary>
    ///     Remote Nocturne instance base URL.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.Url, Required = true, Format = "uri")]
    public string Url { get; set; } = string.Empty;

    /// <summary>
    ///     Direct grant bearer token for the remote instance.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.AccessToken, Required = true, Secret = true, SentInHeader = true)]
    public string AccessToken { get; set; } = string.Empty;

    /// <summary>
    ///     Page size for paginated V4 API requests.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.MaxCount, DefaultValue = "500", MinValue = 50, MaxValue = 5000)]
    public int MaxCount { get; set; } = 500;

    [ConnectorProperty(ConnectorPropertyKey.SyncHeartRate, DefaultValue = "true")]
    public bool SyncHeartRate { get; set; } = true;

    [ConnectorProperty(ConnectorPropertyKey.SyncSleep, DefaultValue = "true")]
    public bool SyncSleep { get; set; } = true;

    /// <summary>
    ///     <inheritdoc cref="ConnectorUrl.ResolveBase" path="/summary"/> A method, not a property,
    ///     so the configuration loader's JSON clone neither carries it nor trips its guard on a
    ///     half-filled configuration.
    /// </summary>
    public string ResolveBaseUrl() => ConnectorUrl.ResolveBase(Url, ConnectorName);
}
