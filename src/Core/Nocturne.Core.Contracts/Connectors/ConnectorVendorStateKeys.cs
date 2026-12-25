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

    /// <summary>
    /// The hold on a connector's scheduled sign-in after its source refused one (<c>ConnectorSignInHold</c>).
    /// Clearing the vendor state ends it.
    /// </summary>
    public const string SignInHold = "sign-in-hold";

    /// <summary>
    /// Since when the connector's owners are told that its sign-in needs a person (<c>ConnectorSignInNotices</c>).
    /// Clearing the vendor state keeps it, because nothing else ends the notice they have.
    /// </summary>
    public const string SignInNotice = "sign-in-notice";
}
