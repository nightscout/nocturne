namespace Nocturne.Core.Models.Authorization;

/// <summary>An edit of a stored set of permissions or roles, made from an earlier read of it.</summary>
public static class PermissionEdit
{
    /// <summary>
    /// <paramref name="wanted"/> when <paramref name="current"/> still holds what the editor read;
    /// otherwise <paramref name="current"/> with only the editor's own additions and removals applied. A
    /// caller judged on the change they asked for then writes no other: a permission someone removed
    /// after the read stays removed, and one someone added stays.
    /// </summary>
    /// <remarks>
    /// A category is given as every level up to the one chosen, and a wider level gives the narrower ones by itself. So a
    /// level the editor takes away goes together with each wider one of its category, which would still give it, and a
    /// level they choose is stored with the narrower ones they left on.
    /// </remarks>
    /// <param name="current">What is stored, read under the lock the write holds.</param>
    /// <param name="read">What the editor saw, or what was stored when the edit was judged.</param>
    /// <param name="wanted">The whole set the editor asked for.</param>
    public static IReadOnlyList<string> Onto(
        IReadOnlyList<string> current, IReadOnlyList<string> read, IReadOnlyList<string> wanted)
    {
        if (read.ToHashSet().SetEquals(current))
            return wanted;

        var removed = read.Except(wanted).ToList();
        var taken = current.Except(wanted).Where(held => removed.Any(level => GivesLevel(held, level))).ToList();
        var chosen = wanted.Except(read).Concat(taken).ToList();
        return [.. current.Except(taken).Union(wanted.Where(level => chosen.Any(wider => GivesLevel(wider, level))))];
    }

    /// <summary><see cref="Onto"/> for role ids, which give nothing of one another.</summary>
    public static IReadOnlyList<Guid> RolesOnto(IReadOnlyList<Guid> current, IReadOnlyList<Guid> read, IReadOnlyList<Guid> wanted) =>
        read.ToHashSet().SetEquals(current)
            ? wanted
            : [.. current.Except(read.Except(wanted)).Union(wanted.Except(read))];

    private static bool GivesLevel(string held, string level) =>
        CategoryOf(held) == CategoryOf(level) && Scope.Satisfies(held, level);

    private static string CategoryOf(string permission) => permission.Split('.')[0];
}
