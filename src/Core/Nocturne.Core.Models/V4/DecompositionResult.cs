namespace Nocturne.Core.Models.V4;

/// <summary>
/// Result of decomposing a single legacy record (e.g., <see cref="Treatment"/>, <see cref="Entry"/>,
/// <see cref="DeviceStatus"/>) into one or more V4 granular models.
/// Tracks which records were created versus updated for idempotency reporting.
/// </summary>
/// <seealso cref="IV4Record"/>
public class DecompositionResult
{
    /// <summary>
    /// Correlation ID linking all records produced from the same legacy record
    /// </summary>
    /// <remarks>
    /// A batch mints one per source record, never one per batch: the devicestatus projection,
    /// meal pairing and Linked Records all group by it. A batch result carries its first record's.
    /// </remarks>
    public Guid? CorrelationId { get; set; }

    /// <summary>
    /// Records that were newly created during decomposition
    /// </summary>
    public List<object> CreatedRecords { get; } = [];

    /// <summary>
    /// Records that already existed and were updated during decomposition.
    /// Most records implement IV4Record, but StateSpan records are also included.
    /// </summary>
    public List<object> UpdatedRecords { get; } = [];

    /// <summary>
    /// Records whose stored row already held what the decomposition produced, so nothing was
    /// written for them.
    /// </summary>
    public List<object> UnchangedRecords { get; } = [];

    /// <summary>Every record the decomposition leaves stored: created, updated or unchanged.</summary>
    public IEnumerable<object> StoredRecords => CreatedRecords.Concat(UpdatedRecords).Concat(UnchangedRecords);

    /// <summary>
    /// Records not written because the user had deleted them. A re-import never brings those back.
    /// </summary>
    public int SkippedDeleted { get; set; }

    /// <summary>
    /// Records not written because another record, with a legacy id of its own, holds their sync key, which names one
    /// record. Each is a second copy of that record, or a record of another event that was given its key.
    /// </summary>
    public List<object> HeldByAnother { get; } = [];

    /// <summary>
    /// Legacy records of a kind Nocturne does not store, such as an entry whose type is not a
    /// sensor reading, meter reading or calibration.
    /// </summary>
    public int SkippedUnsupported { get; set; }

    /// <summary>
    /// Legacy records an import refused for what they hold: before the write, each kept by its cause in the rejected
    /// uploads (an identity or a unit in them is longer than its column, or <see cref="FutureDatedReadings"/> refuses
    /// them), or by the store. It counts each as failed.
    /// </summary>
    public int RefusedAlone { get; set; }

    /// <summary>
    /// Doses read from a Nightscout site that name neither insulin nor carbohydrates and nothing else to store.
    /// </summary>
    public int SkippedEmptyDoses { get; set; }

    /// <summary>
    /// Treatments read from a Nightscout site with nothing else to store than a dose that could not be read
    /// (<see cref="Treatment.UnreadDoses"/>). Counted here and under no other reason.
    /// </summary>
    public int SkippedUnreadDoses { get; set; }

    /// <summary>
    /// Legacy records an import did not write because they carry no time of their own. An upload
    /// is dated by its receipt instead.
    /// </summary>
    public int SkippedUndated { get; set; }
}
