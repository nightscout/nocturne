using Microsoft.EntityFrameworkCore;
using Nocturne.API.Models.Peers;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Peers;

/// <summary>
/// The signing keys the operator blocked (<c>peer_key_blocks</c>). A server that shows or is pinned
/// to a blocked key is refused wherever it is: <see cref="PeerDirectory"/> asks
/// <see cref="AnyAsync"/> of every peer it reads and every document it would pin.
/// </summary>
public class PeerKeyBlocks(INocturneDbContextFactory contexts)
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
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO peer_key_blocks (id, key_id) VALUES ({Guid.CreateVersion7()}, {keyId})
            ON CONFLICT (key_id) DO NOTHING
            """,
            ct);

        return await db.PeerKeyBlocks.AsNoTracking()
            .Where(b => b.KeyId == keyId)
            .Select(b => new PeerKeyBlock(b.Id, b.KeyId, b.SysCreatedAt))
            .SingleAsync(ct);
    }

    public async Task<bool> RemoveAsync(Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.PeerKeyBlocks.Where(b => b.Id == id).ExecuteDeleteAsync(ct) > 0;
    }

    /// <summary>Whether any of <paramref name="keyIds"/> is blocked.</summary>
    internal static Task<bool> AnyAsync(NocturneDbContext db, IReadOnlyCollection<string> keyIds, CancellationToken ct) =>
        db.PeerKeyBlocks.AnyAsync(b => keyIds.Contains(b.KeyId), ct);
}
