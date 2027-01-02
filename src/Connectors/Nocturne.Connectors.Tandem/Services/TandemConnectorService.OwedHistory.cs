using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Tandem.Services;

/// <remarks>
/// A range that starts above the resume point leaves out what lies between, and one with a window that was not
/// answered leaves out that window (<see cref="TandemOwedHistory"/>). Both are recorded before the range publishes
/// anything, and a store that does not take the record fails the run there, since what the range stores moves the
/// resume point past the stretch. So are the days that a new set of the pump's clock shows to be stored at the wrong
/// time (<see cref="MisreadBefore"/>).
/// </remarks>
public partial class TandemConnectorService
{
    private async Task OweHistoryAsync(TandemBffPump device, HistoryStretch skipped, CancellationToken cancellationToken)
    {
        var key = TandemOwedHistory.StateKey(device.AssignmentId);
        var owed = new TandemOwedHistory(skipped.From!.Value, skipped.To)
            .Hull(await VendorStateAsync<TandemOwedHistory>(key, cancellationToken));
        await SetVendorStateAsync(key, owed, cancellationToken);
    }

    /// <summary>
    /// The days before <paramref name="start"/>, the first day of an open-ended run, whose stored records a set of the
    /// pump's clock shows to have been read at the wrong time, or <c>null</c> when there are none. A pump is set by hand,
    /// often days after its zone moved, and until then nothing says that its clock is off.
    /// </summary>
    /// <remarks>
    /// A set after the newest event of the last runs (<paramref name="position"/>) is one they did not know of. A first
    /// sync has no position, and reads every day with the sets in hand.
    /// </remarks>
    private static HistoryStretch? MisreadBefore(
        DateTime start, TandemPosition? position, DateTime? first, IReadOnlyList<TandemPumpEvent> events, TandemPumpClock clock) =>
        position is { SequenceNumber: > 0 }
        && clock.MisreadSince(events, position.SequenceGroup, position.SequenceNumber) is { } since
        && TimeBounds.Later(since.Date, first) is var from
        && from < start
            ? new HistoryStretch(from, start)
            : null;

    /// <summary>
    /// The stretch covering the windows of <paramref name="gaps"/>, or <c>null</c> when there is none. The read reaches a day
    /// past the days asked for, <paramref name="first"/> to <paramref name="last"/>: a window beyond them leaves the
    /// records of the day at that edge incomplete, so it stands for that day.
    /// </summary>
    private static HistoryStretch? UnansweredOf(
        IReadOnlyList<TandemUnansweredWindow> gaps, DateTime first, DateTime last)
    {
        if (gaps.Count == 0)
            return null;

        var from = gaps.Min(gap => gap.From);
        var through = gaps.Max(gap => gap.Through);
        return new HistoryStretch(
            TimeBounds.Earlier(TimeBounds.Later(from, first), last),
            TimeBounds.Later(TimeBounds.Earlier(through, last), first).AddDays(1).AddTicks(-1));
    }

    /// <summary>
    /// Takes what <paramref name="main"/>, the run's own read, covered off the owed history and, on a scheduled
    /// run whose own windows were all answered, reads one piece of the rest.
    /// </summary>
    /// <remarks>
    /// A piece that is not answered fails no run, which has stored the new records, and is given up as a window of the
    /// main read is (<see cref="TandemFailedSyncs"/>), or the days below it would never be read. Its days are named in the
    /// result either way. A piece the store does
    /// not take fails the run and stays owed. A piece asks only within the run's
    /// backfill budget, and starts only with half of it left, so that a slow main read is not counted against it.
    /// </remarks>
    /// <returns>What the piece has to say about a span it could not close, or <c>null</c>.</returns>
    private async Task<string?> ReadOwedHistoryAsync(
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
            return null;

        string? unclosed = null;

        var owed = main.CompleteFrom is { } from && (request.To is null || request.To.Value.Date >= stored.To.Date) ? stored.Below(from) : stored;
        if (owed is not null && request.Resume.Scheduled && main.CompleteFrom is not null && BackfillBudgetLeft >= BackfillBudget / 2)
            owed = await ReadPieceAsync(owed);

        if (owed != stored)
            await WriteStateBestEffortAsync(
                "record the owed history", () => SetVendorStateAsync(key, owed, cancellationToken), cancellationToken);

        return unclosed;

        async Task<TandemOwedHistory?> ReadPieceAsync(TandemOwedHistory history)
        {
            var piece = history.Piece;
            using var budget = new CancellationTokenSource(BackfillBudgetLeft, Clock);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
            var read = await SyncEventsAsync(
                new SyncRequest { From = piece.From, To = piece.To }, region, pumperId, device, pump,
                EnabledTypes(config), time, result, config, session, cancellationToken, limit.Token);
            unclosed = read.Unclosed;
            if (!result.Success)
                return history;
            if (read.CompleteFrom is not null)
                return history.Below(piece.From);
            if (!read.TellsOfItsWindows)
                return history;

            var now = Clock.GetUtcNow().UtcDateTime;
            var failed = TandemFailedSyncs.After(history.Unanswered, WindowId(piece.From), now);
            if (!failed.GivesUpAt(now))
                return history with { Unanswered = failed };

            _logger.LogWarning(
                "[{Source}] Gave up reading the owed pump-logs from {From:yyyy-MM-dd} to {To:yyyy-MM-dd} of device {Device} after {Syncs} failed syncs in a row",
                ConnectorSource, piece.From, piece.To, device.AssignmentId, failed.Count);
            return history.Below(piece.From);
        }
    }
}
