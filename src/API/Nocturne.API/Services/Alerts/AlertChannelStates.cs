using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Whether each of a tenant's alert channels delivers at one instant (<see cref="AlertChannelState"/>).
/// Delivery, the rule responses, low coverage and the owner's notice all read it from here.
/// </summary>
/// <remarks>
/// A channel is judged by where its destination comes from (<see cref="ChannelDestinations.ModeOf"/>):
/// <list type="bullet">
///   <item>
///     A channel that goes to a member, an <c>in_app</c> channel or a direct message, delivers
///     while that member may receive (<see cref="InAppRecipients"/>): a live membership whose
///     roles or permissions grant any access. A member who may read nothing gets no glucose
///     values by either. An <c>in_app</c> channel names the member; a direct message's member is
///     the one its destination is linked to in this tenant. The bot hands a destination to the
///     platform as it is, so without this a removed member, or one whose access has ended, would
///     keep receiving the tenant's alerts in their own chat.
///   </item>
///   <item>A channel whose destination was typed in delivers until its stop (<see cref="AlertRuleChannelSnapshot.StopsAt"/>).</item>
///   <item>A device channel, and one an integration made, always delivers.</item>
///   <item>A channel of a type with no delivery path (<see cref="ChannelDestinations.SupersededBy"/>) never delivers.</item>
/// </list>
/// A channel that sends through Nocturne Relay (<see cref="RelayHealth.IsRelayed"/>) and
/// would deliver by the rules above delivers only while the relay does on its platform
/// (<see cref="AlertChannelState.RelayUnavailable"/>).
/// Nothing is deleted when a channel does not deliver, so it delivers again with no edit once its
/// member may receive again. Removal deletes a member's chat links, so a member who joins again
/// must link their chat account again before a direct message reaches them, and a typed destination
/// judged by their link is stopped then (<see cref="Nocturne.Infrastructure.Data.Repositories.MemberCreations.StopTypedDestinationsLinkedToAsync"/>).
/// </remarks>
public sealed class AlertChannelStates
{
    private readonly IReadOnlyDictionary<Guid, TenantMemberRecord>? _receivers;
    private readonly IReadOnlyDictionary<(string Platform, string PlatformUserId), Guid> _links;
    private readonly DateTime _now;
    private readonly RelayChannels _relay;

    private AlertChannelStates(
        IReadOnlyDictionary<Guid, TenantMemberRecord>? receivers,
        IReadOnlyDictionary<(string, string), Guid> links,
        DateTime now,
        RelayChannels relay)
    {
        _receivers = receivers;
        _links = links;
        _now = now;
        _relay = relay;
    }

    /// <summary>The relay as the channels judged here see it: which types it carries, and whether each delivers.</summary>
    public sealed record RelayChannels(RelayHealth? Health)
    {
        public static readonly RelayChannels None = new((RelayHealth?)null);

        public bool IsRelayed(ChannelType channelType) => Health?.IsRelayed(channelType) == true;

        public static async Task<RelayChannels> LoadAsync(IRelayChannelGate gate, CancellationToken ct) =>
            new(await gate.HealthAsync(ct));

        /// <summary>The relay's health, read only when a channel among <paramref name="channels"/> is a chat platform's.</summary>
        public static async Task<RelayChannels> LoadAsync(
            IRelayChannelGate gate, IEnumerable<AlertRuleChannelSnapshot> channels, CancellationToken ct) =>
            channels.Any(c => ChannelDestinations.PlatformOf(c.ChannelType) is not null)
                ? await LoadAsync(gate, ct)
                : new((RelayHealth?)null);
    }

