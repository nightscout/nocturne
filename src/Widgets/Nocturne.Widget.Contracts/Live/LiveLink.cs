using System.Collections.Concurrent;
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
    private readonly ConcurrentDictionary<string, (ApsSnapshot? Cycle, long AskedAt)> _loopPages = new();
    private readonly TimeProvider _time;

    internal LiveLink(TimeProvider time) => _time = time;

    /// <summary>
    /// Makes the loop request of a card and keeps the answer as what that card shows. Returns false when
    /// <paramref name="read"/> gave no answer; the card then shows an error, so nothing is kept for it.
    /// </summary>
    public async Task<bool> ReadLoopPageAsync(string cardId, Func<Task<PaginatedResponse<ApsSnapshot>?>> read)
    {
        var askedAt = _time.GetTimestamp();
        if (await read() is not { } page)
        {
            _loopPages.TryRemove(cardId, out _);
            return false;
        }

        _loopPages[cardId] = (page.Data?.FirstOrDefault(), askedAt);
        return true;
    }

    /// <summary>The loop page the card shows, or null when it shows none.</summary>
    public LoopPage? LoopPageOf(string cardId) =>
        _loopPages.TryGetValue(cardId, out var kept)
            ? new LoopPage(
                kept.Cycle, TimeAgoHelper.IsStaleMilliseconds((long)_time.GetElapsedTime(kept.AskedAt).TotalMilliseconds))
            : null;
}

/// <summary>What the loop card is drawn from.</summary>
/// <param name="Cycle">The newest loop cycle, or null when the server has none.</param>
/// <param name="IsStale">
/// Whether the page was asked for longer ago than <see cref="TimeAgoHelper.IsStaleMilliseconds"/> allows. Its
/// insulin on board and eventual glucose are then unknown.
/// </param>
public sealed record LoopPage(ApsSnapshot? Cycle, bool IsStale);
