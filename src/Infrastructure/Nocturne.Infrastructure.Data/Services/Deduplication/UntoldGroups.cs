using System.Collections.Concurrent;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Infrastructure.Data.Services.Deduplication;

/// <summary>
/// The duplicate groups the backfills of this process started while a live write was under way. A backfill tells v1 and
/// v3 clients of a connector's recent records at most, so the live write that joins such a group is the one to tell of it
/// (<see cref="RecordTypeChange.Joined"/>); a group stored before the write began may be held already.
/// </summary>
/// <remarks>
/// Ambient because the origin of a write is a parameter of its repository, and the linker is not given it. Kept in
/// memory: a live write in another process joins the group as one clients hold, and they get the dose at their next read.
/// A v1 client that reads such a group between the backfill's commit and the live write's event is sent it a second time.
/// </remarks>
public static class UntoldGroups
{
    private static readonly AsyncLocal<Write?> Current = new();
    private static readonly ConcurrentDictionary<Write, bool> LiveUnderWay = new();

    /// <summary>Opens the scope of a write, before it stores a record. A live write inside a live one is a part of it.</summary>
    /// <param name="origin">The origin of the write.</param>
    /// <param name="tellsLegacyClients">Whether the write is announced to v1 and v3 clients: an upload of treatments.</param>
    public static IDisposable Watch(WriteOrigin origin, bool tellsLegacyClients = false)
    {
        var prior = Current.Value;
        if (origin == WriteOrigin.Live && prior is { Live: true })
            return new Closer(null, prior);

        var write = new Write(origin == WriteOrigin.Live, tellsLegacyClients);
        if (write.Live)
            LiveUnderWay.TryAdd(write, true);
        Current.Value = write;
        return new Closer(write, prior);
    }

    /// <summary>
    /// Notes that the write under way starts the group <paramref name="canonicalId"/>, when it is a backfill. Called
    /// before the group commits, so no live write joins it unaware. A link pass outside a write links records stored
    /// before it, which clients may hold, so it notes nothing.
    /// </summary>
    internal static void Started(Guid canonicalId)
    {
        if (Current.Value is not { Live: false })
            return;
        foreach (var write in LiveUnderWay.Keys)
            write.Untold.TryAdd(canonicalId, true);
    }

    /// <summary>
    /// Whether the live write under way is the one to tell of the group <paramref name="canonicalId"/>. After one that
    /// tells v1 and v3 clients no other write is; one that tells v4 clients alone leaves the group to the others.
    /// Called under the tenant's link lock (<see cref="LinkedRecordTypes.UnderWriteLockAsync{T}"/>).
    /// </summary>
    internal static bool Claim(Guid canonicalId)
    {
        if (Current.Value is not { Live: true } current || !current.Untold.ContainsKey(canonicalId))
            return false;
        foreach (var write in LiveUnderWay.Keys.Where(write => current.TellsLegacyClients && write != current))
            write.Untold.TryRemove(canonicalId, out _);
        return true;
    }

    private sealed class Write(bool live, bool tellsLegacyClients)
    {
        public bool Live => live;

        public bool TellsLegacyClients => tellsLegacyClients;

        public ConcurrentDictionary<Guid, bool> Untold { get; } = new();
    }

    private sealed class Closer(Write? opened, Write? prior) : IDisposable
    {
        public void Dispose()
        {
            if (opened is null)
                return;
            LiveUnderWay.TryRemove(opened, out _);
            Current.Value = prior;
        }
    }
}
