using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// The subject rows a write locks before the locks that hold its staff still. Those rows come first in the
/// order (<see cref="LockRank"/>), so the staff are read before anything stops one more from joining, and read
/// again once the later locks are held.
/// </summary>
internal sealed class StaffRows
{
    private readonly Func<Task<List<Guid>>> _read;
    private readonly HashSet<Guid> _locked;

    private StaffRows(Func<Task<List<Guid>>> read, HashSet<Guid> locked)
    {
        _read = read;
        _locked = locked;
    }

    /// <summary>Reads the staff through <paramref name="read"/> and locks their rows with those of <paramref name="alsoLock"/>.</summary>
    public static async Task<StaffRows> LockAsync(
        NocturneDbContext db, Func<Task<List<Guid>>> read, IEnumerable<Guid> alsoLock, CancellationToken ct)
    {
        var locked = (await read()).Concat(alsoLock).ToHashSet();
        await db.LockSubjectRowsSharedAsync(locked, ct);
        return new StaffRows(read, locked);
    }

    /// <summary>
    /// The staff now, called under the locks that hold them still. Null when one of them has no locked row: it is
    /// too late to lock it, so the write gives up before writing and its caller runs it again.
    /// </summary>
    public async Task<List<Guid>?> ReadAgainAsync()
    {
        var staff = await _read();
        return _locked.IsSupersetOf(staff) ? staff : null;
    }
}
