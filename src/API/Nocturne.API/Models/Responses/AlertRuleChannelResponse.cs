using System.Text.Json.Serialization;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Models.Responses;

public class AlertRuleChannelResponse
{
    public Guid Id { get; set; }
    public ChannelType ChannelType { get; set; }
    /// <summary>Where the channel sends. Absent, not empty, for a caller who may not edit alert
    /// rules (<see cref="AlertRuleResponses.ChannelFor"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Destination { get; set; }
    /// <summary>Set in place of <see cref="Destination"/> when that is absent: the id of one of the
    /// tenant's channels, the same on every channel of one type and destination, so that two channels
    /// can be told apart or found equal.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SameDestinationId { get; set; }
    /// <summary>Whether an <c>in_app</c> channel goes to the caller. Set only when
    /// <see cref="Destination"/> is absent.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? GoesToCaller { get; set; }
    public string? DestinationLabel { get; set; }
    public int SortOrder { get; set; }
    /// <summary>The lowest escalation level a send goes to this channel at; 0 for every send.</summary>
    public int FromLevel { get; set; }
    /// <summary>Whether a <c>webhook</c> channel also gets a message when an alert it got ends or is
    /// acknowledged. False for every other channel type.</summary>
    public bool SendsFollowUps { get; set; }
    /// <summary>Channel-specific config (e.g. device_action capabilities). Null when unset. A caller
    /// who may not edit alert rules gets only the capabilities of a <c>device_action</c> channel.</summary>
    public object? Metadata { get; set; }
    /// <summary>Whether a webhook signing secret is stored for this channel. The secret itself is
    /// never returned.</summary>
    public bool HasSecret { get; set; }
    /// <summary>Who an <c>in_app</c> channel is sent to. Set only for in-app channels, and only
    /// for a caller who may edit alert rules.</summary>
    public InAppRecipientResponse? Recipient { get; set; }
    /// <summary>Whether the channel sends when the rule fires. The fields after it are set only for a
    /// caller who may edit alert rules.</summary>
    public AlertChannelState? State { get; set; }
    /// <summary>The name of the member a channel in <see cref="AlertChannelState.NoRecipient"/>
    /// goes to, when known.</summary>
    public string? MemberName { get; set; }
    /// <summary>Whether the channel's destination is typed in, so it stops with the access of the
    /// member who added it and can be kept by another. A WhatsApp number a member has linked since
    /// it was typed in goes to that member, and is not.</summary>
    public bool? TypedIn { get; set; }
    /// <summary>The name of the member who added a channel whose destination was typed in, when
    /// known.</summary>
    public string? AddedByName { get; set; }
    /// <summary>When a channel whose destination was typed in stops: the end of the access of the
    /// member who added it, or of the member who kept it. Null when it does not stop.</summary>
    public DateTime? StopsAt { get; set; }
}
