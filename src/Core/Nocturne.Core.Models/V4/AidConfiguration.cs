using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.V4;

/// <summary>What an AID app said it was running: its version, plugins, pump driver and therapy settings.</summary>
/// <remarks>
/// Each value is as the app sent it. AAPS 3.4 names its sensitivity and insulin plugins by number, AAPS 4.0
/// names the sensitivity plugin by its class and the insulin not at all, so none is translated or filled in.
/// </remarks>
public sealed record AidConfiguration
{
    public string? Version { get; init; }

    public string? ApsPlugin { get; init; }

    public string? SensitivityPlugin { get; init; }

    public string? InsulinPlugin { get; init; }

    public string? SmoothingPlugin { get; init; }

    public string? Pump { get; init; }

    /// <summary>The settings that change dosing, by the app's own preference name. Each value is a scalar.</summary>
    public IReadOnlyDictionary<string, JsonElement> Settings { get; init; } = new Dictionary<string, JsonElement>();

    /// <summary>Whether nothing was said, as AAPS 3.4 does until its pump driver has started.</summary>
    public bool IsEmpty => Settings.Count == 0
        && (Version ?? ApsPlugin ?? SensitivityPlugin ?? InsulinPlugin ?? SmoothingPlugin ?? Pump) is null;

    /// <summary>By value: the order of the settings and the way a number is written do not count.</summary>
    public bool Equals(AidConfiguration? other) =>
        other is not null
        && (Version, ApsPlugin, SensitivityPlugin, InsulinPlugin, SmoothingPlugin, Pump)
            == (other.Version, other.ApsPlugin, other.SensitivityPlugin, other.InsulinPlugin, other.SmoothingPlugin, other.Pump)
        && Settings.Count == other.Settings.Count
        && Settings.All(s => other.Settings.TryGetValue(s.Key, out var value) && JsonElement.DeepEquals(s.Value, value));

    public override int GetHashCode() =>
        HashCode.Combine(Version, ApsPlugin, SensitivityPlugin, InsulinPlugin, SmoothingPlugin, Pump, Settings.Count);
}

/// <summary>How a configuration reached the server, which decides how long it is known to hold.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AidConfigurationSource>))]
public enum AidConfigurationSource
{
    /// <summary>The <c>configuration</c> of a device status (AAPS 3.4), which the app repeats about every hour.</summary>
    DeviceStatus,

    /// <summary>The <c>aaps</c> settings document (AAPS 4.0), which the app writes when it connects or the configuration changes.</summary>
    SettingsDocument,
}

/// <summary>A configuration an app reported at one time.</summary>
public sealed record AidConfigurationObservation(
    DateTime At, AidConfigurationSource Source, string? App, AidConfiguration Configuration);

/// <summary>
/// A stretch of the history that reports of one configuration confirm throughout: no two of its reports are further
/// apart than <see cref="Joins"/> allows. After a longer silence the same configuration starts another period.
/// </summary>
/// <param name="Start">The first report.</param>
/// <param name="LastSeen">The last report.</param>
/// <param name="End">The start of the next period, or null for the newest.</param>
/// <param name="Source">How the first report came.</param>
/// <param name="App">The app that made the first report, when it named itself.</param>
/// <param name="Configuration">What was reported.</param>
public sealed record AidConfigurationPeriod(
    DateTime Start, DateTime LastSeen, DateTime? End, AidConfigurationSource Source, string? App,
    AidConfiguration Configuration)
{
    /// <summary>
    /// How long after a device status its configuration still counts as known. AAPS 3.4 repeats it about every hour
    /// while it uploads, so a day covers a phone that is off for a night.
    /// </summary>
    public static readonly TimeSpan KnownAfterStatus = TimeSpan.FromDays(1);

    /// <summary>
    /// Whether two reports of one configuration with none between them confirm the time between: always for a settings
    /// document, which the app writes again when something changes, and within <see cref="KnownAfterStatus"/> for a
    /// device status.
    /// </summary>
    public static bool Joins(AidConfigurationSource source, DateTime earlier, DateTime later) =>
        source == AidConfigurationSource.SettingsDocument || later - earlier <= KnownAfterStatus;
}
