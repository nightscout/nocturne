using System.Text.RegularExpressions;
using Nocturne.Core.Models.ClientDevices;

namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// Which alert channel types the rule editor offers, where each one's destination comes from,
/// and the shape that destination must hold. Applied when a rule is saved.
/// </summary>
/// <remarks>
/// Delivery checks who a destination reaches, by its <see cref="ChannelDestinationMode"/>: the
/// member of an <c>in_app</c> channel, the member a linked chat account belongs to, and the access
/// of whoever typed a destination in. It never checks a destination's shape: the bot service hands
/// it to the platform adapter for the channel's type. A destination in the wrong shape therefore
/// produces a channel that is accepted, stored, and silently never delivers.
/// </remarks>
public static partial class ChannelDestinations
{
    /// <summary>
    /// Every channel type the rule editor offers, and where its destination comes from. A type
    /// missing from this map is not offered: <see cref="ChannelType.HomeAssistant"/> channels are
    /// authored by the Home Assistant integration rather than the editor, and the keys of
    /// <see cref="Superseded"/> have no delivery path at all.
    /// </summary>
    private static readonly Dictionary<ChannelType, ChannelDestinationMode> Modes = new()
    {
        [ChannelType.InApp] = ChannelDestinationMode.Member,
        [ChannelType.Webhook] = ChannelDestinationMode.UserSupplied,
        [ChannelType.DiscordDm] = ChannelDestinationMode.LinkedIdentity,
        [ChannelType.DiscordChannel] = ChannelDestinationMode.UserSupplied,
        [ChannelType.SlackDm] = ChannelDestinationMode.LinkedIdentity,
        [ChannelType.SlackChannel] = ChannelDestinationMode.UserSupplied,
        [ChannelType.TelegramDm] = ChannelDestinationMode.LinkedIdentity,
        [ChannelType.TelegramGroup] = ChannelDestinationMode.UserSupplied,
        [ChannelType.WhatsAppDm] = ChannelDestinationMode.LinkedIdentity,
        [ChannelType.ResendEmail] = ChannelDestinationMode.UserSupplied,
        [ChannelType.DeviceAction] = ChannelDestinationMode.DeviceKind,
    };

    /// <summary>
    /// The chat platform each bot-delivered channel type is addressed through. One key serves
    /// three lookups that must agree: the bot adapter name, the <c>platform</c> column of the
    /// chat identity directory, and the platform names the bot heartbeat reports.
    /// </summary>
    private static readonly Dictionary<ChannelType, string> Platforms = new()
    {
        [ChannelType.DiscordDm] = "discord",
        [ChannelType.DiscordChannel] = "discord",
        [ChannelType.SlackDm] = "slack",
        [ChannelType.SlackChannel] = "slack",
        [ChannelType.TelegramDm] = "telegram",
        [ChannelType.TelegramGroup] = "telegram",
        [ChannelType.WhatsAppDm] = "whatsapp",
        [ChannelType.ResendEmail] = "resend",
    };

    /// <summary>
    /// Channel types with no delivery path, and the types that replace them. No provider claims
    /// them, so a dispatch falls through to the unsupported-type branch and is recorded failed.
    /// <see cref="ChannelType.Telegram"/> and <see cref="ChannelType.WhatsApp"/> name a platform
    /// without naming a target; <see cref="ChannelType.WebPush"/> has no receiver, since there is
    /// no push subscription or service worker for it to reach.
    /// </summary>
    private static readonly Dictionary<ChannelType, ChannelType[]> Superseded = new()
    {
        [ChannelType.Telegram] = [ChannelType.TelegramDm, ChannelType.TelegramGroup],
        [ChannelType.WhatsApp] = [ChannelType.WhatsAppDm],
        [ChannelType.WebPush] = [ChannelType.InApp],
    };

    /// <summary>
    /// Linked-identity channel types whose platform also reaches a destination no link names:
    /// WhatsApp delivers to any phone number. A channel of such a type saved with no linked member,
    /// as every WhatsApp channel was before WhatsApp accounts could be linked, is judged as a typed
    /// destination: it delivers until the access of the member who added it ends.
    /// </summary>
    private static readonly HashSet<ChannelType> ReachesUnlinked = [ChannelType.WhatsAppDm];

    private static readonly Dictionary<ChannelType, DestinationShape> Shapes = new()
    {
        [ChannelType.DiscordDm] = new(DiscordSnowflake(), "a Discord ID (17-20 digits)"),
        [ChannelType.DiscordChannel] = new(DiscordSnowflake(), "a Discord ID (17-20 digits)"),
        [ChannelType.SlackDm] = new(SlackMemberId(), "a Slack member ID (U… or W…)"),
        [ChannelType.SlackChannel] = new(SlackChannelId(), "a Slack channel ID (C…, G… or D…)"),
        [ChannelType.TelegramDm] = new(TelegramUserId(), "a Telegram user ID (digits)"),
        [ChannelType.TelegramGroup] = new(
            TelegramGroupId(), "a Telegram group chat ID (-100…) or an @username"),
        [ChannelType.WhatsAppDm] = new(
            WhatsAppUser(), "a WhatsApp phone number with its country code (+15551234567) or user ID"),
    };

    /// <summary>The channel types the rule editor offers, each classified by destination mode.</summary>
    public static IReadOnlyCollection<ChannelType> Offered => Modes.Keys;

