using System.Collections.Concurrent;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Core.Services;

/// <summary>One tenant's connection to a source.</summary>
public readonly record struct SourceConnection(Guid TenantId, string ConnectorId);

/// <summary>
///     When each scheduled sync may ask a source whose address other tenants of this process ask too. A
///     source that limits by address limits them together, so they take turns: each sync has a slot of its
///     own, and a refusal for too many requests (429, or what <see cref="SourceLimit"/> takes for one) holds
///     the others for a short time and spreads the slots further apart.
/// </summary>
/// <remarks>
///     <para>
///     A tenant that is alone at an address is given no turn and no hold, not even for a <c>Retry-After</c>:
///     what it asks and when is the retry loop's and the scheduler's alone, since nobody else gains from
///     its waiting and a header that asks for too much would cost it readings.
///     </para>
///     <para>
///     A refusal does not say whether the limit is the address's or the account's. A tenant speaks for the
///     address with the first of its limited syncs in a row, once in <see cref="EaseAfter"/> at most, which
///     holds the others for a short time. The slots spread only when enough tenants spoke that the limit is
///     taken for the address's, so a few accounts that are limited, always or now and then, wait by
///     themselves, longer with each limited sync in a row.
///     </para>
///     <para>
///     Only the start of a scheduled sync waits. One that a real-time listener asks for takes the next free
///     slot while the address is limited.
///     </para>
///     <para>
///     The pace is this process's own and starts empty: each replica keeps its own, as each has its own
///     address or shares it with processes it cannot see.
///     </para>
/// </remarks>
/// <param name="clock">The clock the holds and turns run on.</param>
/// <param name="jitter">A value in [0, 1] for each wait.</param>
public sealed class SourcePace(TimeProvider clock, Func<double> jitter) : IConnectorCacheInvalidator
{
    /// <summary>
    ///     The interval in which a limited address still answers each of its connections once: the cadence of
    ///     the slowest common sensor and the default sync interval.
    /// </summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    /// <summary>The widest slot of an address that is not limited, the time between two reads of the job ledger.</summary>
    internal static readonly TimeSpan MaxOpenSlot = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     The time in which an address that is not limited has a slot for each of its connections: the
    ///     shortest time between two scheduled syncs of one, so the slots only keep the syncs apart.
    /// </summary>
    internal static readonly TimeSpan OpenRound = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     How long after its last refusal a limited address is given twice the requests again, and how long a
    ///     tenant's refusal counts for the address.
    /// </summary>
    internal static readonly TimeSpan EaseAfter = TimeSpan.FromMinutes(10);

    /// <summary>
    ///     How many slots before its own a connection limited again and again has free at a limited address, so
    ///     that a sync of several requests, as one that signs in first is, finds room for them. Only a
    ///     connection that got an answer before its limit has them. After <see cref="MaxRoomySyncs"/> limited
    ///     syncs in a row it has them for one sync in <see cref="RoomyEvery"/>, since an account that stays
    ///     limited would take them from the others, and one that has yet to sign in would never without them.
    /// </summary>
    internal const int MaxRoom = 2;

    internal const int MaxRoomySyncs = 8;

    internal const int RoomyEvery = 4;

    internal static readonly TimeSpan FirstHold = TimeSpan.FromSeconds(15);

    internal static readonly TimeSpan MaxAddressHold = TimeSpan.FromMinutes(2);

    /// <summary>How long one connection's <c>Retry-After</c> can hold the others while it may be its account's.</summary>
    internal static readonly TimeSpan MaxUnprovenHold = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     The longest <c>Retry-After</c> that is followed, as long as the scheduler's own longest wait after
    ///     a failed sync.
    /// </summary>
    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(15);

    /// <summary>
    ///     How long after its last request a connection still counts as one of its address: the longest sync
    ///     interval of most connectors. One that syncs less often counts only for this long after its sync.
    /// </summary>
    internal static readonly TimeSpan CountedFor = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, Address> _addresses = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The address each connection asked last.</summary>
    private readonly ConcurrentDictionary<SourceConnection, Address> _addressOf = new();

    /// <param name="clock">The clock the holds and turns run on.</param>
    public SourcePace(TimeProvider clock)
        : this(clock, Random.Shared.NextDouble)
    {
    }

    internal int AddressCount => _addresses.Count;

