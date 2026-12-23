using System.Collections.Concurrent;
using Nocturne.Core.Contracts.Events;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// Marks the writes under way as live (<c>WriteOrigin.Live</c>), so every
/// <see cref="IWriteBackTracked"/> row they insert or modify is saved with
/// <see cref="IWriteBackTracked.WrittenLive"/> set, unless they are a <see cref="NightscoutPull"/>, which
/// write-back does not send. Ambient for the reason
/// <see cref="Services.UpstreamFingerprintScope"/> is: the origin is a repository parameter, and the rows are
/// saved by the context those repositories create.
/// </summary>
/// <remarks>
/// A live write under way also learns which duplicate groups a backfill of this process starts meanwhile
/// (<see cref="GroupStarted"/>): a backfill tells no client, so a live write that joins such a group is the one to
/// tell of it, while a group stored before the write may be held already.
/// </remarks>
public static class LiveWriteScope
{
    private static readonly AsyncLocal<Write?> Current = new();
    private static readonly ConcurrentDictionary<Write, bool> LiveUnderWay = new();

    /// <summary>Whether write-back sends what the write under way saves.</summary>
    internal static bool MarksRows => Current.Value is { Live: true } && !NightscoutPull.IsUnderWay;

    /// <summary>
    /// Tells every live write under way that the backfill under way starts the duplicate group
    /// <paramref name="canonicalId"/>. Called before the group commits, so no live write can join it unaware. A link
    /// pass outside a write links records stored before it, which clients may hold, so it tells nothing.
    /// </summary>
    internal static void GroupStarted(Guid canonicalId)
    {
        if (Current.Value is not { Live: false })
            return;
        foreach (var write in LiveUnderWay.Keys)
            write.Untold.TryAdd(canonicalId, true);
    }

    /// <summary>
    /// Whether the live write under way is the one to tell clients of the duplicate group
    /// <paramref name="canonicalId"/>, which a backfill started meanwhile. No other write is told so after it.
    /// </summary>
    internal static bool TellsOf(Guid canonicalId)
    {
        if (Current.Value is not { Live: true } current || !current.Untold.ContainsKey(canonicalId))
            return false;
        foreach (var write in LiveUnderWay.Keys.Where(write => write != current))
            write.Untold.TryRemove(canonicalId, out _);
        return true;
    }

    /// <summary>Opens the scope of a live write when <paramref name="live"/>, and of a backfill otherwise.</summary>
    public static IDisposable Open(bool live)
    {
        var prior = Current.Value;
        var write = new Write(live);
        if (live)
            LiveUnderWay.TryAdd(write, true);
        Current.Value = write;
        return new Closer(write, prior);
    }

    private sealed class Write(bool live)
    {
        public bool Live => live;

        /// <summary>The duplicate groups backfills started since the write began, and no live write has told of.</summary>
        public ConcurrentDictionary<Guid, bool> Untold { get; } = new();
    }

    private sealed class Closer(Write write, Write? prior) : IDisposable
    {
        public void Dispose()
        {
            LiveUnderWay.TryRemove(write, out _);
            Current.Value = prior;
        }
    }
}
