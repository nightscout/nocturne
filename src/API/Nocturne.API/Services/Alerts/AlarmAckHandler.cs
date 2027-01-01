using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Silences the alarms a Nightscout client acknowledged, by the level and the group they went out with.
/// </summary>
/// <remarks>
/// <para>
/// An engine alarm's group is its excursion id (<see cref="EngineAlarmRelay.Map"/>). Nightscout sends
/// every glucose alarm in the group <c>default</c>, so that group, or none, names every engine alarm that
/// sounds. Any group but the id of an excursion, ended ones included, also names the alarms raised through v2
/// notifications, which only the legacy in-memory snooze holds: a script can give such an alarm a uuid too.
/// </para>
/// <para>
/// As in Nightscout, level 2 acknowledges level 1 too, and an ack never silences an alarm more severe than
/// its level. Every unresolved instance of an excursion is snoozed, all or none
/// (<see cref="IAlertSnoozeService.SnoozeTogetherAsync"/>); one excursion that is refused, at its snooze limit
/// for example, does not keep another sounding.
/// </para>
/// <para>
/// Snooze only, never an acknowledgement: the caller may be a relay acting for a subscriber that has
/// no subject to acknowledge or mute for.
/// </para>
/// </remarks>
public interface IAlarmAckHandler
{
    /// <param name="level">The alarm level acknowledged; one below 1 names no alarm and is refused.</param>
    /// <param name="group">The group the alarm went out with; null or empty is <c>default</c>.</param>
    /// <param name="silenceTimeMs">How long to silence it for, in milliseconds; 0 is Nightscout's 30 minutes.</param>
    /// <param name="actingFor">
    /// Who an engine alarm's timeline records the snooze as, when the caller relays it for someone
    /// else (<see cref="IAlertSnoozeService.SnoozeTogetherAsync"/>); null for the caller.
    /// </param>
    /// <param name="ct">The cancellation token.</param>
    Task<NotificationAckResponse> AckAsync(
        int level, string? group, int silenceTimeMs, AlertActor? actingFor, CancellationToken ct);
}

