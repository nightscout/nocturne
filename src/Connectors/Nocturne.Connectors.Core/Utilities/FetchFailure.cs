using System.Net;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Utilities;

/// <summary>Why a request to the source failed, and the status number it was answered with, if it was.</summary>
public readonly record struct FetchFailure(ConnectorSyncReason Reason, int? Status = null)
{
    public static implicit operator FetchFailure(ConnectorSyncReason reason) => new(reason);

    /// <summary>
    ///     What <paramref name="ex"/> names (<see cref="ConnectorFaults.ReasonOf(Exception)"/>), or
    ///     <see cref="ConnectorSyncReason.FetchFailed"/> when it names no cause.
    /// </summary>
    public static FetchFailure Of(Exception ex) =>
        new(ConnectorFaults.ReasonOf(ex) ?? ConnectorSyncReason.FetchFailed, ConnectorFaults.StatusOf(ex));

    /// <inheritdoc cref="Of(Exception)"/>
    public static FetchFailure Of(HttpStatusCode status) =>
        new(ConnectorFaults.ReasonOf(status) ?? ConnectorSyncReason.FetchFailed, (int)status);
}
