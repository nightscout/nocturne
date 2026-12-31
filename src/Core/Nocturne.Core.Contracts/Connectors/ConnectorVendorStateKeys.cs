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

    /// <summary>Since when the connector's owners are told that its sign-in needs a person (<c>ConnectorSignInNotices</c>).</summary>
    public const string SignInNotice = "sign-in-notice";

    /// <summary>
    /// Whether a profile ever came from the source, for a connector whose source may serve none. Absent until the
    /// connector has asked for profiles once.
    /// </summary>
    public const string ProfileCame = "profile-came";

    /// <summary>
    /// The origins of the addresses a platform administrator saved (<c>ApprovedAddresses</c>). Clearing the
    /// vendor state keeps it: it belongs to the configuration, not to a run.
    /// </summary>
    public const string ApprovedAddresses = "approved-addresses";

    /// <summary>
    /// How the connector reads its source, for a connector whose settings offer ways that store the same records under
    /// other ids. Clearing the vendor state keeps it: the stored records are still of that way.
    /// </summary>
    public const string ReadMode = "read-mode";
}
