namespace Nocturne.Core.Models.Services;

/// <summary>A connector that reads local clock time through the tenant's time zone history under its stored settings.</summary>
/// <param name="ConnectorId">The id a sync trigger dispatches on.</param>
/// <param name="DisplayName">The connector's brand name.</param>
/// <param name="RecorrectFrom">Where a re-correction of its imported data starts.</param>
public sealed record ConnectorTimelineReader(string ConnectorId, string DisplayName, DateTime RecorrectFrom);
