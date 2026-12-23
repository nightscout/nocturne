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
/// sounds. Any group but an excursion id also names the alarms raised through v2 notifications, which only
/// the legacy in-memory snooze holds.
/// </para>
/// <para>
/// As in Nightscout, level 2 acknowledges level 1 too, and an ack never silences an alarm more severe than
/// its level. Every unresolved instance of an excursion is snoozed, all or none
/// (<see cref="IAlertSnoozeService.SnoozeTogetherAsync"/>); one excursion at its snooze limit does not keep
/// another sounding.
/// </para>
/// <para>
/// Snooze only, never an acknowledgement: the caller may be a relay acting for a subscriber that has
/// no subject to acknowledge or mute for.
/// </para>
/// </remarks>
public interface IAlarmAckHandler
{
    /// <param name="level">The alarm level acknowledged.</param>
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

        if (Guid.TryParse(group, out var excursionId))
            return await AckExcursionAsync(level, excursionId, silenceTimeMs, actingFor, ct);

        var refused = group == DefaultGroup
            ? await SnoozeSoundingAsync(level, silenceTimeMs, actingFor, ct)
            : [];

        var legacy = await legacyNotifications.AckNotificationAsync(new NotificationAckRequest
        {
            Level = level,
            Group = group,
            Time = silenceTimeMs,
            // A clear_alarm dismisses every alarm a client holds (EngineAlarmRelay), the engine's too.
            SendClear = (await engineAlarms.SoundingAsync(ct)).Count == 0,
        }, ct);

        return refused.Count == 0
            ? legacy
            : Response(success: false, stillSounds: true,
                $"Still sounding: {string.Join("; ", refused.Select(r => Refusal(r.ExcursionId, r.Result)))}");
    }

    private async Task<NotificationAckResponse> AckExcursionAsync(
        int level, Guid excursionId, int silenceTimeMs, AlertActor? actingFor, CancellationToken ct)
    {
        var sounding = (await engineAlarms.SoundingAsync(ct)).FirstOrDefault(s => s.ExcursionId == excursionId);
        if (sounding?.Level > level)
        {
            logger.LogWarning(
                "Alarm ack of level {Level} for excursion {ExcursionId} was refused: its alarm is of level {AlarmLevel}",
                level, excursionId, sounding.Level);
            return Response(success: false, stillSounds: true,
                $"Excursion {excursionId} was not snoozed: its alarm is of level {sounding.Level}");
        }

        var result = await SnoozeAsync(excursionId, silenceTimeMs, actingFor, ct);
        return result == SnoozeResult.Snoozed
            ? Response(success: true, stillSounds: false,
                $"Snoozed excursion {excursionId} for {SilenceMinutes(silenceTimeMs)} minutes")
            : Response(success: false, stillSounds: result == SnoozeResult.LimitReached, Refusal(excursionId, result));
    }

    /// <summary>
    /// Snoozes every sounding engine alarm of <paramref name="level"/> or lower, and returns those that
    /// refused it and still sound. One that ended meanwhile is not among them.
    /// </summary>
    private async Task<List<(Guid ExcursionId, SnoozeResult Result)>> SnoozeSoundingAsync(
        int level, int silenceTimeMs, AlertActor? actingFor, CancellationToken ct)
    {
        var refused = new List<(Guid, SnoozeResult)>();
        foreach (var alarm in (await engineAlarms.SoundingAsync(ct)).Where(s => s.Level <= level))
        {
            var result = await SnoozeAsync(alarm.ExcursionId, silenceTimeMs, actingFor, ct);
            if (result == SnoozeResult.LimitReached)
                refused.Add((alarm.ExcursionId, result));
        }
        return refused;
    }

    private async Task<SnoozeResult> SnoozeAsync(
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

        var at = timeProvider.GetUtcNow().UtcDateTime;
        var outcome = await snoozeService.SnoozeTogetherAsync(
            instanceIds, SilenceMinutes(silenceTimeMs), actingFor, at, ct);
        if (outcome.Result != SnoozeResult.Snoozed)
            logger.LogWarning("Alarm ack for excursion {ExcursionId} was refused: {Refusal}", excursionId, outcome.Result);
        return outcome.Result;
    }

    private static string Refusal(Guid excursionId, SnoozeResult result) =>
        $"Excursion {excursionId} was not snoozed: {result}";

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
