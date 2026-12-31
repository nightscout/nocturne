using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Alerts;

/// <summary>An entry of an alarm's timeline as an alert read returns it.</summary>
/// <param name="Kind">What happened, or <see cref="AlertTimelineEntryKind.Seen"/> for a receipt.</param>
/// <param name="At">When it happened; for a receipt, when the actor saw the alarm; for a showing, when the screen drew it.</param>
/// <param name="ActorKind">What kind of actor did it; <see cref="AlertActorKind.System"/> for what Nocturne did.</param>
/// <param name="ActorId">
/// The actor as <see cref="AlertActor.Id"/> names it, for merging entries; never returned to a
/// caller, since a clock face's id is its public link.
/// </param>
/// <param name="ActorName">Who did it, as <see cref="AlertExcursionEvent"/> or <see cref="AlertReceipt"/> names them.</param>
/// <param name="SnoozedUntil">When a snooze or its extension ends; null for any other entry.</param>
/// <param name="SupersededBy">
/// For <see cref="AlertTimelineEntryKind.Superseded"/> and <see cref="AlertTimelineEntryKind.SupersederUnheard"/>,
/// the name the rule that silenced the alarm, or reached nobody, had then, or null when it was gone; null
/// for any other entry.
/// </param>
/// <param name="SoundPlayed">For <see cref="AlertTimelineEntryKind.Shown"/>, whether the screen played a sound; null for any other entry.</param>
/// <param name="UndeliveredTo">For <see cref="AlertTimelineEntryKind.Undelivered"/>, the kind of device it did not reach; null for any other entry.</param>
/// <param name="UndeliveredReason">For <see cref="AlertTimelineEntryKind.Undelivered"/>, why; null for any other entry.</param>
public sealed record AlertTimelineEntry(
    AlertTimelineEntryKind Kind,
    DateTime At,
    AlertActorKind ActorKind,
    Guid? ActorId,
    string? ActorName,
    DateTime? SnoozedUntil,
    string? SupersededBy = null,
    bool? SoundPlayed = null,
    string? UndeliveredTo = null,
    AlertUndeliveredReason? UndeliveredReason = null);

/// <summary>
/// Reads an alarm's timeline: its events (<see cref="AlertExcursionEventLog"/>), its receipts, its
/// showings and the devices it did not reach, in the order they happened.
/// </summary>
public static class AlertTimeline
{
    /// <summary>
    /// How near a receipt is to an acknowledgement or a mute by the same actor for the receipt to be
    /// part of it: acknowledging records that the caller saw the alarm too.
    /// </summary>
    internal static readonly TimeSpan SeenWithAction = TimeSpan.FromMinutes(1);

    /// <summary>The timelines of <paramref name="excursionIds"/>, oldest entry first.</summary>
    /// <param name="db">The context to read through.</param>
    /// <param name="excursionIds">The excursions to read.</param>
    /// <param name="receipts">The receipts of the same excursions (<see cref="AlertReceiptService.ReadAsync"/>).</param>
    /// <param name="ct">The cancellation token.</param>
    public static async Task<ILookup<Guid, AlertTimelineEntry>> ReadAsync(
        NocturneDbContext db,
        IReadOnlyCollection<Guid> excursionIds,
        ILookup<Guid, AlertReceipt> receipts,
        CancellationToken ct)
    {
        var showings = await AlertShowingService.ReadAsync(db, excursionIds, ct);
        var events = (await AlertExcursionEventLog.ReadAsync(db, excursionIds, ct)).ToLookup(e => e.ExcursionId);
        var undelivered = await UndeliveredAsync(db, excursionIds, ct);

        return excursionIds
            .SelectMany(id => Merge(
                    events[id].SelectMany(EntriesOf).Concat(undelivered[id]),
                    receipts[id],
                    showings[id])
                .Select(entry => (Id: id, Entry: entry)))
            .ToLookup(x => x.Id, x => x.Entry);
    }

