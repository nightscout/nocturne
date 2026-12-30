using Nocturne.API.Services.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Health;

/// <summary>The decomposition of a batch of activities, with what each activity wrote.</summary>
public sealed class ActivityDecomposition : GroupedDecomposition
{
    private readonly HashSet<int> _deletedByUser = [];

    private readonly HashSet<int> _refusedMoves = [];

    /// <summary>
    /// Whether the activity at <paramref name="index"/> was not written: the user deleted it, or the history clamp refused
    /// it (<see cref="HistoryClampRefusalException"/>).
    /// </summary>
    public bool IsLeftOut(int index) => _deletedByUser.Contains(index) || _refusedMoves.Contains(index);

    /// <summary>Whether the history clamp refused an activity.</summary>
    public bool RefusedAMove => _refusedMoves.Count > 0;

    internal void RefusedMove(int index) => _refusedMoves.Add(index);

    internal void DeletedByUser(int index)
    {
        if (_deletedByUser.Add(index))
            SkippedDeleted++;
    }
}
