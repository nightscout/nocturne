using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.ClientDevices;

/// <summary>
/// Stages the removal of a grant's registered devices.
/// </summary>
internal static class ClientDeviceGrantCascade
{
    /// <summary>
    /// Stages removal of every device registered under <paramref name="grantId"/> and returns how
    /// many were staged. The removals commit with the caller's next save.
    /// </summary>
    /// <remarks>
    /// A revoke only stamps the grant's <c>RevokedAt</c>, so the FK cascade that fires on a hard
    /// grant delete never runs and the devices would otherwise keep receiving actuation fan-out. On
    /// PostgreSQL the rows are locked to the commit, so a device that its app removes at the same time is
    /// either gone before the read or still there at the save: called inside the caller's transaction.
    /// </remarks>
    internal static async Task<int> RemoveGrantDevicesAsync(
        this NocturneDbContext db, Guid grantId, CancellationToken ct = default)
    {
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM client_devices WHERE grant_id = {grantId} ORDER BY id FOR UPDATE", ct);

        var devices = await db.ClientDevices
            .Where(d => d.GrantId == grantId)
            .ToListAsync(ct);

        db.ClientDevices.RemoveRange(devices);
        return devices.Count;
    }
}
