using System.Text.Json;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Core.Contracts.Connectors;

namespace Nocturne.API.Services.Migration;

/// <summary>
/// The Nightscout URL, API secret and history limit saved with a connector's configuration. The
/// limit is the connector's <c>HistoryDays</c>: how many days of history to import, or 0 for all.
/// </summary>
public record NightscoutConnectorSource(string? Url, string? ApiSecret, int HistoryDays = 0)
{
    /// <summary><see cref="ConnectorConfigurationResponse.ApprovedOrigins"/> of the saved configuration.</summary>
    public IReadOnlyCollection<string> ApprovedOrigins { get; init; } = [];

    /// <summary>The types whose switch is off. One the connector has no switch for is not among them.</summary>
    public IReadOnlyList<SyncDataType> SwitchedOff { get; init; } = [];

    /// <summary>
    /// The collections an import of what the connector stores reads, or none for all: a collection whose types are all
    /// off is left out.
    /// </summary>
    public List<string> Collections
    {
        get
        {
            (string Name, IReadOnlyList<SyncDataType> Types)[] switched =
            [
                ("entries", [SyncDataType.Glucose]), ("treatments", NightscoutTreatmentSwitches.Types),
                ("devicestatus", [SyncDataType.DeviceStatus]), ("profile", [SyncDataType.Profiles]),
                ("food", [SyncDataType.Food]), ("activity", [SyncDataType.Activity]),
            ];
            List<string> read = ["subjects", .. switched.Where(IsRead).Select(collection => collection.Name)];
            return read.Count > switched.Length ? [] : read;

            bool IsRead((string Name, IReadOnlyList<SyncDataType> Types) collection) => collection.Types.Except(SwitchedOff).Any();
        }
    }

    /// <summary>The oldest instant an import started at <paramref name="now"/> reads, or null for the whole history.</summary>
    public DateTime? HistoryStart(DateTime now) => NightscoutConnectorConfiguration.HistoryStart(HistoryDays, now);

    /// <summary>The Nightscout URL in <paramref name="config"/>, or null when it has none.</summary>
    public static string? SavedUrl(ConnectorConfigurationResponse? config) =>
        config?.Configuration?.RootElement is { ValueKind: JsonValueKind.Object } saved
        && saved.TryGetProperty("url", out var url)
        && url.ValueKind == JsonValueKind.String
            ? url.GetString()
            : null;

    /// <summary>The saved source for <paramref name="connectorName"/>, or null when it has no saved configuration.</summary>
    public static async Task<NightscoutConnectorSource?> ReadAsync(
        IConnectorConfigurationService configurations, string connectorName, CancellationToken ct)
    {
        var config = await configurations.GetConfigurationAsync(connectorName, ct);
        if (config is null)
            return null;

        var secrets = await configurations.GetSecretsAsync(connectorName, ct);
        var root = config.Configuration?.RootElement is { ValueKind: JsonValueKind.Object } saved ? saved : (JsonElement?)null;
        var historyDays = root?.TryGetProperty("historyDays", out var days) == true && days.TryGetInt32(out var limit)
            ? limit
            : 0;

        var switches = new NightscoutConnectorConfiguration();
        if (root is not null)
            ConnectorConfigurationBinder.ApplyJsonToConfig(config.Configuration!, switches);
        List<SyncDataType> supported = [.. ConnectorMetadataService.GetRegistrationByConnectorId(connectorName)?.SupportedDataTypes ?? []];

        return new NightscoutConnectorSource(SavedUrl(config), secrets.GetValueOrDefault("apiSecret"), historyDays)
        {
            ApprovedOrigins = config.ApprovedOrigins,
            SwitchedOff = [.. supported.Except(switches.GetEnabledDataTypes(supported))],
        };
    }
}
