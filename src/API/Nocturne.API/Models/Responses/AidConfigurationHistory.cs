using System.Text.Json;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Models.Responses;

/// <summary>What an AID app was running over a window. Every time is in Unix milliseconds.</summary>
/// <param name="From">Start of the window answered, later than the one asked for when not all of it could be.</param>
/// <param name="To">End of the window answered, now at the latest.</param>
/// <param name="Configurations">One entry per change, oldest first. The first can start before the window.</param>
/// <param name="Unknown">The parts of the window in which no upload says what ran.</param>
public sealed record AidConfigurationHistory(
    long From, long To, IReadOnlyList<AidConfigurationDto> Configurations, IReadOnlyList<UnknownAidConfiguration> Unknown);

/// <summary>A part of the window with no known configuration, in Unix milliseconds.</summary>
public sealed record UnknownAidConfiguration(long From, long To);

/// <summary>A configuration and the time it ran.</summary>
/// <remarks>
/// Each value is as the app sent it: AAPS 3.4 sends numbers for <see cref="Sensitivity"/> and <see cref="Insulin"/>, and
/// AAPS 4.0 sends no insulin.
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

    /// <summary>The settings that change dosing, by the app's own preference name.</summary>
    public required IReadOnlyDictionary<string, JsonElement> Settings { get; init; }

    public static AidConfigurationDto From(AidConfigurationPeriod period, DateTime knownUntil) => new()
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
    };
}
