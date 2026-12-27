namespace Nocturne.Connectors.Tandem.Models;

/// <summary>
/// The syncs in a row that left a pump-logs window a read asked for unanswered. A window the source never
/// answers would hold the read for good, so after <see cref="Limit"/> of them over <see cref="MinimumSpan"/>
/// the read gives it up.
/// </summary>
/// <param name="Id">What the window was asked for: an exercise's id, or the first day of a window of the main read or of a piece of the owed history.</param>
/// <param name="Count">How many syncs.</param>
/// <param name="FirstAt">
/// When the first of them failed, or <c>null</c> for a count stored before it was kept: its span then starts
/// at the next failure.
/// </param>
public sealed record TandemFailedSyncs(string Id, int Count, DateTime? FirstAt = null)
{
    /// <summary>How many syncs in a row may leave the window unanswered before the read gives it up.</summary>
    public const int Limit = 5;

    /// <summary>
    /// How long the window must have gone unanswered as well before the read gives it up. Syncs come every few
    /// minutes, so a count alone would drop the window over a source outage of under an hour; over a day, an
    /// outage shorter than that never drops data, and a window the source never answers is still passed.
    /// </summary>
    public static readonly TimeSpan MinimumSpan = TimeSpan.FromHours(24);

    /// <summary>The count once one more sync, at <paramref name="now"/>, left the window asked for <paramref name="id"/> unanswered.</summary>
    public static TandemFailedSyncs After(TandemFailedSyncs? earlier, string id, DateTime now) =>
        earlier?.Id == id ? new(id, earlier.Count + 1, earlier.FirstAt ?? now) : new(id, 1, now);

    /// <summary>Whether the read gives the window up at <paramref name="now"/>.</summary>
    public bool GivesUpAt(DateTime now) => Count >= Limit && now - FirstAt >= MinimumSpan;
}
