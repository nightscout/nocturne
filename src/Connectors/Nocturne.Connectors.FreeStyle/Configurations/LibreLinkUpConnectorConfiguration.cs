using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Constants;

namespace Nocturne.Connectors.FreeStyle.Configurations;

/// <summary>
///     Configuration specific to LibreLinkUp connector
/// </summary>
[ConnectorRegistration(
    "LibreLinkUp",
    ServiceNames.LibreConnector,
    "LIBRE",
    "ConnectSource.LibreLinkUp",
    DataSources.LibreConnector,
    "libre",
    ConnectorCategory.Cgm,
    "Connect to LibreView for CGM data",
    "FreeStyle Libre",
    Manufacturer = "abbott", Relay = false,
    SupportsHistoricalSync = false,
    SupportsManualSync = true,
    SupportedDataTypes = [SyncDataType.Glucose, SyncDataType.DeviceEvents],
    SensorReadingIntervalSeconds = 300,
    LegacyIdPrefix = "libre"
)]
public class LibreLinkUpConnectorConfiguration : BaseConnectorConfiguration
{
    public LibreLinkUpConnectorConfiguration()
    {
        ConnectSource = ConnectSource.LibreLinkUp;
    }

    /// <summary>
    ///     LibreLinkUp username
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.Username, Required = true)]
    public string Username { get; set; } = string.Empty;

    /// <summary>
    ///     LibreLinkUp password
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.Password, Required = true, Secret = true)]
    public string Password { get; set; } = string.Empty;

    /// <summary>
    ///     LibreLinkUp region
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.Region, DefaultValue = "EU", AllowedValues = ["EU", "EU2", "US", "AE", "AP", "AU", "CA", "DE", "FR", "JP"])]
    public string Region { get; set; } = "EU";

    /// <summary>
    ///     The person to read, by LibreLinkUp's id. Needed when the account follows several people; empty reads
    ///     the only one it follows.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.PatientId, ListsPeople = true)]
    public string PatientId { get; set; } = string.Empty;
}