    /// <summary>
    ///     Notes that <paramref name="connection"/> is about to ask <paramref name="address"/>, and answers
    ///     whether another tenant asks it too.
    /// </summary>
    internal bool Asking(SourceConnection connection, string address)
    {
        var now = clock.GetUtcNow();
        if (!_addresses.TryGetValue(address, out var asked))
        {
            foreach (var (name, unused) in _addresses.Where(a => a.Value.IsUnused(now)).ToList())
                _addresses.TryRemove(new KeyValuePair<string, Address>(name, unused));
            asked = _addresses.GetOrAdd(address, _ => new Address(jitter));
        }

        _addressOf[connection] = asked;
        return asked.Asking(connection, now);
    }

    /// <summary>Records an answer other than a limit to a request sent at <paramref name="askedAt"/>.</summary>
    internal void Answered(SourceConnection connection, DateTimeOffset askedAt)
    {
        if (_addressOf.TryGetValue(connection, out var address))
            address.Answered(connection, askedAt);
    }

    /// <summary>
    ///     Records a limit answered to a request sent at <paramref name="askedAt"/>. A scheduled sync counts once, however
    ///     many of its requests were refused. One that is not <paramref name="scheduled"/> tells of the address
    ///     only: it tries again by itself, and the scheduled syncs of its connection go on as they were.
    /// </summary>
    internal void Refused(
        SourceConnection connection, DateTimeOffset askedAt, TimeSpan? retryAfter, bool scheduled = true)
    {
        if (_addressOf.TryGetValue(connection, out var address))
            address.Refused(connection, askedAt, clock.GetUtcNow(), retryAfter, scheduled);
    }

    /// <summary>
    ///     When a scheduled sync that comes up now has to run instead, or null when it may run now, which
    ///     uses up its turn.
    /// </summary>
    public DateTimeOffset? NotBefore(SourceConnection connection) =>
        _addressOf.TryGetValue(connection, out var address)
            ? address.NotBefore(connection, clock.GetUtcNow())
            : null;

    /// <summary>
    ///     The connection's next turn after a sync that brought its data, no sooner than
    ///     <paramref name="wanted"/>, which is the answer for a tenant alone at its address. A limit it met on
    ///     the way to something else does not hold it.
    /// </summary>
    public DateTimeOffset NextTurn(SourceConnection connection, DateTimeOffset wanted) =>
        _addressOf.TryGetValue(connection, out var address)
            ? address.NextTurn(connection, wanted, clock.GetUtcNow())
            : wanted;

    /// <summary>
    ///     The connection's next turn after a sync that failed and met a limit of a shared address, or null
    ///     when it met none.
    /// </summary>
    public DateTimeOffset? RetryAt(SourceConnection connection) =>
        _addressOf.TryGetValue(connection, out var address) ? address.RetryAt(connection) : null;

    /// <summary>
    ///     Forgets the connection: its new settings can name another account or address, which owes nothing to
    ///     the holds of the old one. That its tenant spoke for the address stays, or saving again and again
    ///     would hold the others for good.
    /// </summary>
    public void Invalidate(string connectorName, Guid tenantId)
    {
        var connection = new SourceConnection(tenantId, ConnectorNames.Canonical(connectorName));
        if (_addressOf.TryRemove(connection, out var address))
            address.Forget(connection);
    }

    private sealed class Address(Func<double> jitter)
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<SourceConnection, Connection> _connections = [];

        private DateTimeOffset _heldUntil;
        private DateTimeOffset _refusedAt;

        /// <summary>When each tenant last spoke for the address.</summary>
        private readonly Dictionary<Guid, DateTimeOffset> _spokeAt = [];

        /// <summary>Refusals in a row that count against the address, and the tenants with one since its last answer.</summary>
        private int _refusals;
        private readonly HashSet<Guid> _refusedInARow = [];

        /// <summary>
        ///     The part of <see cref="Interval"/> the slots of one sync per connection fill, as the last
        ///     refusal at <see cref="_limitedAt"/> left it: 1 leaves room for one sync each.
        /// </summary>
        private double _spread;
        private DateTimeOffset _limitedAt;

        private sealed class Connection
        {
            public DateTimeOffset SeenAt;
            public DateTimeOffset WorkedAt;
            public DateTimeOffset HeldUntil;
            public DateTimeOffset? Turn;

            /// <summary>The limited syncs in a row.</summary>
            public int LimitedSyncs;
            public bool LimitedNow;

            /// <summary>Whether it got an answer other than a limit since its last sync that met no limit.</summary>
            public bool WasAnswered;
        }

