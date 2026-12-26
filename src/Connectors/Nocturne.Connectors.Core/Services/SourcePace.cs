using System.Collections.Concurrent;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Core.Services;

/// <summary>One tenant's connection to a source.</summary>
public readonly record struct SourceConnection(Guid TenantId, string ConnectorId);

/// <summary>
///     When each connection may ask a source whose address other connections of this process ask too. A
///     source that limits by address limits them together, so they take turns: each scheduled sync has a
///     slot of its own, and a refusal for too many requests (429) holds the others for a short time and
///     spreads the slots further apart.
/// </summary>
/// <remarks>
///     <para>
///     A connection that is alone at its address is never given a turn and waits for nothing but the
///     <c>Retry-After</c> it was sent, so what it asks and when stays the retry loop's and the
///     scheduler's.
///     </para>
///     <para>
///     One refusal does not tell a limit of the address from a limit of the account. Refusals of two
///     connections within <see cref="EaseAfter"/> are taken for the address's: only they spread the
///     slots, so one limited account cannot slow the others for good.
///     </para>
///     <para>
///     The pace is this process's own and starts empty: each replica keeps its own, as each has its own
///     address or shares it with processes it cannot see.
///     </para>
/// </remarks>
/// <param name="clock">The clock the holds and turns run on.</param>
/// <param name="jitter">A value in [0, 1] for each wait.</param>
public sealed class SourcePace(TimeProvider clock, Func<double> jitter)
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

    /// <summary>How long after its last refusal a limited address is given twice the requests again.</summary>
    internal static readonly TimeSpan EaseAfter = TimeSpan.FromMinutes(10);

    internal static readonly TimeSpan FirstHold = TimeSpan.FromSeconds(15);

    internal static readonly TimeSpan MaxAddressHold = TimeSpan.FromMinutes(2);

    /// <summary>How long one connection's <c>Retry-After</c> can hold the others while it may be its account's.</summary>
    internal static readonly TimeSpan MaxUnprovenHold = TimeSpan.FromMinutes(1);

    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromHours(1);

    /// <summary>
    ///     How long after its last request a connection still counts as one of its address: the longest sync
    ///     interval a tenant can set.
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

    /// <summary>
    ///     Notes that <paramref name="connection"/> is about to ask <paramref name="address"/>, and answers
    ///     until when it has to wait, or null when it may ask now.
    /// </summary>
    internal DateTimeOffset? Asking(SourceConnection connection, string address)
    {
        var asked = _addresses.GetOrAdd(address, _ => new Address(jitter));
        _addressOf[connection] = asked;
        return asked.Asking(connection, clock.GetUtcNow());
    }

    /// <summary>Whether another connection asked the address <paramref name="connection"/> asked last.</summary>
    internal bool IsShared(SourceConnection connection) =>
        _addressOf.TryGetValue(connection, out var address) && address.IsShared(clock.GetUtcNow());

    /// <summary>Records an answer other than a 429 to a request sent at <paramref name="askedAt"/>.</summary>
    internal void Answered(SourceConnection connection, DateTimeOffset askedAt)
    {
        if (_addressOf.TryGetValue(connection, out var address))
            address.Answered(connection, askedAt, clock.GetUtcNow());
    }

    /// <summary>Records a 429 to a request sent at <paramref name="askedAt"/>.</summary>
    internal void Refused(SourceConnection connection, DateTimeOffset askedAt, TimeSpan? retryAfter)
    {
        if (_addressOf.TryGetValue(connection, out var address))
            address.Refused(connection, askedAt, clock.GetUtcNow(), retryAfter);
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
    ///     The connection's next turn, no sooner than <paramref name="wanted"/>, which is the answer for a
    ///     connection alone at its address.
    /// </summary>
    public DateTimeOffset NextTurn(SourceConnection connection, DateTimeOffset wanted) =>
        _addressOf.TryGetValue(connection, out var address)
            ? address.NextTurn(connection, wanted, clock.GetUtcNow())
            : wanted;

    /// <summary>
    ///     When to sync again after a sync the source refused or a hold stopped, or null when neither did,
    ///     or when the connection is alone and was given no <c>Retry-After</c>.
    /// </summary>
    public DateTimeOffset? RetryAt(SourceConnection connection) =>
        _addressOf.TryGetValue(connection, out var address)
            ? address.RetryAt(connection, clock.GetUtcNow())
            : null;

    private sealed class Address(Func<double> jitter)
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<SourceConnection, Connection> _connections = [];

        private DateTimeOffset _heldUntil;
        private DateTimeOffset _refusedAt;

        /// <summary>Refusals in a row that count against the address, and who got one since its last answer.</summary>
        private int _refusals;
        private readonly HashSet<SourceConnection> _refusedInARow = [];

        /// <summary>
        ///     The part of <see cref="Interval"/> the slots of one sync per connection fill, as the last
        ///     refusal at <see cref="_limitedAt"/> left it: 1 leaves room for one sync each.
        /// </summary>
        private double _spread;
        private DateTimeOffset _limitedAt;

        private sealed class Connection
        {
            public DateTimeOffset SeenAt;
            public DateTimeOffset AnsweredAt;
            public DateTimeOffset? RefusedAt;
            public DateTimeOffset HeldUntil;
            public DateTimeOffset? Turn;
            public int Refusals;
        }

        public DateTimeOffset? Asking(SourceConnection key, DateTimeOffset now)
        {
            lock (_gate)
            {
                if (!_connections.TryGetValue(key, out var connection))
                    _connections[key] = connection = new Connection();
                connection.SeenAt = now;

                foreach (var (other, _) in _connections.Where(c => now - c.Value.SeenAt > CountedFor).ToList())
                    _connections.Remove(other);

                return HoldOf(connection) is var until && until > now ? until : null;
            }
        }

        public bool IsShared(DateTimeOffset now)
        {
            lock (_gate)
                return Count(now) > 1;
        }

        public void Answered(SourceConnection key, DateTimeOffset askedAt, DateTimeOffset now)
        {
            lock (_gate)
            {
                if (!_connections.TryGetValue(key, out var connection))
                    return;

                connection.AnsweredAt = now;
                connection.Refusals = 0;
                if (askedAt < _refusedAt)
                    return;

                _refusals = 0;
                _refusedInARow.Clear();
            }
        }

        public void Refused(SourceConnection key, DateTimeOffset askedAt, DateTimeOffset now, TimeSpan? retryAfter)
        {
            lock (_gate)
            {
                if (!_connections.TryGetValue(key, out var connection))
                    return;

                // Requests sent before an earlier refusal arrived met the same limit, not a further one.
                var isNew = askedAt >= _refusedAt;
                _refusedAt = now;
                _refusedInARow.Add(key);
                connection.RefusedAt = now;
                connection.Refusals++;

                var asked = retryAfter is { } wait && wait > TimeSpan.Zero
                    ? TimeBounds.Shorter(wait, MaxRetryAfter)
                    : (TimeSpan?)null;

                if (Count(now) < 2)
                {
                    if (asked is { } alone)
                        connection.HeldUntil = now + alone;
                    return;
                }

                var ofAddress = _connections.Values.Count(c => c.RefusedAt is { } at && now - at <= EaseAfter) > 1;
                if (ofAddress && isNew)
                {
                    _refusals++;
                    _spread = SpreadAt(now) > 0 ? 1 : 0.5;
                    _limitedAt = now;
                }

                var own = asked ?? Jittered(ofAddress
                    ? Doubled(_refusals, MaxAddressHold)
                    : Doubled(connection.Refusals, Interval));
                connection.HeldUntil = TimeBounds.Later(connection.HeldUntil, now + own);

                if (ofAddress || connection.Refusals == 1)
                {
                    var limit = _refusedInARow.Count > 1 ? Interval : MaxUnprovenHold;
                    _heldUntil = TimeBounds.Later(_heldUntil, now + TimeBounds.Shorter(own, limit));
                }

                LayTurns(connection, now);
            }
        }

        public DateTimeOffset? NotBefore(SourceConnection key, DateTimeOffset now)
        {
            lock (_gate)
            {
                if (!_connections.TryGetValue(key, out var connection))
                    return null;

                var held = HoldOf(connection);
                if (Count(now) < 2)
                    return held > now ? held : null;

                if (held <= now && (SpreadAt(now) == 0 || connection.Turn <= now))
                {
                    connection.Turn = null;
                    return null;
                }

                var laid = connection.Turn;
                connection.Turn = null;
                var free = FirstFree(TimeBounds.Later(now, held), now, Taken(now));
                connection.Turn = laid is { } turn && turn > now && turn >= held && turn < free ? turn : free;
                if (connection.Turn > now)
                    return connection.Turn;

                connection.Turn = null;
                return null;
            }
        }

        public DateTimeOffset NextTurn(SourceConnection key, DateTimeOffset wanted, DateTimeOffset now)
        {
            lock (_gate)
            {
                if (!_connections.TryGetValue(key, out var connection) || Count(now) < 2)
                    return wanted;

                connection.Turn = null;
                var turn = FirstFree(TimeBounds.Later(wanted, HoldOf(connection)), now, Taken(now));
                connection.Turn = turn;
                return turn;
            }
        }

        public DateTimeOffset? RetryAt(SourceConnection key, DateTimeOffset now)
        {
            lock (_gate)
            {
                if (!_connections.TryGetValue(key, out var connection))
                    return null;

                var held = HoldOf(connection);
                if (Count(now) < 2)
                    return held > now ? held : null;

                if (held <= now && connection.Refusals == 0)
                    return null;
            }

            return NotBefore(key, now) ?? now;
        }

        private int Count(DateTimeOffset now) => _connections.Values.Count(c => now - c.SeenAt <= CountedFor);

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
            return [.. _connections.Values.Where(c => c.Turn >= now).Select(c => c.Turn!.Value.UtcTicks / slot)];
        }

        private DateTimeOffset FirstFree(DateTimeOffset from, DateTimeOffset now, HashSet<long> taken)
        {
            var slot = SlotTicks(now);
            var index = (from.UtcTicks + slot - 1) / slot;
            while (!taken.Add(index))
                index++;
            return new DateTimeOffset(index * slot, TimeSpan.Zero);
        }

        /// <summary>
        ///     Lays the turns again behind the hold, the connection that has waited longest for an answer
        ///     first, so that one refused at its turn does not go to the end of the line.
        /// </summary>
        private void LayTurns(Connection refused, DateTimeOffset now)
        {
            refused.Turn ??= now;
            var waiting = _connections.Values.Where(c => c.Turn is not null).OrderBy(c => c.AnsweredAt).ToList();
            var taken = new HashSet<long>();
            foreach (var connection in waiting)
                connection.Turn = FirstFree(
                    TimeBounds.Later(connection.Turn!.Value, TimeBounds.Later(now, HoldOf(connection))), now, taken);
        }

        private TimeSpan Jittered(TimeSpan wait) => wait * (0.5 + 0.5 * Math.Clamp(jitter(), 0, 1));

        private static TimeSpan Doubled(int refusals, TimeSpan limit) =>
            TimeBounds.Shorter(FirstHold * Math.Pow(2, Math.Clamp(refusals - 1, 0, 16)), limit);
    }
}
