namespace Nocturne.Connectors.Core.Utilities;

/// <summary>
///     A connector's configured address cannot be sent to: it is blank, is not an http(s) address, or
///     (for a connector that signs in over HTTPS only) is not https. The message names the connector and
///     never the address, since the address can carry a credential.
/// </summary>
public sealed class UnusableConnectorAddressException(string message) : InvalidOperationException(message);
