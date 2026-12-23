using Nocturne.Core.Models;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The treatments a pull read and left out of those it hands on: its write-back echoes, and those it has nothing to
/// write of, such as an unchanged one. The source still serves them, so a batch written while a scope is open removes
/// none of their records for being a copy of what it drops. Ambient, so that the service, the store and the decomposer
/// between the publisher and the batch do not each pass it on.
/// </summary>
internal static class LeftOutTreatments
{
    private static readonly AsyncLocal<Scope?> Current = new();

    /// <summary>Names the treatments, beside those an enclosing scope names, until the scope is disposed.</summary>
    /// <param name="echoes">The write-back echoes, under the ids their records are stored under.</param>
    /// <param name="unchanged">Those the source has not changed, under the ids they are stored under.</param>
    /// <param name="unwritten">The others, under the ids they are stored under.</param>
    public static IDisposable Open(
        IEnumerable<Treatment> echoes, IEnumerable<Treatment> unchanged, IEnumerable<Treatment> unwritten)
    {
        var prior = Current.Value;
        Current.Value = new Scope(
            [.. echoes, .. prior?.Echoes ?? []],
            [.. unchanged, .. prior?.Unchanged ?? []],
            [.. unwritten, .. prior?.Unwritten ?? []]);
        return new Closer(prior);
    }

    /// <summary>The write-back echoes left out, each of whose records stands whole.</summary>
    public static IReadOnlyList<Treatment> Echoes => Current.Value?.Echoes ?? [];

    /// <summary>The treatments left out as unchanged, each of whose records stands whole, whatever type it was edited to.</summary>
    public static IReadOnlyList<Treatment> Unchanged => Current.Value?.Unchanged ?? [];

    /// <summary>The other treatments left out, each of which names only the records it still describes.</summary>
    public static IReadOnlyList<Treatment> Unwritten => Current.Value?.Unwritten ?? [];

    private sealed record Scope(
        IReadOnlyList<Treatment> Echoes, IReadOnlyList<Treatment> Unchanged, IReadOnlyList<Treatment> Unwritten);

    private sealed class Closer(Scope? prior) : IDisposable
    {
        public void Dispose() => Current.Value = prior;
    }
}
