using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Models.Responses;

/// <summary>What an AID app was running over a window. Every time is in Unix milliseconds.</summary>
/// <param name="From">Start of the window answered, later than the one asked for when not all of it could be.</param>
/// <param name="To">End of the window answered, now at the latest.</param>
/// <param name="Configurations">One entry per change, oldest first. The first can start before the window.</param>
/// <param name="Unknown">The parts of the window in which no upload says what ran.</param>
/// <param name="Recorded">
/// Whether a configuration of any time is known. False for a person who does not use such an app, for whom an unknown
/// window says nothing.
/// </param>
public sealed record AidConfigurationHistory(
    long From, long To, IReadOnlyList<AidConfigurationDto> Configurations, IReadOnlyList<UnknownAidConfiguration> Unknown,
    bool Recorded);

/// <summary>What an AID app was running in two windows.</summary>
/// <param name="A">The first window.</param>
/// <param name="B">The second window.</param>
/// <param name="Differences">
/// What the last configuration known in <paramref name="B"/> has other than the last one known in <paramref name="A"/>.
/// Null when none is known in one of them.
/// </param>
public sealed record AidConfigurationComparison(
    AidConfigurationHistory A, AidConfigurationHistory B, IReadOnlyList<AidConfigurationChange>? Differences);

/// <summary>What one part of a configuration was before and after.</summary>
/// <param name="Part">The part.</param>
/// <param name="Setting">The app's own preference name of a <see cref="AidConfigurationPart.Setting"/>, else null.</param>
/// <param name="Before">The value before, or null when the app did not send it.</param>
/// <param name="After">The value after, or null when the app does not send it.</param>
public sealed record AidConfigurationChange(
    AidConfigurationPart Part, string? Setting, JsonElement? Before, JsonElement? After);

[JsonConverter(typeof(JsonStringEnumConverter<AidConfigurationPart>))]
public enum AidConfigurationPart
{
    Version,
    Aps,
    Sensitivity,
    Insulin,
    Smoothing,
    Pump,
    Setting,
}

/// <summary>A part of the window with no known configuration, in Unix milliseconds.</summary>
public sealed record UnknownAidConfiguration(long From, long To);

/// <summary>A configuration and the time it ran.</summary>
/// <remarks>
/// A plugin has the class name AAPS 4.0 gives it, also when AAPS 3.4 sent a number. AAPS 4.0 sends no insulin, and AAPS
/// 3.4 only the settings of the plugins that run.
/// </remarks>
public sealed record AidConfigurationDto
{
    /// <summary>
    /// The first report of this configuration, or the first after a silence of more than a day when the reports before
    /// that lie outside the answer.
    /// </summary>
    public required long Mills { get; init; }

    /// <summary>The last report of this configuration.</summary>
    public required long LastSeenMills { get; init; }

    /// <summary>When another configuration was reported, or null while this is the newest.</summary>
    public long? EndMills { get; init; }

    /// <summary>
    /// The time up to which this configuration is known to have run. Earlier than <see cref="EndMills"/>, or than now,
    /// when the app stopped saying what it runs. A silence before that is in <see cref="AidConfigurationHistory.Unknown"/>.
    /// </summary>
    public required long KnownUntilMills { get; init; }

    public required AidConfigurationSource Source { get; init; }

    public string? App { get; init; }

    public string? Version { get; init; }

    public string? Aps { get; init; }

    public string? Sensitivity { get; init; }

    public string? Insulin { get; init; }

    public string? Smoothing { get; init; }

    public string? Pump { get; init; }

    /// <summary>
    /// The settings that change dosing, by the app's own preference name: a number, a boolean or a text. Glucose is in
    /// mg/dL.
    /// </summary>
    public required IReadOnlyDictionary<string, JsonElement> Settings { get; init; }

    /// <summary>
    /// What is other than in the entry before, or null when the answer holds none before. A value the app did not send
    /// in one of the two is null there.
    /// </summary>
    public IReadOnlyList<AidConfigurationChange>? Changes { get; init; }

    public static AidConfigurationDto From(
        AidConfigurationPeriod period, DateTime knownUntil, IReadOnlyList<AidConfigurationChange>? changes) => new()
        {
            Mills = period.Start.ToMills(),
            LastSeenMills = period.LastSeen.ToMills(),
            EndMills = period.End?.ToMills(),
            KnownUntilMills = knownUntil.ToMills(),
            Source = period.Source,
            App = period.App,
            Version = period.Configuration.Version,
            Aps = period.Configuration.ApsPlugin,
            Sensitivity = period.Configuration.SensitivityPlugin,
            Insulin = period.Configuration.InsulinPlugin,
            Smoothing = period.Configuration.SmoothingPlugin,
            Pump = period.Configuration.Pump,
            Settings = period.Configuration.Settings,
            Changes = changes,
        };
}
