using System.Runtime.Serialization;
using System.Text.Json.Serialization;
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
/// An urgent low rule cannot have channels on Nocturne Relay as its only channels, since the relay
/// can stop; other low rules only warn. "Low" is the scope class <see cref="LowCoverage"/> reads.
/// </summary>
public static class RelayChannelRequirements
{
    internal const string NonRelayFirstDetail =
        "An urgent low alert needs a channel that does not use Nocturne Relay. Add a channel that does not use Nocturne Relay first.";

    public static RelayChannelRequirement Of(AlertRuleSeverity severity, RuleScopeClass scope) =>
        scope is not (RuleScopeClass.Low or RuleScopeClass.Composite) ? RelayChannelRequirement.None
        : severity == AlertRuleSeverity.Critical ? RelayChannelRequirement.NonRelayFirst
        : RelayChannelRequirement.Warn;

    /// <summary>Whether a rule with <paramref name="requirement"/> may not be saved with <paramref name="channelTypes"/>.</summary>
    public static bool Refuses(
        RelayChannelRequirement requirement, IReadOnlyCollection<ChannelType> channelTypes, Func<ChannelType, bool> isRelayed) =>
        requirement == RelayChannelRequirement.NonRelayFirst
        && channelTypes.Count > 0
        && channelTypes.All(isRelayed);
}
