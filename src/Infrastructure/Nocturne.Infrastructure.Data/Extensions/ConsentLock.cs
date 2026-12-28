using System.Runtime.CompilerServices;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The lock on the consents of one subject to one client (<see cref="AdvisoryLockExtensions"/>): what
/// <see cref="Nocturne.Core.Contracts.Auth.IOAuthGrantRepository.LockConsentAsync"/> takes first.
/// </summary>
internal static class ConsentLock
{
    internal const int Class = 0x4E47_434E;

    /// <exception cref="InvalidOperationException">No transaction is open on the context.</exception>
    internal static Task LockConsentKeyAsync(
        this NocturneDbContext db, string key, CancellationToken ct,
        [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        db.TakeInOrderAsync(
            new RankedLock(LockRank.Consent, key), () => db.LockForTransactionAsync(Class, key, ct), file, line);
}
