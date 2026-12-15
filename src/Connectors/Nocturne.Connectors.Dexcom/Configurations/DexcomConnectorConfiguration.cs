using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Services;

namespace Nocturne.Connectors.Dexcom.Configurations;

/// <summary>
///     Configuration specific to Dexcom Share connector
/// </summary>
[ConnectorRegistration(
    "Dexcom",
    ServiceNames.DexcomConnector,
    "DEXCOM",
    "ConnectSource.Dexcom",
    DataSources.DexcomConnector,
    "dexcom",
    ConnectorCategory.Cgm,
    "Connect to Dexcom Share or Clarity",
    "Dexcom",
    Manufacturer = "dexcom", Relay = false,
    SupportsHistoricalSync = true,
    // Share serves only the last day of readings.
    HistoryReachUnit = HistoryReachUnit.Days,
    HistoryReachAmount = 1,
    SupportsManualSync = true,
    SupportedDataTypes = [SyncDataType.Glucose],
    SensorReadingIntervalSeconds = 300,
    LegacyIdPrefix = "dexcom"
)]
public class DexcomConnectorConfiguration : BaseConnectorConfiguration
{
    public DexcomConnectorConfiguration()
    {
        ConnectSource = ConnectSource.Dexcom;
    }

    /// <summary>
    ///     Dexcom Share username
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.Username, Required = true)]
    public string Username { get; init; } = string.Empty;

    /// <summary>
    ///     Dexcom Share password
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.Password, Required = true, Secret = true)]
    public string Password { get; init; } = string.Empty;

    /// <summary>
    ///     Dexcom server region (US or EU)
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.Server, DefaultValue = "US", AllowedValues = ["US", "EU"])]
    public string Server { get; init; } = "US";
}
