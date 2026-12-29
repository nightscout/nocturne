using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The stored extended part (<see cref="TempBasal.ExtendedBolusRate"/>) that each treatment of a write under way reaches
/// under another legacy id than the one it is written under, by that id: a dose added to an upload since is served with
/// the upload's extended part. The write changes that row, or deletes it when an edit leaves the part out. One stored
/// beside it would count the insulin twice. The row keeps its legacy id, by which its source sends it again. Ambient, as a
/// store above the decomposer resolves the ids.
/// </summary>
internal static class ExtendedPartScope
{
    private static readonly AsyncLocal<IReadOnlyDictionary<string, TempBasal>?> Current = new();

    /// <summary>
    /// Names <paramref name="parts"/> until the scope is disposed. A write inside another that names none keeps those of
    /// the outer one, which has settled the ids.
    /// </summary>
    public static IDisposable Open(IReadOnlyDictionary<string, TempBasal> parts)
    {
        var prior = Current.Value;
        if (parts.Count > 0)
            Current.Value = parts;
        return new Closer(prior);
    }

    /// <summary>The extended part the treatment <paramref name="id"/> reaches, or <c>null</c>.</summary>
    public static TempBasal? Of(string? id) => id is null ? null : Current.Value?.GetValueOrDefault(id);

    private sealed class Closer(IReadOnlyDictionary<string, TempBasal>? prior) : IDisposable
    {
        public void Dispose() => Current.Value = prior;
    }
}
