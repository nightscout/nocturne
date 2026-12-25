using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Connectors.GlookoXt.Mappers;
using Nocturne.Connectors.GlookoXt.Services;
using System.Text.Json;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.GlookoXt.Models;

/// <summary>
///     The account settings the connector reads from <c>GET_USER_DATA</c>. The answer is the patient's whole
///     profile, with name, birth date and national health number, and is parsed by hand so that nothing but the
///     glucose unit and the zone is ever materialized.
/// </summary>
public sealed class GlookoXtAccount
{
    /// <summary><c>mg/dl</c> or <c>mmol/l</c>, as the profile spells it.</summary>
    public string? BloodGlucoseUnit { get; init; }

    public string? TimeZoneId { get; init; }

    /// <summary>The unit every bare glucose number is in, or null when the profile did not say.</summary>
    public GlucoseUnit? Unit => GlookoXtGlucoseUnits.Parse(BloodGlucoseUnit);

    public static GlookoXtAccount? TryParse(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            var text = element.GetString();
            if (string.IsNullOrWhiteSpace(text)) return null;
            using var nested = JsonDocument.Parse(text);
            return TryParse(nested.RootElement.Clone());
        }

        if (element.ValueKind != JsonValueKind.Object) return null;
        if (!element.TryGetProperty("profile", out var profile) || profile.ValueKind != JsonValueKind.Object) return null;

        string? Str(string name) => profile.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        return new GlookoXtAccount
        {
            BloodGlucoseUnit = Str("blood_glucose_unit"),
            TimeZoneId = Str("timezone"),
        };
    }
}
