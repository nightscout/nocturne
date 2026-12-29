namespace Nocturne.Core.Models.Authorization;

/// <summary>An edit of a stored set of permissions or roles, made from an earlier read of it.</summary>
public static class PermissionEdit
{
    /// <summary>
    /// <paramref name="wanted"/> when <paramref name="current"/> still holds what the editor read;
    /// otherwise <paramref name="current"/> with only the editor's own additions and removals applied. A
    /// caller judged on the change they asked for then writes no other: an item someone removed
    /// after the read stays removed, and one someone added stays.
    /// </summary>
    /// <param name="current">What is stored, read under the lock the write holds.</param>
    /// <param name="read">What the editor saw, or what was stored when the edit was judged.</param>
    /// <param name="wanted">The whole set the editor asked for.</param>
    public static IReadOnlyList<T> Onto<T>(
        IReadOnlyList<T> current, IReadOnlyList<T> read, IReadOnlyList<T> wanted) =>
        read.ToHashSet().SetEquals(current)
            ? wanted
            : [.. current.Except(read.Except(wanted)).Union(wanted.Except(read))];
}
