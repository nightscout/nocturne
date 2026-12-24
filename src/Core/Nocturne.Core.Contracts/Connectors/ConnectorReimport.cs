namespace Nocturne.Core.Contracts.Connectors;

/// <summary>How far back the data goes that deletes of a connector's data erased.</summary>
public static class ConnectorReimport
{
    /// <summary>
    /// The resume-state key (<see cref="ConnectorStateSlots.Resume"/>) of the time the next scheduled sync has to read
    /// back to, for a connector whose scheduled sync does not read its history again by itself. It stays until a sync
    /// has read that far, also through another delete.
    /// </summary>
    public const string FromStamp = "reimport-from";

    /// <summary>
    /// The resume-state key of the oldest time a delete that keeps the data out erased. A later delete that lets the
    /// data come back releases that data too, and turns this into <see cref="FromStamp"/>.
    /// </summary>
    public const string KeptOutFromStamp = "kept-out-from";
}
