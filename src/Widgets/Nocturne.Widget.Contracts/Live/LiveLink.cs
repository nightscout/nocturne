using Nocturne.Core.Models.V4;
using Nocturne.Widget.Contracts.Helpers;

namespace Nocturne.Widget.Contracts.Live;

/// <summary>
/// One link of a <see cref="LiveSummary"/> to a server, from a start to the stop or restart that ends it. A display
/// that takes <see cref="LiveSummary.Link"/> before it asks for data, and compares it before it shows them, shows
/// nothing of an ended link. The loop pages kept here are forgotten with it.
/// </summary>
public sealed class LiveLink
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (ApsSnapshot? Cycle, long AskedAt)> _loopPages = [];
    private readonly TimeProvider _time;

    internal LiveLink(TimeProvider time) => _time = time;

    /// <summary>
    /// Makes the loop request of a card and keeps the answer as what that card shows. When <paramref name="read"/>
    /// gives no answer, or is refused, which this throws on, the card shows that, so its page is forgotten. None touches the page of a request
    /// that was made later: requests of one card can overlap and end in any order.
    /// </summary>
    public async Task ReadLoopPageAsync(string cardId, Func<Task<PaginatedResponse<ApsSnapshot>?>> read)
    {
        var askedAt = _time.GetTimestamp();
        try
        {
            Keep(cardId, await read(), askedAt);
        }
        catch (Exception ex) when (AccessRefusal.Is(ex))
        {
            Keep(cardId, null, askedAt);
            throw;
        }
    }

    private void Keep(string cardId, PaginatedResponse<ApsSnapshot>? page, long askedAt)
    {
        lock (_gate)
        {
            if (_loopPages.TryGetValue(cardId, out var kept) && kept.AskedAt > askedAt)
                return;

            if (page is null)
                _loopPages.Remove(cardId);
            else
                _loopPages[cardId] = (page.Data?.FirstOrDefault(), askedAt);
        }
    }

    /// <summary>
    /// The loop page to draw the card from, or null when there is none, also when it was asked for longer ago than
    /// <see cref="TimeAgoHelper.IsStaleMilliseconds"/> allows. A card off screen makes no requests, so its page can
    /// be hours old while the loop runs, and would report a loop that stopped.
    /// </summary>
    public LoopPage? LoopPageOf(string cardId)
    {
        (ApsSnapshot? Cycle, long AskedAt) kept;
        lock (_gate)
        {
            if (!_loopPages.TryGetValue(cardId, out kept))
                return null;
        }

        var age = (long)_time.GetElapsedTime(kept.AskedAt).TotalMilliseconds;
        return TimeAgoHelper.IsStaleMilliseconds(age) ? null : new LoopPage(kept.Cycle);
    }
}

/// <summary>What the loop card is drawn from.</summary>
/// <param name="Cycle">The newest loop cycle, or null when the server has none.</param>
public sealed record LoopPage(ApsSnapshot? Cycle);
