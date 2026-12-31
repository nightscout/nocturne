using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Alerts.Webhooks;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Checks an alert rule's delivery channels from a request and turns them into what the repository
/// stores, for every writer that takes channels from a caller: the rule editor and the setup hub's
/// starter rules.
/// </summary>
public sealed class AlertRuleChannelWriter(ISecretEncryptionService encryption)
{
    /// <summary>Why a channel that goes to a member is not kept, for the rule editor and the setup hub.</summary>
    internal const string KeepMemberChannelDetail =
        "Only a channel with a typed-in destination can be kept. A channel to a member sends again when that member has access.";

    /// <summary>
    /// Fills in a DM channel's destination from the caller's linked identity on that channel's
    /// platform, routes an in-app channel (see <see cref="ResolveInAppRecipientAsync"/>), and
    /// rejects a channel list whose destinations cannot deliver: an in-app channel naming no
    /// member, a <c>device_action</c> channel naming an unknown kind or capability, a channel type
    /// with no delivery path, a channel type that needs a destination and was given none, or a
    /// destination the platform adapter cannot address. Delivery inspects only who a destination
    /// reaches (<see cref="AlertChannelStates"/>), never its shape, so an unrejected one becomes a
    /// channel that stores fine and never delivers. Returns why the
    /// first offender is rejected, or null when all channels are valid. <paramref name="subjectId"/>
    /// is the caller, whose linked identities fill in a DM destination.
    /// </summary>
    /// <param name="channels">
    /// The requested channels, whose destinations are filled in and rewritten in place; null is valid.
    /// </param>
    /// <param name="storedRecipients">
    /// The in-app recipients already stored where these channels come from, which may have left
    /// the site since.
    /// </param>
    /// <param name="db">
    /// The context the caller's linked identities are read on, and whose tenant the members are looked up in.
    /// </param>
    /// <param name="members">
    /// Resolves an in-app channel's destination to a member of the tenant.
    /// </param>
    /// <param name="subjectId">
    /// The caller, or null for none; an in-app channel naming no member is delivered to it.
    /// </param>
    /// <param name="now">The instant a member's end date is judged at.</param>
    /// <param name="ct">
    /// Cancels the operation.
    /// </param>
    public async Task<string?> ResolveAndValidateAsync(
        List<CreateAlertRuleChannelRequest>? channels,
        IReadOnlySet<string> storedRecipients,
        NocturneDbContext db,
        ITenantMembershipRepository members,
        Guid? subjectId,
        DateTime now,
        CancellationToken ct)
    {
        if (channels is null)
        {
            return null;
        }

        if (channels.Count > AlertRuleLimits.MaxChannels)
        {
            return $"A rule can have at most {AlertRuleLimits.MaxChannels} channels.";
        }

        foreach (var ch in channels)
        {
            if (RejectOversizedDestination(ch) is { } badLength)
            {
                return badLength;
            }

            if (RejectOversizedSecret(ch) is { } badSecret)
            {
                return badSecret;
            }

            if (ch.ChannelType == ChannelType.DeviceAction)
            {
                if (RejectInvalidDeviceActionChannel(ch) is { } badDevice)
                {
                    return badDevice;
                }

                continue;
            }

            if (ChannelDestinations.SupersededBy(ch.ChannelType) is { } replacements)
            {
                return $"A {EnumWireNames<ChannelType>.Of(ch.ChannelType)} channel has no delivery path. Use "
                    + $"{string.Join(" or ", replacements.Select(EnumWireNames<ChannelType>.Of))} instead.";
            }

            if (ChannelDestinations.RoutesToMember(ch.ChannelType))
            {
                var goesToSaver = string.IsNullOrWhiteSpace(ch.Destination)
                                  || storedRecipients.Contains(ch.Destination);
                var member = await ResolveInAppRecipientAsync(members, db.TenantId, ch.Destination, storedRecipients, subjectId, now, ct);
                if (member is null)
                {
                    return goesToSaver
                        ? $"A {EnumWireNames<ChannelType>.Of(ch.ChannelType)} channel without a member to name is "
                            + "delivered to the member who saves it, and this caller is not a "
                            + "member of this site."
                        : $"A {EnumWireNames<ChannelType>.Of(ch.ChannelType)} channel's destination must be the subject "
                            + $"id of a member of this site; got '{ch.Destination}'.";
                }

                ch.Destination = member.Value.ToString();
                continue;
            }

            if (ChannelDestinations.ResolvesFromLinkedIdentity(ch.ChannelType)
                && string.IsNullOrWhiteSpace(ch.Destination))
            {
                var platform = ChannelDestinations.PlatformOf(ch.ChannelType)!;
                ch.Destination = await ResolveLinkedPlatformUserIdAsync(db, platform, subjectId, ct);
                if (ch.Destination is null)
                {
                    var name = PlatformDisplayName(platform);
                    var link = platform == "discord"
                        ? "Link Discord in your settings, under Chat accounts"
                        : $"Send /connect to the Nocturne bot in {name}";
                    var destination = platform == "whatsapp" ? "WhatsApp number" : $"{name} user ID";
                    return $"No linked {name} account for this user. {link}, "
                        + $"or enter a {destination} as the destination.";
                }
            }

            if (ChannelDestinations.RequiresDestination(ch.ChannelType)
                && string.IsNullOrWhiteSpace(ch.Destination))
            {
                return $"A {EnumWireNames<ChannelType>.Of(ch.ChannelType)} channel requires a destination.";
            }

            if (!ChannelDestinations.IsWellFormed(ch.ChannelType, ch.Destination))
            {
                return $"A {EnumWireNames<ChannelType>.Of(ch.ChannelType)} channel's destination must be "
                    + $"{ChannelDestinations.DescribeDestination(ch.ChannelType)}; "
                    + $"got '{ch.Destination}'.";
            }
        }

        return null;
    }

