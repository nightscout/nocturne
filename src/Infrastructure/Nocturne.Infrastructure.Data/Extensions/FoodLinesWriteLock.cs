namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// A tenant's food line lock (<see cref="AdvisoryLockExtensions"/>): what replaces the food lines of a meal holds it from
/// its delete to its commit, since a delete does not see the lines that another replace has not committed.
/// </summary>
/// <remarks>
/// It is not on the row of the meal, which the history clamp of the writer can hide. It is taken before any row is written,
/// and the transaction takes no other advisory lock.
/// </remarks>
public static class FoodLinesWriteLock
{
    private const int Class = 0x4E43_464C;

    /// <exception cref="InvalidOperationException">No transaction is open on the context.</exception>
    public static Task LockFoodLinesAsync(this NocturneDbContext db, CancellationToken ct) =>
        db.LockForTransactionAsync(Class, db.TenantId, ct);
}
