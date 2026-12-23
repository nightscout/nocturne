using Microsoft.EntityFrameworkCore;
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
}
