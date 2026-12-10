namespace Nocturne.Core.Contracts.Events;

/// <summary>
/// Hands a committed write to every <see cref="IRecordChangeSubscriber"/>, in
/// <see cref="RecordChangeStage"/> order. The first subscriber to throw faults the caller, and the
/// subscribers after it do not run.
/// </summary>
public interface IRecordChangePublisher
{
    Task PublishAsync(RecordsChanged batch, CancellationToken ct);
}

/// <summary>Publishing for writers that announce a record type without its records.</summary>
public static class RecordChangePublisherExtensions
{
    /// <summary>
    /// Publishes that each of <paramref name="recordTypes"/> was written, with no record to announce
    /// (<see cref="RecordsChanged.Written"/>); nothing when there is no publisher.
    /// </summary>
    /// <remarks>
    /// Uncancellable: the write has committed, so a cancelled request must still clear what it made
    /// stale.
    /// </remarks>
    public static Task PublishWrittenAsync(this IRecordChangePublisher? publisher, IEnumerable<Type> recordTypes) =>
        publisher?.PublishAsync(RecordsChanged.Written(recordTypes), CancellationToken.None) ?? Task.CompletedTask;
}