    /// <summary>Where this channel type's destination comes from, or null when it is not offered.</summary>
    public static ChannelDestinationMode? ModeOf(ChannelType channelType) =>
        Modes.TryGetValue(channelType, out var mode) ? mode : null;

    /// <summary>Whether the user supplies this channel type's destination and it cannot deliver without one.</summary>
    public static bool RequiresDestination(ChannelType channelType) =>
        ModeOf(channelType) == ChannelDestinationMode.UserSupplied;

    /// <summary>Whether this channel type's destination is a member's subject id.</summary>
    public static bool RoutesToMember(ChannelType channelType) =>
        ModeOf(channelType) == ChannelDestinationMode.Member;

    /// <summary>Whether this channel type's destination is filled in from the caller's linked chat identity.</summary>
    public static bool ResolvesFromLinkedIdentity(ChannelType channelType) =>
        ModeOf(channelType) == ChannelDestinationMode.LinkedIdentity;

    /// <summary>
    /// Whether this channel is judged by its typed destination: a type whose destination is typed
    /// in, or a <see cref="ReachesUnlinked"/> type saved with no linked member.
    /// </summary>
    public static bool IsTypedIn(ChannelType channelType, Guid? recipientSubjectId) =>
        ModeOf(channelType) == ChannelDestinationMode.UserSupplied
        || (ReachesUnlinked.Contains(channelType) && recipientSubjectId is null);

    /// <summary>A channel as a rule save identifies it: its type and its destination, compared exactly.</summary>
    public static (ChannelType, string) Key(ChannelType channelType, string destination) =>
        (channelType, destination);

    /// <summary>
    /// The destination as the chat identity directory stores the platform user: a WhatsApp number
    /// without its <c>+</c>, as Meta sends it.
    /// </summary>
    public static string LinkKey(ChannelType channelType, string destination) =>
        channelType == ChannelType.WhatsAppDm ? destination.TrimStart('+') : destination;

    /// <summary>The chat platform this channel type is addressed through, or null when it is not bot-delivered.</summary>
    public static string? PlatformOf(ChannelType channelType) =>
        Platforms.TryGetValue(channelType, out var platform) ? platform : null;

    /// <summary>
    /// Whether a delivery this channel type accepted counts as having reached somebody, for a rule that
    /// waits for another alert to be <c>delivered</c> (docs/alerts/engine-semantics.md §4). An
    /// <c>in_app</c> notice waits for someone to open the app, and a <c>device_action</c> can show on
    /// a connected computer that nobody sits at, or be left to an app that alerts by itself and does not
    /// report back.
    /// </summary>
    public static bool ReachesOutsideApp(ChannelType channelType) =>
        Platforms.ContainsKey(channelType) || channelType is ChannelType.Webhook or ChannelType.HomeAssistant;

    /// <summary>Whether this channel goes to an alert screen (<see cref="DeviceKinds.IsAlertScreen"/>).</summary>
    public static bool IsAlertScreen(ChannelType channelType, string destination) =>
        channelType == ChannelType.DeviceAction && DeviceKinds.IsAlertScreen(destination);

    /// <summary>The channel types <see cref="ReachesOutsideApp"/> holds for.</summary>
    public static IReadOnlyList<ChannelType> OutsideApp { get; } = [.. Enum.GetValues<ChannelType>().Where(ReachesOutsideApp)];

    /// <summary>
    /// The channel types that replace an undeliverable one, or null when this type has a
    /// delivery path.
    /// </summary>
    public static IReadOnlyList<ChannelType>? SupersededBy(ChannelType channelType) =>
        Superseded.TryGetValue(channelType, out var replacements) ? replacements : null;

    /// <summary>The shape this channel type's destination must hold, phrased for an error message.</summary>
    public static string? DescribeDestination(ChannelType channelType) =>
        Shapes.TryGetValue(channelType, out var shape) ? shape.Description : null;

    /// <summary>
    /// Whether the destination holds the shape the channel type's platform adapter addresses.
    /// Types with no shape rule accept anything, including nothing — a blank destination is
    /// rejected by <see cref="RequiresDestination"/> instead.
    /// </summary>
    public static bool IsWellFormed(ChannelType channelType, string? destination) =>
        !Shapes.TryGetValue(channelType, out var shape)
        || (destination is not null && shape.Pattern.IsMatch(destination));

    private sealed record DestinationShape(Regex Pattern, string Description);

    [GeneratedRegex(@"^\d{17,20}$")]
    private static partial Regex DiscordSnowflake();

    [GeneratedRegex("^[UW][A-Z0-9]+$")]
    private static partial Regex SlackMemberId();

    [GeneratedRegex("^[CGD][A-Z0-9]+$")]
    private static partial Regex SlackChannelId();

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex TelegramUserId();

    [GeneratedRegex(@"^(-\d+|@[A-Za-z][A-Za-z0-9_]{4,31})$")]
    private static partial Regex TelegramGroupId();

    // A phone number with its country code, with or without the + (a linked identity is the bare
    // wa_id; the bot sends every number with a +), or the business-scoped user ID WhatsApp gives a
    // user who hides their number.
    [GeneratedRegex(@"^(\+?[1-9]\d{6,14}|[A-Z]{2}\.(ENT\.)?[A-Za-z0-9]{1,128})$")]
    private static partial Regex WhatsAppUser();
}