    /// <summary>
    /// Reads what judging <paramref name="channels"/> of <paramref name="tenantId"/> at
    /// <paramref name="now"/> needs, and nothing a channel of another kind would.
    /// </summary>
    public static async Task<AlertChannelStates> LoadAsync(
        IEnumerable<AlertRuleChannelSnapshot> channels,
        Guid tenantId,
        DateTime now,
        ITenantMembershipRepository members,
        INocturneDbContextFactory contexts,
        IRelayChannelGate relay,
        CancellationToken ct)
    {
        var list = channels as IReadOnlyCollection<AlertRuleChannelSnapshot> ?? channels.ToList();
        var relayChannels = await RelayChannels.LoadAsync(relay, list, ct);
        var modes = list.Select(c => ChannelDestinations.ModeOf(c.ChannelType)).ToHashSet();
        var linked = modes.Contains(ChannelDestinationMode.LinkedIdentity);
        if (!linked && !modes.Contains(ChannelDestinationMode.Member))
            return new AlertChannelStates(new Dictionary<Guid, TenantMemberRecord>(), new Dictionary<(string, string), Guid>(), now, relayChannels);

        var receivers = (await members.ListLivePeopleAsync(tenantId, now, ct))
            .Where(InAppRecipients.MayReceive)
            .ToDictionary(m => m.SubjectId);

        IReadOnlyDictionary<(string Platform, string PlatformUserId), Guid> links =
            new Dictionary<(string, string), Guid>();
        if (linked)
        {
            await using var db = await contexts.CreatePlatformAsync(ct);
            links = await ChatLinks.KeyMapOfTenantAsync(db, tenantId, reachableOnly: true, ct);
        }

        return new AlertChannelStates(receivers, links, now, relayChannels);
    }

    /// <summary>
    /// <see cref="LoadAsync"/>, or <see cref="Unread"/> when the store fails, for a caller whose other
    /// alerts and channels must not wait on the members, or must not take unread members for a stopped channel.
    /// </summary>
    public static async Task<AlertChannelStates> LoadOrUnreadAsync(
        IEnumerable<AlertRuleChannelSnapshot> channels,
        Guid tenantId,
        DateTime now,
        ITenantMembershipRepository members,
        INocturneDbContextFactory contexts,
        IRelayChannelGate relay,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            return await LoadAsync(channels, tenantId, now, members, contexts, relay, ct);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogError(ex,
                "The members of tenant {TenantId} could not be read; alert channels that go to a member are not confirmed",
                tenantId);
            return Unread(now, await RelayChannels.LoadAsync(relay, ct));
        }
    }

    /// <summary>
    /// The states when the members and chat links could not be read. A channel judged from its
    /// own row is judged as ever; a channel that goes to a member is not confirmed, so it is not
    /// sent. Read through <see cref="LoadOrUnreadAsync"/>.
    /// </summary>
    public static AlertChannelStates Unread(DateTime now, RelayChannels relay) =>
        new(null, new Dictionary<(string, string), Guid>(), now, relay);

    /// <summary>
    /// The channel's state, the member it goes to when it names one, and, when it does not deliver,
    /// why, worded for a delivery's error.
    /// </summary>
    public AlertChannelVerdict Of(AlertRuleChannelSnapshot channel)
    {
        var verdict = OfDestination(channel);
        if (!_relay.IsRelayed(channel.ChannelType))
            return verdict;

        verdict = verdict with { Relayed = true };
        var hold = _relay.Health!.HoldOn(channel.ChannelType);
        return verdict.IsActive && hold != RelayHold.None
            ? verdict with
            {
                State = AlertChannelState.RelayUnavailable,
                Reason = $"Not sent: {_relay.Health.ReasonOn(channel.ChannelType)}",
                RelayHold = hold,
            }
            : verdict;
    }

    /// <summary>
    /// What the member the channel goes to may change; <see cref="ChatAlertRecipient.Unknown"/> for a
    /// channel that goes to no member known by their link, such as a group or a typed number.
    /// </summary>
    public ChatAlertRecipient RecipientOf(AlertRuleChannelSnapshot channel) =>
        OfDestination(channel) is { IsActive: true, MemberSubjectId: { } subject }
        && _receivers?.GetValueOrDefault(subject) is { } member
            ? new ChatAlertRecipient
            {
                CanSetTherapy = member.Holds(Scope.TherapyReadWrite),
                CanChangeRule = member.Holds(Scope.AlertsReadWrite),
                HasFullAccess = member.Holds(Scope.FullAccess),
            }
            : ChatAlertRecipient.Unknown;

    private AlertChannelVerdict OfDestination(AlertRuleChannelSnapshot channel)
    {
        switch (ChannelDestinations.ModeOf(channel.ChannelType))
        {
            case ChannelDestinationMode.Member or ChannelDestinationMode.LinkedIdentity
                when _receivers is null && !ChannelDestinations.IsTypedIn(channel.ChannelType, channel.RecipientSubjectId):
                return new(AlertChannelState.NoRecipient, null,
                    "Not sent: the members of this site could not be read")
                { Unknown = true };

            case ChannelDestinationMode.Member:
                if (!Guid.TryParse(channel.Destination, out var named))
                    return new(AlertChannelState.NoRecipient, null, "In-app channel names no recipient");
                return _receivers!.ContainsKey(named)
                    ? new(AlertChannelState.Active, named, null)
                    : new(AlertChannelState.NoRecipient, named,
                        "In-app recipient is not a member of this site who holds any access");

            case ChannelDestinationMode.LinkedIdentity:
                var platform = ChannelDestinations.PlatformOf(channel.ChannelType)!;
                var account = AlertRuleChannelWriter.PlatformDisplayName(platform);
                if (!_links.TryGetValue((platform, ChannelDestinations.LinkKey(channel.ChannelType, channel.Destination)), out var linked))
                    return ChannelDestinations.IsTypedIn(channel.ChannelType, channel.RecipientSubjectId)
                        ? TypedIn(channel)
                        : new(AlertChannelState.NoRecipient, channel.RecipientSubjectId,
                            $"No recipient: no member of this site has linked this {account} account");
                return _receivers!.ContainsKey(linked)
                    ? new(AlertChannelState.Active, linked, null)
                    : new(AlertChannelState.NoRecipient, linked,
                        $"No recipient: the member linked to this {account} account is not a member of this site who holds any access");

            case ChannelDestinationMode.UserSupplied:
                return TypedIn(channel);

            case null when ChannelDestinations.SupersededBy(channel.ChannelType) is not null:
                return new(AlertChannelState.NoRecipient, null,
                    $"Channel type '{EnumWireNames<ChannelType>.Of(channel.ChannelType)}' has no delivery path");

            default:
                return new(AlertChannelState.Active, null, null);
        }
    }

    private AlertChannelVerdict TypedIn(AlertRuleChannelSnapshot channel) =>
        MembershipLiveness.HasEnded(channel.StopsAt, _now)
            ? new(AlertChannelState.Stopped, null,
                $"Stopped at {channel.StopsAt:O}: the access of the member who added this channel has ended, or the member this destination was linked to was removed from this site")
            { TypedIn = true }
            : new(AlertChannelState.Active, null, null) { TypedIn = true };
}

