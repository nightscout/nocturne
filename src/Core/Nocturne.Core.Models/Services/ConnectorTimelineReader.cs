namespace Nocturne.Core.Models.Services;

/// <summary>A connector that reads local clock time through the tenant's time zone history under its stored settings.</summary>
/// <param name="ConnectorId">The id a sync trigger dispatches on.</param>
/// <param name="DisplayName">The connector's brand name.</param>
/// <param name="RecorrectFrom">Where a re-correction of its imported data starts.</param>
public sealed record ConnectorTimelineReader(string ConnectorId, string DisplayName, DateTime RecorrectFrom)
{
    /// <summary>
    /// The time before which a re-correction leaves stored data as it is, but a connector can read up to two
    /// days more to cover its clock's offset. Null when <see cref="RecorrectFrom"/> covers all of it: no record
    /// is stored from before the Unix epoch.
    /// </summary>
    public DateTime? LeavesDataBefore => RecorrectFrom > DateTime.UnixEpoch ? RecorrectFrom : null;
}
