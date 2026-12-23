using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.V4;

/// <summary>Reads pump snapshots as the transitions <see cref="PumpModeSpanClock"/> orders.</summary>
internal static class PumpStatusTransitions
{
    /// <summary>
    /// A snapshot's transition: the pump's own clock, else the ingestion timestamp, judged against when the
    /// server stored the snapshot. The ingestion timestamp is the time the source dated the status, which
    /// orders it.
    /// </summary>
    public static PumpModeSpanClock.Transition TransitionOf(PumpSnapshot snapshot) =>
        new(UploaderTimestamp.ParseUtcDateTime(snapshot.Clock) ?? snapshot.Timestamp, snapshot.CreatedAt, snapshot.Timestamp);

    /// <summary>
    /// The end of a suspension that expired. A pump clock that ran ahead when the pump last said suspended does not
    /// put that status later than it was sent.
    /// </summary>
    public static PumpModeSpanClock.Transition TransitionOf(ReportedSuspensions.Expiry expiry)
    {
        var suspended = TransitionOf(expiry.Status);
        return TransitionOf(expiry.First) with { SuspendedAt = TimeBounds.Earlier(suspended.At, suspended.SentAt ?? suspended.At) };
    }

    /// <summary>The id of the snapshot whose transition opened <paramref name="span"/>, read off its key.</summary>
    public static Guid? OpenerId(StateSpan span)
    {
        var key = span.OriginalId;
        var id = key?.StartsWith(PumpSuspensionSpanKeys.StatusPrefix, StringComparison.Ordinal) == true
                ? key[PumpSuspensionSpanKeys.StatusPrefix.Length..]
            : key?.StartsWith(PumpModeSpanKeys.Prefix, StringComparison.Ordinal) == true ? key[PumpModeSpanKeys.Prefix.Length..]
            : null;
        return Guid.TryParse(id, out var opener) ? opener : null;
    }
}