        public bool Asking(SourceConnection key, DateTimeOffset now)
        {
            lock (_gate)
            {
                if (!_connections.TryGetValue(key, out var connection))
                    _connections[key] = connection = new Connection();
                connection.SeenAt = now;

                foreach (var (other, _) in _connections.Where(c => now - c.Value.SeenAt > CountedFor).ToList())
                    _connections.Remove(other);

                return IsShared(now);
            }
        }

        public bool IsUnused(DateTimeOffset now)
        {
            lock (_gate)
                return Count(now) == 0;
        }

        public void Forget(SourceConnection key)
        {
            lock (_gate)
                _connections.Remove(key);
        }

        public void Answered(SourceConnection key, DateTimeOffset askedAt)
        {
            lock (_gate)
            {
                if (_connections.TryGetValue(key, out var connection))
                    connection.WasAnswered = true;

                if (askedAt < _refusedAt)
                    return;

                _refusals = 0;
                _refusedInARow.Clear();
            }
        }

        public void Refused(SourceConnection key, DateTimeOffset askedAt, DateTimeOffset now, TimeSpan? retryAfter, bool scheduled)
        {
            lock (_gate)
            {
                if (!_connections.TryGetValue(key, out var connection) || !IsShared(now))
                    return;

                var counts = scheduled && !connection.LimitedNow;
                if (counts)
                {
                    connection.LimitedNow = true;
                    connection.LimitedSyncs++;
                }

                foreach (var tenant in _spokeAt.Where(t => now - t.Value > EaseAfter).Select(t => t.Key).ToList())
                    _spokeAt.Remove(tenant);
                _refusedInARow.Add(key.TenantId);
                var speaks = (!scheduled || connection.LimitedSyncs == 1) && _spokeAt.TryAdd(key.TenantId, now);
                if (!speaks && !counts)
                    return;

                // Requests sent before an earlier refusal arrived met the same limit, not a further one.
                var ofAddress = speaks && IsOfAddress(now);
                if (ofAddress && askedAt >= _refusedAt)
                {
                    _refusals++;
                    _spread = SpreadAt(now) > 0 ? 1 : 0.5;
                    _limitedAt = now;
                }

                if (speaks)
                    _refusedAt = now;

                var backoff = Jittered(ofAddress
                    ? Doubled(_refusals, MaxAddressHold)
                    : Doubled(connection.LimitedSyncs, SpreadAt(now) > 0 ? MaxAddressHold : MaxRetryAfter));
                // A sync that is refused again needs more than the one request the header speaks of.
                var own = retryAfter is { } asked && asked > TimeSpan.Zero
                    ? TimeBounds.Shorter(connection.LimitedSyncs > 1 ? TimeBounds.Longer(asked, backoff) : asked, MaxRetryAfter)
                    : backoff;
                if (counts)
                {
                    connection.HeldUntil = TimeBounds.Later(connection.HeldUntil, now + own);
                    connection.Turn ??= now;
                }

                if (speaks)
                    _heldUntil = TimeBounds.Later(
                        _heldUntil, now + TimeBounds.Shorter(own, ofAddress ? Interval : MaxUnprovenHold));

                LayTurns(now);
            }
        }

        public DateTimeOffset? NotBefore(SourceConnection key, DateTimeOffset now)
        {
            lock (_gate)
            {
                if (!_connections.TryGetValue(key, out var connection))
                    return null;

                var held = HoldOf(connection);
                if (IsShared(now) && (held > now || (SpreadAt(now) > 0 && !(connection.Turn <= now))))
                {
                    var laid = connection.Turn;
                    connection.Turn = null;
                    var free = FirstFree(TimeBounds.Later(now, held), now, Taken(now), RoomOf(connection, now));
                    var turn = laid > now && laid >= held && laid < free ? laid.Value : free;
                    if (turn > now)
                    {
                        connection.Turn = turn;
                        return turn;
                    }
                }

                connection.Turn = null;
                connection.LimitedNow = false;
                return null;
            }
        }

        public DateTimeOffset NextTurn(SourceConnection key, DateTimeOffset wanted, DateTimeOffset now)
        {
            lock (_gate)
            {
                if (!_connections.TryGetValue(key, out var connection))
                    return wanted;

                if (!connection.LimitedNow)
                {
                    connection.LimitedSyncs = 0;
                    connection.WasAnswered = false;
                    connection.WorkedAt = now;
                }

                if (!IsShared(now))
                    return wanted;

                connection.Turn = null;
                connection.HeldUntil = default;
                var turn = FirstFree(TimeBounds.Later(wanted, _heldUntil), now, Taken(now), RoomOf(connection, now));
                connection.Turn = turn;
                return turn;
            }
        }

