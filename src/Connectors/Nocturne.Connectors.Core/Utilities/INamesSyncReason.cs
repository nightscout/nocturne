using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Utilities;

/// <summary>
///     An exception whose thrower knows why the sync failed. <see cref="ConnectorFaults.ReasonOf(Exception)"/>
///     takes its word over anything the exception's kind or status says.
/// </summary>
public interface INamesSyncReason
{
    ConnectorSyncReason Reason { get; }

    /// <summary>The status number of the source's answer, when the thrower knows one.</summary>
    int? Status => null;
}
