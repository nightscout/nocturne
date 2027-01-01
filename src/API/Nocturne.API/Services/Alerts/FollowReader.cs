using System.Security.Cryptography;
using System.Text.Json;
using Nocturne.API.Models.Responses;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Answers a phone that sounds for someone else: every part it needs in one read, each with whether it could
/// be read.
/// </summary>
/// <remarks>
/// A part that throws is logged and named as failed, so that one broken part does not take the readings from a
/// phone that needs them. Each part reads through the same reader as the endpoint of its own, so the two agree.
/// Callers must refuse a viewer without an account first, as for <see cref="IAlertRepository.GetRulesAsync"/>.
/// </remarks>
public class FollowReader(
    ISensorGlucoseRepository glucose,
    OpenAlertReader openAlerts,
    IAlertRepository rules,
    IDndWindowRepository windows,
    IUploaderSnapshotRepository uploaders,
    TimeProvider time,
    ILogger<FollowReader> logger)
{
    /// <summary>
    /// How far back the readings go at most. A caller limited to the last 24 hours reads no further back
    /// either, so <see cref="FollowReadings.From"/> is true for them as well.
    /// </summary>
    public static readonly TimeSpan MaxReach = TimeSpan.FromHours(24);

    /// <summary>How far back they go when the phone names no time, or one that is still to come.</summary>
    public static readonly TimeSpan DefaultReach = TimeSpan.FromHours(3);

    public const int MaxReadings = 1000;

    public async Task<FollowResponse> ReadAsync(
        DateTime? since, OpenAlertViewer viewer, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var scopes = viewer.Authority.GrantedScopes;
        return new FollowResponse
        {
            ServerTime = now,
            Readings = await PartAsync(
                "readings", scopes, Scope.GlucoseRead, () => ReadReadingsAsync(since, now, ct),
                status => new FollowReadings { Status = status }, ct),
            OpenAlerts = await PartAsync(
                "open alerts", scopes, Scope.AlertsRead,
                async () => new FollowOpenAlerts { Status = FollowPartStatus.Read, Items = await openAlerts.ReadAsync(viewer, ct) },
                status => new FollowOpenAlerts { Status = status }, ct),
            AlertRules = await PartAsync(
                "alert rules", scopes, Scope.AlertsRead,
                async () => new FollowVersion { Status = FollowPartStatus.Read, Version = VersionOf(await rules.GetRulesAsync(ct)) },
                status => new FollowVersion { Status = status }, ct),
            DndWindows = await PartAsync(
                "Do Not Disturb windows", scopes, Scope.AlertsRead,
                async () => new FollowVersion { Status = FollowPartStatus.Read, Version = VersionOf(await windows.GetActiveAsync(scope: null, ct)) },
                status => new FollowVersion { Status = status }, ct),
            CheckIn = await PartAsync(
                "last check-in", scopes, Scope.DevicesRead,
                async () => new FollowCheckInPart
                {
                    Status = FollowPartStatus.Read,
                    Latest = CheckInOf(await uploaders.GetNewestOfDeviceAsync(DeviceClockSkew.LatestCredible(now), ct)),
                },
                status => new FollowCheckInPart { Status = status }, ct),
        };
    }

    private async Task<TPart> PartAsync<TPart>(
        string part, IReadOnlySet<string> scopes, string needed, Func<Task<TPart>> read, Func<FollowPartStatus, TPart> without,
        CancellationToken ct)
    {
        if (!Scope.Satisfies(scopes, needed))
            return without(FollowPartStatus.NotPermitted);

        try
        {
            return await read();
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogError(ex, "The {Part} could not be read for a phone that follows", part);
            return without(FollowPartStatus.Failed);
        }
    }

    private async Task<FollowReadings> ReadReadingsAsync(DateTime? since, DateTime now, CancellationToken ct)
    {
        // A phone whose clock runs ahead names a time still to come, and an empty answer to it would read as
        // a sensor that went quiet.
        var asked = since is { } named && named <= now ? named : now - DefaultReach;
        var earliest = now - MaxReach;
        var from = asked < earliest ? earliest : asked;
        var latest = DeviceClockSkew.LatestCredible(now);

        var newest = (await glucose.GetTrustedAsync(from, latest, MaxReadings + 1, 0, descending: true, ct)).ToList();
        var ahead = await glucose.GetTrustedAsync(latest.AddMicroseconds(1), to: null, limit: 1, offset: 0, descending: true, ct);

        if (newest.Count > MaxReadings)
        {
            // Every reading of the first moment that did not fit goes, so that From stays true.
            var leftOut = newest[MaxReadings].Timestamp;
            newest.RemoveAll(r => r.Timestamp <= leftOut);
            from = leftOut.AddMicroseconds(1);
        }

        return new FollowReadings
        {
            Status = FollowPartStatus.Read,
            Items = newest,
            From = from,
            Truncated = from > asked,
            DatedAhead = ahead.FirstOrDefault()?.Timestamp,
        };
    }

    /// <summary>
    /// A version of the rules as they are set. What the server's own engine or a channel's state adds to them
    /// when they are served is left out, because it changes while nobody changes a rule. A signing secret
    /// counts only as there or not: it is never served, and its ciphertext changes when the server's key does.
    /// </summary>
    internal static string VersionOf(IEnumerable<AlertRuleRecord> rules) => Hash(rules
        .OrderBy(r => r.Rule.Id)
        .Select(r => r with
        {
            Channels = [.. r.Channels.OrderBy(c => c.Id).Select(c => c with { Secret = c.Secret is null ? null : "set" })],
        })
        .ToList());

    internal static string VersionOf(IEnumerable<DndWindowRecord> windows) => Hash(windows.OrderBy(w => w.Id).ToList());

    private static string Hash<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static FollowCheckIn? CheckInOf(UploaderSnapshot? snapshot) => snapshot is null
        ? null
        : new FollowCheckIn
        {
            Time = snapshot.Timestamp,
            ReceivedAt = snapshot.CreatedAt,
            BatteryPercent = snapshot.Battery,
            App = snapshot.App,
            Device = snapshot.Device,
            DataSource = snapshot.DataSource,
        };
}
