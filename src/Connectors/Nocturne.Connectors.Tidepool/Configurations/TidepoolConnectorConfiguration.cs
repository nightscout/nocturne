using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Constants;

namespace Nocturne.Connectors.Tidepool.Configurations;

[ConnectorRegistration(
    "Tidepool",
    ServiceNames.TidepoolConnector,
    "TIDEPOOL",
    "ConnectSource.Tidepool",
    DataSources.TidepoolConnector,
    "tidepool",
    ConnectorCategory.Sync,
    "Sync glucose, treatment, and profile data from Tidepool",
    "Tidepool",
    Manufacturer = null, Relay = true,
    SupportsHistoricalSync = true,
    SupportsManualSync = true,
    RefusalIsUnproven = true,
    DefaultActiveThresholdMinutes = 180,
    DefaultStaleThresholdMinutes = 360,
    SupportedDataTypes = [
        SyncDataType.Glucose,
        SyncDataType.ManualBG,
        SyncDataType.Boluses,
        SyncDataType.CarbIntake
    ],
    LegacyIdPrefix = "tidepool"
)]
public class TidepoolConnectorConfiguration : BaseConnectorConfiguration
{
    public TidepoolConnectorConfiguration()
    {
        ConnectSource = ConnectSource.Tidepool;
    }

    [ConnectorProperty(ConnectorPropertyKey.Username, Required = true)]
    public string Username { get; set; } = string.Empty;

    [ConnectorProperty(ConnectorPropertyKey.Password, Required = true, Secret = true)]
    public string Password { get; set; } = string.Empty;

    [ConnectorProperty(ConnectorPropertyKey.Server, DefaultValue = "US", AllowedValues = ["US", "Development"])]
    public string Server { get; set; } = "US";

    [ConnectorProperty(ConnectorPropertyKey.UserId)]
    public string UserId { get; set; } = string.Empty;
}
