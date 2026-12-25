using System.Runtime.CompilerServices;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// A site's team access lock (<see cref="AdvisoryLockExtensions"/>): what giving a team access,
/// stopping it, editing or deleting a role, and deleting the site hold from their check to their commit.
/// </summary>
/// <remarks>
/// An approval reads the chosen roles' permissions and a role edit reads whether a team's access gives
/// the role. Without the lock each could read before the other commits, and a team would hold a role
/// that runs the site.
/// <para>
/// It is taken in the order <see cref="LockRank"/> gives.
/// </para>
/// </remarks>
internal static class TeamAccessLock
{
    internal const int Class = 0x4E54_5441;

    internal static Task LockTeamAccessAsync(
        this NocturneDbContext db, Guid tenantId, CancellationToken ct,
        [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        db.TakeInOrderAsync(
            RankedLock.On(LockRank.TeamAccess, tenantId), () => db.LockForTransactionAsync(Class, tenantId, ct), file, line);
}