internal sealed class AlarmAckHandler(
    INocturneDbContextFactory contextFactory,
    IAlertRepository alerts,
    IAlertSnoozeService snoozeService,
    IEngineAlarmRelay engineAlarms,
    INotificationV1Service legacyNotifications,
    TimeProvider timeProvider,
    ILogger<AlarmAckHandler> logger)
    : IAlarmAckHandler
{
    internal static readonly TimeSpan MaxSilence = TimeSpan.FromHours(24);

    private const string DefaultGroup = "default";

    public async Task<NotificationAckResponse> AckAsync(
        int level, string? group, int silenceTimeMs, AlertActor? actingFor, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(group))
            group = DefaultGroup;
        if (silenceTimeMs == 0)
            silenceTimeMs = NotificationAckRequest.DefaultSilenceTimeMs;
        // Its all-clear would read as one for every level.
        if (level < 1)
            return Response(
                success: false, stillSounds: (await engineAlarms.SoundingAsync(ct)).Count > 0, $"No alarm has level {level}");

        if (Guid.TryParse(group, out var excursionId) && await alerts.GetExcursionRuleAsync(excursionId, ct) is not null)
            return await AckExcursionAsync(level, excursionId, silenceTimeMs, actingFor, ct);

        List<Guid> named = group == DefaultGroup
            ? [.. (await engineAlarms.SoundingAsync(ct)).Where(s => s.Level <= level).Select(s => s.ExcursionId)]
            : [];
        var snoozed = 0;
        foreach (var id in named)
        {
            if (await TrySnoozeAsync(id, silenceTimeMs, actingFor, ct))
                snoozed++;
        }

        var sounding = (await engineAlarms.SoundingAsync(ct)).Select(s => s.ExcursionId).ToHashSet();
        var legacy = await legacyNotifications.AckNotificationAsync(new NotificationAckRequest
        {
            Level = level,
            Group = group,
            Time = silenceTimeMs,
            // The snooze that left no engine alarm sounding has sent every alarm client its all-clear.
            Clear = sounding.Count == 0 && snoozed == 0 ? AlarmClearReach.Every : AlarmClearReach.WebOverlay,
        }, ct);

        var still = named.Where(sounding.Contains).ToList();
        if (still.Count > 0)
            return Response(success: false, stillSounds: true, $"Not silenced, still sounding: {string.Join(", ", still)}");
        return snoozed > 0
            ? Response(success: true, stillSounds: false, $"Snoozed {snoozed} alarms for {SilenceMinutes(silenceTimeMs)} minutes")
            : legacy;
    }

    private async Task<NotificationAckResponse> AckExcursionAsync(
        int level, Guid excursionId, int silenceTimeMs, AlertActor? actingFor, CancellationToken ct)
    {
        AlertRuleSeverity? severity;
        await using (var db = await contextFactory.CreateAsync(ct))
        {
            severity = await db.AlertInstances
                .AsNoTracking()
                .OfCondition(includeTest: true)
                .Where(i => i.AlertExcursionId == excursionId && i.AlertExcursion!.AlertRule != null)
                .Select(i => (AlertRuleSeverity?)i.AlertExcursion!.AlertRule!.Severity)
                .FirstOrDefaultAsync(ct);
        }

        var tooSevere = severity is { } stored && EngineAlarmRelay.LevelOf(stored) > level;
        if (!tooSevere && await TrySnoozeAsync(excursionId, silenceTimeMs, actingFor, ct))
            return Response(success: true, stillSounds: false,
                $"Snoozed excursion {excursionId} for {SilenceMinutes(silenceTimeMs)} minutes");

        return Response(
            success: false,
            stillSounds: (await engineAlarms.SoundingAsync(ct)).Any(s => s.ExcursionId == excursionId),
            tooSevere
                ? $"Excursion {excursionId} was not snoozed: its alarm is more severe than level {level}"
                : $"Excursion {excursionId} was not snoozed");
    }

    /// <summary>
    /// Snoozes one excursion, and returns whether it did. A refusal or a lost race is logged, not thrown, so
    /// it keeps no other excursion of the same ack sounding.
    /// </summary>
    private async Task<bool> TrySnoozeAsync(
        Guid excursionId, int silenceTimeMs, AlertActor? actingFor, CancellationToken ct)
    {
        List<Guid> instanceIds;
        await using (var db = await contextFactory.CreateAsync(ct))
        {
            instanceIds = await db.AlertInstances
                .AsNoTracking()
                .OfCondition(includeTest: true)
                .Where(i => i.AlertExcursionId == excursionId && i.ResolvedAt == null)
                .Select(i => i.Id)
                .ToListAsync(ct);
        }

        try
        {
            var outcome = await snoozeService.SnoozeTogetherAsync(
                instanceIds, SilenceMinutes(silenceTimeMs), actingFor, timeProvider.GetUtcNow().UtcDateTime, ct);
            if (outcome.Result == SnoozeResult.Snoozed)
                return true;
            logger.LogWarning("Alarm ack for excursion {ExcursionId} was refused: {Refusal}", excursionId, outcome.Result);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            logger.LogWarning(ex, "Alarm ack for excursion {ExcursionId} lost to other changes of its snooze", excursionId);
        }
        return false;
    }

    private NotificationAckResponse Response(bool success, bool stillSounds, string message) => new()
    {
        Success = success,
        StillSounds = stillSounds,
        Message = message,
        Timestamp = timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
    };

    /// <summary>A silence time in milliseconds as whole snooze minutes, at least one and at most <see cref="MaxSilence"/>.</summary>
    internal static int SilenceMinutes(int silenceTimeMs) =>
        (int)Math.Clamp(Math.Ceiling(silenceTimeMs / 60_000d), 1, MaxSilence.TotalMinutes);
}
