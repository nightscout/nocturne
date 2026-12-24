using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Alerts;

/// <summary>What a <see cref="RelayNoticeMessage"/> says. No <see cref="AlertPayloadKind"/> shares a name with it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RelayNoticeKind>))]
public enum RelayNoticeKind
{
    /// <summary>Nocturne Relay does not send alerts, so they go to the fallback channels.</summary>
    [EnumMember(Value = "relay_stopped"), JsonStringEnumMemberName("relay_stopped")]
    RelayStopped,

    /// <summary>Nocturne Relay sends alerts again.</summary>
    [EnumMember(Value = "relay_restored"), JsonStringEnumMemberName("relay_restored")]
    RelayRestored,
}

/// <summary>
/// The message a fallback channel gets when Nocturne Relay stops or starts to send alerts. It is no
/// <see cref="AlertPayload"/> and has none of its fields but <c>Kind</c> and <c>TenantId</c>, so that no
/// receiver takes it for a glucose alert.
/// </summary>
public sealed record RelayNoticeMessage
{
    public required RelayNoticeKind Kind { get; init; }

    /// <summary>The same on every try of one message.</summary>
    public required Guid Id { get; init; }

    public required Guid TenantId { get; init; }

    /// <summary>The name of the site.</summary>
    public required string Site { get; init; }

    /// <summary>When the relay stopped.</summary>
    public required DateTime Since { get; init; }

    /// <summary>
    /// Why the relay does not send, a wire name of <c>RelayHold</c>. A webhook only: a chat or an email can
    /// go to people who may not know it, and says to look in the app.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Cause { get; init; }
}
