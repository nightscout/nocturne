using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Services;

public class ConnectorCapabilities
{
    [JsonPropertyName("supportedDataTypes")]
    public List<string> SupportedDataTypes { get; set; } = [];

    [JsonPropertyName("supportsHistoricalSync")]
    public bool SupportsHistoricalSync { get; set; }

    [JsonPropertyName("historyReach")]
    public ConnectorHistoryReach HistoryReach { get; set; } = ConnectorHistoryReach.Whole;

    [JsonPropertyName("supportsManualSync")]
    public bool SupportsManualSync { get; set; }

    /// <summary>
    /// Whether the connector asked its source for profiles, none ever came, and the site has no therapy
    /// profile from anywhere else. Always false for a caller without connectors.read.
    /// </summary>
    [JsonPropertyName("noProfileCame")]
    public bool NoProfileCame { get; set; }

    /// <summary>
    /// Whether an API secret saved on this connector can be adopted as a working api-secret
    /// credential, which a handed-off session may not make.
    /// </summary>
    [JsonPropertyName("adoptsSecret")]
    public bool AdoptsSecret { get; set; }

    /// <summary>
    /// When an API secret the caller saves on this connector stops working: the end of the caller's
    /// own access, since the secret is adopted as a device credential they made. Null for a connector
    /// that adopts no secret, for a caller whose access does not end, and for a caller who makes no
    /// credential (<see cref="SavedSecretMakesNoCredential"/>).
    /// </summary>
    [JsonPropertyName("savedSecretStopsAt")]
    public DateTime? SavedSecretStopsAt { get; set; }

    /// <summary>
    /// Whether an API secret the caller saves on this connector is kept for the connector's own use
    /// only, with no credential made from it, because the caller may not make one. False for a
    /// connector that adopts no secret.
    /// </summary>
    [JsonPropertyName("savedSecretMakesNoCredential")]
    public bool SavedSecretMakesNoCredential { get; set; }
}
