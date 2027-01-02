using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Chat;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.API.Services.Realtime;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Creates one delivery row per channel attached to a fired alert rule and dispatches each
/// to the matching channel provider (<c>in_app</c>, <c>webhook</c>, chat-bot variants). Delivery
/// rows are persisted before the provider call so the audit trail is complete on provider
/// failure. A row is marked delivered only when its provider reached a recipient; a channel type
/// no provider claims is marked failed, and so is a channel <see cref="AlertChannelStates"/> finds
/// does not deliver, without its provider being called.
/// </summary>
/// <remarks>
/// DND suppression is the caller's responsibility — by the time DispatchAsync is called we
/// already know the rule should reach the user. Snooze is enforced here instead, because it
/// belongs to the instance rather than the rule: <see cref="DispatchAsync"/> sends nothing, on
/// any channel, for an instance under <see cref="AlertSnooze"/>, or whose excursion is silent
/// (docs/alerts/engine-semantics.md §6.5.6). A send goes at the level of the instance's latest
/// re-notification, 0 before the first (docs/alerts/engine-semantics.md §6.5.7), to the channels
/// whose <see cref="AlertRuleChannelSnapshot.FromLevel"/> is at or below the level
/// <see cref="AlertSendLevel.SentAt"/> picks, and its payload carries the send's own level and the
/// re-notification's cause; a notice goes to every channel. Real-time
/// <see cref="ISignalRBroadcastService"/> notifications and the <see cref="IEngineAlarmRelay"/> alarm
/// are sent alongside channel deliveries, whatever the channels.
/// </remarks>
internal sealed class AlertDeliveryService(
    INocturneDbContextFactory contextFactory,
    ITenantMembershipRepository members,
    IAlertRuleRepository rules,
    ITenantAccessor tenantAccessor,
    IRelayChannelGate relay,
    IRelayFallbackChannels fallbackChannels,
    RelayDeliveryWatch relayWatch,
    ISignalRBroadcastService broadcastService,
    IEngineAlarmRelay alarmRelay,
    IServiceProvider serviceProvider,
    ILogger<AlertDeliveryService> logger,
    TimeProvider timeProvider)
    : IAlertDeliveryService
{
    /// <summary>
    /// How long a test-fired excursion with a <c>device_action</c> channel stays visible in the
    /// active-intents snapshot (via a future EndedAt) before self-withdrawing.
    /// </summary>
    internal static readonly TimeSpan DeviceActionTestFireWindow = TimeSpan.FromSeconds(90);

    /// <inheritdoc/>
    /// <remarks>
    /// <inheritdoc/>
    /// The start of the latest send is <see cref="AlertInstanceEntity.RenotifiedAt"/>.
    /// </remarks>
    public Task DispatchAsync(
        Guid alertInstanceId,
        IReadOnlyList<AlertRuleChannelSnapshot> channels,
        AlertPayload payload,
        CancellationToken ct) =>
        SendAsync(alertInstanceId, channels, payload, owedOnly: true, ct);

    /// <inheritdoc/>
    public Task RenotifyAsync(
        Guid alertInstanceId,
        IReadOnlyList<AlertRuleChannelSnapshot> channels,
        AlertPayload payload,
        CancellationToken ct) =>
        SendAsync(alertInstanceId, channels, payload, owedOnly: false, ct);

    private async Task SendAsync(
        Guid alertInstanceId,
        IReadOnlyList<AlertRuleChannelSnapshot> channels,
        AlertPayload payload,
        bool owedOnly,
        CancellationToken ct)
    {
        var tenantId = tenantAccessor.TenantId;

        await using var db = await contextFactory.CreateAsync(ct);

        var instance = await db.AlertInstances
            .AsNoTracking()
            .Where(i => i.Id == alertInstanceId)
            .Select(i => new
            {
                i.SnoozedUntil,
                i.ResolvedAt,
                i.RenotifiedAt,
                i.RenotifyLevel,
                i.RenotifyCause,
                i.MetBy,
                Silenced = i.AlertExcursion!.SilencedAt != null,
            })
            .FirstOrDefaultAsync(ct);
        if (owedOnly && instance?.ResolvedAt is not null)
        {
            logger.LogInformation(
                "Alert instance {InstanceId} was resolved before its dispatch; dispatch skipped", alertInstanceId);
            return;
        }

        var snoozedUntil = instance?.SnoozedUntil;
        if (AlertSnooze.IsSnoozed(snoozedUntil, timeProvider.GetUtcNow().UtcDateTime))
        {
            logger.LogInformation(
                "Alert instance {InstanceId} is snoozed until {SnoozedUntil}; dispatch skipped",
                alertInstanceId, snoozedUntil);
            return;
        }

        if (instance?.Silenced == true)
        {
            logger.LogInformation(
                "Alert instance {InstanceId} is silent while a rule that supersedes it is open; dispatch skipped",
                alertInstanceId);
            return;
        }

        var latestSend = instance?.RenotifiedAt;
        var earlier = owedOnly
            ? await db.AlertDeliveries
                .Where(d => d.AlertInstanceId == alertInstanceId && !d.IsTest && d.FallbackForDeliveryId == null
                            && (latestSend == null || d.CreatedAt >= latestSend))
                .OrderBy(d => d.CreatedAt)
                .ThenBy(d => d.Id)
                .ToListAsync(ct)
            : [];

        var states = await StatesAsync(channels, ct);
        var notice = payload.Kind.IsNotice();
        var configured = channels.Count;
        var rowChannels = new RowChannels(channels);
        var level = 0;
        var sentAt = 0;
        if (notice)
            channels = AlertSendLevel.NoticeChannels(channels);
        else
        {
            if (AlertMetPoints.Read(instance?.MetBy) is { Count: > 0 } metBy)
                payload = payload with { MetBy = metBy };
            if (instance?.RenotifiedAt is not null)
            {
                payload = payload with
                {
                    Level = instance.RenotifyLevel,
                    Cause = AlertRenotifyCauses.FromStored(instance.RenotifyCause),
                };
                level = payload.Level;
            }
            sentAt = AlertSendLevel.SentAt(channels, level, states);
            channels = [.. channels.Where(c => c.FromLevel <= sentAt)];
        }

        var muted = channels.Count == 0
            ? null
            : await MutedDestinationsAsync(db, tenantId, payload.ExcursionId, channels, ct);
        var mutedIds = muted is null ? [] : channels.Where(muted.Contains).Select(c => c.Id).ToHashSet();

        var owed = new List<(AlertRuleChannelSnapshot Channel, AlertDeliveryEntity? Row)>();
        var reused = new HashSet<Guid>();
        foreach (var channel in channels.Where(c => !muted!.Contains(c)).OrderBy(c => c.SortOrder))
        {
            var rows = earlier.Where(d => rowChannels.Of(d).Contains(channel.Id)).ToList();
            if (!rows.All(d => d.Status == "pending"))
                continue;
            var row = rows.FirstOrDefault(d => !reused.Contains(d.Id));
            if (rows.Count > 0 && row is null)
                continue;
            if (row is not null)
                reused.Add(row.Id);
            owed.Add((channel, row));
        }

        var owedIds = owed.Select(o => o.Channel.Id).ToHashSet();
        var sendIds = channels.Select(c => c.Id).ToHashSet();
        var unowed = earlier
            .Select(d => (Row: d, Channels: rowChannels.Of(d)))
            .Where(x => x.Channels.Count > 0
                        && !reused.Contains(x.Row.Id)
                        && (!notice || x.Channels.Any(sendIds.Contains)))
            .GroupBy(x => x.Channels.Any(owedIds.Contains) ? ChannelRemoved
                : x.Channels.Any(mutedIds.Contains) ? ChannelMuted
                : NoLongerOwed(sentAt));
        foreach (var reason in unowed)
            await SettlePendingAsync(db, reason.Select(x => x.Row), reason.Key, ct);
        await SettlePendingAsync(db, earlier.Where(d => rowChannels.Of(d).Count == 0), ChannelRemoved, ct);

        if (earlier.Count > 0 && owed.Count == 0)
            return;

        if (sentAt != level)
            logger.LogWarning(
                "Alert instance {InstanceId} has no channel at level {Level} or below that sends; sent to the channels at level {SentAt}",
                alertInstanceId, level, sentAt);

        // Every fire emits the alert_dispatch broadcast so SignalR-connected web clients render
        // the toast even when there are zero configured channels (the user explicitly opted
        // out of every push/sound/in-app delivery surface). A notice reaches only its channels:
        // the hub's subscribers are not its recipients.
        if (!notice)
        {
            await broadcastService.BroadcastAlertEventAsync(HubEvent.AlertDispatch, payload);
        }

        await alarmRelay.RaiseAsync(payload, ct);

        var payloadJson = JsonSerializer.Serialize(payload);

        if (channels.Count == 0)
        {
            var anchor = NoChannelAnchor(
                tenantId, alertInstanceId, payloadJson, timeProvider.GetUtcNow().UtcDateTime, isTest: false);
            if (configured > 0)
                anchor.LastError = ColumnText.Fit(payload.Kind switch
                {
                    _ when !notice =>
                        $"No channel of the rule starts at level {level} or below, and no channel above it sends",
                    _ when payload.Kind.IsHeld() => "No channel of the rule carries a notice that it has waited for usable data",
                    AlertPayloadKind.PartlyUnevaluable =>
                        "No channel of the rule carries a notice that its auto-resolve or smart-snooze conditions cannot be evaluated",
                    AlertPayloadKind.RepeatUnevaluable =>
                        "No channel of the rule carries a notice that its repeat settings cannot be evaluated",
                    AlertPayloadKind.NoLevelZeroChannel =>
                        "No channel of the rule carries a notice that no level 0 channel sends",
                    AlertPayloadKind.OpenState =>
                        "No channel of the rule carries a notice that a state it reads has no recorded end",
                    AlertPayloadKind.ForecastOff =>
                        "No channel of the rule carries a notice that a setting its forecast needs is not set",
                    _ => "No channel of the rule carries a notice that it cannot be evaluated",
                }, ColumnLengths.AlertDelivery.LastError);
            db.AlertDeliveries.Add(anchor);
            await db.SaveChangesAsync(ct);
            return;
        }

        var deliveries = new List<(AlertDeliveryEntity Row, AlertRuleChannelSnapshot Channel)>(owed.Count);
        foreach (var (channel, row) in owed)
        {
            var delivery = row ?? new AlertDeliveryEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                AlertInstanceId = alertInstanceId,
                AlertRuleChannelId = channel.Id,
                ChannelType = channel.ChannelType,
                Destination = channel.Destination,
                Status = "pending",
            };
            delivery.Payload = payloadJson;
            // A row an earlier run left can be hours old, and how long a bot may take to report runs from this send.
            delivery.CreatedAt = timeProvider.GetUtcNow().UtcDateTime;
            delivery.DispatchedAt = null;
            delivery.AlertRuleChannelId = channel.Id;
            delivery.ViaRelay = states.Of(channel).Relayed;
            if (row is null)
                db.AlertDeliveries.Add(delivery);
            deliveries.Add((delivery, channel));
        }
        await db.SaveChangesAsync(ct);

        var watched = deliveries.Any(d => IsChat(d.Row.ChannelType))
            && relayWatch.IsWatched(payload.Severity, await rules.GetScopeOfInstanceAsync(alertInstanceId, ct));
        // The channels go out one after another, and an alert screen may not hold up one that reaches a person.
        foreach (var (delivery, channel) in deliveries.OrderBy(d => d.Channel.IsAlertScreen))
        {
            await DispatchIsolatedAsync(delivery, channel, states, payload, DispatchKind.Send, ct);
            if (watched && IsChat(delivery.ChannelType) && tenantAccessor.Context is { } tenant)
                relayWatch.Watch(tenant, delivery.Id, timeProvider.GetUtcNow().UtcDateTime);
        }
    }

    /// <summary>The reason a resend settles a pending row it no longer owes (<see cref="IAlertDeliveryService.DispatchAsync"/>).</summary>
    internal static string NoLongerOwed(int level) => $"Level {level} became reachable again";

    /// <summary>
    /// The channels of the rule a delivery row belongs to: its own channel, or, when that id is null or
    /// names no channel of the rule, every channel holding its <see cref="ChannelDestinations.Key"/>
    /// (<see cref="IAlertDeliveryService.DispatchAsync"/>). A row of no channel is empty.
    /// </summary>
    internal sealed class RowChannels(IReadOnlyList<AlertRuleChannelSnapshot> channels)
    {
        private readonly HashSet<Guid> _ids = channels.Select(c => c.Id).ToHashSet();

        private readonly ILookup<(ChannelType, string), Guid> _byKey = channels
            .ToLookup(c => ChannelDestinations.Key(c.ChannelType, c.Destination), c => c.Id);

        public IReadOnlyList<Guid> Of(AlertDeliveryEntity row) =>
            row.AlertRuleChannelId is { } id && _ids.Contains(id)
                ? [id]
                : [.. _byKey[ChannelDestinations.Key(row.ChannelType, row.Destination)]];
    }

    /// <summary>The reason a resend settles a pending row whose channel is no longer among the rule's.</summary>
    internal const string ChannelRemoved = "The channel was removed from the rule";

    /// <summary>The reason a resend settles a pending row of a channel muted for the excursion.</summary>
    internal const string ChannelMuted = "The channel was muted";

    /// <summary>
    /// Settles the rows still pending as failed with <paramref name="reason"/>; a row a report of its
    /// send settled first keeps that outcome.
    /// </summary>
    private static async Task SettlePendingAsync(
        NocturneDbContext db, IEnumerable<AlertDeliveryEntity> rows, string reason, CancellationToken ct)
    {
        var ids = rows.Where(d => d.Status == "pending").Select(d => d.Id).ToList();
        if (ids.Count > 0)
            await db.AlertDeliveries
                .Where(d => ids.Contains(d.Id) && d.Status == "pending")
                .ExecuteUpdateAsync(u => u
                    .SetProperty(d => d.Status, "failed")
                    .SetProperty(d => d.LastError, reason), ct);
    }

    private enum DispatchKind { Send, TestFire, DryRun }

    /// <summary>
    /// Hands one delivery to its provider so that no failure of the provider call stops the deliveries
    /// after it. Every such failure is isolated, a defect included, because the rows are already
    /// persisted and a provider reports a bad URL or secret as an <see cref="InvalidOperationException"/>,
    /// which no failure predicate separates from a defect. It is logged at error and, unless the
    /// delivery is a <see cref="DispatchKind.DryRun"/> with no row, recorded on its row
    /// (<see cref="RecordAsync"/>).
    /// </summary>
    private async Task DispatchIsolatedAsync(
        AlertDeliveryEntity delivery,
        AlertRuleChannelSnapshot channel,
        AlertChannelStates states,
        AlertPayload payload,
        DispatchKind kind,
        CancellationToken ct)
    {
        SendOutcome outcome;
        try
        {
            outcome = await SendToProviderAsync(delivery, channel, states, payload, ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogError(ex, "Failed to dispatch {Kind} delivery {DeliveryId} via {ChannelType}",
                kind, delivery.Id, delivery.ChannelType);
            outcome = SendOutcome.Failed(
                delivery.ChannelType == ChannelType.HomeAssistant ? Providers.HomeAssistantProvider.SendFailed(ex) : ex.Message,
                Providers.ChatBotProvider.FailureOf(ex));
        }

        if (kind != DispatchKind.DryRun)
            await RecordAsync(delivery, outcome, ct);
    }

    /// <summary>What a provider did with one delivery.</summary>
    /// <param name="Taken">Whether the provider took the alert; null when the row stays pending, for a bot that has yet to report, a device action whose devices could not be read, or a channel with no provider here.</param>
    /// <param name="Error">Why the alert was not sent, for one not taken.</param>
    /// <param name="Failure">Whether an alert not taken may be sent again.</param>
    /// <param name="FallBack">Why a chat delivery that was not taken falls back, or null when it does not.</param>
    private sealed record SendOutcome(
        bool? Taken, string? Error = null, ChatSendFailure Failure = ChatSendFailure.Refused, RelayFallbackReason? FallBack = null)
    {
        public static readonly SendOutcome Delivered = new(true);
        public static readonly SendOutcome Unsettled = new((bool?)null);

        public static SendOutcome Failed(
            string error, ChatSendFailure failure = ChatSendFailure.Refused, RelayFallbackReason? fallBack = RelayFallbackReason.SendFailed) =>
            new(false, error, failure, fallBack);
    }

    /// <summary>
    /// How often the outcome of a send is saved before it is given up. Each save already waits out a
    /// transient failure in the context's own retries, and the channels after it wait meanwhile.
    /// </summary>
    private const int MaxRecordAttempts = 2;

    /// <summary>
    /// Saves what became of a send, again on a fresh context when the save fails. Once the provider took
    /// the alert, no failure of the save records it as failed or stops the deliveries after it: its row
    /// stays pending (<see cref="IAlertDeliveryService.DispatchAsync"/>), and a stop of the caller does
    /// not cancel the save. A failure that cannot be recorded reaches the caller, since the alert did not
    /// go out either.
    /// </summary>
    private async Task RecordAsync(AlertDeliveryEntity delivery, SendOutcome outcome, CancellationToken ct)
    {
        if (outcome.Taken is not { } taken)
            return;

        (AlertDeliveryEntity Delivery, RelayFallbackReason? Owed)? failed = null;
        var token = taken ? CancellationToken.None : ct;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (taken)
                    await MarkDeliveredAsync(delivery.Id, null, null, token);
                else
                    failed = await SaveFailedAsync(delivery.Id, null, outcome.Error!, outcome.Failure, outcome.FallBack, token);
                break;
            }
            catch (Exception ex) when (attempt < MaxRecordAttempts && CallerCancellation.IsNot(ex, token))
            {
                logger.LogWarning(ex, "Could not record the outcome of delivery {DeliveryId}; trying again", delivery.Id);
            }
            // A device action was pushed whatever its outcome says, so it may not stop the channels after it.
            catch (Exception ex) when (taken || delivery.ChannelType == ChannelType.DeviceAction)
            {
                logger.LogError(ex,
                    "Delivery {DeliveryId} via {ChannelType} was sent and could not be recorded; it stays pending",
                    delivery.Id, delivery.ChannelType);
                return;
            }
        }

        if (failed is not { } recorded)
            return;
        try
        {
            await SendFailedAsync(recorded.Delivery, relayFault: false, recorded.Owed, ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogError(ex, "Delivery {DeliveryId} could not fall back; the alert sweep falls back for it", delivery.Id);
        }
    }

    /// <summary>
    /// The destinations of members who muted the excursion. Two channel kinds name a member: an
    /// <c>in_app</c> channel by subject id, and a linked-identity DM by the platform id of that
    /// member's linked chat identity, which is unique per tenant. A <c>device_action</c> channel
    /// names a device kind and reaches every member's devices, so a mute is applied to it in the
    /// per-device active-intents snapshot instead (<c>ClientDeviceService.GetActiveIntentsAsync</c>).
    /// </summary>
    private async Task<MutedDestinations> MutedDestinationsAsync(
        NocturneDbContext db,
        Guid tenantId,
        Guid excursionId,
        IReadOnlyList<AlertRuleChannelSnapshot> channels,
        CancellationToken ct)
    {
        var subjects = await db.AlertExcursionMutes
            .AsNoTracking()
            .Where(m => m.AlertExcursionId == excursionId)
            .Select(m => m.SubjectId)
            .ToHashSetAsync(ct);

        var chatIdentities = new HashSet<(string Platform, string PlatformUserId)>();
        if (subjects.Count > 0 && channels.Any(c => ChannelDestinations.ResolvesFromLinkedIdentity(c.ChannelType)))
        {
            var directory = serviceProvider.GetRequiredService<Chat.ChatIdentityDirectoryService>();
            foreach (var link in await directory.GetByTenantAsync(tenantId, ct))
            {
                if (subjects.Contains(link.NocturneUserId))
                    chatIdentities.Add((link.Platform, link.PlatformUserId));
            }
        }

        return new MutedDestinations(subjects, chatIdentities);
    }

    private sealed record MutedDestinations(
        IReadOnlySet<Guid> Subjects, IReadOnlySet<(string Platform, string PlatformUserId)> ChatIdentities)
    {
        public bool Contains(AlertRuleChannelSnapshot channel)
        {
            if (channel.ChannelType == ChannelType.InApp)
                return Guid.TryParse(channel.Destination, out var subjectId) && Subjects.Contains(subjectId);

            return ChannelDestinations.ResolvesFromLinkedIdentity(channel.ChannelType)
                   && ChannelDestinations.PlatformOf(channel.ChannelType) is { } platform
                   && ChatIdentities.Contains((platform, ChannelDestinations.LinkKey(channel.ChannelType, channel.Destination)));
        }
    }

    public async Task<AlertTestFire> TestFireAsync(
        Guid alertRuleId,
        IReadOnlyList<AlertRuleChannelSnapshot> channels,
        AlertPayload payload,
        CancellationToken ct)
    {
        var tenantId = tenantAccessor.TenantId;
        await using var db = await contextFactory.CreateAsync(ct);

        // Synthesise a parent excursion so the delivery rows have somewhere to hang. The
        // excursion is opened and immediately resolved — it never participates in tracker
        // state because we don't go through IExcursionTracker (which would mutate the live
        // ActiveExcursionId on the rule's alert tracker state and confuse the orchestrator).
        //
        // device_action channels are the exception: push-mode devices actuate from the
        // active-intents snapshot, which only surfaces excursions that have not yet ended.
        // Give the test excursion a short future end so it appears in the snapshot for the
        // window and then self-withdraws — no background job needed. Consumers that must treat
        // the fire as live during the window (the snapshot, AlertAcknowledgementService) filter
        // on EndedAt == null || EndedAt > now; alert history filters on EndedAt <= now so the
        // future end stays out of it until the window lapses.
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var endedAt = channels.Any(c => c.ChannelType == ChannelType.DeviceAction)
            ? now + DeviceActionTestFireWindow
            : now;
        var excursion = new AlertExcursionEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            AlertRuleId = alertRuleId,
            StartedAt = now,
            EndedAt = endedAt,
        };
        db.AlertExcursions.Add(excursion);

        var instance = new AlertInstanceEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            AlertExcursionId = excursion.Id,
            Status = "test",
            TriggeredAt = now,
            ResolvedAt = now,
            ResolutionReason = "test",
            IsTest = true,
        };
        db.AlertInstances.Add(instance);
        await db.SaveChangesAsync(ct);

        // Broadcast so the firing toast renders for SignalR-connected web clients —
        // mirrors the real-fire UX so users learn what a real fire feels like.
        await broadcastService.BroadcastAlertEventAsync(HubEvent.AlertTestFire, payload);

        if (channels.Count == 0)
        {
            db.AlertDeliveries.Add(NoChannelAnchor(tenantId, instance.Id, JsonSerializer.Serialize(payload), now, isTest: true));
            await db.SaveChangesAsync(ct);
            return new AlertTestFire(instance.Id, []);
        }

        var payloadJson = JsonSerializer.Serialize(payload);
        var deliveryRows = new List<AlertDeliveryEntity>(channels.Count);
        foreach (var channel in channels)
        {
            var delivery = new AlertDeliveryEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                AlertInstanceId = instance.Id,
                AlertRuleChannelId = channel.Id,
                ChannelType = channel.ChannelType,
                Destination = channel.Destination,
                Payload = payloadJson,
                Status = "pending",
                CreatedAt = now,
                IsTest = true,
            };
            db.AlertDeliveries.Add(delivery);
            deliveryRows.Add(delivery);
        }
        await db.SaveChangesAsync(ct);

        var states = await StatesAsync(channels, ct);
        var notSent = NotSent(channels, states);
        for (var i = 0; i < deliveryRows.Count; i++)
        {
            await DispatchIsolatedAsync(deliveryRows[i], channels[i], states, payload, DispatchKind.TestFire, ct);
        }

        return new AlertTestFire(instance.Id, notSent);
    }

    public async Task<IReadOnlyList<AlertChannelNotSent>> TestFireDryRunAsync(
        IReadOnlyList<AlertRuleChannelSnapshot> channels,
        AlertPayload payload,
        CancellationToken ct)
    {
        await broadcastService.BroadcastAlertEventAsync(HubEvent.AlertTestFire, payload);

        // Push directly to providers without persisting delivery rows. Failures are logged
        // but not retryable — there's no row to mark failed. Dry-run callers know this is
        // an editor preview, not an audit-tracked send.
        var states = await StatesAsync(channels, ct);
        var notSent = NotSent(channels, states);
        var skipped = notSent.Select(n => n.Index).ToHashSet();
        for (var i = 0; i < channels.Count; i++)
        {
            if (skipped.Contains(i))
                continue;

            var channel = channels[i];
            var fauxDelivery = new AlertDeliveryEntity
            {
                Id = Guid.CreateVersion7(),
                ChannelType = channel.ChannelType,
                Destination = channel.Destination,
            };
            await DispatchIsolatedAsync(fauxDelivery, channel, states, payload, DispatchKind.DryRun, ct);
        }

        return notSent;
    }

    /// <summary>
    /// The channels a test fire does not send to, by position in <paramref name="channels"/>: those
    /// <see cref="SendToProviderAsync"/> skips for their state, and those a demo site holds back.
    /// </summary>
    private List<AlertChannelNotSent> NotSent(
        IReadOnlyList<AlertRuleChannelSnapshot> channels, AlertChannelStates states)
    {
        var notSent = new List<AlertChannelNotSent>();
        for (var i = 0; i < channels.Count; i++)
        {
            if (StaysInDemo(tenantAccessor.Context, channels[i].ChannelType))
                notSent.Add(new AlertChannelNotSent(i, channels[i].ChannelType, AlertChannelState.Stopped));
            else if (states.Of(channels[i]) is { IsActive: false } verdict)
                notSent.Add(new AlertChannelNotSent(i, channels[i].ChannelType, verdict.State));
        }
        return notSent;
    }

    /// <summary>
    /// The delivery row a fire of a rule with no channels leaves behind. Without it History cannot
    /// tell "every provider is broken" from "no channels were chosen", and the <c>alert_dispatch</c>
    /// broadcast would be the fire's only trace. It reached no one, so it is recorded failed. A
    /// notice about a rule is not carried by a <c>device_action</c> channel (an
    /// actuation is a glucose alarm on the device), so a rule with only those leaves this row too.
    /// </summary>
    private static AlertDeliveryEntity NoChannelAnchor(
        Guid tenantId, Guid alertInstanceId, string payloadJson, DateTime now, bool isTest) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            AlertInstanceId = alertInstanceId,
            AlertRuleChannelId = null,
            ChannelType = ChannelType.InApp,
            Destination = string.Empty,
            Payload = payloadJson,
            Status = "failed",
            LastError = "The rule has no delivery channels",
            CreatedAt = now,
            IsTest = isTest,
        };

    public Task MarkDeliveredAsync(Guid deliveryId, string? platformMessageId, string? platformThreadId, CancellationToken ct) =>
        RecordDeliveredAsync(deliveryId, platformMessageId, platformThreadId, ct);

    public async Task MarkRelayDeliveredAsync(
        Guid deliveryId, string? platformMessageId, string? platformThreadId, CancellationToken ct)
    {
        if (await RecordDeliveredAsync(deliveryId, platformMessageId, platformThreadId, ct) is { ViaRelay: true })
            await relay.RecordSendAsync(true, ct);
    }

    /// <returns>The delivery, or null when there is none or it stays failed.</returns>
    private async Task<AlertDeliveryEntity?> RecordDeliveredAsync(
        Guid deliveryId, string? platformMessageId, string? platformThreadId, CancellationToken ct)
    {
        return await SettleAsync(deliveryId, Outcome.Delivered, platformMessageId, delivery =>
        {
            delivery.Status = "delivered";
            delivery.DeliveredAt = timeProvider.GetUtcNow().UtcDateTime;
            delivery.PlatformMessageId = platformMessageId;
            delivery.PlatformThreadId = platformThreadId;
            delivery.LastError = null;
            delivery.RetryAt = null;
        }, ct);
    }

    public Task MarkFailedAsync(Guid deliveryId, string error, ChatSendFailure failure, CancellationToken ct) =>
        MarkFailedAsync(deliveryId, null, error, failure, relayFault: false, ct);

    public Task MarkRelayFailedAsync(Guid deliveryId, string error, ChatSendFailure failure, CancellationToken ct) =>
        MarkFailedAsync(deliveryId, null, error, failure, relayFault: true, ct);

    public Task MarkSentMessageFailedAsync(
        Guid deliveryId, string platformMessageId, string error, ChatSendFailure failure, CancellationToken ct) =>
        MarkFailedAsync(deliveryId, platformMessageId, error, failure, relayFault: false, ct);

    // relayFault: the relay says it could not send, so the failure counts against it
    // (IRelayChannelGate.RecordSendAsync). A destination that refused, a bot that could not be
    // reached, or a channel held before it was handed over does not.
    private async Task MarkFailedAsync(
        Guid deliveryId, string? platformMessageId, string error, ChatSendFailure failure, bool relayFault, CancellationToken ct)
    {
        if (await SaveFailedAsync(deliveryId, platformMessageId, error, failure, RelayFallbackReason.SendFailed, ct) is not { } failed)
            return;
        try
        {
            await SendFailedAsync(failed.Delivery, relayFault, failed.Owed, ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogError(ex, "Delivery {DeliveryId} could not fall back; the alert sweep falls back for it", deliveryId);
        }
    }

    /// <summary>
    /// Records a delivery as failed (<see cref="Replaces"/>), with its next try and the fallback it owes; null when
    /// it was settled before.
    /// </summary>
    private async Task<(AlertDeliveryEntity Delivery, RelayFallbackReason? Owed)?> SaveFailedAsync(
        Guid deliveryId, string? platformMessageId, string error, ChatSendFailure failure, RelayFallbackReason? fallBack, CancellationToken ct)
    {
        var severity = await SeverityOfAsync(deliveryId, ct);
        RelayFallbackReason? owed = null;
        var failed = await SettleAsync(deliveryId, Outcome.Failed, platformMessageId, delivery =>
        {
            var before = delivery.Status;
            delivery.Status = "failed";
            delivery.RetryCount++;
            delivery.LastError = ColumnText.Fit(error, ColumnLengths.AlertDelivery.LastError);
            delivery.PlatformMessageId = platformMessageId ?? delivery.PlatformMessageId;
            delivery.RetryAt = IsChat(delivery.ChannelType) && !delivery.IsTest
                ? ChatRetry.NextAt(failure, severity, delivery.RetryCount, timeProvider.GetUtcNow().UtcDateTime)
                : null;
            owed = before == "failed" ? null : OweFallback(delivery, fallBack);
        }, ct);
        return failed is null ? null : (failed, owed);
    }

    /// <summary>Counts a failure the relay is at fault for, and falls back for the one that owes it.</summary>
    private async Task SendFailedAsync(AlertDeliveryEntity failed, bool relayFault, RelayFallbackReason? owed, CancellationToken ct)
    {
        if (relayFault && failed.ViaRelay)
            await relay.RecordSendAsync(false, ct);
        if (owed is { } reason)
            await FallBackAsync(failed.Id, RelayFallbackReasons.Wire(reason), onlyWhilePending: false, ct);
    }

    private async Task<AlertRuleSeverity> SeverityOfAsync(Guid deliveryId, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateAsync(ct);
        return AlertRuleMapper.Readable(await db.AlertDeliveries.AsNoTracking()
            .Where(d => d.Id == deliveryId)
            .Select(d => (AlertRuleSeverity?)d.AlertInstance!.AlertExcursion!.AlertRule!.Severity)
            .FirstOrDefaultAsync(ct) ?? AlertRuleSeverity.Warning);
    }

    private static bool IsChat(ChannelType channelType) =>
        Providers.ChatBotProvider.SupportedChannelTypes.Contains(channelType);

    private enum Outcome { Delivered, Failed }

    /// <summary>
    /// Whether <paramref name="outcome"/>, reported for the message <paramref name="messageId"/> or for a send
    /// that names none, replaces what <paramref name="row"/> records. The reports of one delivery land in any
    /// order: its tries can each leave a message, and a platform can fail one before its send is reported.
    /// <list type="bullet">
    ///   <item>A message recorded as failed stays failed: a report of its send says only that the platform took it.</item>
    ///   <item>A delivery stands delivered while a message of it arrived: only a failure of that message undoes it.</item>
    ///   <item>A failure that names no message is of the send that is pending, and an expired delivery has none.</item>
    /// </list>
    /// </summary>
    private static bool Replaces(AlertDeliveryEntity row, Outcome outcome, string? messageId)
    {
        if (messageId is not null && row.PlatformMessageId == messageId && row.Status is "failed" or "pending")
            return false;
        if (outcome == Outcome.Delivered)
            return true;
        return row.Status switch
        {
            "pending" => true,
            "failed" => messageId is not null,
            "delivered" => messageId is not null && (row.PlatformMessageId is null || row.PlatformMessageId == messageId),
            _ => false,
        };
    }

    private const int DeliveryLockClass = 0x4E44_4C56;

    /// <summary>
    /// Writes <paramref name="outcome"/> on the delivery when it <see cref="Replaces"/> what is there, under
    /// the lock that a retry's claim takes too, so of two reports that land together the second is judged by
    /// the first. Null when nothing was written.
    /// </summary>
    private async Task<AlertDeliveryEntity?> SettleAsync(
        Guid deliveryId, Outcome outcome, string? messageId, Action<AlertDeliveryEntity> write, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateAsync(ct);
        return await db.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                await db.LockForTransactionAsync(DeliveryLockClass, deliveryId, token);
                var delivery = await db.AlertDeliveries.FirstOrDefaultAsync(d => d.Id == deliveryId, token);
                if (delivery is null || !Replaces(delivery, outcome, messageId))
                    return null;
                write(delivery);
                await db.SaveChangesAsync(token);
                return delivery;
            },
            standsWithoutCheck: written => written is null,
            ct: ct);
    }

    /// <summary>
    /// Writes on a failed chat delivery why its alert falls back, in the save that records the failure, so
    /// that the alert sweep falls back for it when this process stops before it does
    /// (<see cref="IAlertRepository.GetSendsOwingFallbackAsync"/>).
    /// </summary>
    private static RelayFallbackReason? OweFallback(AlertDeliveryEntity delivery, RelayFallbackReason? reason)
    {
        if (reason is not { } owed || !IsChat(delivery.ChannelType) || delivery.IsTest || delivery.FallbackForDeliveryId is not null)
            return null;
        delivery.FallbackReason = RelayFallbackReasons.Wire(owed);
        return owed;
    }

    /// <summary>
    /// Serialises, within this process, the decision of each alert instance to fall back, so two of
    /// its sends that fail together fall back once. Only the read and the insert are held, never a send.
    /// </summary>
    private static readonly SemaphoreSlim[] FallbackLocks =
        [.. Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1))];

    private static SemaphoreSlim FallbackLockOf(Guid alertInstanceId) =>
        FallbackLocks[(int)((uint)alertInstanceId.GetHashCode() % (uint)FallbackLocks.Length)];

    public async Task<bool> FallBackAsync(Guid deliveryId, string reason, bool onlyWhilePending, CancellationToken ct)
    {
        Guid alertInstanceId;
        bool silentAtRelay;
        await using (var db = await contextFactory.CreateAsync(ct))
        {
            var from = await db.AlertDeliveries.AsNoTracking()
                .Where(d => d.Id == deliveryId)
                .Select(d => new { d.ChannelType, d.ViaRelay, d.IsTest, d.FallbackForDeliveryId, d.AlertInstanceId })
                .FirstOrDefaultAsync(ct);
            if (from is not { IsTest: false, FallbackForDeliveryId: null } || !IsChat(from.ChannelType))
                return false;
            alertInstanceId = from.AlertInstanceId;
            silentAtRelay = onlyWhilePending && from.ViaRelay;
        }

        var gate = FallbackLockOf(alertInstanceId);
        List<(AlertDeliveryEntity Row, AlertRuleChannelSnapshot Channel)>? rows;
        AlertPayload? payload;
        await gate.WaitAsync(ct);
        try
        {
            (rows, payload) = await ClaimFallbackAsync(deliveryId, reason, onlyWhilePending, ct);
        }
        finally
        {
            gate.Release();
        }

        if (rows is null || payload is null)
            return false;

        logger.LogWarning(
            "Alert instance {InstanceId} falls back from a chat channel to {Count} channels: {Reason}",
            payload.InstanceId, rows.Count, reason);
        var states = await StatesAsync([.. rows.Select(r => r.Channel)], ct);
        foreach (var (row, channel) in rows)
        {
            try
            {
                if (await HandOverAsync(row.Id, ct))
                    await DispatchIsolatedAsync(row, channel, states, payload, DispatchKind.Send, ct);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                logger.LogError(ex, "Fallback delivery {DeliveryId} via {ChannelType} could not be claimed or recorded",
                    row.Id, row.ChannelType);
            }
        }
        if (silentAtRelay)
            await relay.RecordSendAsync(false, ct);
        return true;
    }

    /// <summary>
    /// Claims one fallback row directly before its send, so that the alert sweep sends each row this
    /// process stopped before, and none that waits for the report of a bot. The lock lets one claim win
    /// when the sweep reaches a row while the sends before it are still slow.
    /// </summary>
    private async Task<bool> HandOverAsync(Guid deliveryId, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateAsync(ct);
        return await db.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                await db.LockForTransactionAsync(DeliveryLockClass, deliveryId, token);
                var row = await db.AlertDeliveries.FirstOrDefaultAsync(
                    d => d.Id == deliveryId && d.DispatchedAt == null && d.Status == "pending", token);
                if (row is null)
                    return false;
                row.DispatchedAt = timeProvider.GetUtcNow().UtcDateTime;
                await db.SaveChangesAsync(token);
                return true;
            },
            standsWithoutCheck: claimed => !claimed,
            ct: ct);
    }

    /// <summary>
    /// Writes the fallback rows of a send, once per send of its alert, and returns them with the
    /// alert; nothing when the alert needs no fallback now. A fallback goes to the tenant's fallback
    /// channels and always to its owners in the app, so it reaches someone whatever was set
    /// (<see cref="IRelayFallbackChannels.ChannelsAsync"/>). Left out are the channels the relay carries, when
    /// the relay failed the send or does not deliver on them, and a chat channel this send went to already.
    /// </summary>
    private async Task<(List<(AlertDeliveryEntity Row, AlertRuleChannelSnapshot Channel)>? Rows, AlertPayload? Payload)>
        ClaimFallbackAsync(Guid deliveryId, string reason, bool onlyWhilePending, CancellationToken ct)
    {
        var tenantId = tenantAccessor.TenantId;
        await using var db = await contextFactory.CreateAsync(ct);
        var from = await db.AlertDeliveries.AsNoTracking()
            .Where(d => d.Id == deliveryId)
            .Select(d => new { d.Status, d.AlertInstanceId, d.Payload, d.ViaRelay, d.CreatedAt })
            .FirstOrDefaultAsync(ct);
        if (from is null || (onlyWhilePending && from.Status != "pending"))
            return (null, null);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (await UnansweredAsync(db, from.AlertInstanceId, now, ct) is not { } alert || !alert.Stands(from.CreatedAt))
            return (null, null);

        var since = alert.RenotifiedAt;
        if (await db.AlertDeliveries.AnyAsync(
                d => d.AlertInstanceId == from.AlertInstanceId && d.FallbackForDeliveryId != null
                     && (since == null || d.CreatedAt >= since), ct))
            return (null, null);

        var payload = JsonSerializer.Deserialize<AlertPayload>(from.Payload)
            ?? throw new InvalidOperationException($"Delivery {deliveryId} has no payload");
        var health = await relay.HealthAsync(ct);
        var sentTo = (await db.AlertDeliveries.AsNoTracking()
                .Where(d => d.AlertInstanceId == from.AlertInstanceId && !d.IsTest && (since == null || d.CreatedAt >= since))
                .Select(d => new { d.ChannelType, d.Destination })
                .ToListAsync(ct))
            .Where(d => IsChat(d.ChannelType))
            .Select(d => ChannelDestinations.Key(d.ChannelType, d.Destination))
            .ToHashSet();
        var channels = (await fallbackChannels.ChannelsAsync(tenantId, ct))
            .Where(c => !health.IsRelayed(c.ChannelType)
                        || (!from.ViaRelay && health.HoldOn(c.ChannelType) == RelayHold.None))
            .Where(c => !sentTo.Contains(ChannelDestinations.Key(c.ChannelType, c.Destination)))
            .ToList();
        var rows = channels.Select(c => (Row: new AlertDeliveryEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            AlertInstanceId = from.AlertInstanceId,
            ChannelType = c.ChannelType,
            Destination = c.Destination,
            Payload = from.Payload,
            Status = "pending",
            CreatedAt = now,
            FallbackForDeliveryId = deliveryId,
            FallbackReason = reason,
            ViaRelay = health.IsRelayed(c.ChannelType),
        }, Channel: c)).ToList();
        if (rows.Count == 0)
        {
            var anchor = NoChannelAnchor(tenantId, from.AlertInstanceId, from.Payload, now, isTest: false);
            anchor.LastError = "No fallback channel sends, and this site has no owner to tell in the app";
            anchor.FallbackForDeliveryId = deliveryId;
            anchor.FallbackReason = reason;
            db.AlertDeliveries.Add(anchor);
        }
        else
        {
            db.AlertDeliveries.AddRange(rows.Select(r => r.Row));
        }

        await db.SaveChangesAsync(ct);
        return (rows, payload);
    }

    /// <summary>
    /// The alert of <paramref name="alertInstanceId"/> while it may still fall back, or null once it is
    /// resolved, acknowledged, silenced or snoozed. The acknowledgement an info alert gets with its send is no
    /// one's answer.
    /// </summary>
    private static async Task<UnansweredAlert?> UnansweredAsync(
        NocturneDbContext db, Guid alertInstanceId, DateTime now, CancellationToken ct)
    {
        var instance = await db.AlertInstances.AsNoTracking()
            .Where(i => i.Id == alertInstanceId)
            .Select(i => new
            {
                i.ResolvedAt,
                i.RenotifiedAt,
                i.SnoozedUntil,
                i.SuppressionReason,
                Acknowledged = i.AlertExcursion!.AcknowledgedAt != null
                               && i.AlertExcursion.AcknowledgedBy != AlertExcursion.AutoAcknowledgedBy,
                Silenced = i.AlertExcursion!.SilencedAt != null,
                IsNotice = i.AlertExcursion!.UnevaluableConditionVersion != null,
            })
            .FirstOrDefaultAsync(ct);
        return instance is null || instance.ResolvedAt is not null || instance.Acknowledged || instance.Silenced
               || AlertSnooze.IsSnoozed(instance.SnoozedUntil, now)
            ? null
            : new UnansweredAlert(instance.RenotifiedAt, Held: instance.SuppressionReason is not null && !instance.IsNotice);
    }

    /// <param name="RenotifiedAt">When its latest re-notification started, or null before the first.</param>
    /// <param name="Held">Do Not Disturb holds back its next send, which goes to every channel once it ends. Never so for a notice about a rule, which has one send and keeps the mark after it.</param>
    private sealed record UnansweredAlert(DateTime? RenotifiedAt, bool Held)
    {
        /// <summary>
        /// Whether a delivery written at <paramref name="createdAt"/> is of the alert's latest send, with no other
        /// held back: only that one is tried again or falls back.
        /// </summary>
        public bool Stands(DateTime createdAt) => !Held && (RenotifiedAt is null || createdAt >= RenotifiedAt);
    }

    public async Task DispatchFallbackAsync(Guid deliveryId, CancellationToken ct)
    {
        AlertDeliveryEntity? row;
        AlertRuleChannelSnapshot? channel = null;
        await using (var db = await contextFactory.CreateAsync(ct))
        {
            row = await db.AlertDeliveries
                .FirstOrDefaultAsync(
                    d => d.Id == deliveryId && d.FallbackForDeliveryId != null
                         && d.Status == "pending" && d.DispatchedAt == null, ct);
            if (row is not null)
                channel = await FallbackChannelOfAsync(row, ct);
            if (row is not null
                && (channel is null
                    || (await UnansweredAsync(db, row.AlertInstanceId, timeProvider.GetUtcNow().UtcDateTime, ct))?.Stands(row.CreatedAt) != true))
            {
                row.Status = "expired";
                await db.SaveChangesAsync(ct);
                logger.LogInformation(
                    "Fallback delivery {DeliveryId} was never sent and its alert or its channel needs none now; it is not sent", deliveryId);
                return;
            }
        }

        if (row is null || channel is null)
            return;

        var payload = JsonSerializer.Deserialize<AlertPayload>(row.Payload)
            ?? throw new InvalidOperationException($"Delivery {deliveryId} has no payload");
        var states = await StatesAsync([channel], ct);
        if (!await HandOverAsync(deliveryId, ct))
            return;

        logger.LogWarning("Fallback delivery {DeliveryId} via {ChannelType} was never sent; sending it now", deliveryId, row.ChannelType);
        await DispatchIsolatedAsync(row, channel, states, payload, DispatchKind.Send, ct);
    }

    public async Task RetryAsync(Guid deliveryId, SensorContext current, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (await ClaimRetryAsync(deliveryId, current, now, ct) is not var (row, channel, states, payload))
            return;

        logger.LogInformation(
            "Sending delivery {DeliveryId} via {ChannelType} again after {Failures} failures", deliveryId, row.ChannelType, row.RetryCount);
        await DispatchIsolatedAsync(row, channel, states, payload, DispatchKind.Send, ct);
    }

    /// <summary>
    /// Takes the retry of a failed delivery that is due: its row is pending again with the alert as
    /// <paramref name="current"/> shows it. Null when it is not due, or when its tries end: the alert was
    /// answered, silenced, held back, ended or sent again since, or its channel was removed or muted.
    /// </summary>
    private async Task<(AlertDeliveryEntity Row, AlertRuleChannelSnapshot Channel, AlertChannelStates States, AlertPayload Payload)?>
        ClaimRetryAsync(Guid deliveryId, SensorContext current, DateTime now, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateAsync(ct);
        var read = await db.AlertDeliveries.AsNoTracking()
            .Where(d => d.Id == deliveryId)
            .Select(d => new { Row = d, RuleId = d.AlertInstance!.AlertExcursion!.AlertRuleId, d.AlertInstance.AlertExcursionId })
            .FirstOrDefaultAsync(ct);
        if (read is null)
            return null;

        var channel = read.Row.FallbackForDeliveryId is null
            ? await RuleChannelOfAsync(db, read.Row, read.RuleId, read.AlertExcursionId, ct)
            : await FallbackChannelOfAsync(read.Row, ct);
        var states = channel is null ? null : await StatesAsync([channel], ct);
        var payload = AlertPayloads.WithReading(
            JsonSerializer.Deserialize<AlertPayload>(read.Row.Payload)
                ?? throw new InvalidOperationException($"Delivery {deliveryId} has no payload"),
            current, now);

        var row = await db.ExecuteInTransactionJudgedByCommitAsync<AlertDeliveryEntity?>(
            async token =>
            {
                await db.LockForTransactionAsync(DeliveryLockClass, deliveryId, token);
                var due = await db.AlertDeliveries.FirstOrDefaultAsync(
                    d => d.Id == deliveryId && d.Status == "failed" && d.RetryAt != null && d.RetryAt <= now, token);
                if (due is null)
                    return null;

                due.RetryAt = null;
                var claimed = channel is not null
                    && await UnansweredAsync(db, due.AlertInstanceId, now, token) is { } alert
                    && alert.Stands(due.CreatedAt);
                if (claimed)
                {
                    due.Status = "pending";
                    due.DispatchedAt = now;
                    due.Payload = JsonSerializer.Serialize(payload);
                    due.ViaRelay = states!.Of(channel!).Relayed;
                }
                await db.SaveChangesAsync(token);
                return claimed ? due : null;
            },
            standsWithoutCheck: _ => false,
            ct: ct);
        return row is null ? null : (row, channel!, states!, payload);
    }

    /// <summary>The channel of the rule a delivery row belongs to; null once the rule has it no more, or its member muted the alert.</summary>
    private async Task<AlertRuleChannelSnapshot?> RuleChannelOfAsync(
        NocturneDbContext db, AlertDeliveryEntity row, Guid ruleId, Guid excursionId, CancellationToken ct)
    {
        var channels = (await rules.GetChannelsAsync([ruleId], ct)).GetValueOrDefault(ruleId) ?? [];
        var own = new RowChannels(channels).Of(row);
        var channel = channels.Where(c => own.Contains(c.Id)).MinBy(c => c.SortOrder);
        return channel is null || (await MutedDestinationsAsync(db, row.TenantId, excursionId, [channel], ct)).Contains(channel)
            ? null
            : channel;
    }

    private async Task<AlertRuleChannelSnapshot?> FallbackChannelOfAsync(AlertDeliveryEntity row, CancellationToken ct) =>
        (await fallbackChannels.ChannelsAsync(row.TenantId, ct)).FirstOrDefault(c =>
            ChannelDestinations.Key(c.ChannelType, c.Destination) == ChannelDestinations.Key(row.ChannelType, row.Destination));

    /// <summary>
    /// The channels' states at dispatch, not only on save: the member a channel goes to may since
    /// have left the site, and a channel's stop may have passed. A failed read of the members holds
    /// back only the channels that go to a member (<see cref="AlertChannelStates.Unread"/>), so the
    /// rest of an urgent low still goes out.
    /// </summary>
    private Task<AlertChannelStates> StatesAsync(IReadOnlyList<AlertRuleChannelSnapshot> channels, CancellationToken ct) =>
        AlertChannelStates.LoadOrUnreadAsync(
            channels, tenantAccessor.TenantId, timeProvider.GetUtcNow().UtcDateTime, members, contextFactory, relay, logger, ct);

    /// <summary>
    /// Adds where the profile in use comes from to a <paramref name="recipient"/> whose notice names a setting of
    /// it (<see cref="ChatAlertRecipient.ProfileSource"/>). The notice goes out without it when the read fails.
    /// </summary>
    private async Task<ChatAlertRecipient> WithProfileAsync(
        ChatAlertRecipient recipient, AlertPayload payload, CancellationToken ct)
    {
        if (!recipient.CanSetTherapy
            || payload.MissingSetting is null or MissingTherapySetting.InsulinActionTime or MissingTherapySetting.AbsorptionRate
            || serviceProvider.GetService<IActiveProfileResolver>() is not { } profiles
            || serviceProvider.GetService<IProfileOrigins>() is not { } origins)
            return recipient;

        try
        {
            var name = await profiles.GetProfileNameAsync(timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), ct);
            var origin = await origins.OfAsync(name, ct);
            return recipient with { ProfileSource = origin.Source, ProfileApp = origin.SourceName };
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "Could not read where the therapy profile comes from for a forecast notice");
            return recipient;
        }
    }

    /// <summary>The error of a delivery a demo site does not send (<see cref="StaysInDemo"/>).</summary>
    internal const string DemoSendsNothingOutside = "Not sent: a demo site sends nothing outside itself";

    /// <summary>
    /// Whether a channel is held back because <paramref name="site"/> is a demo, which sends
    /// only to its own apps.
    /// </summary>
    internal static bool StaysInDemo(TenantContext? site, ChannelType channel) =>
        site is { IsDemo: true }
        && channel is not (ChannelType.InApp or ChannelType.DeviceAction or ChannelType.HomeAssistant);

    private async Task<SendOutcome> SendToProviderAsync(
        AlertDeliveryEntity delivery,
        AlertRuleChannelSnapshot channel,
        AlertChannelStates states,
        AlertPayload payload,
        CancellationToken ct)
    {
        if (StaysInDemo(tenantAccessor.Context, channel.ChannelType))
        {
            logger.LogInformation("Delivery {DeliveryId} via {ChannelType} not sent: a demo site", delivery.Id, delivery.ChannelType);
            return SendOutcome.Failed(DemoSendsNothingOutside, fallBack: null);
        }

        var verdict = states.Of(channel);
        if (!verdict.IsActive)
        {
            logger.LogInformation(
                "Delivery {DeliveryId} via {ChannelType} not sent: {Reason}", delivery.Id, delivery.ChannelType, verdict.Reason);
            var held = verdict.State == AlertChannelState.RelayUnavailable;
            return SendOutcome.Failed(
                verdict.Reason!,
                held || verdict.Unknown ? ChatSendFailure.NotSent : ChatSendFailure.Refused,
                held ? RelayFallbackReasons.Of(verdict.RelayHold)
                    : verdict.Unknown ? RelayFallbackReason.SendFailed
                    : null);
        }

        switch (delivery.ChannelType)
        {
            case ChannelType.InApp:
                if (serviceProvider.GetService<Providers.InAppProvider>() is not { } inAppProvider)
                    return SendOutcome.Unsettled;
                return await inAppProvider.SendAsync(delivery.Destination, payload, ct)
                    ? SendOutcome.Delivered
                    : SendOutcome.Failed("In-app channel names no recipient");

            case ChannelType.Webhook:
                if (serviceProvider.GetService<Providers.WebhookProvider>() is not { } webhookProvider)
                    return SendOutcome.Unsettled;
                await webhookProvider.SendAsync(delivery.Destination, channel.Secret, payload, channel.AddedBySubjectId, ct);
                return SendOutcome.Delivered;

            case var ch when Providers.ChatBotProvider.SupportedChannelTypes.Contains(ch):
                if (serviceProvider.GetService<Providers.ChatBotProvider>() is { } chatBotProvider)
                {
                    var recipient = await WithProfileAsync(states.RecipientOf(channel), payload, ct);
                    if (serviceProvider.GetService<ChatDisplays>() is { } displays)
                        recipient = recipient with { Display = await displays.ResolveAsync(verdict.MemberSubjectId, ct) };
                    await chatBotProvider.SendAsync(
                        delivery.Id, delivery.ChannelType, delivery.Destination, payload, recipient, ct);
                }
                return SendOutcome.Unsettled;

            case ChannelType.HomeAssistant:
                if (serviceProvider.GetService<Providers.HomeAssistantProvider>() is not { } haProvider)
                    return SendOutcome.Unsettled;
                return await haProvider.SendAsync(delivery.TenantId, delivery.Destination, payload, ct)
                    ? SendOutcome.Delivered
                    : SendOutcome.Failed(Providers.HomeAssistantProvider.NotConnected);

            case ChannelType.DeviceAction:
                if (serviceProvider.GetService<Providers.DeviceActionProvider>() is not { } deviceActionProvider)
                    return SendOutcome.Unsettled;
                return await deviceActionProvider.SendAsync(delivery.Destination, payload, channel.Metadata, ct) switch
                {
                    Providers.DeviceActionOutcome.Sent or Providers.DeviceActionOutcome.LeftToLocalEngine =>
                        SendOutcome.Delivered,
                    Providers.DeviceActionOutcome.Unconfirmed => SendOutcome.Unsettled,
                    Providers.DeviceActionOutcome.NotConnected =>
                        SendOutcome.Failed(Providers.DeviceActionProvider.NotConnected),
                    Providers.DeviceActionOutcome.RateLimited =>
                        SendOutcome.Failed(Providers.DeviceActionProvider.RateLimited),
                    Providers.DeviceActionOutcome.NotSetUp =>
                        SendOutcome.Failed(Providers.DeviceActionProvider.NotSetUp),
                    _ => SendOutcome.Failed("The device_action channel names no known device kind"),
                };

            default:
                logger.LogWarning("Unsupported channel type '{ChannelType}' for delivery {DeliveryId}",
                    delivery.ChannelType, delivery.Id);
                return SendOutcome.Failed($"Channel type '{delivery.ChannelType}' has no delivery path");
        }
    }
}
