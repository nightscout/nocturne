namespace Nocturne.Connectors.Core.Interfaces;

public interface IConnectorPublisher
{
    bool IsAvailable { get; }
    IGlucosePublisher Glucose { get; }
    ITreatmentPublisher Treatments { get; }
    IDevicePublisher Device { get; }
    IMetadataPublisher Metadata { get; }

    /// <summary>What the publishing connector copied from another store.</summary>
    ICopiedRecords Copied { get; }

    /// <summary>The state the publishing connector keeps between runs.</summary>
    IConnectorStateStore State { get; }

    /// <summary>What the publishing connector could not read and still has to.</summary>
    IUnreadRecordKeeper Unread { get; }

    /// <summary>
    /// Records this publisher's scope has left unwritten so far because the user had deleted them.
    /// Cumulative, so a run reads the difference across itself.
    /// </summary>
    int SkippedDeleted { get; }

    /// <summary>
    /// Records this publisher's scope has refused so far because a value in them could never be
    /// stored; each is kept in the tenant's rejected uploads. Cumulative, like
    /// <see cref="SkippedDeleted"/>.
    /// </summary>
    int Refused { get; }

    /// <summary>
    /// Records this publisher's scope has left unwritten so far because a stored row of another source holds
    /// their legacy id. Cumulative, like <see cref="SkippedDeleted"/>.
    /// </summary>
    int HeldByAnotherSource { get; }
}