    /// <summary>
    /// The largest signing secret accepted, measured in UTF-8 bytes because that — not the
    /// character count — is what the stored ciphertext is sized from. Stating the bound keeps a
    /// secret of legal length in non-Latin script from being discovered as a 500 at the column.
    /// </summary>
    internal const int SecretMaxBytes = 256;

    /// <summary>The size of a signing secret as it is stored: see <see cref="SecretMaxBytes"/>.</summary>
    internal static int SecretBytes(string? secret) => System.Text.Encoding.UTF8.GetByteCount(secret?.Trim() ?? string.Empty);

    private static string? RejectOversizedSecret(CreateAlertRuleChannelRequest ch) =>
        SecretBytes(ch.Secret) is var bytes && bytes <= SecretMaxBytes
            ? null
            : $"A {EnumWireNames<ChannelType>.Of(ch.ChannelType)} channel's signing secret must be at most "
                + $"{SecretMaxBytes} bytes once UTF-8 encoded; got {bytes}.";

    private static string? RejectOversizedDestination(CreateAlertRuleChannelRequest ch)
    {
        if (ch.Destination?.Length > ColumnLengths.AlertRuleChannel.Destination)
        {
            return $"A {EnumWireNames<ChannelType>.Of(ch.ChannelType)} channel's destination must be at most "
                + $"{ColumnLengths.AlertRuleChannel.Destination} characters.";
        }

        return ch.ChannelType == ChannelType.Webhook
               && WebhookProvider.UrlsOf(ch.Destination ?? "").Length > WebhookRequestSender.MaxUrls
            ? $"A webhook channel can name at most {WebhookRequestSender.MaxUrls} addresses."
            : null;
    }

    private static string? RejectInvalidDeviceActionChannel(CreateAlertRuleChannelRequest ch)
    {
        if (string.IsNullOrWhiteSpace(ch.Destination) || !DeviceKinds.IsValid(ch.Destination))
        {
            return $"A device_action channel's destination must be a device kind "
                + $"({string.Join(", ", DeviceKinds.All)}); got '{ch.Destination}'.";
        }

        var requested = DeviceCapabilities.ParseRequestedCapabilities(SerializeMetadata(ch.Metadata));
        foreach (var capability in requested)
        {
            if (!DeviceCapabilities.IsKnown(capability))
            {
                return $"Unknown device capability '{capability}'.";
            }

            if (!DeviceCapabilities.Registry[capability].Kinds.Contains(ch.Destination))
            {
                return $"Capability '{capability}' is not available on "
                    + $"device kind '{ch.Destination}'.";
            }
        }

        return null;
    }

    /// <summary>
    /// Returns the platform user ID linked to the calling subject within this tenant, or null when
    /// the subject has no link on that platform. Resolution happens here rather than at
    /// delivery because a dispatch runs from the background orchestrator, where there is no caller
    /// to attribute a DM to — and a rule carries no owner of its own.
    /// </summary>
    private static async Task<string?> ResolveLinkedPlatformUserIdAsync(
        NocturneDbContext db, string platform, Guid? subjectId, CancellationToken ct)
    {
        if (subjectId is null)
        {
            return null;
        }

        return await ChatLinks.ReachableOfTenant(db, db.TenantId)
            .Where(d => d.NocturneUserId == subjectId.Value && d.Platform == platform)
            .OrderBy(d => d.CreatedAt)
            .Select(d => d.PlatformUserId)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// The member an in-app channel delivers to: the member it names, or the caller when it names
    /// none. Null when it names a subject who may not receive (<see cref="InAppRecipients"/>).
    /// </summary>
    /// <remarks>
    /// A stored recipient who has since left the site, or can no longer receive, goes to the
    /// caller as well, rather than failing the save: the editor sends back the destination it
    /// loaded, so refusing it would leave the rule uneditable, and keeping it would leave the
    /// channel reaching no one.
    /// </remarks>
    private static async Task<Guid?> ResolveInAppRecipientAsync(
        ITenantMembershipRepository members, Guid tenantId, string? destination, IReadOnlySet<string> storedRecipients,
        Guid? subjectId, DateTime now, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(destination)
            && await InAppRecipients.ResolveAsync(members, tenantId, destination, now, ct) is { } named)
        {
            return named;
        }

        if (!string.IsNullOrWhiteSpace(destination) && !storedRecipients.Contains(destination))
        {
            return null;
        }

        return await InAppRecipients.ResolveAsync(members, tenantId, subjectId?.ToString(), now, ct);
    }

