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

    /// <summary>
    /// The start of one write, taken before it loads or stores a row. A scope that lives through many writes, as a
    /// connector sync does, asks with it, so that what others did before the write does not count as overlapping it.
    /// </summary>
    public long Begin() => recent.Next();

    /// <summary><see cref="RecentWrites.Tell"/> for a write of this scope.</summary>
    /// <param name="rows">The copies of the record.</param>
    /// <param name="document">The id of the document the write is to send it in.</param>
    /// <param name="sent">The documents the write sends together.</param>
    /// <param name="creates">As <see cref="RecentWrites.Tell"/> has it.</param>
    /// <param name="began">The write's <see cref="Begin"/>; the start of the scope when it has none.</param>
    /// <param name="recreates">Whether the write deletes the document first.</param>
    public Telling Tell(
        IReadOnlyCollection<Guid> rows, string document, IReadOnlySet<string> sent, bool creates, long? began = null,
        bool recreates = false) =>
        recent.Tell(tenant.TenantId, _start, began ?? _start, rows, document, sent, creates, recreates);

    /// <summary><see cref="RecentWrites.ToldIn"/> for a write of this scope.</summary>
    /// <param name="rows">The rows.</param>
    /// <param name="began">The write's <see cref="Begin"/>; the start of the scope when it has none.</param>
    public IReadOnlyList<(Guid Row, string Document)> ToldIn(IReadOnlyCollection<Guid> rows, long? began = null) =>
        recent.ToldIn(tenant.TenantId, began ?? _start, rows);

    /// <summary><see cref="RecentWrites.Sent"/> for this scope.</summary>
    public IReadOnlyCollection<CrossedRow> Sent() => recent.Sent(tenant.TenantId, _start);

    /// <summary><see cref="RecentWrites.Forget"/> for this scope.</summary>
    /// <param name="documents">The documents deleted.</param>
    /// <param name="began"><see cref="Begin"/>, taken before the delete was sent.</param>
    public IReadOnlyCollection<CrossedRow> Forget(IReadOnlySet<string> documents, long began) =>
        recent.Forget(tenant.TenantId, _start, began, documents);

    /// <summary>
    /// Those of <paramref name="rows"/> another write noted after <paramref name="since"/>, which becomes the time of
    /// this look, so the next one finds only what is noted from here on.
    /// </summary>
    public IReadOnlyCollection<Guid> TakeMoved(IReadOnlyCollection<Guid> rows, ref long since)
    {
        var now = recent.Next();
        var moved = recent.NotedByOthers(tenant.TenantId, _start, rows, since);
        since = now;
        return moved;
    }

    /// <summary>
    /// Runs <paramref name="correct"/>, which reads and sends again, for those of <paramref name="rows"/> another write
    /// noted, until no new note is found. It reads nothing when no write overlapped.
    /// </summary>
    /// <remarks>
    /// The write has committed and its events are sent, so a correction whose read fails is given up: clients
    /// keep what they hold until their next read.
    /// </remarks>
    /// <param name="rows">The rows the write sent.</param>
    /// <param name="correct">Reads and sends the rows it is given.</param>
    /// <param name="began">The write's <see cref="Begin"/>; the start of the scope when it has none.</param>
    /// <param name="again">The rows whose last events are to be corrected although no other write noted them since; none when not given.</param>
    public async Task CorrectAsync(
        IReadOnlyCollection<Guid> rows, Func<IReadOnlyCollection<Guid>, Task> correct, long? began = null,
        Func<IEnumerable<Guid>>? again = null)
    {
        var since = began ?? _start;
        while (true)
        {
            var moved = TakeMoved(rows, ref since);
            if (again is not null)
                moved = [.. moved.Union(again())];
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
        }
    }
}
