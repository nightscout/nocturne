using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Services;

namespace Nocturne.Connectors.GlookoXt.Configurations;

/// <summary>
///     Settings of the Glooko XT connector. Glooko XT is the former Diabnext service: a separate product from
///     Glooko, with its own accounts, sign-in and transport.
/// </summary>
[ConnectorRegistration(
    "GlookoXt",
    ServiceNames.GlookoXtConnector,
    "GLOOKOXT",
    "ConnectSource.GlookoXt",
    DataSources.GlookoXtConnector,
    "glookoxt",
    ConnectorCategory.Sync,
    "Import data from a Glooko XT (formerly Diabnext) account",
    "Glooko XT",
    Manufacturer = null, Relay = true,
    SupportsHistoricalSync = true,
    HistoryReachUnit = HistoryReachUnit.Months,
    HistoryReachAmount = 12,
    SupportsManualSync = true,
    DefaultActiveThresholdMinutes = 180,
    DefaultStaleThresholdMinutes = 360,
    SupportedDataTypes =
    [
        SyncDataType.Glucose,
        SyncDataType.ManualBG,
        SyncDataType.Boluses,
        SyncDataType.BolusCalculations,
        SyncDataType.BasalInjections,
        SyncDataType.CarbIntake,
        SyncDataType.TempBasals,
        SyncDataType.StateSpans,
        SyncDataType.DeviceEvents,
        SyncDataType.Profiles,
        SyncDataType.Notes,
    ],
    LegacyIdPrefix = "glookoxt",
    // The vendor state is only how far the account was read.
    KeptOutPurgeClears = ConnectorStateSlots.Resume | ConnectorStateSlots.Vendor
)]
public class GlookoXtConnectorConfiguration : BaseConnectorConfiguration
{
    public GlookoXtConnectorConfiguration()
    {
        ConnectSource = ConnectSource.GlookoXt;
        SyncIntervalMinutes = 15;
    }

    /// <summary>
    ///     The email of the account. The sign-in needs it, and it shows which account is connected.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.Email, Required = true)]
    public string Email { get; init; } = string.Empty;

    /// <summary>
    ///     The JWT that the emailed code was traded for, which Glooko XT issues for about a year. The connect flow
    ///     stores it, and a person never enters it.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.AccessToken, Hidden = true, Secret = true)]
    public string? AccessToken { get; init; }
}
