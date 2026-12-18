namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// Marks the writes under way as live (<c>WriteOrigin.Live</c>), so every
/// <see cref="IWriteBackTracked"/> row they insert or modify is saved with
/// <see cref="IWriteBackTracked.WrittenLive"/> set, except a row recorded as a pull
/// (<see cref="RecordPull"/>). Ambient for the reason
/// <see cref="Services.UpstreamFingerprintScope"/> is: the origin is a repository parameter, and the rows are
/// saved by the context those repositories create.
/// </summary>
public static class LiveWriteScope
{
    private static readonly AsyncLocal<State?> Current = new();

    internal static bool IsOpen => Current.Value is { Live: true };

    /// <summary>Opens the scope when <paramref name="live"/>, and closes it for the write otherwise.</summary>
    public static IDisposable Open(bool live)
    {
        var prior = Current.Value;
        Current.Value = new State(live);
        return new Closer(prior);
    }

    /// <summary>
    /// Records that the write under way puts a document the Nightscout connector pulled onto the stored row
    /// <paramref name="entity"/>. Write-back sends no pulled document, and the row may keep another uploader's
    /// source, which would otherwise say it does.
    /// </summary>
    internal static void RecordPull(object entity)
    {
        if (entity is IWriteBackTracked row)
            Current.Value?.Pulled.Add(row.Id);
    }

    /// <summary>Whether <see cref="RecordPull"/> recorded the row with this id in the write under way.</summary>
    internal static bool IsPull(Guid rowId) => Current.Value?.Pulled.Contains(rowId) == true;

    private sealed record State(bool Live)
    {
        public HashSet<Guid> Pulled { get; } = [];
    }

    private sealed class Closer(State? prior) : IDisposable
    {
        public void Dispose() => Current.Value = prior;
    }
}
