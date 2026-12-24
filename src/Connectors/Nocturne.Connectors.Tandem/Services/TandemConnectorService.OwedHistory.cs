using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Models;

namespace Nocturne.Connectors.Tandem.Services;

/// <remarks>
/// A range that starts above the resume point leaves out what lies between (<see cref="TandemOwedHistory"/>).
/// It is recorded before the range publishes anything, and a store that does not take the record fails the run
/// there, since what the range stores moves the resume point past the stretch.
/// </remarks>
public partial class TandemConnectorService
{
    private async Task OweHistoryAsync(TandemBffPump device, HistoryStretch skipped, CancellationToken cancellationToken)
    {
        var key = TandemOwedHistory.StateKey(device.AssignmentId);
        var owed = new TandemOwedHistory(skipped.From!.Value, skipped.To)
            .Hull(await VendorStateAsync<TandemOwedHistory>(key, cancellationToken));
        await SetVendorStateAsync(key, owed, cancellationToken);
        ReportHistoryToCome(skipped);
    }

    /// <summary>
    /// Takes what <paramref name="main"/>, the run's own read, covered off the owed history and, on a scheduled
    /// run whose own windows were all answered, reads one piece of the rest.
    /// </summary>
    /// <remarks>
    /// A piece that is not answered is given up as a window of the main read is (<see cref="TandemFailedSyncs"/>),
    /// or the days below it would never be read.
    /// </remarks>
    private async Task ReadOwedHistoryAsync(
        SyncRequest request, EventsRead main, TandemConstants.RegionUrls region, string pumperId, TandemBffPump device,
        TandemPumpKey pump, TandemTimeResolver time, SyncResult result, TandemConnectorConfiguration config,
        TokenSession session, CancellationToken cancellationToken)
    {
        var key = TandemOwedHistory.StateKey(device.AssignmentId);
        var stored = await ReadStateBestEffortAsync(
            "read the owed history; leaving it to a later sync",
            null,
            () => VendorStateAsync<TandemOwedHistory>(key, cancellationToken),
            cancellationToken);
        if (stored is null)
            return;

        var owed = main.CompleteFrom is { } from && (request.To is null || request.To >= stored.To) ? stored.Below(from) : stored;
        if (owed is not null && request.Resume.Scheduled && main.CompleteFrom is not null)
            owed = await ReadPieceAsync(owed);

        if (owed != stored)
            await WriteStateBestEffortAsync(
                "record the owed history", () => SetVendorStateAsync(key, owed, cancellationToken), cancellationToken);

        async Task<TandemOwedHistory?> ReadPieceAsync(TandemOwedHistory history)
        {
            var piece = history.Piece;
            var read = await SyncEventsAsync(
                new SyncRequest { From = piece.From, To = piece.To }, region, pumperId, device, pump,
                EnabledTypes(config), time, result, config, session, cancellationToken, readsOwed: true);
            if (!result.Success)
                return history;
            if (read.CompleteFrom is not null)
                return history.Below(piece.From);

            var now = Clock.GetUtcNow().UtcDateTime;
            var failed = TandemFailedSyncs.After(history.Unanswered, WindowId(piece), now);
            if (!failed.GivesUpAt(now))
                return history with { Unanswered = failed };

            _logger.LogWarning(
                "[{Source}] Gave up reading the owed pump-logs from {From:yyyy-MM-dd} to {To:yyyy-MM-dd} of device {Device} after {Syncs} failed syncs in a row",
                ConnectorSource, piece.From, piece.To, device.AssignmentId, failed.Count);
            return history.Below(piece.From);
        }
    }
}
