using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;

namespace Nocturne.API.Services.Alerts;

/// <summary>What a rule needs of its channels when some send through Nocturne Relay.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RelayChannelRequirement>))]
public enum RelayChannelRequirement
{
    /// <summary>Any channels.</summary>
    [EnumMember(Value = "none"), JsonStringEnumMemberName("none")]
    None,

    /// <summary>A low rule that is not urgent: channels that all use the relay get a warning.</summary>
    [EnumMember(Value = "warn"), JsonStringEnumMemberName("warn")]
    Warn,

    /// <summary>An urgent low rule: it needs a channel that does not use the relay before one that does.</summary>
    [EnumMember(Value = "non_relay_first"), JsonStringEnumMemberName("non_relay_first")]
    NonRelayFirst,
}

/// <summary>
/// An urgent low rule cannot have channels on Nocturne Relay as its only channels at the level it
/// first sends at, since the relay can stop; other low rules only warn. "Low" is a rule that alerts for
/// low glucose, as <see cref="LowCoverage"/> reads it. Every writer of a rule's channels checks it here: the rules API
/// and the setup hub's starter rules.
/// </summary>
public static class RelayChannelRequirements
{
    internal const string NonRelayFirstDetail =
        "An urgent low alert needs a channel that does not use Nocturne Relay. Add a channel that does not use Nocturne Relay first.";

    public static RelayChannelRequirement Of(AlertRuleSeverity severity, bool alertsOnLow) =>
        !alertsOnLow ? RelayChannelRequirement.None
        : severity == AlertRuleSeverity.Critical ? RelayChannelRequirement.NonRelayFirst
        : RelayChannelRequirement.Warn;

    /// <summary>
    /// Whether a rule with <paramref name="requirement"/> may not be saved with
    /// <paramref name="channels"/>: it needs one, and every channel at the lowest level among them
    /// goes through the relay. An alert screen is not counted (<see cref="DeviceKinds.IsAlertScreen"/>).
    /// </summary>
    public static bool Refuses(
        RelayChannelRequirement requirement,
        IEnumerable<(ChannelType Type, string Destination, int FromLevel)> channels,
        Func<ChannelType, bool> isRelayed)
    {
        if (requirement != RelayChannelRequirement.NonRelayFirst)
            return false;
        var first = channels.Where(c => !ChannelDestinations.IsAlertScreen(c.Type, c.Destination))
            .GroupBy(c => c.FromLevel).MinBy(g => g.Key);
        return first is not null && first.All(c => isRelayed(c.Type));
    }

    /// <summary>
    /// Whether an urgent low rule saved with channels off the relay has none left that delivers at
    /// its lowest level, while one there goes through the relay: a platform moved to the relay, or
    /// its other channel stopped or names a member who left.
    /// </summary>
    public static bool LeftOnRelay(
        AlertRuleSeverity severity,
        bool alertsOnLow,
        IEnumerable<AlertRuleChannelSnapshot> channels,
        AlertChannelStates states)
    {
        if (Of(severity, alertsOnLow) != RelayChannelRequirement.NonRelayFirst)
            return false;
        var first = channels.Where(c => !c.IsAlertScreen).GroupBy(c => c.FromLevel).MinBy(g => g.Key)?.Select(states.Of).ToList() ?? [];
        return first.Any(v => v.Relayed) && !first.Any(v => !v.Relayed && v.IsActive);
    }
}
