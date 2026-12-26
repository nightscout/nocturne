using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>
/// The categories of stored spans that the app whose activities, treatments or device statuses are being uploaded may
/// write. An upload names a span by the id it sent, or a fold by the key it makes of the record, whatever the span is
/// stored as by now. The store leaves one of another category as it is and says so (<see cref="StateSpanUpsert.Kept"/>),
/// and writes the rest of the upload.
/// </summary>
/// <remarks>
/// Ambient because an upload runs through every service, decomposer and fold down to the span store, and one of them
/// that did not pass the limit on would lift it. Opened where the caller's scopes are known: the v1 and v3 write actions,
/// the v4 pump snapshots and the legacy socket. Connectors, pulls, imports and jobs write for no caller and open none.
/// <para>
/// A span still stored in the category that is sent is not limited. The upload was let in for the record it sends, and
/// a fold makes spans that the scope of that record does not name: a pump mode of a treatment, an override of a status.
/// A status whose id names the override of a treatment is limited.
/// </para>
/// <para>
/// A span under the key of a fold (<see cref="PumpModeSpanKeys.IsOfAFold"/>) in another category is one a person moved.
/// With no caller, nobody holds the scope to write over it, so it is kept for connectors, jobs, deletes and restores too.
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
