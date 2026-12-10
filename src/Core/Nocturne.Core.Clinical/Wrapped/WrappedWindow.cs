namespace Nocturne.Core.Clinical.Wrapped;

/// <summary>
/// The local dates a Wrapped story covers, both inclusive: 1 January to today for a year to date,
/// or the whole calendar year once it is final. Day indexes count from <see cref="From"/>.
/// </summary>
public sealed record WrappedWindow(DateOnly From, DateOnly To)
{
    public int DayCount => To.DayNumber - From.DayNumber + 1;

    public DateOnly DateOf(int day) => From.AddDays(day);
}

/// <summary>
/// The person's typical sleep, in local minutes of the day. <see cref="AsleepFromMinute"/> is
/// usually after <see cref="AsleepToMinute"/>: the window crosses midnight.
/// </summary>
public sealed record WrappedSleepWindow(int AsleepFromMinute, int AsleepToMinute)
{
    /// <summary>Whether the hour that starts at <paramref name="hour"/>:00 starts inside the window.</summary>
    public bool ContainsHour(int hour)
    {
        var minute = hour * 60;
        return AsleepFromMinute <= AsleepToMinute
            ? minute >= AsleepFromMinute && minute < AsleepToMinute
            : minute >= AsleepFromMinute || minute < AsleepToMinute;
    }
}
