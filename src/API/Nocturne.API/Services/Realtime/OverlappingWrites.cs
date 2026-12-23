using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Realtime;

/// <summary>
/// One scope's live writes, as seen by the writes that overlap them. Every writer notes the rows it changed
/// before it sends their events (<see cref="Note"/>), and looks for the notes of others after it has sent them
/// (<see cref="CorrectAsync"/>).
/// </summary>
/// <remarks>
/// Each writer reads what it sends after its own commit, or holds what it committed. So when two writes change one
/// record, the event of the later commit is right, and the other write either sent its event first or finds the note
/// and sends the record again. The event a client receives last is then what reads serve.
/// </remarks>
internal sealed class OverlappingWrites(
    RecentWrites recent, ITenantAccessor tenant, ILogger<OverlappingWrites> logger)
{
    // A repository or service holds this object before it loads a row, so no change to one it loads is older.
    private readonly long _start = recent.Next();

    /// <summary>Tells overlapping writes that this one changed <paramref name="rows"/>.</summary>
    public void Note(IReadOnlyCollection<Guid> rows) => recent.Note(tenant.TenantId, _start, rows);

    /// <summary><see cref="RecentWrites.Tell"/> for this scope's writes.</summary>
    public Telling Tell(IReadOnlyCollection<Guid> rows, string document, IReadOnlySet<string> sent, bool creates) =>
        recent.Tell(tenant.TenantId, _start, rows, document, sent, creates);

    /// <summary>
    /// Runs <paramref name="correct"/>, which reads and sends again, for those of <paramref name="rows"/> another write
    /// noted, until no new note is found. It reads nothing when no write overlapped.
    /// </summary>
    /// <remarks>
    /// The write has committed and its events are sent, so a correction whose read fails is given up: clients
    /// keep what they hold until their next read.
    /// </remarks>
    public async Task CorrectAsync(IReadOnlyCollection<Guid> rows, Func<IReadOnlyCollection<Guid>, Task> correct)
    {
        var since = _start;
        while (true)
        {
            var now = recent.Next();
            var moved = recent.NotedByOthers(tenant.TenantId, _start, rows, since);
            if (moved.Count == 0)
                return;

            try
            {
                await correct(moved);
            }
            catch (Exception ex) when (StoreFailure.Is(ex))
            {
                logger.LogWarning(ex, "{Count} records an overlapping write changed could not be read again", moved.Count);
                return;
            }

            since = now;
        }
    }
}
