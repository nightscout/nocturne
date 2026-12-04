namespace Nocturne.Connectors.Core.Interfaces;

/// <summary>The keys the services every connector holds are registered under.</summary>
public static class ConnectorServiceKeys
{
    /// <summary>
    ///     The <see cref="Nocturne.Core.Contracts.Connectors.IConnectorConfigurationService"/> a
    ///     connector holds: the host's service with a failure of the database raised as
    ///     <see cref="ConnectorStoreUnavailableException"/>. The host's own readers take the unkeyed
    ///     service and see the raw failure.
    /// </summary>
    public const string Configuration = "ConnectorConfiguration";
}