    /// <summary>The in-app recipients stored on <paramref name="channels"/>.</summary>
    public static HashSet<string> InAppRecipientsOf(IEnumerable<AlertRuleChannelSnapshot> channels) =>
        channels.Where(c => c.ChannelType == ChannelType.InApp).Select(c => c.Destination).ToHashSet();

    public static readonly IReadOnlySet<string> NoStoredRecipients = new HashSet<string>();

    /// <summary>A chat platform's name as a person reads it.</summary>
    internal static string PlatformDisplayName(string platform) => platform switch
    {
        "whatsapp" => "WhatsApp",
        _ => char.ToUpperInvariant(platform[0]) + platform[1..],
    };

    /// <summary>
    /// The channels as stored, once <see cref="ResolveAndValidateAsync"/> has accepted them. A
    /// secret omitted from the request keeps the one stored against its channel type and
    /// destination (<see cref="AlertRuleChannelWrite.KeepsStoredSecret"/>); one that is empty once
    /// trimmed clears it.
    /// </summary>
    /// <remarks>
    /// A channel whose destination was typed in is stamped with <paramref name="saverId"/>, the
    /// caller, and <paramref name="saverAccessEndsAt"/>, when the caller's access ends
    /// (<see cref="Extensions.HttpContextExtensions.CallerAccessEndsAt"/>), so it stops then; a
    /// write no member makes stamps nothing. The repository keeps the stamps of a channel the rule
    /// already holds (<see cref="AlertRuleChannelWrite.AddedBySubjectId"/>). A direct message is
    /// stamped with the member its linked account belongs to, read from the chat links of
    /// <paramref name="db"/>'s tenant, so it can still name them once the link is gone.
    /// </remarks>
    public async Task<List<AlertRuleChannelWrite>> ToWritesAsync(
        IEnumerable<CreateAlertRuleChannelRequest> requests,
        Guid? saverId,
        DateTime? saverAccessEndsAt,
        NocturneDbContext db,
        CancellationToken ct)
    {
        var channels = requests.ToList();
        IReadOnlyDictionary<(string Platform, string PlatformUserId), Guid> links =
            new Dictionary<(string, string), Guid>();
        if (channels.Any(c => ChannelDestinations.ResolvesFromLinkedIdentity(c.ChannelType)))
            links = await ChatLinks.KeyMapOfTenantAsync(db, db.TenantId, ct);

        return channels.Select(req =>
        {
            var destination = req.Destination ?? string.Empty;
            var mode = ChannelDestinations.ModeOf(req.ChannelType);
            Guid? recipient = mode == ChannelDestinationMode.LinkedIdentity
                              && links.TryGetValue(
                                  (ChannelDestinations.PlatformOf(req.ChannelType)!,
                                   ChannelDestinations.LinkKey(req.ChannelType, destination)),
                                  out var linked)
                ? linked
                : null;
            var stamped = ChannelDestinations.IsTypedIn(req.ChannelType, recipient) && saverId is not null;
            return new AlertRuleChannelWrite(
                req.ChannelType,
                destination,
                AddedBySubjectId: stamped ? saverId : null,
                StopsAt: stamped ? saverAccessEndsAt : null,
                RecipientSubjectId: recipient,
                req.DestinationLabel,
                SerializeMetadata(req.Metadata),
                Secret: req.Secret is null ? null : EncryptSecret(req.Secret),
                KeepsStoredSecret: req.Secret is null,
                FromLevel: req.FromLevel,
                SendsFollowUps: req.ChannelType == ChannelType.Webhook ? req.SendsFollowUps : null);
        }).ToList();
    }

    /// <summary>
    /// Ciphertext for a caller-supplied secret, or null when it is blank. Surrounding whitespace is
    /// dropped rather than signed with: it does not survive a copy-paste round trip through the
    /// receiver's own configuration.
    /// </summary>
    public string? EncryptSecret(string? secret)
    {
        var trimmed = secret?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : encryption.Encrypt(trimmed);
    }

    public static string? SerializeMetadata(object? metadata) =>
        metadata is not null ? JsonSerializer.Serialize(metadata) : null;
}
