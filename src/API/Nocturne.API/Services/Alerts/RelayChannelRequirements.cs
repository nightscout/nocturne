using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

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
/// first sends at, since the relay can stop; other low rules only warn. "Low" is the scope class
/// <see cref="LowCoverage"/> reads. Every writer of a rule's channels checks it here: the rules API
/// and the setup hub's starter rules.
/// </summary>
public static class RelayChannelRequirements
{
    internal const string NonRelayFirstDetail =
        "An urgent low alert needs a channel that does not use Nocturne Relay. Add a channel that does not use Nocturne Relay first.";

    public static RelayChannelRequirement Of(AlertRuleSeverity severity, RuleScopeClass scope) =>
        scope is not (RuleScopeClass.Low or RuleScopeClass.Composite) ? RelayChannelRequirement.None
        : severity == AlertRuleSeverity.Critical ? RelayChannelRequirement.NonRelayFirst
        : RelayChannelRequirement.Warn;

    /// <summary>
    /// Whether a rule with <paramref name="requirement"/> may not be saved with
    /// <paramref name="channels"/>: it needs one, and every channel at the lowest level among them
    /// goes through the relay.
    /// </summary>
    public static bool Refuses(
        RelayChannelRequirement requirement,
        IReadOnlyCollection<(ChannelType Type, int FromLevel)> channels,
        Func<ChannelType, bool> isRelayed)
    {
        if (requirement != RelayChannelRequirement.NonRelayFirst || channels.Count == 0)
            return false;
        var lowest = channels.Min(c => c.FromLevel);
        return channels.Where(c => c.FromLevel == lowest).All(c => isRelayed(c.Type));
    }

    /// <summary>
    /// Whether an urgent low rule saved with channels off the relay has none left that delivers at
    /// its lowest level, while one there goes through the relay: a platform moved to the relay, or
    /// its other channel stopped or names a member who left.
    /// </summary>
    public static bool LeftOnRelay(
        AlertRuleSeverity severity,
        RuleScopeClass scope,
        IReadOnlyCollection<AlertRuleChannelSnapshot> channels,
        AlertChannelStates states)
    {
        if (Of(severity, scope) != RelayChannelRequirement.NonRelayFirst || channels.Count == 0)
            return false;
        var lowest = channels.Where(c => c.FromLevel == channels.Min(x => x.FromLevel)).Select(states.Of).ToList();
        return lowest.Any(v => v.Relayed) && !lowest.Any(v => !v.Relayed && v.IsActive);
    }
}
