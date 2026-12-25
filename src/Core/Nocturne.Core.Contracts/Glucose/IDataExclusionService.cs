using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Glucose;

/// <summary>
/// Writes <see cref="StateSpanCategory.DataExclusion"/> spans: time whose readings statistics leave out as missing
/// data. An accepted compression low and a person's mark of inaccurate readings are both written here.
/// </summary>
public interface IDataExclusionService
{
    /// <summary>Writes a span over [<paramref name="startMills"/>, <paramref name="endMills"/>).</summary>
    /// <exception cref="ArgumentException">The end is not after the start.</exception>
    Task<StateSpan> MarkAsync(
        DataExclusionState state,
        long startMills,
        long endMills,
        string source,
        WriteOrigin origin,
        IReadOnlyDictionary<string, object>? metadata = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves a <see cref="DataExclusionState.UserMarked"/> span to [<paramref name="startMills"/>,
    /// <paramref name="endMills"/>). Null when no such span has the id: a span of another state is not a person's
    /// mark, so it is not found.
    /// </summary>
    /// <exception cref="ArgumentException">The end is not after the start.</exception>
    Task<StateSpan?> UpdateMarkAsync(string id, long startMills, long endMills, WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>Deletes a <see cref="DataExclusionState.UserMarked"/> span; false when no such span has the id.</summary>
    Task<bool> DeleteMarkAsync(string id, WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives a span of any state that has no end the end <paramref name="endMills"/>. Null when no span with no end
    /// has the id.
    /// </summary>
    /// <exception cref="StateSpanEndsBeforeStartException">The end is not after the span's start.</exception>
    Task<StateSpan?> EndOpenAsync(string id, long endMills, WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>Deletes a span of any state that has no end; false when no such span has the id.</summary>
    Task<bool> DeleteOpenAsync(string id, WriteOrigin origin, CancellationToken cancellationToken = default);
}
