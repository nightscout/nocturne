using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// Reason why a notification <see cref="ChannelType"/> is not <see cref="ChannelStatus.Available"/> now.
/// </summary>
/// <seealso cref="ChannelStatus"/>
/// <seealso cref="ChannelType"/>
[JsonConverter(typeof(JsonStringEnumConverter<ChannelUnavailableReason>))]
public enum ChannelUnavailableReason
{
    /// <summary>
    /// The adapter for this channel has not been configured (e.g., missing bot token or webhook URL).
    /// </summary>
    [EnumMember(Value = "adapter_not_configured"), JsonStringEnumMemberName("adapter_not_configured")]
    AdapterNotConfigured,

    /// <summary>
    /// The bot has not reported for too long, or never has since the API started, so it may be down.
    /// </summary>
    [EnumMember(Value = "heartbeat_stale"), JsonStringEnumMemberName("heartbeat_stale")]
    HeartbeatStale,

    /// <summary>
    /// The API started a moment ago and the bot has not reported to it yet, so whether the channel
    /// delivers is not known.
    /// </summary>
    [EnumMember(Value = "not_reported_yet"), JsonStringEnumMemberName("not_reported_yet")]
    NotReportedYet,

    /// <summary>The channel sends through Nocturne Relay, which does not deliver now.</summary>
    [EnumMember(Value = "relay_unavailable"), JsonStringEnumMemberName("relay_unavailable")]
    RelayUnavailable,
}
