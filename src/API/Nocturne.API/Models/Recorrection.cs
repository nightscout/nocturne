using System.Text.Json.Serialization;

namespace Nocturne.API.Models;

/// <summary>The re-import of the connected sources after a change to the time zone history that was started last.</summary>
/// <param name="IsRunning">Whether it still runs or waits to run. No other can start until it ends.</param>
/// <param name="StartedAt">When a person started it, or null when none was ever started.</param>
/// <param name="Outcomes">How far each connector is, in the order they are re-imported.</param>
/// <param name="HistoryChanged">
/// Whether the time zone history is another than when one of the connectors started, so the data of that one may have
/// times of the old history.
/// </param>
public record Recorrection(
    bool IsRunning, DateTime? StartedAt, IReadOnlyList<RecorrectOutcome> Outcomes, bool HistoryChanged = false);

/// <summary>What a re-correction did for one connector.</summary>
/// <param name="ConnectorId">The connector's id.</param>
/// <param name="DisplayName">The connector's brand name.</param>
/// <param name="Outcome">How far its re-sync is, or how it ended.</param>
/// <param name="UnreadBefore">
/// With <see cref="RecorrectOutcomeKind.CutShort"/>, the time before which the stored records it did not reach
/// were last changed at the source, or null when the source did not say.
/// </param>
/// <param name="Unreadable">How many records the source sent that could not be read. A stored copy of one keeps its time.</param>
/// <param name="UnreadableDoses">
/// How many doses the source sent that could not be read, for example because they have no amount, and whose stored
/// copy, if there is one, was not found and keeps its time.
/// </param>
public record RecorrectOutcome(
    string ConnectorId, string DisplayName, RecorrectOutcomeKind Outcome, DateTimeOffset? UnreadBefore = null, int Unreadable = 0,
    int UnreadableDoses = 0);

/// <summary>How far one connector's re-correction re-sync is, or how it ended.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RecorrectOutcomeKind>))]
public enum RecorrectOutcomeKind
{
    /// <summary>The re-sync has not started. It waits for the connectors before it, or for another sync of the connector to end.</summary>
    Waiting,

    /// <summary>The re-sync is running.</summary>
    Running,

    /// <summary>The re-sync completed.</summary>
    Resynced,

    /// <summary>The re-sync did not complete.</summary>
    Failed,

    /// <summary>The connector has no credentials or other required setting, so no re-sync ran.</summary>
    NotSetUp,

    /// <summary>
    /// The re-sync stopped before it reached every stored record. It reads the records changed most recently
    /// at the source first, and corrected those of them that are stored.
    /// </summary>
    CutShort,
}
