using Microsoft.EntityFrameworkCore;
using Nocturne.API.Models.Peers;
using Nocturne.Core.Models.Peers;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Peers;

/// <summary>The operator's listed and blocked server addresses (<c>peer_address_rules</c>).</summary>
public class PeerAddressRules(INocturneDbContextFactory contexts, TimeProvider time)
{
    public async Task<IReadOnlyList<PeerAddressRule>> ListAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.PeerAddressRules.AsNoTracking()
            .OrderBy(r => r.Address)
            .Select(r => new PeerAddressRule(r.Id, r.Address, r.Disposition, r.SysCreatedAt))
            .ToListAsync(ct);
    }

    /// <param name="address">An address as <see cref="PeerAddress"/> normalizes it.</param>
    public async Task<PeerAddressDisposition?> FindAsync(string address, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.PeerAddressRules.AsNoTracking()
            .Where(r => r.Address == address)
            .Select(r => (PeerAddressDisposition?)r.Disposition)
            .SingleOrDefaultAsync(ct);
    }

    /// <summary>
    /// Lists or blocks <paramref name="address"/>, replacing what was said about it before, or
    /// returns null when it is not a server address.
    /// </summary>
    public async Task<PeerAddressRule?> SetAsync(string address, PeerAddressDisposition disposition, CancellationToken ct)
    {
        if (!PeerAddress.TryNormalize(address, out var normalized))
            return null;

        var now = time.GetUtcNow().UtcDateTime;
        await using var db = await contexts.CreatePlatformAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO peer_address_rules (id, address, disposition, sys_created_at, sys_updated_at)
            VALUES ({Guid.CreateVersion7()}, {normalized}, {disposition.ToString()}, {now}, {now})
            ON CONFLICT (address) DO UPDATE SET disposition = EXCLUDED.disposition, sys_updated_at = EXCLUDED.sys_updated_at
            """,
            ct);

        return await db.PeerAddressRules.AsNoTracking()
            .Where(r => r.Address == normalized)
            .Select(r => new PeerAddressRule(r.Id, r.Address, r.Disposition, r.SysCreatedAt))
            .SingleAsync(ct);
    }

    public async Task<bool> RemoveAsync(Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.PeerAddressRules.Where(r => r.Id == id).ExecuteDeleteAsync(ct) > 0;
    }
}
