using System.Text.Json.Serialization;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Constants;

namespace Nocturne.Connectors.CareLink.Configurations;

[ConnectorRegistration(
    "CareLink", ServiceNames.CareLinkConnector, "CARELINK",
    nameof(ConnectSource.CareLink), DataSources.CareLinkConnector, "carelink",
    ConnectorCategory.Pump, "Connect to Medtronic CareLink",
    "Medtronic CareLink",
    Manufacturer = "medtronic", Relay = false, LegacyDataSourceIds = [DataSources.MiniMedConnector],
    SupportsHistoricalSync = false,
    SupportsManualSync = true,
    SupportedDataTypes = [SyncDataType.Glucose, SyncDataType.DeviceStatus, SyncDataType.Boluses, SyncDataType.CarbIntake, SyncDataType.TempBasals, SyncDataType.StateSpans, SyncDataType.DeviceEvents],
    DefaultActiveThresholdMinutes = 10,
    DefaultStaleThresholdMinutes = 30,
    SensorReadingIntervalSeconds = 300,
    LegacyIdPrefix = "carelink"
)]
public class CareLinkConnectorConfiguration : BaseConnectorConfiguration
{
    public CareLinkConnectorConfiguration()
    {
        ConnectSource = ConnectSource.CareLink;
        SyncIntervalMinutes = 5;
    }

    [ConnectorProperty(ConnectorPropertyKey.Username, Required = true)]
    public string Username { get; init; } = string.Empty;

    [ConnectorProperty(ConnectorPropertyKey.Password, Secret = true)]
    public string? Password { get; init; }

    [ConnectorProperty(ConnectorPropertyKey.RefreshToken, Secret = true)]
    public string? RefreshToken { get; init; }

    /// <summary>
    /// The username <see cref="RefreshToken"/> belongs to, stored with it by <see cref="CareLinkSignInSecrets"/>.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.RefreshTokenUsername, Hidden = true, Secret = true)]
    public string? RefreshTokenUsername { get; init; }

    /// <inheritdoc />
    [JsonIgnore]
    public override bool HoldsTokenOfAnotherUsername =>
        !string.IsNullOrEmpty(RefreshToken) && string.IsNullOrEmpty(CareLinkSignInSecrets.RefreshTokenFor(this));

    [ConnectorProperty(ConnectorPropertyKey.Server, AllowedValues = ["EU", "US"])]
    public string Server { get; init; } = "EU";

    [ConnectorProperty(ConnectorPropertyKey.CountryCode)]
    public string CountryCode { get; init; } = "gb";

    [ConnectorProperty(ConnectorPropertyKey.LanguageCode)]
    public string LanguageCode { get; init; } = "en";

    [ConnectorProperty(ConnectorPropertyKey.PatientId)]
    public string? PatientId { get; init; }
}
