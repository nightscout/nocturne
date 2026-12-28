using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Alerts;

/// <summary>A showing as an alert read returns it.</summary>
public sealed record AlertShowing(Guid ClientDeviceId, string? DeviceLabel, DateTime ShownAt, bool SoundPlayed);

/// <summary>
/// Records what an alert screen (<see cref="DeviceKinds.IsAlertScreen"/>) reports about an alarm: that it
/// drew it, and that someone hid it there. Neither changes anything about the alert.
/// </summary>
public sealed class AlertShowingService(INocturneDbContextFactory contexts, TimeProvider timeProvider)
{
    /// <summary>
    /// Records that the screen <paramref name="deviceId"/> drew the excursion. Reported again, it keeps the
    /// first time and adds the sound: a screen that showed a warning without one plays it when the alert gets
    /// more serious. False when <paramref name="subjectId"/> owns no such screen or no open excursion has
    /// that id.
    /// </summary>
    public Task<bool> RecordShownAsync(
        Guid deviceId, Guid subjectId, Guid excursionId, bool soundPlayed, CancellationToken ct) =>
        RecordAsync(deviceId, subjectId, excursionId, (shown, _) => shown.SoundPlayed |= soundPlayed, ct);

    /// <summary>
    /// Records that someone at the screen saw the excursion, whoever that was: the holder of the remote is not
    /// known, so it names the screen and not its owner. False as for <see cref="RecordShownAsync"/>.
    /// </summary>
    public Task<bool> RecordSeenAsync(Guid deviceId, Guid subjectId, Guid excursionId, CancellationToken ct) =>
        RecordAsync(deviceId, subjectId, excursionId, (shown, now) => shown.SeenAt ??= now, ct);

    private async Task<bool> RecordAsync(
        Guid deviceId, Guid subjectId, Guid excursionId, Action<AlertShowingEntity, DateTime> report, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        var screen = await db.ClientDevices.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == deviceId && d.SubjectId == subjectId, ct);
        if (screen is null || !DeviceKinds.IsAlertScreen(screen.Kind))
            return false;

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var excursion = await db.AlertExcursions
            .AsNoTracking()
            .OfCondition(includeTest: true)
            .NotEndedBy(e => e.EndedAt, now)
            .Where(e => e.Id == excursionId)
            .Select(e => new { e.Id, e.TenantId })
            .FirstOrDefaultAsync(ct);
        if (excursion is null)
            return false;

        if (await ReportOnStoredAsync())
            return true;

        // A screen that reports the hiding first has shown the alert too.
        var showing = new AlertShowingEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = excursion.TenantId,
            AlertExcursionId = excursionId,
            ClientDeviceId = deviceId,
            DeviceLabel = screen.Label,
            ShownAt = now,
        };
        report(showing, now);
        db.AlertShowings.Add(showing);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // The same screen's other report won the insert.
            db.ChangeTracker.Clear();
            await ReportOnStoredAsync();
        }

        return true;

        async Task<bool> ReportOnStoredAsync()
        {
            var stored = await db.AlertShowings
                .FirstOrDefaultAsync(s => s.AlertExcursionId == excursionId && s.ClientDeviceId == deviceId, ct);
            if (stored is null)
                return false;
            report(stored, now);
            await db.SaveChangesAsync(ct);
            return true;
        }
    }

    /// <summary>The showings of <paramref name="excursionIds"/>, by excursion.</summary>
    public static async Task<ILookup<Guid, AlertShowing>> ReadAsync(
        NocturneDbContext db, IReadOnlyCollection<Guid> excursionIds, CancellationToken ct) =>
        (await db.AlertShowings.AsNoTracking()
            .Where(s => excursionIds.Contains(s.AlertExcursionId))
            .OrderBy(s => s.ShownAt)
            .ToListAsync(ct))
        .ToLookup(
            s => s.AlertExcursionId,
            s => new AlertShowing(s.ClientDeviceId, s.DeviceLabel, s.ShownAt, s.SoundPlayed));
}
