using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Infrastructure;

/// <summary>
/// Links newly written records to the duplicate groups of the records that describe the same event
/// from another source, or to groups of their own.
/// </summary>
public interface IDuplicateLinker
{
    /// <summary>
    /// Finds or creates the duplicate group of each of <paramref name="records"/> and links it there.
    /// A record already linked is left as it is.
    /// </summary>
    Task<DeduplicationBatchResult> DeduplicateBatchAsync(
        RecordType recordType,
        IReadOnlyList<DeduplicationInput> records,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Judges the duplicate group of each of <paramref name="records"/> again, whose stored values have changed. A
    /// record that still matches another live record of its group stays there. Any other leaves it and is linked as
    /// a new record is.
    /// </summary>
    /// <returns>
    /// <see cref="DeduplicationBatchResult.Promoted"/> also names the records of the batch that reads now show, and
    /// the record that each left group is now read through.
    /// </returns>
    Task<DeduplicationBatchResult> RelinkAsync(
        RecordType recordType,
        IReadOnlyList<DeduplicationInput> records,
        CancellationToken cancellationToken = default);
}