    /// <summary>
    /// The first send of each excursion that reached no device, for each kind of device, unless a device of that
    /// kind took a later one. A repeating alert has one for every repeat, which would say the same.
    /// </summary>
    private static async Task<ILookup<Guid, AlertTimelineEntry>> UndeliveredAsync(
        NocturneDbContext db, IReadOnlyCollection<Guid> excursionIds, CancellationToken ct)
    {
        var rows = await db.AlertDeliveries.AsNoTracking()
            .Where(d => d.ChannelType == ChannelType.DeviceAction && d.Status == "failed"
                && excursionIds.Contains(d.AlertInstance!.AlertExcursionId)
                && !db.AlertDeliveries.Any(later => later.ChannelType == ChannelType.DeviceAction && later.Status == "delivered"
                    && later.Destination == d.Destination
                    && later.AlertInstance!.AlertExcursionId == d.AlertInstance!.AlertExcursionId
                    && later.CreatedAt > d.CreatedAt))
            .OrderBy(d => d.CreatedAt)
            .Select(d => new { d.AlertInstance!.AlertExcursionId, d.Destination, d.LastError, d.CreatedAt })
            .ToListAsync(ct);
        return rows
            .Select(d => (d.AlertExcursionId, d.Destination, d.CreatedAt, Reason: ReasonOf(d.LastError)))
            .Where(d => d.Reason is not null)
            .DistinctBy(d => (d.AlertExcursionId, d.Destination))
            .ToLookup(d => d.AlertExcursionId, d => new AlertTimelineEntry(
                AlertTimelineEntryKind.Undelivered, d.CreatedAt, AlertActorKind.System, null, null, null,
                UndeliveredTo: d.Destination, UndeliveredReason: d.Reason));
    }

    private static AlertUndeliveredReason? ReasonOf(string? lastError) => lastError switch
    {
        DeviceActionProvider.NotConnected => AlertUndeliveredReason.NotConnected,
        DeviceActionProvider.NotSetUp => AlertUndeliveredReason.NotSetUp,
        DeviceActionProvider.RateLimited => AlertUndeliveredReason.RateLimited,
        _ => null,
    };

    /// <summary>
    /// One excursion's timeline, oldest first. Identical events (one acknowledgement snoozes every
    /// instance of the excursion at the same instant) read as one, and a receipt that came with an
    /// acknowledgement or a mute by the same actor is left out.
    /// </summary>
    internal static IEnumerable<AlertTimelineEntry> Merge(
        IEnumerable<AlertTimelineEntry> events, IEnumerable<AlertReceipt> receipts, IEnumerable<AlertShowing> showings)
    {
        var distinct = events.Distinct().ToList();
        var actions = distinct
            .Where(e => e.Kind is AlertTimelineEntryKind.Acknowledged or AlertTimelineEntryKind.Muted)
            .ToList();

        var seen = receipts
            .Where(r => !actions.Any(a =>
                a.ActorKind == r.ActorKind
                && a.ActorId == r.ActorId
                && (a.At - r.SeenAt).Duration() <= SeenWithAction))
            .Select(r => new AlertTimelineEntry(
                AlertTimelineEntryKind.Seen, r.SeenAt, r.ActorKind, r.ActorId, r.ActorLabel, null));

        var shown = showings.Select(s => new AlertTimelineEntry(
            AlertTimelineEntryKind.Shown, s.ShownAt, AlertActorKind.Screen, s.ClientDeviceId, s.DeviceLabel, null,
            SoundPlayed: s.SoundPlayed));

        return distinct.Concat(seen).Concat(shown).OrderBy(e => e.At);
    }

    /// <summary>
    /// The event's entry, and when a long gap ended what it records, Nocturne's entry that says so.
    /// </summary>
    internal static IEnumerable<AlertTimelineEntry> EntriesOf(AlertExcursionEvent e)
    {
        yield return new AlertTimelineEntry(
            KindOf(e.Kind), e.OccurredAt, e.ActorKind, e.ActorId, e.ActorName, e.SnoozedUntil, e.SupersededBy);
        if (e.EndedAt is { } endedAt)
            yield return new AlertTimelineEntry(
                AlertTimelineEntryKind.AcknowledgementEnded, endedAt, AlertActorKind.System, null, null, null);
    }

    private static AlertTimelineEntryKind KindOf(AlertExcursionEventKind kind) => kind switch
    {
        AlertExcursionEventKind.Snoozed => AlertTimelineEntryKind.Snoozed,
        AlertExcursionEventKind.SnoozeExtended => AlertTimelineEntryKind.SnoozeExtended,
        AlertExcursionEventKind.SnoozeEnded => AlertTimelineEntryKind.SnoozeEnded,
        AlertExcursionEventKind.Acknowledged => AlertTimelineEntryKind.Acknowledged,
        AlertExcursionEventKind.Muted => AlertTimelineEntryKind.Muted,
        AlertExcursionEventKind.Superseded => AlertTimelineEntryKind.Superseded,
        AlertExcursionEventKind.SupersessionEnded => AlertTimelineEntryKind.SupersessionEnded,
        AlertExcursionEventKind.SupersederUnheard => AlertTimelineEntryKind.SupersederUnheard,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
