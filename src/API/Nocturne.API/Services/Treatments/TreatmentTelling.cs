using System.Collections.Concurrent;
using Nocturne.API.Services.Realtime;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Who tells v1 and v3 clients of the treatment records a scope writes. By default
/// <see cref="TreatmentRecordAnnouncer"/> does, of each write as the repositories report it. A writer that tells of its
/// own write says so for as long as it runs (<see cref="ByTheWriter"/>), and a connector's sync says what it is
/// (<see cref="OfASync"/>).
/// </summary>
internal sealed class TreatmentTelling(OverlappingWrites? overlapping = null)
{
    private int _byTheWriter;
    private int _ofASync;
    private ConcurrentQueue<Func<Task>>? _held;

    public bool IsByTheWriter => _byTheWriter > 0;

    public bool IsOfASync => _ofASync > 0;

    /// <summary><see cref="OverlappingWrites.Begin"/> of the sync's publish under way, or null.</summary>
    public long? SyncBegan { get; private set; }

    public IDisposable ByTheWriter()
    {
        _byTheWriter++;
        return new Closer(() => _byTheWriter--);
    }

    public IDisposable OfASync()
    {
        if (_ofASync++ == 0)
            SyncBegan = overlapping?.Begin();
        return new Closer(() =>
        {
            if (--_ofASync == 0)
                SyncBegan = null;
        });
    }

    /// <summary>
    /// Runs <paramref name="write"/>, which stores a treatment as records of several types, and tells of it once it has
    /// ended: told of table by table, a dose would be sent without the note or the foods stored after it.
    /// </summary>
    public async Task<T> TogetherAsync<T>(Func<Task<T>> write)
    {
        var held = _held = [];
        try
        {
            return await write();
        }
        finally
        {
            _held = null;
            foreach (var tell in held)
                await tell();
        }
    }

    /// <summary>Whether <paramref name="tell"/> waits for the end of a <see cref="TogetherAsync{T}"/> under way.</summary>
    public bool Holds(Func<Task> tell)
    {
        _held?.Enqueue(tell);
        return _held is not null;
    }

    private sealed class Closer(Action close) : IDisposable
    {
        private Action? _close = close;

        public void Dispose() => Interlocked.Exchange(ref _close, null)?.Invoke();
    }
}
