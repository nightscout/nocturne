using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// Sends the messages of a Nocturne Relay outage to the tenant's fallback channels: one when the relay
/// stops, whatever the hour or Do Not Disturb, and one when it sends again to each channel that got the
/// first.
/// </summary>
/// <remarks>
/// A message that its channel does not take is tried again up to <see cref="MaxAttempts"/> times. Then the
/// owners are told in the app which fallback channel does not work, before an alert needs it. A chat message
/// that may have arrived is not sent twice, so its tries end there. The in-app channels are not among them:
/// <see cref="RelayOutageNoticeJob"/> tells their members itself.
/// </remarks>
public interface IRelayNoticeOutbox
{
    /// <summary>Tells the tenant's fallback channels that <paramref name="current"/> does not carry that the relay stopped at <paramref name="since"/>.</summary>
    Task StoppedAsync(DateTimeOffset since, RelayHealth current, CancellationToken ct);

    /// <summary>
    /// Ends the outage: what was still owed of it is dropped, and with <paramref name="restored"/> each
    /// channel that was told is told that the relay sends again.
    /// </summary>
    Task EndedAsync(bool restored, CancellationToken ct);

    /// <summary>Sends each message whose next try is due, and gives up the wait for a report the bot never made.</summary>
    Task SendDueAsync(CancellationToken ct);

    /// <summary>Records the bot's report that a message was sent. False when <paramref name="deliveryId"/> is no relay notice.</summary>
    Task<bool> MarkDeliveredAsync(Guid deliveryId, CancellationToken ct);

    /// <summary>Records the bot's report that a message failed. False when <paramref name="deliveryId"/> is no relay notice.</summary>
    Task<bool> MarkFailedAsync(Guid deliveryId, string error, ChatSendFailure failure, CancellationToken ct);
}

