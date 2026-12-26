using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>The other rows a save made canonical or secondary (<see cref="GlucoseStreamFlags"/>).</summary>
public sealed class StreamFlips
{
    private readonly List<Guid> _promoted = [];
    private readonly HashSet<Guid> _demoted = [];

    public IReadOnlyCollection<Guid> Promoted => _promoted;

    /// <summary>
    /// The rows that were canonical until this save, so clients hold them. A copy competes with its own group until it is
    /// linked, so the linking can make such a row canonical again.
    /// </summary>
    public IReadOnlyCollection<Guid> Demoted => _demoted;

    public void Clear()
    {
        _promoted.Clear();
        _demoted.Clear();
    }

    internal void Take(GlucoseStreamFlags.Flipped flipped)
    {
        _promoted.AddRange(flipped.Promoted);
        _demoted.UnionWith(flipped.Demoted);
    }
}
