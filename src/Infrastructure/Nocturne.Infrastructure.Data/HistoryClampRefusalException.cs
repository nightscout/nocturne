using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.Infrastructure.Data;

/// <summary>
/// Refuses a history-clamped write that would move a row the clamp hides into the window
/// (<see cref="HistoryClamp"/>), where the writer would read the key it is stored under. It is refused as a
/// value the store cannot hold is (<see cref="StoreRefusal"/>), so the rest of its batch is written.
/// </summary>
public sealed class HistoryClampRefusalException() : DbUpdateException(Reason)
{
    private const string Reason =
        "This credential is limited to the last 24 hours, and a record stored before them cannot be moved into them";

    /// <summary>
    /// Whether a write that gives a row the clamp hides from the writer of <paramref name="db"/> the time
    /// <paramref name="recency"/>, in the column the clamp reads, is refused: the row keeps stored values the writer did
    /// not send, such as its source, its legacy id or its sync key, and the writer would then read them.
    /// </summary>
    internal static bool Refuses(NocturneDbContext db, DateTime? recency) =>
        HistoryClamp.Shows(recency, db.Clock.GetUtcNow().UtcDateTime);

    /// <summary><see cref="Refuses(NocturneDbContext, DateTime?)"/> for a column of Unix milliseconds, which can be of no date.</summary>
    internal static bool Refuses(NocturneDbContext db, long recencyMills) =>
        recencyMills >= (db.Clock.GetUtcNow().UtcDateTime - HistoryClamp.Window).ToMills();

    internal static void ThrowIfRefused(NocturneDbContext db, DateTime? recency)
    {
        if (Refuses(db, recency))
            throw new HistoryClampRefusalException();
    }

    internal static void ThrowIfRefused(NocturneDbContext db, long recencyMills)
    {
        if (Refuses(db, recencyMills))
            throw new HistoryClampRefusalException();
    }
}
