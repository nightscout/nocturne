namespace Nocturne.Core.Contracts.Connectors;

/// <summary>The keys of a connector's vendor state (<see cref="ConnectorStateSlots.Vendor"/>) its store knows by name.</summary>
public static class ConnectorVendorStateKeys
{
    /// <summary>
    /// The profile zones a connector has read its source's local times in (<see cref="ConnectorProfileZone"/>).
    /// Clearing the vendor state keeps it: a re-import without it would read all history in today's zone. A value
    /// that does not read is cleared, since the connector stores nothing while it is there.
    /// </summary>
    public const string ProfileZones = "profile-zones";
}
