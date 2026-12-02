using Microsoft.EntityFrameworkCore;
using Nocturne.API.Models.Peers;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Peers;

/// <summary>
/// The signing keys the operator blocked (<c>peer_key_blocks</c>). What a block does is for
/// <see cref="PeerAdmission"/> to say.
/// </summary>
public class PeerKeyBlocks(INocturneDbContextFactory contexts, PeerAdmission admission)
{
    public async Task<IReadOnlyList<PeerKeyBlock>> ListAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.PeerKeyBlocks.AsNoTracking()
            .OrderBy(b => b.SysCreatedAt)
            .Select(b => new PeerKeyBlock(b.Id, b.KeyId, b.SysCreatedAt))
            .ToListAsync(ct);
    }

    /// <summary>Blocks the key with id <paramref name="keyId"/>. Blocking it again changes nothing.</summary>
    public async Task<PeerKeyBlock> BlockAsync(string keyId, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.ExecuteInTransactionAsync(async token =>
        {
            await admission.HoldAsync(db, token);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO peer_key_blocks (id, key_id) VALUES ({Guid.CreateVersion7()}, {keyId})
                ON CONFLICT (key_id) DO NOTHING
                """,
                token);

            return await db.PeerKeyBlocks.AsNoTracking()
                .Where(b => b.KeyId == keyId)
                .Select(b => new PeerKeyBlock(b.Id, b.KeyId, b.SysCreatedAt))
                .SingleAsync(token);
        }, ct: ct);
    }

    /// <summary>The block removed, or null when there was none with that id.</summary>
    public async Task<PeerKeyBlock?> RemoveAsync(Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.ExecuteInTransactionAsync(async token =>
        {
            await admission.HoldAsync(db, token);
            var block = await db.PeerKeyBlocks.AsNoTracking()
                .Where(b => b.Id == id)
                .Select(b => new PeerKeyBlock(b.Id, b.KeyId, b.SysCreatedAt))
                .SingleOrDefaultAsync(token);
            return block is not null && await db.PeerKeyBlocks.Where(b => b.Id == id).ExecuteDeleteAsync(token) > 0
                ? block
                : null;
        }, ct: ct);
    }
}