/// <summary>
/// What <see cref="AlertChannelStates.Of"/> decides for one channel: its state; the member an
/// <c>in_app</c> channel names, or the member a direct message's account is linked to, or was when
/// the channel was saved, null for other channels and when unknown; and why the channel does not
/// deliver, null when it does.
/// </summary>
public sealed record AlertChannelVerdict(AlertChannelState State, Guid? MemberSubjectId, string? Reason)
{
    public bool IsActive => State == AlertChannelState.Active;

    /// <summary>
    /// Whether an alert sent to the channel now is delivered: by the channel, or, while Nocturne Relay does
    /// not deliver on it (<see cref="AlertChannelState.RelayUnavailable"/>), by the fallback channels.
    /// </summary>
    public bool CarriesAlert => IsActive || State == AlertChannelState.RelayUnavailable;

    /// <summary>
    /// Whether the channel was judged as typed in, by who added it and when that stops. A typed
    /// WhatsApp number that a member has since linked is judged by the link, and this is false.
    /// </summary>
    public bool TypedIn { get; init; }

    /// <summary>
    /// Whether the channel was not judged, as it goes to a member and the members could not be read
    /// (<see cref="AlertChannelStates.Unread"/>): it is not sent, but it is not known to have stopped.
    /// </summary>
    public bool Unknown { get; init; }

    /// <summary>Whether the channel sends through Nocturne Relay.</summary>
    public bool Relayed { get; init; }

    /// <summary>Why the relay does not deliver on this channel, when that is why it is <see cref="AlertChannelState.RelayUnavailable"/>.</summary>
    public RelayHold RelayHold { get; init; }
}
