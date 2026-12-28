using System.Reflection;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Services;

namespace Nocturne.Connectors.Core.Extensions;

/// <summary>
///     Marks a property as an Aspire parameter, binding it from configuration.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public abstract class AspireParameterAttribute(
    string parameterName,
    string configPath,
    bool secret = false,
    string? description = null,
    string? defaultValue = null)
    : Attribute
{
    /// <summary>
    ///     The Aspire parameter name (e.g., "librelinkup-username")
    /// </summary>
    public string ParameterName { get; } = parameterName;

    /// <summary>
    ///     The configuration path relative to Parameters:Connectors:{ConnectorName} (e.g., "Username")
    /// </summary>
    public string ConfigPath { get; } = configPath;

    /// <summary>
    ///     Whether this parameter contains sensitive data (passwords, tokens, etc.)
    /// </summary>
    public bool IsSecret { get; } = secret;

    /// <summary>
    ///     Description shown in Aspire Dashboard
    /// </summary>
    public string? Description { get; } = description;

    /// <summary>
    ///     Default value if not specified in configuration
    /// </summary>
    public string? DefaultValue { get; } = defaultValue;
}

/// <summary>
///     A connector's identity and display metadata, declared on its configuration class. Its
///     service, installer and token provider read their names and data source from here.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public class ConnectorRegistrationAttribute(
    string connectorName,
    string serviceName,
    string environmentPrefix,
    string connectSourceName,
    string dataSourceId = "",
    string icon = "",
    ConnectorCategory category = ConnectorCategory.Other,
    string description = "",
    string displayName = ""
) : Attribute
{
    /// <summary>
    ///     Connector name used in configuration paths (e.g., "LibreLinkUp")
    /// </summary>
    public string ConnectorName { get; } = connectorName;

    /// <summary>
    ///     The key every sync trigger dispatches on — the API route segment, the stored
    ///     <c>ConnectorConfiguration.ConnectorName</c> lowered, and the id the tenant UI sends back
    ///     (e.g. "librelinkup"). Derived so the name and the key cannot drift apart.
    /// </summary>
    public string ConnectorId { get; } = ConnectorNames.Canonical(connectorName);

    /// <summary>
    ///     Service name constant (e.g., "ServiceNames.LibreConnector")
    /// </summary>
    /// <example>ServiceNames.LibreConnector</example>
    public string ServiceName { get; } = serviceName;

    /// <summary>
    ///     The part of the connector's variables that names it, <c>CONNECT_{EnvironmentPrefix}_*</c>
    ///     (e.g. "LIBRE"): what the settings schema shows and what is read.
    /// </summary>
    public string EnvironmentPrefix { get; } = environmentPrefix;

    /// <summary>
    ///     A prefix the variables were read under while the schema showed <see cref="EnvironmentPrefix"/>,
    ///     or null. A server may still use it: it is read too, and <see cref="EnvironmentPrefix"/> wins.
    /// </summary>
    public string? LegacyEnvironmentPrefix { get; init; }

    /// <summary>
    ///     ConnectSource enum value (e.g., "ConnectSource.LibreLinkUp")
    /// </summary>
    public string ConnectSourceName { get; } = connectSourceName;

    /// <summary>
    ///     The DataSources constant value used to identify data from this connector (e.g., "libre-connector")
    /// </summary>
    public string DataSourceId { get; } = dataSourceId;

    /// <summary>
    ///     What every key <see cref="Utilities.ConnectorLegacyIds"/> builds for this connector starts
    ///     with. <see cref="DataSourceId"/> unless declared: a connector whose stored keys predate the
    ///     rule declares the prefix they carry; see <see cref="Utilities.ConnectorLegacyIds"/> for why a key must not change.
    /// </summary>
    public string LegacyIdPrefix
    {
        get => _legacyIdPrefix ?? DataSourceId;
        set => _legacyIdPrefix = value;
    }

    private string? _legacyIdPrefix;

    /// <summary>
    ///     Data source ids this connector's records carried before <see cref="DataSourceId"/>. Stored
    ///     rows and v4 clients may still send one. Only the manufacturer lookup
    ///     (<see cref="Services.ConnectorMetadataService.ManufacturerOfDataSource"/>) resolves it to this
    ///     connector; the registry's other data source lookups know only <see cref="DataSourceId"/>.
    /// </summary>
    public string[] LegacyDataSourceIds { get; set; } = [];

    /// <summary>
    ///     The manufacturer whose devices this connector reads, matched against
    ///     <c>PatientDevice.Manufacturer</c> without case (e.g. "dexcom" matches "Dexcom"), or null for an aggregator or service that carries any
    ///     manufacturer's data. Required so a new connector must classify itself.
    /// </summary>
    public required string? Manufacturer { get; init; }

    /// <summary>
    ///     Whether the connector copies records another server, service or export already holds
    ///     (<see cref="Nocturne.Core.Constants.DataSources.RelayConnectors"/>). Required so a new
    ///     connector must classify itself.
    /// </summary>
    public required bool Relay { get; init; }

    /// <summary>
    ///     Whether the connector relays the person's CGM readings while its other records are its own
    ///     (<see cref="Nocturne.Core.Constants.DataSources.GlucoseOnlyRelayConnectors"/>). Never set with
    ///     <see cref="Relay"/>, which already covers glucose.
    /// </summary>
    public bool RelaysGlucoseOnly { get; init; }

    /// <summary>
    ///     Icon identifier for the connector in the UI (e.g., "libre", "dexcom", "glooko")
    /// </summary>
    public string Icon { get; } = icon;

    /// <summary>
    ///     Category for grouping in UI (e.g., "cgm", "pump", "data", "connector")
    /// </summary>
    public ConnectorCategory Category { get; } = category;

    /// <summary>
    ///     Human-readable description of the connector
    /// </summary>
    public string Description { get; } = description;

    /// <summary>
    ///     Human-readable display name for UI (e.g., "FreeStyle Libre").
    ///     Falls back to ConnectorName if not specified.
    /// </summary>
    public string DisplayName { get; } = string.IsNullOrEmpty(displayName) ? connectorName : displayName;

    /// <summary>
    ///     Whether the connector supports historical sync (date range).
    /// </summary>
    public bool SupportsHistoricalSync { get; set; } = true;

    /// <summary>
    ///     What <see cref="HistoryReachAmount"/> counts. The default, <see cref="HistoryReachUnit.Whole"/>,
    ///     declares a source that serves its whole history.
    /// </summary>
    public HistoryReachUnit HistoryReachUnit { get; set; } = HistoryReachUnit.Whole;

    /// <summary>How many <see cref="HistoryReachUnit"/>s back the source serves records.</summary>
    public int HistoryReachAmount { get; set; }

    /// <summary>
    ///     How far back the source serves records. This is the one declaration of it, which a
    ///     configuration answers through <see cref="BaseConnectorConfiguration.HistoryReach"/>: a range
    ///     naming no lower bound starts at that (<c>BaseConnectorService.HistoryStart</c>) and the
    ///     connector dialogs show it, so neither keeps a figure of its own.
    /// </summary>
    public ConnectorHistoryReach HistoryReach => new(HistoryReachUnit, HistoryReachAmount);

    /// <summary>
    ///     Whether the connector supports manual sync triggers.
    /// </summary>
    public bool SupportsManualSync { get; set; } = true;

    /// <summary>
    ///     The connector has no sync: its data arrives as a file the user imports.
    /// </summary>
    public bool IsImport { get; set; }

    /// <summary>
    ///     What a purge of this connector's data that keeps it from being imported again clears of
    ///     the connector's state. A purge that allows re-import clears both slots of every connector.
    /// </summary>
    public ConnectorStateSlots KeptOutPurgeClears { get; set; } = ConnectorStateSlots.Resume;

    /// <summary>
    ///     Whether the source can give the answer the connector reads as refused credentials when the
    ///     credentials are right, or is not known to give it for wrong ones. A <c>ConnectorSignInHold</c>
    ///     then asks once more before it waits for the person.
    /// </summary>
    public bool RefusalIsUnproven { get; set; }

    /// <summary>
    ///     Supported data types for this connector.
    /// </summary>
    public SyncDataType[] SupportedDataTypes { get; set; } = [SyncDataType.Glucose];

    /// <summary>
    ///     Default minutes without data before status changes from active to stale.
    ///     Real-time connectors (CGM) use 15; batch connectors use 180.
    /// </summary>
    public int DefaultActiveThresholdMinutes { get; set; } = 15;

    /// <summary>
    ///     Default minutes without data before status changes from stale to inactive.
    ///     Real-time connectors use 60; batch connectors use 360.
    /// </summary>
    public int DefaultStaleThresholdMinutes { get; set; } = 60;

    /// <summary>
    ///     How often, in seconds, the sensor behind this connector produces a reading; 0 when its
    ///     data has no fixed cadence. A connector that declares one is polled just after each reading
    ///     is due rather than on a free-running interval, finding its newest reading by
    ///     <see cref="DataSourceId"/>, which it must therefore declare too.
    /// </summary>
    public int SensorReadingIntervalSeconds { get; set; }

    /// <summary>
    ///     The connector's setup guide in the Nocturne docs, or <c>null</c> when it has none.
    /// </summary>
    public string? DocumentationUrl { get; set; }

    /// <summary>
    ///     The name <paramref name="configType"/> answers to in messages, falling back to its type
    ///     name less the <c>Configuration</c> suffix for a config that declares no registration of
    ///     its own.
    /// </summary>
    public static string NameFor(Type configType) =>
        configType.GetCustomAttribute<ConnectorRegistrationAttribute>()?.ConnectorName
        ?? configType.Name.Replace("Configuration", "");

    /// <summary>
    ///     The registration <paramref name="configType"/> declares itself.
    /// </summary>
    /// <remarks>
    ///     Read without inheritance: a config declared by subclassing another connector's config
    ///     (Gluroo extends Nightscout) would otherwise answer the parent's registration and be
    ///     registered under the parent's connector.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     <paramref name="configType"/> carries no registration of its own, so nothing could ever
    ///     dispatch to it.
    /// </exception>
    public static ConnectorRegistrationAttribute DeclaredOn(Type configType) =>
        Find(configType)
        ?? throw new InvalidOperationException(
            $"{configType.Name} declares no {nameof(ConnectorRegistrationAttribute)} of its own.");

    /// <summary>
    ///     The registration <paramref name="configType"/> declares itself, read as
    ///     <see cref="DeclaredOn"/> reads it, or null for a configuration that carries none.
    /// </summary>
    public static ConnectorRegistrationAttribute? Find(Type configType) =>
        configType.GetCustomAttribute<ConnectorRegistrationAttribute>(inherit: false);
}
