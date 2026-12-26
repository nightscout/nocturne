namespace Nocturne.Core.Contracts.Treatments;

/// <summary>
/// The rules a food create or update follows.
/// </summary>
public enum FoodWriteMode
{
    /// <summary>
    /// HTML in the text fields is sanitized and trimmed, a name that sanitizes to empty is refused, and a created document that repeats an earlier one in the batch is dropped.
    /// </summary>
    Native,

    /// <summary>
    /// Legacy Nightscout rules: a create purifies every string of each document, as 15.0.9's storage purifier
    /// does, and keeps every created document in the batch. An update stores the food as given: its caller
    /// purifies what it sets, the whole document for a replace and only the named members for a change.
    /// Each food is a whole document, so a stored field of its extension data that it does not send is removed.
    /// </summary>
    Legacy,
}
