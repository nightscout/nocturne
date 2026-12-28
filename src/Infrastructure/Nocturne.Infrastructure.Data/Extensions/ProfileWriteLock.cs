namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// A tenant's profile write lock (<see cref="AdvisoryLockExtensions"/>): what entering a profile by hand and choosing
/// the default profile hold from their read to their commit, so that two at once cannot leave two defaults.
/// </summary>
/// <remarks>
/// The delete of a profile does not take it. It checks on a snapshot, which its transaction would take as it asks for
/// the lock, so before the last holder's commit; it meets a new default on the rows both write.
/// </remarks>
public static class ProfileWriteLock
{
    private const int Class = 0x4E48_5052;

    /// <exception cref="InvalidOperationException">No transaction is open on the context.</exception>
    public static Task LockProfileWritesAsync(this NocturneDbContext db, CancellationToken ct) =>
        db.LockForTransactionAsync(Class, db.TenantId, ct);
}
