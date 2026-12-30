using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Core.Models;

/// <summary>
///     Base implementation of connector configuration with common properties
/// </summary>
public abstract class BaseConnectorConfiguration : IConnectorConfiguration
{
    private static readonly ConcurrentDictionary<Type, Dictionary<SyncDataType, PropertyInfo>>
        SyncTogglePropertyCache = new();

    protected string ConnectorName => ConnectorRegistrationAttribute.NameFor(GetType());

    /// <summary>
    ///     Timezone offset in hours (default 0).
    ///     Can be set via environment variable: CONNECT_{CONNECTORNAME}_TIMEZONE_OFFSET
    ///     or appsettings: {Configuration}:TimezoneOffset
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.TimezoneOffset, MinValue = -12, MaxValue = 14)]
    public double TimezoneOffset { get; set; } = 0;

    [Required] public ConnectSource ConnectSource { get; set; }

    /// <summary>
    ///     Whether the connector is enabled and should sync data.
    ///     When disabled, the connector enters standby mode.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.Enabled)]
    public bool Enabled { get; set; } = true;

    [ConnectorProperty(ConnectorPropertyKey.MaxRetryAttempts, MinValue = 0, MaxValue = 10)]
    public int MaxRetryAttempts { get; set; } = 3;

    [ConnectorProperty(ConnectorPropertyKey.BatchSize, MinValue = 1, MaxValue = 500)]
    public int BatchSize { get; set; } = 50;

    [ConnectorProperty(ConnectorPropertyKey.SyncIntervalMinutes, MinValue = 1, MaxValue = 60)]
    public virtual int SyncIntervalMinutes { get; set; } = 5;

    [ConnectorProperty(ConnectorPropertyKey.GlucoseProcessing)]
    public GlucoseProcessing GlucoseProcessing { get; set; } = GlucoseProcessing.Smoothed;

    [ConnectorProperty(ConnectorPropertyKey.SyncGlucose, DefaultValue = "true")]
    public bool SyncGlucose { get; set; } = true;

    [ConnectorProperty(ConnectorPropertyKey.SyncManualBG, DefaultValue = "true")]
    public bool SyncManualBG { get; set; } = true;

    [ConnectorProperty(ConnectorPropertyKey.SyncBoluses, DefaultValue = "true")]
    public bool SyncBoluses { get; set; } = true;

    [ConnectorProperty(ConnectorPropertyKey.SyncBasalInjections, DefaultValue = "true")]
    public bool SyncBasalInjections { get; set; } = true;

    [ConnectorProperty(ConnectorPropertyKey.SyncCarbIntake, DefaultValue = "true")]
    public bool SyncCarbIntake { get; set; } = true;

    [ConnectorProperty(ConnectorPropertyKey.SyncBolusCalculations, DefaultValue = "true")]
    public bool SyncBolusCalculations { get; set; } = true;

    [ConnectorProperty(ConnectorPropertyKey.SyncNotes, DefaultValue = "true")]
    public bool SyncNotes { get; set; } = true;

    [ConnectorProperty(ConnectorPropertyKey.SyncDeviceEvents, DefaultValue = "true")]
    public bool SyncDeviceEvents { get; set; } = true;

    [ConnectorProperty(ConnectorPropertyKey.SyncStateSpans, DefaultValue = "true")]
    public bool SyncStateSpans { get; set; } = true;

    [ConnectorProperty(ConnectorPropertyKey.SyncTempBasals, DefaultValue = "true")]
    public bool SyncTempBasals { get; set; } = true;

    [ConnectorProperty(ConnectorPropertyKey.SyncProfiles, DefaultValue = "true")]
    public bool SyncProfiles { get; set; } = true;

    [ConnectorProperty(ConnectorPropertyKey.SyncDeviceStatus, DefaultValue = "true")]
    public bool SyncDeviceStatus { get; set; } = true;

    [ConnectorProperty(ConnectorPropertyKey.SyncActivity, DefaultValue = "true")]
    public bool SyncActivity { get; set; } = true;

    /// <remarks>
    /// No attribute default: binding a configuration section would apply it over a connector's own,
    /// and a connector that starts with meals off must keep them off until a person selects them.
    /// </remarks>
    [ConnectorProperty(ConnectorPropertyKey.SyncFood)]
    public bool SyncFood { get; set; } = true;

    /// <remarks>No attribute default, as <see cref="SyncFood"/>.</remarks>
    [ConnectorProperty(ConnectorPropertyKey.SyncHydration)]
    public bool SyncHydration { get; set; } = true;

    /// <summary>
    ///     Override for active threshold (minutes). 0 = use connector default.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.ActiveThresholdMinutes)]
    public int ActiveThresholdMinutes { get; set; } = 0;

    /// <summary>
    ///     Override for stale threshold (minutes). 0 = use connector default.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.StaleThresholdMinutes)]
    public int StaleThresholdMinutes { get; set; } = 0;

    private ConnectorSyncReason? _notSyncingReason;
    private string? _notSyncingDetail;
    private IReadOnlyList<string> _unreadableAddresses = [];
    private bool _leavesOutInstanceSecrets;
    private IReadOnlyCollection<string> _approvedOrigins = [];

    /// <summary>
    ///     Why the loader set <see cref="Enabled"/> to false, or null when the person turned the connector
    ///     off (<see cref="ConnectorSyncReason.TurnedOff"/>). Set when the tenant's configuration is
    ///     loaded, never bound or stored.
    /// </summary>
    [JsonIgnore]
    public ConnectorSyncReason? NotSyncingReason => _notSyncingReason;

    /// <summary>What <see cref="StopSyncing"/> was told beside the reason, for the log and the stored health.</summary>
    [JsonIgnore]
    public string? NotSyncingDetail => _notSyncingDetail;

    /// <summary>Stops the connector syncing, for <paramref name="reason"/> (<see cref="NotSyncingReason"/>).</summary>
    public void StopSyncing(ConnectorSyncReason reason, string? detail = null)
    {
        Enabled = false;
        _notSyncingReason = reason;
        _notSyncingDetail = detail;
    }

    /// <summary>
    ///     The keys of the stored addresses that do not decrypt under the current instance key and
    ///     that the connector cannot read as blank
    ///     (<see cref="ConnectorPropertyAttribute.BlankFallsBackToTenantAddress"/>). Set when the
    ///     tenant's configuration is read, never bound or stored. A connector holding one does not run.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<string> UnreadableAddresses => _unreadableAddresses;

    /// <summary>
    ///     The stored secrets this run signs in with, by stored key: those the loader read, then those of the
    ///     run's own last write. A run writes its secrets only while the store still holds these
    ///     (<see cref="ConnectorSecretExtensions.MergeSecretsAsync"/>). Null when none were read.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, string>? StoredSecrets { get; private set; }

    /// <summary>
    ///     Whether a write of this run found other secrets stored than <see cref="StoredSecrets"/>. What the
    ///     run signed in with is then no longer the connector's, so nothing of its sign-in may outlive it.
    /// </summary>
    [JsonIgnore]
    public bool StoredSecretsReplaced { get; private set; }

    /// <summary>
    ///     Whether the refresh token these settings hold belongs to another username than theirs, so that
    ///     the connector does not send it (<see cref="AccountBoundRefreshToken"/>).
    /// </summary>
    [JsonIgnore]
    public virtual bool HoldsTokenOfAnotherUsername => false;

    /// <summary>Takes <paramref name="secrets"/> as the <see cref="StoredSecrets"/>.</summary>
    public void HoldStoredSecrets(IReadOnlyDictionary<string, string> secrets) =>
        StoredSecrets = new Dictionary<string, string>(secrets);

    internal void MarkStoredSecretsReplaced() => StoredSecretsReplaced = true;

    internal void HoldUnreadableAddresses(IReadOnlyList<string> keys) => _unreadableAddresses = keys;

    /// <summary>
    ///     Whether the site names an address of its own, so the secrets the instance's settings hold were
    ///     left out. Set when the tenant's configuration is read, never bound or stored.
    /// </summary>
    [JsonIgnore]
    public bool LeavesOutInstanceSecrets => _leavesOutInstanceSecrets;

    internal void LeaveOutInstanceSecrets() => _leavesOutInstanceSecrets = true;

    /// <summary>
    ///     The origins of this configuration that are on a private network and that a platform administrator
    ///     saved. What the connector sends goes out under the
    ///     <see cref="Nocturne.Infrastructure.Outbound.PrivateAddressPermit"/> for them. Set when the tenant's
    ///     configuration is read, never bound or stored.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<string> ApprovedOrigins => _approvedOrigins;

    /// <summary>Sets <see cref="ApprovedOrigins"/>.</summary>
    public void ApproveOrigins(IReadOnlyCollection<string> origins) => _approvedOrigins = origins;

    /// <summary>
    ///     Whether this configuration has <paramref name="type"/> switched on. A data type with no
    ///     sync toggle property — Calibrations and BGChecks — has nothing to switch it off, so it
    ///     syncs whenever the connector declares it supported.
    /// </summary>
    public bool IsDataTypeEnabled(SyncDataType type)
        => !SyncToggleProperties(GetType()).TryGetValue(type, out var toggle)
           || (bool)toggle.GetValue(this)!;

    public List<SyncDataType> GetEnabledDataTypes(List<SyncDataType> supportedTypes)
        => supportedTypes.Where(IsDataTypeEnabled).ToList();

    /// <summary>
    ///     The bool properties carrying a sync toggle key on a concrete configuration type, indexed
    ///     by the data type each one gates.
    /// </summary>
    private static Dictionary<SyncDataType, PropertyInfo> SyncToggleProperties(Type configurationType)
        => SyncTogglePropertyCache.GetOrAdd(configurationType, static type =>
        {
            var toggles = new Dictionary<SyncDataType, PropertyInfo>();

            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                var key = property.GetCustomAttribute<ConnectorPropertyAttribute>()?.Key;

                if (key is not null && ConnectorSyncToggles.ByPropertyKey.TryGetValue(key.Value, out var dataType))
                    toggles[dataType] = property;
            }

            return toggles;
        });

    /// <summary>
    ///     Whether every required property — those marked [Required] or
    ///     [ConnectorProperty(Required = true)] — has a value. Required secrets are merged into the
    ///     configuration before this is evaluated, so a connector that is enabled but missing its
    ///     credentials (e.g. enabled via the UI toggle, or saved before secrets were entered, or a
    ///     required secret later removed) reports false here and must not sync — otherwise it polls
    ///     every cycle with empty credentials and fails authentication forever.
    /// </summary>
    public bool HasRequiredConfiguration() => MissingRequiredProperties().Count == 0;

    /// <summary>
    ///     How far back the source serves records under this configuration: the registration's
    ///     <see cref="ConnectorRegistrationAttribute.HistoryReach"/>, unless a setting changes the
    ///     protocol the connector reads the source with. A range naming no lower bound starts at it
    ///     and the connector dialogs show it.
    /// </summary>
    public virtual ConnectorHistoryReach HistoryReach() =>
        ConnectorRegistrationAttribute.Find(GetType())?.HistoryReach ?? ConnectorHistoryReach.Whole;

    /// <summary>
    ///     Has the configuration read its source as the stored records were read (<paramref name="readMode"/>, stored under
    ///     <see cref="ConnectorVendorStateKeys.ReadMode"/>) when the settings ask for another way. Nothing for a connector
    ///     with one way.
    /// </summary>
    public virtual void GoOnReading(JsonNode? readMode)
    {
    }

    /// <summary>
    ///     What <see cref="GoOnReading"/> takes to read as these settings ask. Null for a connector with one way.
    /// </summary>
    public virtual JsonNode? AskedReading() => null;

    /// <summary>
    ///     Where a re-correction of already-imported data starts when this configuration has the
    ///     connector read local clock time through the tenant's time zone history, or null when it does
    ///     not. A connector that reads the history overrides it.
    /// </summary>
    public virtual DateTime? TimelineReadFrom(DateTime now) => null;

    /// <summary>
    ///     The display names of the required properties that have no value, so a caller can say which
    ///     ones are missing rather than only that something is.
    /// </summary>
    public IReadOnlyList<string> MissingRequiredProperties()
    {
        var missing = new List<string>();
        foreach (var (property, displayName) in GetRequiredProperties())
        {
            if (IsRequiredValueMissing(property, property.GetValue(this)))
                missing.Add(displayName);
        }

        return missing;
    }

    /// <summary>
    ///     The key names (<see cref="ConnectorPropertyAttribute.GetKeyName"/>) of the
    ///     <see cref="ConnectorPropertyAttribute.SentInHeader"/> properties whose value is outside
    ///     <see cref="ConnectorHeaderValue"/>.
    /// </summary>
    public IReadOnlyList<string> PropertiesNoHeaderCarries() =>
    [
        .. GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => (Property: property, Attribute: property.GetCustomAttribute<ConnectorPropertyAttribute>()))
            .Where(p => p.Attribute is { SentInHeader: true }
                && p.Property.GetValue(this) is string value
                && !ConnectorHeaderValue.Carries(value))
            .Select(p => p.Attribute!.GetKeyName()),
    ];

    /// <summary>
    ///     Enumerates the properties required via [Required] or [ConnectorProperty(Required = true)],
    ///     with their display name.
    /// </summary>
    private IEnumerable<(PropertyInfo Property, string DisplayName)> GetRequiredProperties()
    {
        foreach (var property in GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            string? displayName = null;

            if (property.GetCustomAttribute<RequiredAttribute>() != null)
                displayName = property.Name;

            var connectorProp = property.GetCustomAttribute<ConnectorPropertyAttribute>();
            if (connectorProp is { Required: true })
                displayName = connectorProp.GetKeyName();

            if (displayName != null)
                yield return (property, displayName);
        }
    }

    /// <summary>
    ///     Whether a required property's value counts as missing: null/whitespace for strings,
    ///     null for nullable value types. Non-nullable value types always carry a value.
    /// </summary>
    private static bool IsRequiredValueMissing(PropertyInfo property, object? value)
    {
        if (property.PropertyType == typeof(string))
            return string.IsNullOrWhiteSpace(value as string);

        if (Nullable.GetUnderlyingType(property.PropertyType) != null)
            return value == null;

        return false;
    }
}
