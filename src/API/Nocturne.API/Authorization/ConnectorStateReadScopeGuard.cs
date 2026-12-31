using Nocturne.API.Extensions;
using Nocturne.API.Models;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Services;

namespace Nocturne.API.Authorization;

/// <summary>
/// What the services endpoints answer about server connectors. The records a connector stored are read
/// with <see cref="Scope.DevicesRead"/>, like those of any other source. Which connectors are set up and
/// how their syncs go need <see cref="Scope.ConnectorsRead"/>, as on the connector endpoints.
/// </summary>
internal static class ConnectorStateReadScopeGuard
{
    private static bool MayRead(HttpContext httpContext) => httpContext.HasScope(Scope.ConnectorsRead);

    /// <summary>The source without its connector's sync state, when the caller may not read it.</summary>
    public static DataSourceInfo Redact(DataSourceInfo source, HttpContext httpContext)
    {
        if (!MayRead(httpContext))
            source.LastSuccessfulSync = null;
        return source;
    }

    public static ServicesOverview Redact(ServicesOverview overview, HttpContext httpContext)
    {
        if (MayRead(httpContext))
            return overview;

        overview.AvailableConnectors = [];
        foreach (var source in overview.ActiveDataSources)
            source.LastSuccessfulSync = null;
        return overview;
    }

    /// <summary>
    /// Leaves a connector in the list only as the source of the records it stored, active when it stored
    /// one in the last 24 hours. Who else a connector's account lists is for the person who may answer whose data
    /// it stores.
    /// </summary>
    public static ConnectionsOverview Redact(ConnectionsOverview overview, HttpContext httpContext)
    {
        if (!httpContext.HasScope(Scope.ConnectorsReadWrite))
            foreach (var connection in overview.Connections)
                connection.OtherPerson = null;

        if (MayRead(httpContext))
            return overview;

        overview.Connections.RemoveAll(c => c is { Kind: ConnectionKind.Connector, TotalRecords: 0 });
        foreach (var connector in overview.Connections.Where(c => c.Kind == ConnectionKind.Connector))
        {
            connector.LastSyncAt = null;
            connector.ErrorReason = null;
            connector.ErrorRead = null;
            connector.SourceEnd = null;
            connector.TypesNotPermitted = [];
            connector.AapsSettingsNotPermitted = null;
            connector.LastPumpUploadAt = null;
            connector.TimeZone = null;
            if (connector.Status != ConnectionStatus.Imported)
                connector.Status = connector.RecordsLast24Hours > 0 ? ConnectionStatus.Active : ConnectionStatus.Quiet;
        }

        return overview;
    }

    /// <summary>
    /// The status without what its syncs could not read, when the caller reads only the last 24 hours: that can be of
    /// any time. A basal program is named to a caller who reads the therapy settings,
    /// and a note of basal programs alone is shown to no other.
    /// </summary>
    public static ConnectorStatusDto Redact(ConnectorStatusDto status, HttpContext httpContext)
    {
        if (httpContext.IsCallerHistoryClamped())
            status.Unread = null;
        else if (status.Unread is { } unread && !httpContext.HasScope(Scope.TherapyRead))
        {
            unread.BasalPrograms = [];
            if (unread is { Records: 0, Doses: 0 })
                status.Unread = null;
        }
        return status;
    }

    /// <summary>
    /// The re-import without what its connectors could not read, when the caller reads only the last 24 hours, as
    /// <see cref="Redact(ConnectorStatusDto, HttpContext)"/> leaves it out.
    /// </summary>
    public static Recorrection Redact(Recorrection recorrection, HttpContext httpContext) =>
        httpContext.IsCallerHistoryClamped()
            ? recorrection with
            {
                Outcomes = [.. recorrection.Outcomes.Select(o => o with { UnreadBefore = null, Unreadable = 0, UnreadableDoses = 0 })],
            }
            : recorrection;

    /// <summary>
    /// The outcome of a sync without how many records it stored, when the caller reads only the last
    /// 24 hours: a sync may cover any window.
    /// </summary>
    public static SyncResult Redact(SyncResult result, HttpContext httpContext) =>
        httpContext.IsCallerHistoryClamped()
            ? new SyncResult
            {
                Success = result.Success,
                Reason = result.Reason,
                AlreadyRunning = result.AlreadyRunning,
                LedgerHeld = result.LedgerHeld,
                DurationMs = result.DurationMs,
            }
            : result;
}
