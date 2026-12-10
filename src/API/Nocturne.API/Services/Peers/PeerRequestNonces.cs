using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Peers;

/// <summary>
/// The signed requests peers have already used (<c>peer_request_nonces</c>), which is what makes
/// one single use. In the database because the API runs as several processes and a memory of used
/// requests in one would not stop a replay through another.
/// </summary>
public class PeerRequestNonces(INocturneDbContextFactory contexts, TimeProvider time)
{
    /// <summary>
    /// How long a row is kept past the request's expiry. Processes judge expiry on their own
    /// clocks, so a row pruned on the dot could still be within another process's window.
    /// </summary>
    internal static readonly TimeSpan PruneMargin = TimeSpan.FromMinutes(5);

    internal static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(1);

    private long _nextPruneTicks;

    /// <summary>
    /// Records the request and returns true, or returns false when the peer already used that id.
    /// Call it last, for a request whose signature has passed: an unverified id would let anyone
    /// fill the table or burn a peer's ids.
    /// </summary>
    /// <param name="expiresAt">When the request stops being accepted.</param>
    public async Task<bool> TryConsumeAsync(Guid peerId, string requestId, DateTime expiresAt, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;

        var due = Interlocked.Read(ref _nextPruneTicks);
        if (now.Ticks >= due
            && Interlocked.CompareExchange(ref _nextPruneTicks, (now + PruneInterval).Ticks, due) == due)
        {
            var cutoff = now - PruneMargin;
            await db.PeerRequestNonces.Where(n => n.ExpiresAt < cutoff).ExecuteDeleteAsync(ct);
        }

        var inserted = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO peer_request_nonces (peer_id, request_id, expires_at)
            VALUES ({peerId}, {requestId}, {expiresAt})
            ON CONFLICT (peer_id, request_id) DO NOTHING
            """,
            ct);
        return inserted == 1;
    }
}
