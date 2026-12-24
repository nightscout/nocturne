using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Services;

namespace Nocturne.Connectors.Eversense.Configurations;

[ConnectorRegistration(
    "Eversense",
    ServiceNames.EversenseConnector,
    "EVERSENSE",
    "ConnectSource.Eversense",
    DataSources.EversenseConnector,
    "eversense",
    ConnectorCategory.Cgm,
    "Read glucose through an Eversense NOW account that follows the person who wears the sensor. Nocturne does not read Eversense DMS.",
    "Eversense",
    Manufacturer = "senseonics", Relay = false,
    SupportsHistoricalSync = true,
    HistoryReachUnit = HistoryReachUnit.Days,
    HistoryReachAmount = EversenseConnectorConfiguration.MaxHistoryDays,
    SupportsManualSync = true,
    SupportedDataTypes = [SyncDataType.Glucose],
    SensorReadingIntervalSeconds = 300,
    LegacyIdPrefix = "eversense",
    // The vendor state holds only the history still owed, which is not to come back either.
    KeptOutPurgeClears = ConnectorStateSlots.Resume | ConnectorStateSlots.Vendor
)]
public class EversenseConnectorConfiguration : BaseConnectorConfiguration
{
    public EversenseConnectorConfiguration()
    {
        ConnectSource = ConnectSource.Eversense;
    }

    /// <summary>
    /// Username (email) of the Eversense NOW account that follows the sensor wearer.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.Username, Required = true)]
    public string Username { get; init; } = string.Empty;

    /// <summary>
    /// Eversense Now account password.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.Password, Required = true, Secret = true)]
    public string Password { get; init; } = string.Empty;

    /// <summary>
    /// How far back a sync may ask the care API for glucose history. The Eversense apps upload up
    /// to 30 days after a gap; how much the API returns has not been confirmed.
    /// </summary>
    public const int MaxHistoryDays = 30;

    /// <summary>
    /// Server region: "US", or "OUS" for accounts outside the United States.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.Server, DefaultValue = "US", AllowedValues = ["US", "OUS"])]
    public string Server { get; init; } = "US";

    /// <summary>
    /// Username (email) of the patient to follow. Required when the account follows multiple patients.
    /// If omitted and only one patient is followed, that patient is auto-selected. One that is set but not
    /// followed fails the sync.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.PatientUsername, ListsPeople = true)]
    public string? PatientUsername { get; init; }
}
