namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The lock on the configured-provider sync (<see cref="AdvisoryLockExtensions"/>): what the sync
/// holds from its read of <c>oidc_providers</c> to its save, so a second API process starting at the
/// same time reads the rows the first one wrote instead of inserting them again.
/// </summary>
internal static class OidcConfigSyncLock
{
    internal const int Class = 0x4E4F_4350;

    /// <exception cref="InvalidOperationException">No transaction is open on the context.</exception>
    internal static Task LockOidcConfigSyncAsync(this NocturneDbContext db, CancellationToken ct) =>
        db.LockForTransactionAsync(Class, "config-sync", ct);
}
