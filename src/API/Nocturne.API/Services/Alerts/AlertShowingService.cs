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
public sealed class AlertShowingService(
    INocturneDbContextFactory contexts, AlertReceiptService receipts, TimeProvider timeProvider)
{
    /// <summary>
    /// Records that the screen <paramref name="deviceId"/> drew the excursion. Reported again, it keeps the
    /// first time and adds the sound: a screen that showed a warning without one plays it when the alert gets
    /// more serious. False when <paramref name="subjectId"/> owns no such screen or no open excursion has
    /// that id.
    /// </summary>
    public async Task<bool> RecordShownAsync(
        Guid deviceId, Guid subjectId, Guid excursionId, bool soundPlayed, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        if (await ScreenAsync(db, deviceId, subjectId, ct) is not { } screen)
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

        if (await AddSoundAsync())
            return true;

        db.AlertShowings.Add(new AlertShowingEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = excursion.TenantId,
            AlertExcursionId = excursionId,
            ClientDeviceId = deviceId,
            DeviceLabel = screen.Label,
            ShownAt = now,
            SoundPlayed = soundPlayed,
        });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // The same screen's other report won the insert.
            db.ChangeTracker.Clear();
            await AddSoundAsync();
        }

        return true;

        async Task<bool> AddSoundAsync()
        {
            var shown = await db.AlertShowings
                .FirstOrDefaultAsync(s => s.AlertExcursionId == excursionId && s.ClientDeviceId == deviceId, ct);
            if (shown is null)
                return false;
            if (soundPlayed && !shown.SoundPlayed)
            {
                shown.SoundPlayed = true;
                await db.SaveChangesAsync(ct);
            }

            return true;
        }
    }

    /// <summary>
    /// Records that someone at the screen saw the excursion, as a receipt that names the screen and not its
    /// owner: whoever holds the remote is not known. False as for <see cref="RecordShownAsync"/>.
    /// </summary>
    public async Task<bool> RecordSeenAsync(Guid deviceId, Guid subjectId, Guid excursionId, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await ScreenAsync(db, deviceId, subjectId, ct) is { } screen
            && await receipts.RecordAsync(
                excursionId, new AlertActor(AlertActorKind.Screen, screen.Id, screen.Label), ct);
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

    private static async Task<ClientDeviceEntity?> ScreenAsync(
        NocturneDbContext db, Guid deviceId, Guid subjectId, CancellationToken ct)
    {
        var device = await db.ClientDevices.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == deviceId && d.SubjectId == subjectId, ct);
        return device is not null && DeviceKinds.IsAlertScreen(device.Kind) ? device : null;
    }
}
