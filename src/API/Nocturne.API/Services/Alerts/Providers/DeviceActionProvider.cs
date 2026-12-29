using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Nocturne.API.Hubs;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Models;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Alerts.Providers;

/// <summary>What became of an intent handed to <see cref="DeviceActionProvider"/>.</summary>
internal enum DeviceActionOutcome
{
    /// <summary>A device that alerts for it was connected to receive it.</summary>
    Sent,

    /// <summary>
    /// The kind runs its own engine, so the server pushes it nothing. A device of it is set up; whether it
    /// alerted is not known here.
    /// </summary>
    LeftToLocalEngine,

    /// <summary>
    /// No device that alerts for it was connected. One that connects takes it from its snapshot, which records
    /// it delivered.
    /// </summary>
    NotConnected,

    /// <summary>
    /// The rate limit kept the push back from a connected device, which takes it from its next snapshot. That
    /// records it delivered.
    /// </summary>
    RateLimited,

    /// <summary>The kind runs its own engine, and no device of it that alerts for this is set up.</summary>
    NotSetUp,

    /// <summary>The devices could not be read, so what became of it is not known. A push went out.</summary>
    Unconfirmed,

    UnknownKind,
}

/// <summary>
/// Delivers alert actuation intents to registered client devices. The channel's destination is the
/// target device KIND; metadata carries the requested capabilities.
/// </summary>
/// <remarks>
/// Local-engine kinds (e.g. Prelude) are suppressed here — they evaluate the rule and actuate from
/// their own synced config, so a runtime cloud push would race that offline evaluation. Push-mode
/// kinds (e.g. the Companion) receive a real-time <c>device_action</c> intent on the tenant's
/// authenticated DataHub group; devices treat the active-intents snapshot as authoritative and
/// reconcile from it on (re)connect, so this live push is a low-latency nudge rather than the source
/// of truth.
/// <para>
/// A per-(tenant, kind) rate limit caps how many live nudges are broadcast per window, as a backstop
/// against a runaway/flapping producer flooding the hub. It deliberately throttles ONLY the live
/// nudge, never the active-intents snapshot — a real (safety) alert is never hidden; a throttled
/// device simply learns it on its next periodic reconcile instead of instantly.
/// </para>
/// </remarks>
internal sealed class DeviceActionProvider(
    ISignalRBroadcastService broadcastService,
    INocturneDbContextFactory contexts,
    ClientDeviceConnections connections,
    IMemoryCache cache,
    ILogger<DeviceActionProvider> logger,
    TimeProvider timeProvider)
{
    /// <summary>Max live device_action nudges broadcast per (tenant, kind) per <see cref="RateWindow"/>.</summary>
    internal const int MaxNudgesPerWindow = 30;

    private static readonly TimeSpan RateWindow = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The reason a delivery records for <see cref="DeviceActionOutcome.NotConnected"/>. A device that then
    /// reads the alert from its active-intents snapshot turns the row to delivered
    /// (<c>ClientDeviceService.GetActiveIntentsAsync</c>).
    /// </summary>
    internal const string NotConnected = "No device that can show this alert was connected";

    /// <summary>
    /// The reason a delivery records for <see cref="DeviceActionOutcome.RateLimited"/>. It turns to delivered
    /// as <see cref="NotConnected"/> does.
    /// </summary>
    internal const string RateLimited = "Too many alerts went to this kind of device within a minute";

    /// <summary>The reason a delivery records for <see cref="DeviceActionOutcome.NotSetUp"/>.</summary>
    internal const string NotSetUp = "No device that can show this alert is set up";

    /// <summary>
    /// How long the read of the devices may take. The channels of a send go out one after another, so the
    /// next one waits for it.
    /// </summary>
    private static readonly TimeSpan DeviceReadLimit = TimeSpan.FromSeconds(3);

    /// <summary>Sends an actuation intent for a channel targeting <paramref name="targetKind"/>.</summary>
    public async Task<DeviceActionOutcome> SendAsync(
        string targetKind, AlertPayload payload, string? channelMetadata, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(targetKind) || !DeviceKinds.IsValid(targetKind))
        {
            // The only raw user string logged in this path; strip newlines to keep log records intact.
            var sanitizedKind = targetKind?.ReplaceLineEndings(" ");
            logger.LogWarning("device_action channel has unknown target kind '{Kind}'; skipping.", sanitizedKind);
            return DeviceActionOutcome.UnknownKind;
        }

        if (DeviceKinds.HasLocalEngine(targetKind))
        {
            // Suppressed by design: a local-engine device actuates from its own synced rule config.
            logger.LogDebug(
                "Suppressing device_action push to local-engine kind {Kind} for excursion {ExcursionId}.",
                targetKind, payload.ExcursionId);
            return await GrantsThatAlertAsync(targetKind, payload, channelMetadata, ct) switch
            {
                null => DeviceActionOutcome.Unconfirmed,
                [] => DeviceActionOutcome.NotSetUp,
                _ => DeviceActionOutcome.LeftToLocalEngine,
            };
        }

        // The push goes first: nothing read to record it may delay it or keep it back.
        var pushed = await TryBroadcastAsync(targetKind, payload, channelMetadata);

        return await GrantsThatAlertAsync(targetKind, payload, channelMetadata, ct) switch
        {
            null => DeviceActionOutcome.Unconfirmed,
            { } grants when grants.Exists(g => g is { } grant && connections.IsConnected(payload.TenantId, grant)) =>
                pushed ? DeviceActionOutcome.Sent : DeviceActionOutcome.RateLimited,
            _ => DeviceActionOutcome.NotConnected,
        };
    }

    /// <summary>
    /// The grant of each device of <paramref name="kind"/> that alerts for this: one with a capability the
    /// channel asks for, whose owner did not mute the alert. Null when they cannot be read, whatever the
    /// reason: the alert has gone out, so no failure here may read as one of the send.
    /// </summary>
    private async Task<List<Guid?>?> GrantsThatAlertAsync(
        string kind, AlertPayload payload, string? channelMetadata, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(DeviceReadLimit);
        try
        {
            await using var db = await contexts.CreateAsync(limit.Token);
            var devices = await db.ClientDevices
                .AsNoTracking()
                .Where(d => d.Kind == kind
                    && !db.AlertExcursionMutes.Any(m =>
                        m.AlertExcursionId == payload.ExcursionId && m.SubjectId == d.SubjectId))
                .Select(d => new { d.GrantId, d.Capabilities })
                .ToListAsync(limit.Token);
            var requested = DeviceCapabilities.ParseRequestedCapabilities(channelMetadata);
            return [.. devices.Where(d => d.Capabilities.Intersect(requested).Any()).Select(d => d.GrantId)];
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read which {Kind} devices alert for excursion {ExcursionId}", kind, payload.ExcursionId);
            return null;
        }
    }

    /// <summary>Pushes the alert to the connected devices. False when the rate limit kept it back.</summary>
    private async Task<bool> TryBroadcastAsync(string targetKind, AlertPayload payload, string? channelMetadata)
    {
        if (!WithinRateLimit(payload.TenantId, targetKind))
        {
            // Backstop only: suppress the live nudge. The active-intents snapshot is untouched, so
            // connected devices still pick this excursion up on their next reconcile — the alert is
            // throttled, not lost.
            logger.LogWarning(
                "device_action nudge rate limit hit for tenant {TenantId} kind {Kind}; suppressing the live push (snapshot still delivers on reconcile).",
                payload.TenantId, targetKind);
            return false;
        }

        var intent = new DeviceActionIntent
        {
            Intent = "opened",
            ExcursionId = payload.ExcursionId,
            RuleName = payload.RuleName,
            Severity = payload.Severity,
            TargetKind = targetKind,
            Capabilities = [.. DeviceCapabilities.ParseRequestedCapabilities(channelMetadata)],
            Acknowledged = false,
            StartedAt = payload.ReadingTimestamp,
            GlucoseValue = payload.GlucoseValue,
            OutsideSensorRange = payload.OutsideSensorRange,
            Trend = payload.Trend,
        };

        await broadcastService.BroadcastDeviceActionAsync(intent);
        return true;
    }

    /// <summary>
    /// Fixed-window per-(tenant, kind) counter. Best-effort (the increment is not strictly atomic,
    /// which is fine for an abuse backstop). Returns false once the window's nudge budget is spent.
    /// </summary>
    private bool WithinRateLimit(Guid tenantId, string kind)
    {
        var bucket = timeProvider.GetUtcNow().UtcDateTime.Ticks / RateWindow.Ticks;
        var key = $"device_action_rl:{tenantId}:{kind}:{bucket}";
        var count = cache.GetOrCreate(key, entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = RateWindow;
            return 0;
        });

        count++;
        cache.Set(key, count, RateWindow);
        return count <= MaxNudgesPerWindow;
    }
}
