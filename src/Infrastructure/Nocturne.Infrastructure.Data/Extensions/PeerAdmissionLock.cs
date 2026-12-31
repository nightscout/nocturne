namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The one lock (<see cref="AdvisoryLockExtensions"/>) that orders every change to what the operator
/// says of other servers, the peer policy, the address rules and the key blocks, against every pin,
/// refresh and reinstatement of a peer.
/// </summary>
/// <remarks>
/// Each of those takes it first in its transaction, before any row lock. A pin, refresh or
/// reinstatement that leaves the peer in good standing judges it, writes, and judges it again for
/// its answer, so a change lands either before the first judgment or after the commit, and the
/// answer is what was stored. Every one of them waits for the holder, which therefore reads and
/// writes the database and does nothing else.
/// </remarks>
public static class PeerAdmissionLock
{
    private const int Class = 0x4E50_4144;

    /// <exception cref="InvalidOperationException">No transaction is open on the context.</exception>
    public static Task LockPeerAdmissionAsync(this NocturneDbContext db, CancellationToken ct) =>
        db.LockForTransactionAsync(Class, "peer-admission", ct);
}
