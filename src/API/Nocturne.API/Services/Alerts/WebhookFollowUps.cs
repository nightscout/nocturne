using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Tells the webhook channels that ask for it (<see cref="AlertRuleChannelSnapshot.SendsFollowUps"/>) that an alert
/// they got has ended or was acknowledged for everyone.
/// </summary>
/// <remarks>
/// <para>
/// A channel hears only of an alert it got: one of its own sends of it is recorded delivered. A test, a
/// fallback send and a notice about a rule do not count. Do Not Disturb does not hold a follow-up, since
/// the alert itself already went out.
/// </para>
/// <para>
/// The caller waits for the reads and never for a receiver: the messages are sent after the call returns,
/// once each, and a failure is logged. No failure reaches the caller, whose close or acknowledgement has
/// already been stored.
/// </para>
/// </remarks>
public interface IWebhookFollowUps
{
    /// <summary>
    /// Sends <see cref="AlertPayloadKind.Resolved"/> for an excursion whose close is stored, once per
    /// channel however often the close runs. A run after a send that landed while the excursion closed
    /// tells the channel of that send.
    /// </summary>
    Task ResolvedAsync(Guid excursionId);

    /// <summary>
    /// Sends <see cref="AlertPayloadKind.Acknowledged"/> for each excursion this acknowledgement, already
    /// stored, was the one to acknowledge.
    /// </summary>
    Task AcknowledgedAsync(IReadOnlyCollection<Guid> excursionIds, string acknowledgedBy, DateTime at);
}