        public DateTimeOffset? RetryAt(SourceConnection key)
        {
            lock (_gate)
                return _connections.TryGetValue(key, out var connection) && connection.LimitedNow ? connection.Turn : null;
        }

        /// <summary>
        ///     Whether the refusals are the address's: a quarter of its tenants, and at least two, spoke lately,
        ///     or three were refused with no answer to anyone in between. Of two tenants, both are needed.
        /// </summary>
        private bool IsOfAddress(DateTimeOffset now)
        {
            var tenants = Counted(now).Select(c => c.Key.TenantId).Distinct().Count();
            return _spokeAt.Count >= Math.Max(2, (tenants + 3) / 4)
                   || _refusedInARow.Count >= Math.Min(3, tenants);
        }

        private IEnumerable<KeyValuePair<SourceConnection, Connection>> Counted(DateTimeOffset now) =>
            _connections.Where(c => now - c.Value.SeenAt <= CountedFor);

        private int Count(DateTimeOffset now) => Counted(now).Count();

        private bool IsShared(DateTimeOffset now) => Counted(now).Select(c => c.Key.TenantId).Distinct().Skip(1).Any();

        private DateTimeOffset HoldOf(Connection connection) => TimeBounds.Later(connection.HeldUntil, _heldUntil);

        /// <summary>What is left of <see cref="_spread"/>, or 0 once the address is not taken for limited.</summary>
        private double SpreadAt(DateTimeOffset now)
        {
            var left = _spread * Math.Pow(0.5, Math.Floor((now - _limitedAt) / EaseAfter));
            return left < 0.5 ? 0 : left;
        }

        private long SlotTicks(DateTimeOffset now)
        {
            var spread = SpreadAt(now);
            var count = Math.Max(1, Count(now));
            var slot = spread > 0 ? Interval * spread / count : TimeBounds.Shorter(MaxOpenSlot, OpenRound / count);
            return Math.Max(1, slot.Ticks);
        }

        private HashSet<long> Taken(DateTimeOffset now)
        {
            var slot = SlotTicks(now);
            return
            [
                .. _connections.Values
                    .Where(c => c.Turn >= now)
                    .SelectMany(c => Enumerable.Range(0, RoomOf(c, now) + 1).Select(n => c.Turn!.Value.UtcTicks / slot - n)),
            ];
        }

        private int RoomOf(Connection connection, DateTimeOffset now) =>
            SpreadAt(now) > 0
            && connection.WasAnswered
            && (connection.LimitedSyncs <= MaxRoomySyncs || connection.LimitedSyncs % RoomyEvery == 0)
                ? Math.Clamp(connection.LimitedSyncs - 1, 0, MaxRoom)
                : 0;

        /// <summary>
        ///     Takes the first slot at or after <paramref name="from"/> that is free, with <paramref name="room"/>
        ///     free slots before it.
        /// </summary>
        private DateTimeOffset FirstFree(DateTimeOffset from, DateTimeOffset now, HashSet<long> taken, int room)
        {
            var slot = SlotTicks(now);
            var index = (from.UtcTicks + slot - 1) / slot;
            while (Enumerable.Range(0, room + 1).Any(n => taken.Contains(index - n)))
                index++;
            for (var n = 0; n <= room; n++)
                taken.Add(index - n);
            return new DateTimeOffset(index * slot, TimeSpan.Zero);
        }

        /// <summary>
        ///     Lays the turns again behind the hold, the connection whose last sync that worked is the oldest
        ///     first, so that one refused at its turn does not go to the end of the line.
        /// </summary>
        private void LayTurns(DateTimeOffset now)
        {
            var waiting = _connections.Values.Where(c => c.Turn is not null).OrderBy(c => c.WorkedAt).ToList();
            var taken = new HashSet<long>();
            foreach (var connection in waiting)
                connection.Turn = FirstFree(
                    TimeBounds.Later(connection.Turn!.Value, TimeBounds.Later(now, HoldOf(connection))), now, taken, RoomOf(connection, now));
        }

        private TimeSpan Jittered(TimeSpan wait) => wait * (0.5 + 0.5 * Math.Clamp(jitter(), 0, 1));

        private static TimeSpan Doubled(int refusals, TimeSpan limit) =>
            TimeBounds.Shorter(FirstHold * Math.Pow(2, Math.Clamp(refusals - 1, 0, 16)), limit);
    }
}
