using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Models;

/// <summary>
///     The outcome of a connector credential verification attempt: whether the connector supports
///     verification at all, whether the provider accepted the credentials, and why not.
/// </summary>
public class ConnectorCredentialVerificationResult
{
    /// <summary>Whether the connector supports credential verification.</summary>
    public bool Supported { get; init; }

    /// <summary>Whether the provider accepted the credentials.</summary>
    public bool Success { get; init; }

    /// <summary>Why a supported verification failed; null when it succeeded or is not supported.</summary>
    public ConnectorSyncReason? Reason { get; init; }

    public static ConnectorCredentialVerificationResult NotSupported() => new()
    {
        Supported = false,
        Success = false,
    };

    public static ConnectorCredentialVerificationResult Verified() => new()
    {
        Supported = true,
        Success = true,
    };

    public static ConnectorCredentialVerificationResult Failed(ConnectorSyncReason reason) => new()
    {
        Supported = true,
        Success = false,
        Reason = reason,
    };
}
