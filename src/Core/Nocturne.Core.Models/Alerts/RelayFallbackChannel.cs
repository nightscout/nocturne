using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Alerts;

/// <summary>A channel of this server that gets an alert a chat channel could not deliver, and the messages of a relay outage.</summary>
/// <param name="ChannelType">The kind of channel.</param>
/// <param name="Destination">Where it sends: see <see cref="ChannelDestinations"/>.</param>
/// <param name="AddedBySubjectId">As <see cref="AlertRuleChannelWrite.AddedBySubjectId"/>: who typed the destination in.</param>
/// <param name="StopsAt">As <see cref="AlertRuleChannelSnapshot.StopsAt"/>: when the access of who typed it in ends.</param>
/// <param name="Secret">A webhook's signing secret as ciphertext, or null to send unsigned.</param>
public sealed record RelayFallbackChannel(
    [property: JsonPropertyName("channelType")] ChannelType ChannelType,
    [property: JsonPropertyName("destination")] string Destination,
    [property: JsonPropertyName("addedBySubjectId")] Guid? AddedBySubjectId = null,
    [property: JsonPropertyName("stopsAt")] DateTime? StopsAt = null,
    [property: JsonPropertyName("secret"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Secret = null)
{
    /// <summary>
    /// The channel types a fallback may use: the ones this server delivers without the relay, or
    /// through its own bot credentials. A type the bot reaches through the relay when an alert falls
    /// back is skipped then.
    /// </summary>
    public static readonly IReadOnlySet<ChannelType> Allowed = new HashSet<ChannelType>
    {
        ChannelType.InApp,
        ChannelType.Webhook,
        ChannelType.ResendEmail,
        ChannelType.DiscordChannel,
        ChannelType.SlackChannel,
        ChannelType.TelegramGroup,
    };

    /// <summary>Whether a fallback may use this channel: an allowed type with a destination.</summary>
    public bool IsUsable => Allowed.Contains(ChannelType) && !string.IsNullOrWhiteSpace(Destination);
}
