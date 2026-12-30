using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Models;

public class SyncResult
{
    public bool Success { get; set; }

    /// <summary>What the run did, for the log. A reader of the result shows <see cref="Reason"/> instead.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>Why the run did not run or failed, which the web app words; null for a run that succeeded.</summary>
    public ConnectorSyncReason? Reason { get; set; }

    /// <summary>The shutdown of the source that can be behind the failure, if any.</summary>
    public ConnectorSourceEnd? SourceEnd { get; set; }

    /// <summary>
    /// The read that failed and gave the run its <see cref="Reason"/>, or null when the reason is not about a
    /// read or the failure named no type of data.
    /// </summary>
    public ConnectorFailedRead? FailedRead
    {
        get => ConnectorFailedRead.Explains(Reason) ? field : null;
        set;
    }

    /// <summary>
    /// When the source last changed the oldest record a re-import read: the stored records it did not reach
    /// were last changed no later. Null when the source did not say, and for a run that ends with any
    /// <see cref="Reason"/> but <see cref="ConnectorSyncReason.ReimportCutShort"/>.
    /// </summary>
    public DateTimeOffset? UnreadBefore
    {
        get => Reason == ConnectorSyncReason.ReimportCutShort ? field : null;
        set;
    }

    /// <summary>
    /// Set when the run was refused because another run of the same connector and tenant was
    /// already in flight. Distinct from <see cref="Success"/> being false, which reports a run
    /// that was attempted and failed.
    /// </summary>
    public bool AlreadyRunning { get; set; }

    /// <summary>
    /// Set with <see cref="AlreadyRunning"/> when the connector's ledger row refused the run: a scheduled
    /// run, an operator job or another instance holds it, possibly for minutes, and nothing in this process
    /// tells when it is let go. Unset when a run in this process refused it.
    /// </summary>
    public bool LedgerHeld { get; set; }

    /// <summary>
    /// How many records of each type the run checked were saved, the unchanged ones it saved again included. A
    /// batch whose save failed counts as 0, and a type the run did not check has no key.
    /// </summary>
    public Dictionary<SyncDataType, int> ItemsSynced { get; init; } = new();

    /// <summary>
    /// Records the run fetched but did not write because the user had deleted them. Kept apart from
    /// <see cref="ItemsSynced"/>, which counts them too when the rest of their batch was saved.
    /// </summary>
    public int ItemsSkipped { get; set; }

    /// <summary>
    /// Records the run fetched but did not write because a value in them could never be stored.
    /// Each is kept in the tenant's rejected uploads.
    /// </summary>
    public int ItemsRefused { get; set; }

    /// <summary>
    /// Records the source holds in a form the connector could not read, left out of the run. A copy read
    /// before is kept.
    /// </summary>
    public int ItemsUnreadable { get; set; }

    /// <summary>
    /// Records the run took but for a dose the source holds in a form the connector could not read, or gives no
    /// time the connector can use. What was stored of that dose is kept.
    /// </summary>
    public int DosesUnreadable { get; set; }

    /// <summary>
    /// How many of <see cref="DosesUnreadable"/> a re-correction (<see cref="SyncRequest.IsRecorrection"/>) left at no
    /// wrong time: it moved their stored rows, or looked for them by ids that hold no amount and found none.
    /// </summary>
    public int DosesRedated { get; set; }

    /// <summary>
    /// Carb entries left out because the source gives them only on its graph, where they can be the carbs of a meal or
    /// a bolus drawn again.
    /// </summary>
    public int CarbsLeftOut { get; set; }

    /// <summary>
    /// Foods left out because the source gave them no id, and they cannot be told apart from a stored food with the
    /// same time and carbs.
    /// </summary>
    public int FoodsNotToldApart { get; set; }

    /// <summary>Carbs left out because the source holds them in exchanges, which are no fixed number of grams.</summary>
    public int CarbsInExchanges { get; set; }

    /// <summary>The basal programs left out because a rate in them could not be read.</summary>
    public List<UnreadableBasalProgram> UnreadableBasalPrograms { get; init; } = [];

    /// <summary>
    /// The days the source did not answer for, oldest first. A run can succeed with some, and none of their
    /// records is stored or deleted by it.
    /// </summary>
    public List<UnansweredDays> UnansweredDays { get; init; } = [];

    /// <summary>
    /// Records the run fetched but did not write because a stored row of another source holds their
    /// legacy id. That row is left as it is.
    /// </summary>
    public int ItemsHeldByAnotherSource { get; set; }

    /// <summary>
    /// The types the run left out because the token the connector signs in with has no right to read them. The run
    /// is good without them.
    /// </summary>
    public List<SyncDataType> TypesNotPermitted { get; init; } = [];

    /// <summary>
    /// The history this run left out between the records stored before it and the start it was asked for,
    /// which the next scheduled syncs read. Null when it left out none.
    /// </summary>
    public HistoryStretch? HistoryToCome { get; set; }

    public List<string> Errors { get; init; } = [];

    /// <summary>
    /// When the sign-in stops working, for a connector whose sign-in only a person can renew; null otherwise. The
    /// owners are told ahead of it.
    /// </summary>
    public DateTime? SignInExpiresAt { get; set; }

    /// <summary>
    /// Null when the run was refused or never reached a connector.
    /// </summary>
    public long? DurationMs { get; set; }
}