namespace Nocturne.Core.Models;

/// <summary>
/// The later or earlier of two <see cref="DateTime"/> bounds. A null bound is no bound: with one
/// null, the other stands, and with both null the result is null.
/// </summary>
public static class TimeBounds
{
    public static DateTime? Later(DateTime? a, DateTime? b) =>
        a is { } x && b is { } y ? Later(x, y) : a ?? b;

    public static DateTime? Earlier(DateTime? a, DateTime? b) =>
        a is { } x && b is { } y ? Earlier(x, y) : a ?? b;

    public static DateTime Later(DateTime a, DateTime b) => a > b ? a : b;

    public static DateTime Earlier(DateTime a, DateTime b) => a < b ? a : b;

    public static DateTime Later(DateTime value, DateTime? floor) => Later((DateTime?)value, floor) ?? value;

    public static DateTime Earlier(DateTime value, DateTime? ceiling) => Earlier((DateTime?)value, ceiling) ?? value;
}
