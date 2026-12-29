using System.Text.Json;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.AidConfigurations;

/// <summary>Reads the configuration AAPS uploads, or null when an upload holds none.</summary>
/// <remarks>The upload is already stored when it is read, so a part that cannot be read is left out and never refused.</remarks>
internal static class AapsConfigurationReader
{
    /// <summary>The key of the device status extras AAPS 3.4 sends its configuration under.</summary>
    public const string StatusKey = "configuration";

    /// <summary>The key of the settings document AAPS 4.0 keeps its configuration in.</summary>
    public const string DocumentKey = "aaps";

    private static readonly string[] PluginSections =
        ["apsConfiguration", "sensitivityConfiguration", "insulinConfiguration", "safetyConfiguration"];

    public static AidConfigurationObservation? OfStatus(DeviceStatusExtras extras)
    {
        if (Element(extras.Extras, StatusKey) is not { ValueKind: JsonValueKind.Object } sent)
            return null;

        var configuration = new AidConfiguration
        {
            Version = Text(sent, "version"),
            ApsPlugin = Text(sent, "aps"),
            SensitivityPlugin = Text(sent, "sensitivity"),
            InsulinPlugin = Text(sent, "insulin"),
            SmoothingPlugin = Text(sent, "smoothing"),
            Pump = Text(sent, "pump"),
            Settings = TherapySettings(PluginSections.Select(section => Member(sent, section))),
        };

        return configuration.IsEmpty
            ? null
            : new(
                extras.Timestamp, AidConfigurationSource.DeviceStatus,
                ColumnText.DeviceOrApp(Element(extras.Extras, "app") is { } app ? Text(app) : null), configuration);
    }

    /// <param name="document">The settings document.</param>
    /// <param name="receivedAt">When a document that names no <c>srvModified</c> was written.</param>
    /// <remarks>
    /// A report is dated by <c>signedAt</c>, but never later than the server took the document: a phone whose clock runs
    /// ahead cannot have written it later. The time is then the same however often one document is read.
    /// The document's own <c>date</c> is the time it was first created, which later writes keep. The document names no
    /// insulin, so the configuration has none.
    /// </remarks>
    public static AidConfigurationObservation? OfDocument(Settings document, DateTime receivedAt)
    {
        try
        {
            return ReadDocument(document, receivedAt);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Not JSON, or a name or text of it that no string can hold.
            return null;
        }
    }

    private static AidConfigurationObservation? ReadDocument(Settings document, DateTime receivedAt)
    {
        if (document.Key != DocumentKey || Signed(document) is not { } signed
            || Member(signed, "runningConfig") is not { ValueKind: JsonValueKind.Object } running)
            return null;

        var preferences = Member(running, "syncedPrefs");
        var configuration = new AidConfiguration
        {
            Version = Text(running, "version"),
            ApsPlugin = Text(preferences, "active_plugin_aps"),
            SensitivityPlugin = Text(preferences, "active_plugin_sensitivity"),
            SmoothingPlugin = Text(preferences, "active_plugin_smoothing"),
            Pump = Text(running, "pump"),
            Settings = TherapySettings([preferences]),
        };

        return configuration.IsEmpty
            ? null
            : new(
                ReportedAt(signed, document, receivedAt), AidConfigurationSource.SettingsDocument,
                ColumnText.DeviceOrApp(document.App), configuration);
    }

    /// <remarks>The upload repairs the text it stores, not the JSON inside it, whose names and values are read here.</remarks>
    private static JsonElement? Signed(Settings document)
    {
        if (document.AdditionalProperties is not { } fields || !fields.TryGetValue("signed", out var signed)
            || signed.ValueKind != JsonValueKind.String)
            return null;

        using var parsed = JsonDocument.Parse(StorableText.RepairJsonEscapes(signed.GetString()!));
        return parsed.RootElement.Clone();
    }

    private static DateTime ReportedAt(JsonElement signed, Settings document, DateTime receivedAt)
    {
        var written = document.SrvModified is { } mills && mills > 0 && RepresentableInstant.Holds(mills)
            ? mills.ToUtcDateTime()
            : receivedAt;
        return SignedAt(signed) is { } at && at < written ? at : written;
    }

    private static DateTime? SignedAt(JsonElement signed) => Member(signed, "signedAt") switch
    {
        { ValueKind: JsonValueKind.Number } at when at.TryGetInt64(out var mills)
            && mills > 0 && RepresentableInstant.Holds(mills) => mills.ToUtcDateTime(),
        { ValueKind: JsonValueKind.String } at => RecordTime.ParseUploaded(Text(at)),
        _ => null,
    };

    private static Dictionary<string, JsonElement> TherapySettings(IEnumerable<JsonElement?> sections)
    {
        var settings = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var section in sections)
        {
            foreach (var name in AapsTherapyPreferences.Names)
            {
                if (Member(section, name) is { } value && Scalar(value) is { } kept)
                    settings.TryAdd(name, kept);
            }
        }

        return settings;
    }

    private static JsonElement? Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True or JsonValueKind.False => value,
        // Through a decimal, since jsonb refuses a number of too large an exponent.
        JsonValueKind.Number => value.TryGetDecimal(out var number) ? JsonSerializer.SerializeToElement(number) : null,
        JsonValueKind.String => Text(value) is { } text ? JsonSerializer.SerializeToElement(text) : null,
        _ => null,
    };

    private static JsonElement? Element(Dictionary<string, object?>? extras, string key) =>
        extras?.GetValueOrDefault(key) switch
        {
            null => null,
            JsonElement element => element,
            var value => JsonSerializer.SerializeToElement(value),
        };

    private static JsonElement? Member(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } section && section.TryGetProperty(name, out var value) ? value : null;

    private static string? Text(JsonElement? parent, string name) =>
        Member(parent, name) is { } value ? Text(value) : null;

    /// <summary>A text or number as its column holds it: without the null character, which PostgreSQL refuses, and cut.</summary>
    private static string? Text(JsonElement value)
    {
        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!.Replace("\0", "").Trim(),
            JsonValueKind.Number => value.GetRawText(),
            _ => "",
        };
        return text.Length == 0 ? null : ColumnText.Fit(text, ColumnLengths.AidConfiguration.Name);
    }
}
