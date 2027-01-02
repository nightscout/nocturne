namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// A tenant's lock on what a device status holds beside its snapshots, its extras and its sensor state report
/// (<see cref="AdvisoryLockExtensions"/>): a write holds it from the read for a stored row to its commit, so that the
/// second of two uploads of one status that overlap finds the rows of the first.
/// </summary>
/// <remarks>
/// A unique index on the correlation id would not do: each of two uploads of a status sent without an id makes its own.
/// The transaction asks for it before it writes, and takes any other advisory lock after it.
/// </remarks>
public static class StatusExtrasWriteLock
{
    private const int Class = 0x4E53_4558;

    /// <exception cref="InvalidOperationException">No transaction is open on the context.</exception>
    public static Task LockStatusExtrasAsync(this NocturneDbContext db, CancellationToken ct) =>
        db.LockForTransactionAsync(Class, db.TenantId, ct);
}
