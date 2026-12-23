using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// The free-text addresses of a connector's configuration: the properties
/// <see cref="DelegatedConfigurationGuard.ChoosesDestination"/> picks, which its schema marks
/// <see cref="SchemaMarker"/>. The path or query of an address can be the credential
/// (<see cref="ConnectorAddress"/>), so a client is given only its
/// <see cref="ConnectorAddress.Shown"/> form and has no stored value to send back. A save keeps
/// the stored address unless it names a new one: an address it leaves out, or a required one it
/// sends blank, is the stored one. A blank optional address clears it. The sent value is never
/// compared with the shown form, as every path on one host shows the same.
/// </summary>
public sealed class ConnectorAddresses
{
    /// <summary>The schema keyword that marks a property as an address.</summary>
    public const string SchemaMarker = "x-address";

    private readonly IReadOnlyList<(string Key, bool Required)> _addresses;

    private ConnectorAddresses(IReadOnlyList<(string Key, bool Required)> addresses) => _addresses = addresses;

    /// <summary>The addresses of <paramref name="connectorName"/>'s configuration; none for an unknown connector.</summary>
    public static ConnectorAddresses Of(string connectorName) =>
        ConnectorMetadataService.GetConfigurationTypeByConnectorId(connectorName) is { } configType
            ? Of(ConnectorConfigurationService.GenerateSchemaFromType(configType))
            : new ConnectorAddresses([]);

    /// <summary>The addresses <paramref name="schema"/>, a connector's configuration schema, marks.</summary>
    public static ConnectorAddresses Of(JsonDocument schema)
    {
        var root = schema.RootElement;
        var required = RequiredIn(root);
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object)
            return new ConnectorAddresses([]);

        return new ConnectorAddresses(properties.EnumerateObject()
            .Where(property => property.Value.ValueKind == JsonValueKind.Object
                && property.Value.TryGetProperty(SchemaMarker, out var marker)
                && marker.ValueKind == JsonValueKind.True)
            .Select(property => (property.Name, required.Contains(property.Name)))
            .ToList());
    }

    /// <summary>The properties <paramref name="schemaRoot"/>, a configuration schema, lists as required.</summary>
    public static IReadOnlySet<string> RequiredIn(JsonElement schemaRoot) =>
        schemaRoot.ValueKind == JsonValueKind.Object
        && schemaRoot.TryGetProperty("required", out var requiredFields)
        && requiredFields.ValueKind == JsonValueKind.Array
            ? requiredFields.EnumerateArray().Select(field => field.GetString()).OfType<string>().ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Each address <paramref name="configuration"/> names, by key, leaving out a blank one.</summary>
    public Dictionary<string, string> Named(JsonDocument configuration)
    {
        var named = new Dictionary<string, string>(StringComparer.Ordinal);
        if (configuration.RootElement.ValueKind != JsonValueKind.Object)
            return named;

        foreach (var (key, _) in _addresses)
        {
            if (configuration.RootElement.TryGetProperty(key, out var value)
                && value.ValueKind == JsonValueKind.String
                && value.GetString() is { } address
                && !string.IsNullOrWhiteSpace(address))
                named[key] = address;
        }

        return named;
    }

    /// <summary>
    /// <paramref name="address"/> in its <see cref="ConnectorAddress.Shown"/> form, or as it is when
    /// it is blank, which holds nothing to hide.
    /// </summary>
    public static string? ShownForm(string? address) =>
        string.IsNullOrWhiteSpace(address) ? address : ConnectorAddress.Shown(address);

    /// <summary><paramref name="configuration"/> with each address it holds in its shown form.</summary>
    public JsonDocument Shown(JsonDocument configuration) => WithEachAddress(configuration, ShownForm);

    /// <summary>
    /// <paramref name="configuration"/> with each address it names in its
    /// <see cref="ConnectorAddress.StoredForm"/>.
    /// </summary>
    public JsonDocument Stored(JsonDocument configuration) => WithEachAddress(configuration, ConnectorAddress.StoredForm);

    private JsonDocument WithEachAddress(JsonDocument configuration, Func<string?, string?> form)
    {
        if (_addresses.Count == 0 || JsonNode.Parse(configuration.RootElement.GetRawText()) is not JsonObject document)
            return configuration;

        foreach (var (key, _) in _addresses)
        {
            if (document[key] is JsonValue value && value.TryGetValue<string>(out var address))
                document[key] = form(address);
        }

        return JsonDocument.Parse(document.ToJsonString());
    }

    /// <summary>
    /// <paramref name="proposed"/> with each address it leaves out, and each required one it sends
    /// blank, taken from <paramref name="stored"/>.
    /// </summary>
    public JsonDocument WithStored(JsonDocument proposed, JsonDocument? stored)
    {
        if (_addresses.Count == 0
            || stored is not { RootElement.ValueKind: JsonValueKind.Object } storedDocument
            || JsonNode.Parse(proposed.RootElement.GetRawText()) is not JsonObject document)
            return proposed;

        var kept = false;
        foreach (var (key, required) in _addresses)
        {
            if (!storedDocument.RootElement.TryGetProperty(key, out var storedAddress) || !Keeps(document, key, required))
                continue;

            document[key] = JsonNode.Parse(storedAddress.GetRawText());
            kept = true;
        }

        return kept ? JsonDocument.Parse(document.ToJsonString()) : proposed;
    }

    /// <summary>
    /// The addresses of <paramref name="keys"/> that a save of <paramref name="proposed"/> would keep
    /// from the stored configuration (<see cref="WithStored"/>).
    /// </summary>
    public IReadOnlyList<string> Kept(JsonDocument proposed, IReadOnlyCollection<string> keys)
    {
        if (keys.Count == 0 || JsonNode.Parse(proposed.RootElement.GetRawText()) is not JsonObject document)
            return [];

        return _addresses
            .Where(address => keys.Contains(address.Key) && Keeps(document, address.Key, address.Required))
            .Select(address => address.Key)
            .ToList();
    }

    /// <summary>Whether <paramref name="key"/> is an address.</summary>
    public bool Contains(string key) => _addresses.Any(address => address.Key == key);

    /// <summary>Whether <paramref name="key"/> is an address the schema lists as required.</summary>
    public bool IsRequired(string key) => _addresses.Any(address => address.Key == key && address.Required);

    private static bool Keeps(JsonObject proposed, string key, bool required) =>
        !proposed.TryGetPropertyValue(key, out var sent) || (required && IsBlank(sent));

    private static bool IsBlank(JsonNode? value) =>
        value is null || (value is JsonValue text && text.TryGetValue<string>(out var address) && string.IsNullOrWhiteSpace(address));
}
