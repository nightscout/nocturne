namespace Nocturne.Core.Contracts.Connectors;

/// <summary>What a delete that lets a connector import its data again leaves for the next sync.</summary>
public static class ConnectorReimport
{
    /// <summary>
    /// The resume-state key (<see cref="ConnectorStateSlots.Resume"/>) of the time the next scheduled sync has to read
    /// back to, for a connector whose scheduled sync does not read its history again by itself. It stays until a sync
    /// has read that far, also through another such delete.
    /// </summary>
    public const string FromStamp = "reimport-from";
}
