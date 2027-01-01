using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Connectors;

/// <summary>What a followed Nightscout that AAPS 4.0 or later uploads to let the connector read of the settings of AAPS.</summary>
/// <param name="Site">A digest of the address of the site, so that another site starts with nothing known.</param>
/// <param name="NotPermitted">What the access token lacks, or null when the site did not refuse the settings.</param>
public sealed record ConnectorAapsSettings(
    [property: JsonPropertyName("site")] string Site,
    [property: JsonPropertyName("notPermitted")] AapsSettingsNotPermitted? NotPermitted = null)
{
    /// <summary>The key a connector keeps it under in its vendor state, for the connection list to read.</summary>
    public const string VendorStateKey = "aapsSettings";

    /// <summary>What is stored under <see cref="VendorStateKey"/>, or null when nothing is or it cannot be read.</summary>
    public static ConnectorAapsSettings? FromStored(JsonNode? stored)
    {
        try { return stored?.Deserialize<ConnectorAapsSettings>(); }
        catch (JsonException) { return null; }
    }
}

/// <summary>Why a Nightscout does not give the settings of AAPS to a connector whose syncs are good without them.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AapsSettingsNotPermitted>))]
public enum AapsSettingsNotPermitted
{
    /// <summary>The connector holds no access token, and the site gives them to no API secret.</summary>
    NoToken,

    /// <summary>The site does not know the access token.</summary>
    TokenRefused,

    /// <summary>The site knows the access token, and its roles do not let it read them.</summary>
    TokenLacksRight,
}
