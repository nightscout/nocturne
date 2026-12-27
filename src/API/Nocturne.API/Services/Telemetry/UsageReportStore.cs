using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Telemetry;

/// <summary>
/// The switch "Opt out of usage tracking" and what the server remembers of its usage reports
/// (<see cref="UsageReportStateEntity"/>).
/// </summary>
/// <remarks>
/// The switch is a <c>platform_settings</c> row of its own category, on until an administrator opts
/// out. It holds no secret and is not one of <see cref="PlatformSettingsService"/>'s categories.
/// </remarks>
public sealed class UsageReportStore(INocturneDbContextFactory contexts, TimeProvider time)
{
    /// <summary>
    /// The settled day while this server sends no report, so that nothing counted then is ever sent. Not
    /// <see cref="DateOnly.MaxValue"/>, which has no day after it.
    /// </summary>
    internal static readonly DateOnly NotSending = new(9999, 1, 1);

    /// <summary>The switch's <c>category</c>.</summary>
    public const string Category = "usage-tracking";

    public async Task<bool> IsTrackingOnAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.PlatformSettings.AsNoTracking()
            .Where(s => s.Category == Category)
            .Select(s => (bool?)s.Enabled)
            .SingleOrDefaultAsync(ct) ?? true;
    }

    /// <summary>
    /// Opts out of usage tracking or back in. Opting back in settles every day up to today, so page
    /// views of the time before it are never sent.
    /// </summary>
    public async Task SetTrackingAsync(bool on, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var row = await db.PlatformSettings.SingleOrDefaultAsync(s => s.Category == Category, ct);
        if (on && row is { Enabled: false }
            && await db.UsageReportStates.SingleOrDefaultAsync(s => s.Id == UsageReportStateEntity.SingletonId, ct) is { } state
            && state.PageViewsSettledThrough != NotSending)
            state.PageViewsSettledThrough = Today();

        if (row is null)
            db.PlatformSettings.Add(new PlatformSettingsEntity { Id = Guid.CreateVersion7(), Category = Category, Enabled = on });
        else
            row.Enabled = on;

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The state, made on the first call with a random id and time of day. Page views up to and
    /// including that day are settled: they were counted before the server said that it sends them.
    /// </summary>
    /// <remarks>
    /// The last minute of the day is never drawn: a run that comes some seconds late would count for the
    /// next day.
    /// </remarks>
    /// <returns>The state, and whether this call made it.</returns>
    public async Task<(UsageReportStateEntity State, bool Created)> GetOrCreateAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var created = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO usage_report_state (id, server_id, send_second, page_views_settled_through)
            VALUES ({UsageReportStateEntity.SingletonId}, {Guid.NewGuid()}, {Random.Shared.Next(24 * 60 * 60 - 60)}, {Today()})
            ON CONFLICT (id) DO NOTHING
            """,
            ct);
        var state = await db.UsageReportStates.AsNoTracking().SingleAsync(s => s.Id == UsageReportStateEntity.SingletonId, ct);
        return (state, created == 1);
    }

    /// <summary>
    /// Settles page views for good while this server sends no report (<see cref="UsageReportReceiver"/>),
    /// and through today once it sends again: only whole days after that are sent.
    /// </summary>
    /// <remarks>
    /// One date cannot leave a gap, so days that still waited for a report when the server stopped
    /// sending are not sent either. A server with no state yet has nothing to settle.
    /// </remarks>
    public async Task FollowSendingAsync(bool sends, CancellationToken ct)
    {
        var through = sends ? Today() : NotSending;
        await using var db = await contexts.CreatePlatformAsync(ct);
        await db.UsageReportStates
            .Where(s => s.Id == UsageReportStateEntity.SingletonId && (s.PageViewsSettledThrough == NotSending) == sends)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.PageViewsSettledThrough, through), ct);
    }

    /// <summary>The state, or null before the first run of <see cref="UsageReportJob"/>.</summary>
    public async Task<UsageReportStateEntity?> FindAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.UsageReportStates.AsNoTracking().SingleOrDefaultAsync(s => s.Id == UsageReportStateEntity.SingletonId, ct);
    }

    /// <summary>Claims <paramref name="day"/> for its one report. False when it was claimed before.</summary>
    public async Task<bool> TryClaimAsync(DateOnly day, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.UsageReportStates
            .Where(s => s.Id == UsageReportStateEntity.SingletonId && (s.AttemptedOn == null || s.AttemptedOn != day))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.AttemptedOn, day), ct) == 1;
    }

    /// <summary>
    /// Records a delivered report. <paramref name="settledThrough"/> never moves the settled day back:
    /// an administrator can opt back in while a report is under way.
    /// </summary>
    public async Task RecordSentAsync(string body, DateOnly? settledThrough, CancellationToken ct)
    {
        var sentAt = time.GetUtcNow().UtcDateTime;
        var through = settledThrough ?? DateOnly.MinValue;
        await using var db = await contexts.CreatePlatformAsync(ct);
        await db.UsageReportStates
            .Where(s => s.Id == UsageReportStateEntity.SingletonId)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(r => r.LastSentAt, sentAt)
                    .SetProperty(r => r.LastReport, body)
                    .SetProperty(
                        r => r.PageViewsSettledThrough,
                        r => through > r.PageViewsSettledThrough ? through : r.PageViewsSettledThrough),
                ct);
    }

    private DateOnly Today() => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
}
