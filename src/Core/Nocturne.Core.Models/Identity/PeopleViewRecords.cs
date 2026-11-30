using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Identity;

/// <summary>How the People page shows a person: their figures now, or over a review period.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PeopleLens>))]
public enum PeopleLens
{
    Now,

    Review,
}

/// <summary>
/// The columns the People page's table can show beside the person: the Now lens's, then the Review lens's. Each shows
/// figures the overview or the review read already holds, so a choice of columns changes no read, except
/// <see cref="Goals"/>: the overview reads each person's goals only while it is shown.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<PeopleColumn>))]
public enum PeopleColumn
{
    /// <summary>The newest reading, its trend and its change.</summary>
    Glucose,

    /// <summary>The time since the newest reading.</summary>
    ReadingAge,

    /// <summary>The readings of the last 3 hours, as a trace.</summary>
    RecentGlucose,

    /// <summary>The active alerts.</summary>
    Alerts,

    /// <summary>Insulin on board.</summary>
    Iob,

    /// <summary>Carbs on board.</summary>
    Cob,

    Reservoir,

    PumpBattery,

    /// <summary>The active trackers.</summary>
    Trackers,

    /// <summary>The percent of the review period in each glucose range.</summary>
    TimeInRanges,

    /// <summary>The percent of the review period below the target range, and very low.</summary>
    TimeBelow,

    /// <summary>The percent of the review period above the target range, and very high.</summary>
    TimeAbove,

    /// <summary>Time in range less that of the period before, in points.</summary>
    TimeInRangeChange,

    /// <summary>How many of the person's goals are met, each judged over its own days rather than the review period.</summary>
    Goals,

    /// <summary>The glucose percentiles of each hour of the day.</summary>
    HourlyProfile,

    Gmi,

    Cv,

    /// <summary>The Glycemia Risk Index of the review period.</summary>
    Gri,

    /// <summary>The percent of the review period the sensor was worn.</summary>
    Wear,
}

/// <summary>The columns of each lens.</summary>
public static class PeopleColumns
{
    public static readonly IReadOnlySet<PeopleColumn> Now = new HashSet<PeopleColumn>
    {
        PeopleColumn.Glucose,
        PeopleColumn.ReadingAge,
        PeopleColumn.RecentGlucose,
        PeopleColumn.Alerts,
        PeopleColumn.Iob,
        PeopleColumn.Cob,
        PeopleColumn.Reservoir,
        PeopleColumn.PumpBattery,
        PeopleColumn.Trackers,
    };

    public static readonly IReadOnlySet<PeopleColumn> Review = new HashSet<PeopleColumn>
    {
        PeopleColumn.TimeInRanges,
        PeopleColumn.TimeBelow,
        PeopleColumn.TimeAbove,
        PeopleColumn.TimeInRangeChange,
        PeopleColumn.Goals,
        PeopleColumn.HourlyProfile,
        PeopleColumn.Gmi,
        PeopleColumn.Cv,
        PeopleColumn.Gri,
        PeopleColumn.Wear,
    };

    public static IReadOnlySet<PeopleColumn> Of(PeopleLens lens) => lens == PeopleLens.Review ? Review : Now;
}

/// <summary>A viewer's saved slice of the people they follow, which only that viewer sees.</summary>
/// <param name="Position">Its place in the viewer's order, from 0.</param>
/// <param name="ReviewDays">For the Review lens, the period it opens on: 14, 30 or 90 days; null for the Now lens.</param>
/// <param name="Columns">
/// The columns of its lens the table shows, each once (<see cref="PeopleColumns.Of"/>); null for the columns the page
/// shows a lens with when none are chosen.
/// </param>
public sealed record PeopleView(
    Guid Id,
    string Name,
    int Position,
    PeopleQuery Query,
    PeopleLens Lens,
    int? ReviewDays,
    IReadOnlyList<PeopleColumn>? Columns,
    DateTime CreatedAt,
    DateTime UpdatedAt);

/// <summary>A view as it is created or changed.</summary>
public sealed record PeopleViewDraft(
    string Name, PeopleQuery Query, PeopleLens Lens, int? ReviewDays, IReadOnlyList<PeopleColumn>? Columns = null);

public static class PeopleViewLimits
{
    /// <summary>The most views one viewer may hold.</summary>
    public const int PerViewer = 20;

    public const int NameLength = 100;
}

/// <summary>What a write of a viewer's view found.</summary>
public enum PeopleViewChange
{
    Changed,

    /// <summary>The viewer holds no such view.</summary>
    NotFound,

    /// <summary>Another view of the viewer's has the name, ignoring case.</summary>
    NameTaken,

    /// <summary>The viewer already holds <see cref="PeopleViewLimits.PerViewer"/> views.</summary>
    LimitReached,

    /// <summary>A reorder that does not name each of the viewer's views exactly once.</summary>
    OrderMismatch,
}

/// <summary>A write of a viewer's view, and the view as written when <see cref="Change"/> is changed.</summary>
public sealed record PeopleViewWrite(PeopleViewChange Change, PeopleView? View);
