using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;

namespace Nocturne.API.Services.ConnectorPublishing;

/// <summary>
/// In-process implementation of <see cref="IConnectorPublisher"/> that wires connector output
/// directly to the running API services without HTTP or message-queue overhead.
/// Used when connectors run in the same process as the API (the default Aspire configuration).
/// A connector holds every store as <see cref="ConnectorStoreFailures{TStore}"/>.
/// </summary>
/// <seealso cref="IConnectorPublisher"/>
/// <seealso cref="IGlucosePublisher"/>
/// <seealso cref="ITreatmentPublisher"/>
/// <seealso cref="IDevicePublisher"/>
/// <seealso cref="IMetadataPublisher"/>
public class InProcessConnectorPublisher : IConnectorPublisher
{
    private readonly PublishSkipTally _skips;

    /// <inheritdoc />
    public bool IsAvailable => true;

    /// <inheritdoc />
    public IGlucosePublisher Glucose { get; }

    /// <inheritdoc />
    public ITreatmentPublisher Treatments { get; }

    /// <inheritdoc />
    public IDevicePublisher Device { get; }

    /// <inheritdoc />
    public IMetadataPublisher Metadata { get; }

    /// <inheritdoc />
    public ICopiedRecords Copied { get; }

    /// <inheritdoc />
    public IConnectorStateStore State { get; }

    /// <inheritdoc />
    public IUnreadRecordKeeper Unread { get; }

    /// <inheritdoc />
    public int SkippedDeleted => _skips.SkippedDeleted;

    public int Refused => _skips.Refused;

    public int HeldByAnotherSource => _skips.HeldByAnotherSource;

    /// <summary>
    /// Initializes a new instance of <see cref="InProcessConnectorPublisher"/>.
    /// </summary>
    /// <param name="glucose">The glucose publisher for incoming CGM readings.</param>
    /// <param name="treatments">The treatment publisher for bolus, basal, and carb data.</param>
    /// <param name="device">The device publisher for device status and metadata.</param>
    /// <param name="metadata">The metadata publisher for connector-level metadata.</param>
    /// <param name="copied">What the publishing connector copied from another store.</param>
    /// <param name="state">The state the publishing connector keeps between runs.</param>
    /// <param name="unread">What the publishing connector could not read and still has to.</param>
    /// <param name="skips">The scope's tally the four publishers add to.</param>
    public InProcessConnectorPublisher(
        IGlucosePublisher glucose,
        ITreatmentPublisher treatments,
        IDevicePublisher device,
        IMetadataPublisher metadata,
        ICopiedRecords copied,
        IConnectorStateStore state,
        IUnreadRecordKeeper unread,
        PublishSkipTally skips)
    {
        _skips = skips;
        Glucose = ConnectorStoreFailures<IGlucosePublisher>.Over(glucose);
        Treatments = ConnectorStoreFailures<ITreatmentPublisher>.Over(treatments);
        Device = ConnectorStoreFailures<IDevicePublisher>.Over(device);
        Metadata = ConnectorStoreFailures<IMetadataPublisher>.Over(metadata);
        Copied = ConnectorStoreFailures<ICopiedRecords>.Over(copied);
        State = ConnectorStoreFailures<IConnectorStateStore>.Over(state);
        Unread = ConnectorStoreFailures<IUnreadRecordKeeper>.Over(unread);
    }
}
