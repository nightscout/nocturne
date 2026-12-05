using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.ConnectorPublishing;

/// <summary>
/// How a stored row takes the time its source now reads for its record: the times and the offset move to
/// the record's, and nothing else the row holds changes. <see cref="Connectors.Tandem.TandemRedate"/> and a
/// sync's re-date (<see cref="ConnectorPublisherBase"/>) both move rows by it.
/// </summary>
internal static class StoredRedate
{
    /// <returns>Whether <paramref name="stored"/> moved.</returns>
    public static bool Record<T>(T stored, T mapped) where T : IV4Record
    {
        if (stored.Timestamp == mapped.Timestamp && stored.UtcOffset == mapped.UtcOffset)
            return false;

        stored.Timestamp = mapped.Timestamp;
        stored.UtcOffset = mapped.UtcOffset;
        return true;
    }

    /// <summary>
    /// <see cref="Record{T}"/> for a span, with its end. The origin follows the record's, to be settled
    /// again for the new start (<see cref="ReportedTempBasals.SettleAsync"/>). With <paramref name="keepEnd"/>
    /// the stored end stays, because what ends the span lies beyond the events read.
    /// </summary>
    /// <returns>Whether <paramref name="stored"/> moved.</returns>
    public static bool Span(TempBasal stored, TempBasal span, bool keepEnd)
    {
        var end = keepEnd ? stored.EndTimestamp : span.EndTimestamp;
        if (stored.StartTimestamp == span.StartTimestamp && stored.EndTimestamp == end && stored.UtcOffset == span.UtcOffset)
            return false;

        stored.StartTimestamp = span.StartTimestamp;
        stored.EndTimestamp = end;
        stored.UtcOffset = span.UtcOffset;
        stored.Origin = span.Origin;
        return true;
    }
}
