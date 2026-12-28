namespace Nocturne.Core.Models;

/// <summary>
/// The later or earlier of two <see cref="DateTime"/>, <see cref="DateTimeOffset"/> or <see cref="DateOnly"/>
/// bounds, and the longer or shorter of two <see cref="TimeSpan"/> lengths. A null bound is no
/// bound: with one null, the other stands, and with both null the result is null.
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

    public static DateTimeOffset? Later(DateTimeOffset? a, DateTimeOffset? b) =>
        a is { } x && b is { } y ? Later(x, y) : a ?? b;

    public static DateTimeOffset? Earlier(DateTimeOffset? a, DateTimeOffset? b) =>
        a is { } x && b is { } y ? Earlier(x, y) : a ?? b;

    public static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    public static DateTimeOffset Earlier(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    public static DateTimeOffset Later(DateTimeOffset value, DateTimeOffset? floor) =>
        Later((DateTimeOffset?)value, floor) ?? value;

    public static DateTimeOffset Earlier(DateTimeOffset value, DateTimeOffset? ceiling) =>
        Earlier((DateTimeOffset?)value, ceiling) ?? value;

    public static DateOnly? Later(DateOnly? a, DateOnly? b) =>
        a is { } x && b is { } y ? Later(x, y) : a ?? b;

    public static DateOnly Later(DateOnly a, DateOnly b) => a > b ? a : b;

    public static DateOnly Earlier(DateOnly a, DateOnly b) => a < b ? a : b;

    public static TimeSpan Longer(TimeSpan a, TimeSpan b) => a > b ? a : b;

    public static TimeSpan Shorter(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
