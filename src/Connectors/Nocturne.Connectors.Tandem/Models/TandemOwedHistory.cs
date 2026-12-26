using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Tandem.Models;

/// <summary>
/// The stretch of a pump's log that a person's sync left out: the days between the resume point and the start it was
/// asked for, and those of a window that was not answered. The resume point lies past the stretch, so the scheduled
/// syncs read it from here, one piece each and the newest first.
/// </summary>
/// <param name="From">Where the stretch starts.</param>
/// <param name="To">Where it ends: each piece read moves it down.</param>
/// <param name="Unanswered">The syncs in a row that left the piece at <paramref name="To"/> unanswered.</param>
public sealed record TandemOwedHistory(DateTime From, DateTime To, TandemFailedSyncs? Unanswered = null)
{
    /// <summary>
    /// How far below <see cref="To"/> a piece starts. A bounded read covers the whole days of both its ends and
    /// one day either side, so this is the longest piece that takes one request.
    /// </summary>
    private const int PieceDays = TandemConstants.PumpLogsWindowDays - 3;

    /// <summary>The vendor-state key a pump's owed history is kept under.</summary>
    public static string StateKey(string deviceAssignmentId) => $"owed:{deviceAssignmentId}";

    /// <summary>The smallest stretch covering this and <paramref name="other"/>.</summary>
    public TandemOwedHistory Hull(TandemOwedHistory? other) =>
        other is null ? this : new(TimeBounds.Earlier(From, other.From), TimeBounds.Later(To, other.To));

    /// <summary>The newest piece one sync reads.</summary>
    public (DateTime From, DateTime To) Piece => (TimeBounds.Later(From, To.Date.AddDays(-PieceDays)), To);

    /// <summary>What is left of the stretch once everything from <paramref name="from"/> to its end is stored, or <c>null</c> when nothing is.</summary>
    public TandemOwedHistory? Below(DateTime from) =>
        from <= From ? null : from >= To ? this : new(From, from);
}
