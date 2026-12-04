using Microsoft.EntityFrameworkCore;
using Nocturne.API.Models.Peers;
using Nocturne.Core.Models.Peers;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Peers;

/// <summary>The operator's listed and blocked server addresses (<c>peer_address_rules</c>).</summary>
public class PeerAddressRules(INocturneDbContextFactory contexts, PeerAdmission admission, TimeProvider time)
{
    public async Task<IReadOnlyList<PeerAddressRule>> ListAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.PeerAddressRules.AsNoTracking()
            .OrderBy(r => r.Address)
            .Select(r => new PeerAddressRule(r.Id, r.Address, r.Disposition, r.SysCreatedAt))
            .ToListAsync(ct);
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
        return await db.ExecuteInTransactionAsync(async token =>
        {
            await admission.HoldAsync(db, token);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO peer_address_rules (id, address, disposition, sys_created_at, sys_updated_at)
                VALUES ({Guid.CreateVersion7()}, {normalized}, {disposition.ToString()}, {now}, {now})
                ON CONFLICT (address) DO UPDATE SET disposition = EXCLUDED.disposition, sys_updated_at = EXCLUDED.sys_updated_at
                """,
                token);

            return await db.PeerAddressRules.AsNoTracking()
                .Where(r => r.Address == normalized)
                .Select(r => new PeerAddressRule(r.Id, r.Address, r.Disposition, r.SysCreatedAt))
                .SingleAsync(token);
        }, ct: ct);
    }

    /// <summary>The rule removed, or null when there was none with that id.</summary>
    public async Task<PeerAddressRule?> RemoveAsync(Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.ExecuteInTransactionAsync(async token =>
        {
            await admission.HoldAsync(db, token);
            var rule = await db.PeerAddressRules.AsNoTracking()
                .Where(r => r.Id == id)
                .Select(r => new PeerAddressRule(r.Id, r.Address, r.Disposition, r.SysCreatedAt))
                .SingleOrDefaultAsync(token);
            return rule is not null && await db.PeerAddressRules.Where(r => r.Id == id).ExecuteDeleteAsync(token) > 0
                ? rule
                : null;
        }, ct: ct);
    }
}
