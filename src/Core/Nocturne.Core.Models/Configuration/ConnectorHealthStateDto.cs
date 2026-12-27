using Nocturne.Core.Models.Connectors;

namespace Nocturne.Core.Models.Configuration;

/// <summary>
/// Health state information for a data connector, tracking sync success and failure history.
/// </summary>
/// <seealso cref="Nocturne.Core.Models.Services.ConnectorCapabilities"/>
public class ConnectorHealthStateDto
{
    /// <summary>When the most recent sync attempt occurred (successful or not).</summary>
    public DateTime? LastSyncAttempt { get; set; }

    /// <summary>When the most recent successful sync completed.</summary>
    public DateTime? LastSuccessfulSync { get; set; }

    /// <summary>Detail of the most recent failed sync, for logs; a reader shows <see cref="LastErrorReason"/>.</summary>
    public string? LastErrorMessage { get; set; }

    /// <summary>Why the most recent sync failed, if it did.</summary>
    public ConnectorSyncReason? LastErrorReason { get; set; }

    /// <summary>The read that <see cref="LastErrorReason"/> is about, when it is about one.</summary>
    public ConnectorFailedRead? LastErrorRead { get; set; }

    /// <summary>When the most recent error occurred.</summary>
    public DateTime? LastErrorAt { get; set; }

    /// <summary>Whether the connector is considered healthy based on recent sync history.</summary>
    public bool IsHealthy { get; set; }
}