/// <inheritdoc cref="IRelayNoticeOutbox"/>
internal sealed class RelayNoticeOutbox(
    INocturneDbContextFactory contexts,
    ITenantAccessor tenantAccessor,
    IRelayFallbackChannels fallbackChannels,
    ITenantOwnerResolver owners,
    IInAppNotificationService notifications,
    IServiceProvider services,
    TimeProvider time,
    ILogger<RelayNoticeOutbox> logger) : IRelayNoticeOutbox
{
    internal const string Source = "relay-fallback";

    internal const int MaxAttempts = 4;

    private const int NoticeLockClass = 0x4E52_4E44;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public async Task StoppedAsync(DateTimeOffset since, RelayHealth current, CancellationToken ct)
    {
        var channels = (await fallbackChannels.ChannelsAsync(tenantAccessor.TenantId, ct))
            .Where(c => c.ChannelType != ChannelType.InApp && !current.IsRelayed(c.ChannelType))
            .DistinctBy(c => ChannelDestinations.Key(c.ChannelType, c.Destination));
        await QueueAsync(
            channels.Select(c => Row(
                RelayNoticeKind.RelayStopped, since.UtcDateTime, EnumWireNames<RelayHold>.Of(current.Hold), c.ChannelType, c.Destination)),
            ended: [], ct);
    }

    public async Task EndedAsync(bool restored, CancellationToken ct)
    {
        List<RelayNoticeDeliveryEntity> told;
        await using (var db = await contexts.CreateAsync(ct))
            told = await db.RelayNoticeDeliveries.AsNoTracking()
                .Where(d => d.Kind == RelayNoticeKind.RelayStopped)
                .OrderBy(d => d.CreatedAt).ThenBy(d => d.Id)
                .ToListAsync(ct);

        // A chat message the bot has yet to report was handed over, so the people in it may have read it.
        var restoredTo = told
            .Where(d => restored && (d.Status == "delivered" || (d.Status == "pending" && d.NextTryAt is null)))
            .Select(d => Row(RelayNoticeKind.RelayRestored, d.Since, cause: null, d.ChannelType, d.Destination));
        await QueueAsync(restoredTo, ended: [.. told.Select(d => d.Id)], ct);
    }

    private RelayNoticeDeliveryEntity Row(
        RelayNoticeKind kind, DateTime since, string? cause, ChannelType channelType, string destination) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantAccessor.TenantId,
            Kind = kind,
            Since = since,
            Cause = cause,
            ChannelType = channelType,
            Destination = destination,
            NextTryAt = Now,
        };

    /// <summary>Stores <paramref name="messages"/> in the write that removes the <paramref name="ended"/> ones, then sends them.</summary>
    private async Task QueueAsync(IEnumerable<RelayNoticeDeliveryEntity> messages, IReadOnlyList<Guid> ended, CancellationToken ct)
    {
        var rows = messages.ToList();
        if (rows.Count == 0 && ended.Count == 0)
            return;

        await using (var db = await contexts.CreateAsync(ct))
        {
            db.RelayNoticeDeliveries.RemoveRange(await db.RelayNoticeDeliveries.Where(d => ended.Contains(d.Id)).ToListAsync(ct));
            db.RelayNoticeDeliveries.AddRange(rows);
            await db.SaveChangesAsync(ct);
        }

        foreach (var row in rows)
            await SendIsolatedAsync(row.Id, ct);
    }

    public async Task SendDueAsync(CancellationToken ct)
    {
        var now = Now;
        var unreportedBefore = now - ChatBotProvider.ReportBound;
        List<(Guid Id, bool Due)> owed;
        await using (var db = await contexts.CreateAsync(ct))
            owed = [.. (await db.RelayNoticeDeliveries.AsNoTracking()
                    .Where(d => d.Status == "pending"
                                && (d.NextTryAt <= now || (d.NextTryAt == null && d.HandedOverAt < unreportedBefore)))
                    .OrderBy(d => d.CreatedAt).ThenBy(d => d.Id)
                    .Select(d => new { d.Id, d.NextTryAt })
                    .ToListAsync(ct))
                .Select(d => (d.Id, d.NextTryAt is not null))];

        foreach (var (id, due) in owed)
        {
            if (due)
                await SendIsolatedAsync(id, ct);
            else
                await MarkFailedAsync(id, ChatBotProvider.NoReport, ChatSendFailure.Unknown, ct);
        }
    }

    private async Task SendIsolatedAsync(Guid id, CancellationToken ct)
    {
        try
        {
            await SendAsync(id, ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogError(ex, "Relay notice {NoticeId} could not be sent; the alert sweep tries it again", id);
        }
    }

    private async Task SendAsync(Guid id, CancellationToken ct)
    {
        var now = Now;
        var row = await ChangeAsync(id, d => d.Status == "pending" && d.NextTryAt <= now, d =>
        {
            d.NextTryAt = null;
            d.HandedOverAt = now;
            d.Attempts++;
        }, ct);
        if (row is null)
            return;

        var channel = (await fallbackChannels.ChannelsAsync(row.TenantId, ct)).FirstOrDefault(c =>
            ChannelDestinations.Key(c.ChannelType, c.Destination) == ChannelDestinations.Key(row.ChannelType, row.Destination));
        if (channel is null)
        {
            await RemoveAsync(id, ct);
            return;
        }

        var notice = new RelayNoticeMessage
        {
            Kind = row.Kind,
            Id = row.Id,
            TenantId = row.TenantId,
            Site = tenantAccessor.Context?.DisplayName ?? string.Empty,
            Since = DateTime.SpecifyKind(row.Since, DateTimeKind.Utc),
            Cause = row.Cause,
        };
        try
        {
            if (row.ChannelType == ChannelType.Webhook)
            {
                await services.GetRequiredService<WebhookProvider>().SendAsync(row.Destination, channel.Secret, notice, ct);
                await MarkDeliveredAsync(id, ct);
                return;
            }

            await services.GetRequiredService<ChatBotProvider>()
                .SendNoticeAsync(id, row.ChannelType, row.Destination, notice, await TimeZoneAsync(ct), ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogWarning(ex, "Relay notice {NoticeId} failed via {ChannelType}", id, row.ChannelType);
            await MarkFailedAsync(id, ex.Message, ChatBotProvider.FailureOf(ex), ct);
        }
    }

    /// <summary>The site's time zone, or null when none is set or it cannot be read: the message goes out in UTC then.</summary>
    private async Task<string?> TimeZoneAsync(CancellationToken ct)
    {
        try
        {
            return await services.GetRequiredService<ITherapySettingsResolver>().GetTimezoneAsync(ct: ct);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "Could not read the time zone of tenant {TenantId} for a relay notice", tenantAccessor.TenantId);
            return null;
        }
    }

    public async Task<bool> MarkDeliveredAsync(Guid deliveryId, CancellationToken ct)
    {
        if (!await ExistsAsync(deliveryId, ct))
            return false;

        var row = await ChangeAsync(deliveryId, d => d.Status != "delivered", d =>
        {
            d.Status = "delivered";
            d.NextTryAt = null;
            d.LastError = null;
        }, ct);
        if (row is null)
            return true;

        foreach (var owner in await owners.GetOwnerSubjectIdsAsync(row.TenantId, ct))
            await notifications.ArchiveBySourceAsync(
                owner, InAppNotificationType.SystemFallbackFailed, ChannelKey(row), NotificationArchiveReason.ConditionMet, ct);
        if (row.Kind == RelayNoticeKind.RelayRestored)
            await RemoveAsync(deliveryId, ct);
        return true;
    }

    /// <remarks>
    /// A webhook tells one message from another by its id, so it is tried again after any failure. A chat is
    /// tried again only when the message certainly did not arrive.
    /// </remarks>
    public async Task<bool> MarkFailedAsync(Guid deliveryId, string error, ChatSendFailure failure, CancellationToken ct)
    {
        if (!await ExistsAsync(deliveryId, ct))
            return false;

        var row = await ChangeAsync(deliveryId, d => d.Status == "pending" && d.NextTryAt is null, d =>
        {
            var again = d.ChannelType == ChannelType.Webhook ? ChatSendFailure.NotSent : failure;
            d.LastError = ColumnText.Fit(error, ColumnLengths.AlertDelivery.LastError);
            d.NextTryAt = d.Attempts < MaxAttempts
                ? ChatRetry.NextAt(again, AlertRuleSeverity.Warning, d.Attempts, Now)
                : null;
            if (d.NextTryAt is null)
                d.Status = "failed";
        }, ct);
        if (row is not { Status: "failed" })
            return true;

        await TellOwnersAsync(row, ct);
        if (row.Kind == RelayNoticeKind.RelayRestored)
            await RemoveAsync(deliveryId, ct);
        return true;
    }

    private async Task TellOwnersAsync(RelayNoticeDeliveryEntity row, CancellationToken ct)
    {
        logger.LogWarning(
            "The fallback channel of type {ChannelType} of tenant {TenantId} did not take a relay notice after {Attempts} tries",
            row.ChannelType, row.TenantId, row.Attempts);
        var metadata = new Dictionary<string, object>
        {
            ["channelType"] = EnumWireNames<ChannelType>.Of(row.ChannelType),
            ["destination"] = ShownDestination(row),
        };
        foreach (var owner in await owners.GetOwnerSubjectIdsAsync(row.TenantId, ct))
            await notifications.CreateNotificationUnlessActiveAsync(
                owner,
                InAppNotificationType.SystemFallbackFailed,
                NotificationLabel.FallbackFailed.ToWireString(),
                ChannelKey(row),
                category: NotificationCategory.ActionRequired,
                source: Source,
                metadata: metadata,
                cancellationToken: ct);
    }

    /// <summary>Which channel it is, for its owner. A webhook's path and query can hold a secret, so only its host is shown.</summary>
    private static string ShownDestination(RelayNoticeDeliveryEntity row) =>
        row.ChannelType != ChannelType.Webhook ? row.Destination
        : Uri.TryCreate(row.Destination, UriKind.Absolute, out var url) ? url.Host
        : string.Empty;

    /// <summary>One key per channel, so that an owner has one notice of it, short enough for the notification's source id.</summary>
    private static string ChannelKey(RelayNoticeDeliveryEntity row)
    {
        var (type, destination) = ChannelDestinations.Key(row.ChannelType, row.Destination);
        return Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{EnumWireNames<ChannelType>.Of(type)}:{destination}")).AsSpan(0, 16));
    }

    private async Task<bool> ExistsAsync(Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.RelayNoticeDeliveries.AnyAsync(d => d.Id == id, ct);
    }

    /// <summary>
    /// Changes the message while <paramref name="when"/> holds for it, under a lock on it, so of two callers
    /// that reach one message together one acts. Null when it does not hold, or the message is gone.
    /// </summary>
    private async Task<RelayNoticeDeliveryEntity?> ChangeAsync(
        Guid id, Func<RelayNoticeDeliveryEntity, bool> when, Action<RelayNoticeDeliveryEntity> change, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionJudgedByCommitAsync<RelayNoticeDeliveryEntity?>(
            async token =>
            {
                await db.LockForTransactionAsync(NoticeLockClass, id, token);
                var row = await db.RelayNoticeDeliveries.FirstOrDefaultAsync(d => d.Id == id, token);
                if (row is null || !when(row))
                    return null;
                change(row);
                await db.SaveChangesAsync(token);
                return row;
            },
            standsWithoutCheck: changed => changed is null,
            ct: ct);
    }

    private async Task RemoveAsync(Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        if (await db.RelayNoticeDeliveries.FirstOrDefaultAsync(d => d.Id == id, ct) is not { } row)
            return;
        db.RelayNoticeDeliveries.Remove(row);
        await db.SaveChangesAsync(ct);
    }
}
