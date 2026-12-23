namespace Nocturne.API.Services.Realtime;

/// <summary>How clients were told of a record since a write began.</summary>
internal enum Telling
{
    /// <summary>In no document a write created since.</summary>
    Unknown,

    /// <summary>In the document asked about.</summary>
    Here,

    /// <summary>In another document, which the asking write sends again without it.</summary>
    Moved,

    /// <summary>In another document, which the asking write does not send.</summary>
    Elsewhere,
}

/// <summary>
/// The rows live writes changed in the last minutes, and the treatment document each new one was sent in, by
/// tenant. Writes that overlap find each other here (<see cref="OverlappingWrites"/>), without a lock and without a
/// read of the database.
/// </summary>
/// <remarks>
/// It is the memory of one process, as SignalR's groups are. A tenant keeps its latest <see cref="NotesPerTenant"/>
/// notes, so a write that overlaps a live batch of about that many rows can miss one. A backfill sends nothing to
/// a client and is not noted.
/// </remarks>
internal sealed class RecentWrites(TimeProvider clock)
{
    /// <summary>How long a row is kept: far longer than a write takes from its commit to its last event.</summary>
    internal static readonly TimeSpan Kept = TimeSpan.FromMinutes(5);

    internal const int NotesPerTenant = 10_000;

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, TenantRows> _tenants = [];
    private DateTimeOffset _nextSweep;
    private long _sequence;

    /// <summary>The rows held, of every tenant.</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
                return _tenants.Values.Sum(tenant => tenant.Rows.Count);
        }
    }

    /// <summary>A number later than every note so far. It also names the writer that takes it as its start.</summary>
    public long Next()
    {
        lock (_gate)
            return ++_sequence;
    }

    /// <summary>Notes that <paramref name="writer"/> changed <paramref name="rows"/>.</summary>
    public void Note(Guid tenant, long writer, IReadOnlyCollection<Guid> rows)
    {
        if (rows.Count == 0)
            return;

        var now = clock.GetUtcNow();
        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenant, out var held))
                _tenants[tenant] = held = new TenantRows();
            foreach (var row in rows)
                held.Note(row, writer, ++_sequence, now);

            held.Forget(now - Kept);
            if (now >= _nextSweep)
                Sweep(now);
        }
    }

    /// <summary>Those of <paramref name="rows"/> a writer other than <paramref name="writer"/> noted after <paramref name="since"/>.</summary>
    public IReadOnlyCollection<Guid> NotedByOthers(
        Guid tenant, long writer, IReadOnlyCollection<Guid> rows, long since)
    {
        lock (_gate)
        {
            return _tenants.TryGetValue(tenant, out var held)
                ? [.. rows.Where(row => held.Rows.TryGetValue(row, out var note) && note.LastNotBy(writer) > since).Distinct()]
                : [];
        }
    }

    /// <summary>
    /// How clients were told, since <paramref name="writer"/> began, of the record whose copies are
    /// <paramref name="rows"/>. When it is to be created in <paramref name="document"/>, because
    /// <paramref name="creates"/> says so or it moved there, that is kept in the same step, so of two writers one
    /// creates it.
    /// </summary>
    /// <param name="sent">The documents the writer sends together.</param>
    public Telling Tell(
        Guid tenant, long writer, IReadOnlyCollection<Guid> rows, string document, IReadOnlySet<string> sent, bool creates)
    {
        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenant, out var held))
                return Telling.Unknown;

            var notes = rows.Select(row => held.Rows.GetValueOrDefault(row)).OfType<RowNote>().ToList();
            var told = notes.Where(note => note.ToldAt > writer).Select(note => note.Document!).ToHashSet();
            var telling = told.Count == 0 ? Telling.Unknown
                : told.Contains(document) ? Telling.Here
                : told.All(sent.Contains) ? Telling.Moved
                : Telling.Elsewhere;
            if (telling == Telling.Moved || (telling == Telling.Unknown && creates))
            {
                var now = ++_sequence;
                foreach (var note in notes)
                    (note.Document, note.ToldAt) = (document, now);
            }

            return telling;
        }
    }

    private void Sweep(DateTimeOffset now)
    {
        _nextSweep = now + Kept;
        foreach (var (tenant, held) in _tenants.ToList())
        {
            held.Forget(now - Kept);
            if (held.Rows.Count == 0)
                _tenants.Remove(tenant);
        }
    }

    private sealed class TenantRows
    {
        private readonly Queue<(Guid Row, long Sequence, DateTimeOffset At)> _order = new();

        public Dictionary<Guid, RowNote> Rows { get; } = [];

        public void Note(Guid row, long writer, long sequence, DateTimeOffset now)
        {
            if (!Rows.TryGetValue(row, out var note))
                Rows[row] = note = new RowNote();
            note.By(writer, sequence);
            _order.Enqueue((row, sequence, now));
            if (_order.Count > NotesPerTenant)
                ForgetOldest();
        }

        public void Forget(DateTimeOffset before)
        {
            while (_order.TryPeek(out var oldest) && oldest.At < before)
                ForgetOldest();
        }

        private void ForgetOldest()
        {
            var (row, sequence, _) = _order.Dequeue();
            if (Rows.TryGetValue(row, out var note) && note.Last == sequence)
                Rows.Remove(row);
        }
    }

    private sealed class RowNote
    {
        private long _writer;
        private long _lastByAnother;

        public long Last { get; private set; }

        public string? Document { get; set; }

        public long ToldAt { get; set; }

        public void By(long writer, long sequence)
        {
            if (writer != _writer)
                _lastByAnother = Last;
            (_writer, Last) = (writer, sequence);
        }

        /// <summary>The latest note by a writer other than <paramref name="writer"/>, or 0.</summary>
        public long LastNotBy(long writer) => _writer == writer ? _lastByAnother : Last;
    }
}
