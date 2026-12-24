namespace Nocturne.API.Services.Realtime;

/// <summary>How clients were told of a record since a write began.</summary>
internal enum Telling
{
    /// <summary>In no document a write created since.</summary>
    Unknown,

    /// <summary>In the document asked about.</summary>
    Here,

    /// <summary>In the document asked about, whose create another write is about to send.</summary>
    Coming,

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
/// notes, one for each time a write notes a row. A legacy upload notes each of its rows twice, with its V4 events and
/// with its treatment events, and a temp basal's document once, so a write that overlaps a live batch of about a third of
/// that many rows can miss a note. A backfill sends nothing to a client and is not noted.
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
    /// How clients were told, after <paramref name="since"/>, of the record whose copies are
    /// <paramref name="rows"/>. When it is to be created in <paramref name="document"/>, because
    /// <paramref name="creates"/> says so or it moved there, that is kept in the same step, so of two writers one
    /// creates it.
    /// </summary>
    /// <param name="tenant">The tenant of the rows.</param>
    /// <param name="writer">The asking writer. A create it is to send is on its way until <see cref="Sent"/>.</param>
    /// <param name="since">When the asking write began.</param>
    /// <param name="rows">The copies.</param>
    /// <param name="document">The id of the document the write is to send the record in.</param>
    /// <param name="sent">The documents the write sends together.</param>
    /// <param name="creates">Whether the write creates the document.</param>
    public Telling Tell(
        Guid tenant, long writer, long since, IReadOnlyCollection<Guid> rows, string document, IReadOnlySet<string> sent, bool creates)
    {
        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenant, out var held))
                return Telling.Unknown;

            var notes = rows.Select(row => held.Rows.GetValueOrDefault(row)).OfType<RowNote>().ToList();
            if (notes.Any(note => note.Document == document && note.Sender is { } sender && sender != writer))
                return Telling.Coming;

            var told = notes.Where(note => note.ToldAt > since).Select(note => note.Document!).ToHashSet();
            var telling = told.Count == 0 ? Telling.Unknown
                : told.Contains(document) ? Telling.Here
                : told.All(sent.Contains) ? Telling.Moved
                : Telling.Elsewhere;
            if (telling == Telling.Moved || (telling == Telling.Unknown && creates))
            {
                var now = ++_sequence;
                foreach (var note in notes)
                    (note.Document, note.ToldAt, note.Sender) = (document, now, writer);
            }
            else if (telling == Telling.Here && creates)
            {
                // A writer that began since the create, and stored the record in a row of its own, is to find it too.
                var now = ++_sequence;
                foreach (var note in notes.Where(note => note.Document is null || note.Document == document))
                    (note.Document, note.ToldAt) = (document, now);
            }

            return telling;
        }
    }

    /// <summary>Notes that the creates of <paramref name="writer"/> are sent, or failed.</summary>
    public void Sent(Guid tenant, long writer, IReadOnlySet<string> documents)
    {
        if (documents.Count == 0)
            return;

        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenant, out var held))
                return;

            foreach (var note in held.Rows.Values.Where(note =>
                note.Sender == writer && note.Document is { } document && documents.Contains(document)))
                note.Sender = null;
        }
    }

    /// <summary>
    /// Forgets that <paramref name="documents"/> were created, once <paramref name="writer"/> told clients of their delete:
    /// a record one held is in no document, whichever copy of it is still stored. A create another write has yet to send
    /// comes after that delete, so its document is kept.
    /// </summary>
    public void Forget(Guid tenant, long writer, IReadOnlySet<string> documents)
    {
        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenant, out var held))
                return;

            foreach (var note in held.Rows.Values.Where(note =>
                note.Document is { } document && documents.Contains(document) && (note.Sender ?? writer) == writer))
                (note.Document, note.ToldAt, note.Sender) = (null, 0, null);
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

        /// <summary>The writer about to send the create of <see cref="Document"/>, until it has.</summary>
        public long? Sender { get; set; }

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
