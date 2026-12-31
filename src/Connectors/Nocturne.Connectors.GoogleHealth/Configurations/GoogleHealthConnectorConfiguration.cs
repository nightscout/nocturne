using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Connectors.GoogleHealth.Services;

namespace Nocturne.Connectors.GoogleHealth.Configurations;

[ConnectorRegistration(
    GoogleHealthConnectorService.ConnectorName, ServiceNames.GoogleHealthConnector, "GOOGLE_HEALTH",
    nameof(ConnectSource.GoogleHealth), DataSources.GoogleHealthConnector, "google-health",
    ConnectorCategory.Sync, "Import health and fitness data from Google Health", "Google Health",
    Manufacturer = null, Relay = false,
    LegacyEnvironmentPrefix = "GOOGLEHEALTH",
    SupportsHistoricalSync = true,
    SupportsManualSync = true,
    SupportedDataTypes = [
        SyncDataType.Steps, SyncDataType.HeartRate, SyncDataType.BodyWeight, SyncDataType.Sleep,
        SyncDataType.Food, SyncDataType.Hydration],
    DefaultActiveThresholdMinutes = 30,
    DefaultStaleThresholdMinutes = 180,
    DocumentationUrl = UrlConstants.External.DocsGoogleHealth,
    // Its resume slot is the live position and the historical range still owed. Reading again what
    // the purge keeps out costs Google requests (months of them for an unfinished import date) and
    // stores nothing, since every record is refused.
    KeptOutPurgeClears = ConnectorStateSlots.None)]
public sealed class GoogleHealthConnectorConfiguration : BaseConnectorConfiguration
{
    /// <remarks>
    /// Meals and fluid intake are imported only once a person selects them: a connection stored before
    /// they could be imported has no key for them, and must keep importing just the types it chose.
    /// </remarks>
    public GoogleHealthConnectorConfiguration()
    {
        ConnectSource = ConnectSource.GoogleHealth;
        SyncIntervalMinutes = 15;
        SyncFood = false;
        SyncHydration = false;
    }

    [ConnectorProperty(ConnectorPropertyKey.RefreshToken, Secret = true, Hidden = true)]
    public string? RefreshToken { get; set; }

    /// <summary>
    /// The client <see cref="RefreshToken"/> was issued to, under the <c>clientId</c> key a former
    /// per-tenant client was stored under, so such a session is checked against the instance client
    /// like any other (<see cref="Services.GoogleHealthSessionStore.IssuedToAnotherClientAsync"/>).
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.ClientId, Secret = true, Hidden = true)]
    public string? SessionClientId { get; set; }

    [ConnectorProperty(ConnectorPropertyKey.LookbackDays, DefaultValue = "7", MinValue = 1, MaxValue = 90)]
    public int HistoryDays { get; set; } = 7;

    [ConnectorProperty(ConnectorPropertyKey.ImportFrom, Hidden = true)]
    public string? ImportFrom { get; set; }

    [ConnectorProperty(ConnectorPropertyKey.PreviewOnly, Hidden = true)]
    public bool PreviewOnly { get; set; }

    [ConnectorProperty(ConnectorPropertyKey.GrantedScopes, Hidden = true)]
    public string? GrantedScopes { get; set; }

    /// <summary>
    /// Whether the stored refresh token belongs to a client other than the instance's: a former
    /// per-tenant client, or one the operator replaced. Google refuses it, so only a new sign-in
    /// recovers.
    /// </summary>
    public bool IssuedToAnotherClient(GoogleHealthPlatformOptions platform) =>
        platform.IsConfigured &&
        !string.IsNullOrWhiteSpace(RefreshToken) &&
        !string.Equals(SessionClientId, platform.ClientId, StringComparison.Ordinal);

    public string[] ParsedGrantedScopes() => (GrantedScopes ?? string.Empty)
        .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    [ConnectorProperty(ConnectorPropertyKey.SyncSteps, DefaultValue = "true")]
    public bool SyncSteps { get; set; } = true;

    [ConnectorProperty(ConnectorPropertyKey.SyncHeartRate, DefaultValue = "true")]
    public bool SyncHeartRate { get; set; } = true;

    [ConnectorProperty(ConnectorPropertyKey.SyncBodyWeight, DefaultValue = "true")]
    public bool SyncBodyWeight { get; set; } = true;

    [ConnectorProperty(ConnectorPropertyKey.SyncSleep, DefaultValue = "true")]
    public bool SyncSleep { get; set; } = true;

    /// <inheritdoc cref="Nocturne.Core.Models.Health.GoogleHealthOptions.NutritionAsCarbs"/>
    [ConnectorProperty(ConnectorPropertyKey.NutritionAsCarbs, DefaultValue = "false", Hidden = true)]
    public bool NutritionAsCarbs { get; set; }

    /// <inheritdoc cref="Nocturne.Core.Models.Health.GoogleHealthOptions.NutritionToLoops"/>
    [ConnectorProperty(ConnectorPropertyKey.NutritionToLoops, DefaultValue = "false", Hidden = true)]
    public bool NutritionToLoops { get; set; }
}
