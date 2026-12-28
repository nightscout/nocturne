using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Mappers;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Tandem.Services;

/// <remarks>
/// The pump logs a bolus as several events, from its request to the end of its extended part, which can lie on two
/// days: an extended part runs for hours (<see cref="Bolus.MaxExtendedDuration"/> at most). An open-ended run starts on
/// the day of its resume point, so it can read the end of a bolus and not its request. It then reads the day before for
/// that bolus alone (<see cref="ReadHeldBolusesAsync"/>): no other record, the basal reconcile or the pump's position
/// reads those events. A day that was not answered holds the position back, as a window of the run's own does, so the
/// next run asks again.
/// </remarks>
public partial class TandemConnectorService
{
    private static readonly int[] BolusEventIds = TandemEventClasses.IdsOf(TandemEventClass.Bolus);

    /// <summary>
    /// The events, on the day before <paramref name="fetchFrom"/>, of each bolus in <paramref name="events"/> that was
    /// requested before that date, or <c>null</c> when there is none or the day cannot be read: the pump holds nothing
    /// that old, or the runs gave the day up (<see cref="TandemPosition.NotBefore"/>).
    /// </summary>
    private async Task<FetchedEvents?> ReadHeldBolusesAsync(
        TandemConstants.RegionUrls region, string pumperId, TandemBffPump device, TandemTimeResolver time,
        IReadOnlyList<TandemPumpEvent> events, TandemPosition? position, DateTime fetchFrom,
        HashSet<SyncDataType> activeTypes, TandemConnectorConfiguration config, TokenSession session,
        CancellationToken cancellationToken)
    {
        if (!activeTypes.Overlaps([SyncDataType.Boluses, SyncDataType.CarbIntake, SyncDataType.BolusCalculations]))
            return null;

        var day = fetchFrom.Date.AddDays(-1);
        if (day < position?.NotBefore?.Date || (FirstEvent(device, time) is { } first && day < PumpDate(first, time)))
            return null;

        var held = TandemBolusMapper.RequestedBefore(fetchFrom.Date, events.Where(IsBolus));
        if (held.Count == 0)
            return null;

        var read = await FetchEventsAsync(
            region, pumperId, device.AssignmentId, [(day, day)], BolusEventIds, config, session, cancellationToken,
            filterOnClient: true);
        return read with { Events = Held(read.Events), Untimed = Held(read.Untimed) };

        List<TandemPumpEvent> Held(List<TandemPumpEvent> read) =>
            [.. read.Where(e => TandemBolusMapper.BolusOf(e) is { } bolus && held.Contains(bolus))];
    }

    /// <summary><paramref name="records"/> with the boluses of <paramref name="events"/> put together with the <paramref name="held"/> events.</summary>
    private TandemRecords WithHeldBoluses(
        TandemRecords records, TandemPumpKey pump, IEnumerable<TandemPumpEvent> events, FetchedEvents? held,
        TandemPumpClock clock, DateTime now)
    {
        if (held is null)
            return records;

        List<TandemPumpEvent> earlier = [.. held.Events];
        DropEventsAhead(earlier, clock, now);
        return records with
        {
            Boluses = new TandemBolusMapper(_logger, clock, pump).Map([.. earlier, .. held.Untimed, .. events.Where(IsBolus)]),
        };
    }

    /// <summary>
    /// <paramref name="boluses"/> with each one of <paramref name="inPart"/> settled against its stored row, so that writing
    /// it loses nothing an earlier read learned: it is left out when the row holds every event this read does and more, and
    /// put together with the row when each holds an event the other lacks. A row's events are its
    /// <see cref="Bolus.PumpRecordId"/>.
    /// </summary>
    private async Task<List<Bolus>> SettledWithStoredAsync(
        List<Bolus> boluses, IReadOnlyDictionary<string, BolusPart> inPart, HashSet<SyncDataType> activeTypes, CancellationToken cancellationToken)
    {
        var ids = boluses.Select(bolus => bolus.LegacyId!).Where(inPart.ContainsKey).ToList();
        if (ids.Count == 0 || !activeTypes.Contains(SyncDataType.Boluses) || Publisher is not { IsAvailable: true } publisher)
            return boluses;

        var stored = await publisher.Treatments.GetStoredBolusesAsync(ConnectorSource, ids, cancellationToken);
        List<Bolus> settled = [];
        foreach (var bolus in boluses)
        {
            if (!stored.TryGetValue(bolus.LegacyId!, out var row))
            {
                settled.Add(bolus);
                continue;
            }

            var read = EventsOf(bolus);
            var held = EventsOf(row);
            if (held.IsSubsetOf(read))
                settled.Add(bolus);
            else if (!read.IsSubsetOf(held))
                settled.Add(TandemBolusMapper.Together(bolus, row, inPart[bolus.LegacyId!]));
        }

        return settled;
    }

    /// <summary>
    /// <paramref name="doses"/> without the end of each extended part, of <paramref name="endsAlone"/>, whose stored bolus
    /// has that part: as it was programmed, or with this very end. A row of the immediate part alone lacks it.
    /// </summary>
    private async Task<List<FeedRecord>> WithoutStoredEndsAsync(
        List<FeedRecord> doses, IReadOnlyDictionary<string, string> endsAlone, CancellationToken cancellationToken)
    {
        var ids = doses.Where(dose => dose.IsUnread && endsAlone.ContainsKey(dose.Key)).Select(dose => dose.Key).ToList();
        if (ids.Count == 0 || Publisher is not { IsAvailable: true } publisher)
            return doses;

        var stored = await publisher.Treatments.GetStoredBolusesAsync(ConnectorSource, ids, cancellationToken);
        return
        [
            .. doses.Where(dose => !dose.IsUnread || !endsAlone.TryGetValue(dose.Key, out var end)
                || !stored.TryGetValue(dose.Key, out var row) || (row.Delivered is not null && !EventsOf(row).Contains(end))),
        ];
    }

    private static HashSet<string> EventsOf(Bolus bolus) =>
        [.. (bolus.PumpRecordId ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)];

    private static bool IsBolus(TandemPumpEvent ev) => TandemEventClasses.ForEvent(ev) == TandemEventClass.Bolus;
}