/// <inheritdoc cref="IWebhookFollowUps"/>
/// <remarks>
/// The reads run in a scope of their own, so that who acknowledges does not decide which deliveries are
/// seen, and that scope lives until the last message is sent.
/// </remarks>
internal sealed class WebhookFollowUps(
    IServiceScopeFactory scopes,
    ITenantAccessor tenantAccessor,
    TimeProvider timeProvider,
    ILogger<WebhookFollowUps> logger)
    : IWebhookFollowUps
{
    internal const string AuditEndpoint = "service:webhook-follow-ups";

    private const int ResolvedLockClass = 0x4E46_5746;

    /// <summary>The sends the latest call started, which only a test waits for.</summary>
    internal Task Sending { get; private set; } = Task.CompletedTask;

    private sealed record Message(AlertRuleChannelSnapshot Channel, AlertPayload Payload);

    public Task ResolvedAsync(Guid excursionId) =>
        TellAsync([excursionId], onlyOnce: true, (payload, excursion, instance) => payload with
        {
            Kind = AlertPayloadKind.Resolved,
            ReadingTimestamp = excursion.EndedAt ?? payload.ReadingTimestamp,
            ResolvedAt = excursion.EndedAt ?? payload.ReadingTimestamp,
            Reason = EnumWireNames<ExcursionCloseReason>.Parse(instance.ResolutionReason),
        });

    public Task AcknowledgedAsync(IReadOnlyCollection<Guid> excursionIds, string acknowledgedBy, DateTime at) =>
        TellAsync(excursionIds, onlyOnce: false, (payload, _, _) => payload with
        {
            Kind = AlertPayloadKind.Acknowledged,
            ReadingTimestamp = at,
            AcknowledgedAt = at,
            AcknowledgedBy = acknowledgedBy,
        });

    private async Task TellAsync(
        IReadOnlyCollection<Guid> excursionIds,
        bool onlyOnce,
        Func<AlertPayload, AlertExcursionEntity, AlertInstanceEntity, AlertPayload> describe)
    {
        if (tenantAccessor.Context is not { IsDemo: false } tenant)
            return;

        AsyncServiceScope? scope = null;
        IReadOnlyList<Message> messages = [];
        try
        {
            scope = TenantJobScope.Open(scopes, tenant, AuditEndpoint);
            messages = await MessagesAsync(scope.Value.ServiceProvider, tenant.TenantId, excursionIds, onlyOnce, describe);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, CancellationToken.None))
        {
            logger.LogError(ex, "Could not tell the webhooks of {Count} alerts what became of them", excursionIds.Count);
        }

        if (scope is not { } opened)
            return;
        if (messages.Count == 0)
            await opened.DisposeAsync();
        else
            Sending = SendAsync(opened, messages);
    }

    private async Task<IReadOnlyList<Message>> MessagesAsync(
        IServiceProvider services,
        Guid tenantId,
        IReadOnlyCollection<Guid> excursionIds,
        bool onlyOnce,
        Func<AlertPayload, AlertExcursionEntity, AlertInstanceEntity, AlertPayload> describe)
    {
        var ct = CancellationToken.None;
        var contexts = services.GetRequiredService<INocturneDbContextFactory>();
        await using var db = await contexts.CreateAsync(ct);

        var excursions = await db.AlertExcursions
            .AsNoTracking()
            .OfCondition()
            .Where(e => excursionIds.Contains(e.Id)
                        && e.AlertRule!.Channels.Any(c => c.SendsFollowUps && c.ChannelType == ChannelType.Webhook))
            .Include(e => e.Instances)
            .Include(e => e.AlertRule!.Channels)
            .ToListAsync(ct);
        if (excursions.Count == 0)
            return [];

        var repository = services.GetRequiredService<IAlertRepository>();
        var subject = await repository.GetTenantAlertContextAsync(tenantId, ct);
        var active = await repository.CountActiveExcursionsAsync(ct);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var messages = new List<Message>();
        foreach (var excursion in excursions)
        {
            var rule = AlertRuleMapper.ToRecord(excursion.AlertRule!);
            var asking = rule.Channels.Where(c => c.SendsFollowUps && c.ChannelType == ChannelType.Webhook).ToList();
            var states = await AlertChannelStates.LoadOrUnreadAsync(
                asking, tenantId, now, services.GetRequiredService<ITenantMembershipRepository>(), contexts,
                services.GetRequiredService<IRelayChannelGate>(), logger, ct);
            asking.RemoveAll(c => !states.Of(c).IsActive);
            if (asking.Count == 0 || excursion.Instances.MaxBy(i => i.TriggeredAt) is not { } instance)
                continue;

            var told = await db.ExecuteInTransactionJudgedByCommitAsync(
                token => TakeAsync(db, excursion.Id, rule.Channels, asking, onlyOnce, now, token),
                standsWithoutCheck: taken => taken.Count == 0,
                ct: ct);
            var payload = describe(
                AlertPayloads.FollowUp(rule.Rule, tenantId, excursion.Id, instance.Id, subject, active, now), excursion, instance);
            messages.AddRange(told.Select(channel => new Message(channel, payload)));
        }
        return messages;
    }

    /// <summary>
    /// The channels of <paramref name="asking"/> that got the alert. With <paramref name="onlyOnce"/>, only those
    /// not told of its end yet, which are marked as told under a lock, so of two closes that run at once
    /// one tells each channel.
    /// </summary>
    private static async Task<IReadOnlyList<AlertRuleChannelSnapshot>> TakeAsync(
        NocturneDbContext db,
        Guid excursionId,
        IReadOnlyList<AlertRuleChannelSnapshot> channels,
        IReadOnlyList<AlertRuleChannelSnapshot> asking,
        bool onlyOnce,
        DateTime now,
        CancellationToken ct)
    {
        if (onlyOnce)
            await db.LockForTransactionAsync(ResolvedLockClass, excursionId, ct);

        var rowChannels = new AlertDeliveryService.RowChannels(channels);
        var sends = (await db.AlertDeliveries
                .AsNoTracking()
                .Where(d => d.AlertInstance!.AlertExcursionId == excursionId && d.ChannelType == ChannelType.Webhook
                            && d.Status == "delivered" && !d.IsTest && d.FallbackForDeliveryId == null)
                .ToListAsync(ct))
            .Select(d => (Row: d, Channels: rowChannels.Of(d)))
            .ToList();

        var taken = asking
            .Where(c => sends.Any(s => s.Channels.Contains(c.Id))
                        && !(onlyOnce && sends.Any(s => s.Row.ResolvedToldAt != null && s.Channels.Contains(c.Id))))
            .ToList();
        if (!onlyOnce || taken.Count == 0)
            return taken;

        var takenIds = taken.Select(c => c.Id).ToHashSet();
        var rows = sends.Where(s => s.Channels.Any(takenIds.Contains)).Select(s => s.Row.Id).ToList();
        await db.AlertDeliveries
            .Where(d => rows.Contains(d.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(d => d.ResolvedToldAt, now), ct);
        return taken;
    }

    private async Task SendAsync(AsyncServiceScope scope, IReadOnlyList<Message> messages)
    {
        await using (scope)
        {
            var provider = scope.ServiceProvider.GetRequiredService<WebhookProvider>();
            await Task.WhenAll(messages.Select(message => SendOneAsync(provider, message)));
        }
    }

    private async Task SendOneAsync(WebhookProvider provider, Message message)
    {
        var (channel, payload) = message;
        try
        {
            await provider.SendAsync(
                channel.Destination, channel.Secret, payload, channel.AddedBySubjectId, CancellationToken.None);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, CancellationToken.None))
        {
            logger.LogError(ex,
                "Webhook channel {ChannelId} was not told that excursion {ExcursionId} is {Kind}",
                channel.Id, payload.ExcursionId, payload.Kind);
        }
    }
}
