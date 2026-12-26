using System.Text.Json;
using Nocturne.API.Models.Responses;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.AidConfigurations;

/// <summary>What changed between two configurations that <see cref="AapsVocabulary.Read"/> gave.</summary>
internal static class AidConfigurationDiff
{
    /// <remarks>
    /// A pump only one of the two names is no change: AAPS 4.0 leaves the pump out while it is not ready, such as
    /// between two pods.
    /// </remarks>
    public static IReadOnlyList<AidConfigurationChange> Between(AidConfiguration before, AidConfiguration after)
    {
        List<AidConfigurationChange> changes = [];
        AddText(AidConfigurationPart.Version, before.Version, after.Version);
        AddText(AidConfigurationPart.Aps, before.ApsPlugin, after.ApsPlugin);
        AddText(AidConfigurationPart.Sensitivity, before.SensitivityPlugin, after.SensitivityPlugin);
        AddText(AidConfigurationPart.Insulin, before.InsulinPlugin, after.InsulinPlugin);
        AddText(AidConfigurationPart.Smoothing, before.SmoothingPlugin, after.SmoothingPlugin);
        if (before.Pump is not null && after.Pump is not null)
            AddText(AidConfigurationPart.Pump, before.Pump, after.Pump);

        foreach (var name in AapsTherapyPreferences.Names)
        {
            var (old, current) = (Setting(before, name), Setting(after, name));
            if (old is { } a && current is { } b ? !JsonElement.DeepEquals(a, b) : old.HasValue != current.HasValue)
                changes.Add(new AidConfigurationChange(AidConfigurationPart.Setting, name, old, current));
        }

        return changes;

        void AddText(AidConfigurationPart part, string? old, string? current)
        {
            if (old != current)
                changes.Add(new AidConfigurationChange(part, null, Json(old), Json(current)));
        }
    }

    private static JsonElement? Setting(AidConfiguration configuration, string name) =>
        configuration.Settings.TryGetValue(name, out var value) ? value : null;

    private static JsonElement? Json(string? text) => text is null ? null : JsonSerializer.SerializeToElement(text);
}
