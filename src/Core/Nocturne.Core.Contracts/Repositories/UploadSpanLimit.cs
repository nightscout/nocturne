using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>
/// The categories of stored spans that the app whose activities or treatments are being uploaded may write. An upload
/// names a span by the id it sent, whatever the span is stored as by now, so the store leaves one of another category
/// as it is and says so (<see cref="StateSpanUpsert.Kept"/>), and writes the rest of the upload.
/// </summary>
/// <remarks>
/// Ambient because an upload runs through every activity and treatment service, decomposer and fold down to the span
/// store, and one of them that did not pass the limit on would lift it. Opened where the caller's scopes are known: the
/// v1 and v3 write actions and the legacy socket. Connectors, pulls and imports write for no caller and open none.
/// <para>
/// A pump mode span is not limited: no activity or treatment is stored as one, so it comes from a fold, under a key of
/// Nocturne's own (<see cref="PumpSuspensionSpanKeys"/>).
/// </para>
/// </remarks>
public static class UploadSpanLimit
{
    private static readonly AsyncLocal<IReadOnlySet<StateSpanCategory>?> Current = new();

    /// <summary>The categories the upload under way may write, or null when nothing limits it.</summary>
    public static IReadOnlySet<StateSpanCategory>? Writable => Current.Value;

    /// <summary>Limits the uploads under way to <paramref name="writable"/> until disposed.</summary>
    public static IDisposable Open(IReadOnlySet<StateSpanCategory> writable)
    {
        var prior = Current.Value;
        Current.Value = writable;
        return new Closer(prior);
    }

    private sealed class Closer(IReadOnlySet<StateSpanCategory>? prior) : IDisposable
    {
        public void Dispose() => Current.Value = prior;
    }
}
