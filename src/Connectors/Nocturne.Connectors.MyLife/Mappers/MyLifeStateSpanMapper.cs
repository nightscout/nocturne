using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Mappers.Handlers;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.MyLife.Mappers;

/// <summary>
///     Mapper for converting MyLife events to TempBasal records.
///     Produces TempBasal V4 domain model objects for basal delivery tracking.
/// </summary>
internal sealed class MyLifeStateSpanMapper
{
    private static readonly IReadOnlyList<IMyLifeStateSpanHandler> Handlers =
    [
        new BasalRateHandler(),
        new BasalAmountHandler(),
        new TempBasalHandler(),
    ];

    /// <summary>
    ///     Maps MyLife events to TempBasal records for basal delivery.
    /// </summary>
    internal static IEnumerable<TempBasal> MapTempBasals(
        IEnumerable<MyLifeEvent> events,
        bool enableTempBasalConsolidation,
        int tempBasalConsolidationWindowMinutes
    )
    {
        var eventList = events.ToList();
        var context = MyLifeContext.Create(
            eventList,
            false,
            enableTempBasalConsolidation,
            tempBasalConsolidationWindowMinutes
        );

        return MapTempBasals(eventList, context);
    }

    /// <summary>
    ///     Maps MyLife events to TempBasal records using a pre-built context. This allows building
    ///     context from a wider event set (e.g. for cross-month consolidation) while only iterating
    ///     a subset for output.
    /// </summary>
    /// <param name="withoutRate">
    ///     Takes the basal rate and basal amount events whose number could not be read. A temp basal program
    ///     can name a percentage alone, so one with no rate is not among them.
    /// </param>
    internal static IEnumerable<TempBasal> MapTempBasals(
        IReadOnlyList<MyLifeEvent> events,
        MyLifeContext context,
        ICollection<MyLifeEvent>? withoutRate = null
    )
    {
        // When BasalRate (17) events exist, skip Basal (22) events to avoid
        // double-counting. BasalRate events are the authoritative rate source
        // for algorithm pumps (CamAPS); Basal events are redundant delivery
        // confirmations that overlap with the same time periods.
        var hasBasalRateEvents = events.Any(e =>
            !e.Deleted && e.EventTypeId == MyLifeEventType.BasalRate);

        var tempBasals = new List<TempBasal>();
        var programsWithoutRate = new List<TempBasal>();
        var reportedRates = new List<TempBasal>();
        foreach (var ev in events)
        {
            if (ev.Deleted)
                continue;

            // Skip Basal amount events when BasalRate events are present
            if (hasBasalRateEvents && ev.EventTypeId == MyLifeEventType.Basal)
                continue;

            foreach (var handler in Handlers)
            {
                if (!handler.CanHandleStateSpan(ev))
                    continue;

                var mapped = handler.HandleStateSpan(ev, context).ToList();
                if (ev.EventTypeId != MyLifeEventType.TempBasal && mapped.Any(t => t.Rate is null))
                    withoutRate?.Add(ev);

                if (ev.EventTypeId == MyLifeEventType.BasalRate)
                    reportedRates.AddRange(mapped);
                else if (ev.EventTypeId == MyLifeEventType.TempBasal && !TempBasalHandler.NamesARate(ev))
                    programsWithoutRate.AddRange(mapped);

                tempBasals.AddRange(mapped);
                break;
            }
        }

        var joined = JoinProgramsToReportedRates(tempBasals, programsWithoutRate, reportedRates);
        RemoveUnknownsAtAKnownStart(tempBasals);

        // Post-process to set EndTimestamp on consecutive TempBasal records
        CalculateTempBasalEndTimes(tempBasals, joined);

        // Return sorted by StartTimestamp for consistent ordering
        return tempBasals.OrderBy(t => t.StartTimestamp);
    }

    /// <summary>
    ///     Gives a program that names no rate the one the pump reported at the same instant, and removes the
    ///     record of that rate event: two records with one start hide each other in the readers. Of two such programs
    ///     with one start, the last stands and the other is removed too.
    /// </summary>
    /// <remarks>
    ///     The joined record takes the legacy id of the rate event. The store skips a record whose legacy id it
    ///     holds, so a rate row that a person edited or deleted stays as they left it, and of two rows stored apart
    ///     the known one stays. Under the id of the program the unknown one would.
    ///     The rate holds until the next record starts, so a joined program ends there when that is before its own
    ///     end. A rate reported inside a program does not say whether the program still runs, so it stays a record
    ///     of its own, with the origin that <see cref="ManualProgramRates"/> finds for it.
    ///     No capture shows whether the pump marks the rate of a temp basal that a person set as temporary, so a
    ///     program of unknown rate also takes an unmarked one. A 0 % program is known to deliver 0 U/h, and an
    ///     unmarked rate above 0 can be the start of a schedule segment, so it does not take that.
    ///     <see cref="TempBasal.Percent"/> stays null: a record that has one is served to Nightscout clients without
    ///     its absolute rate, and they would work out another from their profile.
    /// </remarks>
    /// <returns>The programs that were given a rate.</returns>
    private static HashSet<TempBasal> JoinProgramsToReportedRates(
        List<TempBasal> tempBasals,
        List<TempBasal> programsWithoutRate,
        List<TempBasal> reportedRates)
    {
        var joined = new HashSet<TempBasal>();
        var ratesByStart = reportedRates.Where(t => t.Rate is not null).ToLookup(t => t.StartTimestamp);

        var superseded = new HashSet<TempBasal>();

        foreach (var programs in programsWithoutRate.Where(RanForSomeTime).GroupBy(t => t.StartTimestamp).ToList())
        {
            var program = programs.Last();

            // Of two rates at one instant, the one the pump marks as temporary is the program's. Otherwise the last
            // stands, as it does where no program starts.
            var reported = ratesByStart[program.StartTimestamp]
                .Where(t => program.Rate is null || t.Origin == TempBasalOrigin.Algorithm || t.Rate == 0)
                .OrderBy(t => t.Origin == TempBasalOrigin.Algorithm)
                .LastOrDefault();
            if (reported is null)
                continue;

            program.Rate = reported.Rate;
            program.LegacyId = reported.LegacyId;
            joined.Add(program);
            superseded.UnionWith(programs.Where(t => t != program));

            var nextStart = tempBasals
                .Where(t => t.StartTimestamp > program.StartTimestamp)
                .Min(t => (DateTime?)t.StartTimestamp);
            if (program.EndTimestamp > nextStart)
                program.EndTimestamp = nextStart;
        }

        var joinedStarts = joined.Select(t => t.StartTimestamp).ToHashSet();
        superseded.UnionWith(reportedRates.Where(t => joinedStarts.Contains(t.StartTimestamp)));
        tempBasals.RemoveAll(superseded.Contains);
        return joined;
    }

    private static bool RanForSomeTime(TempBasal tempBasal) =>
        tempBasal.EndTimestamp is not { } end || end > tempBasal.StartTimestamp;

    /// <summary>
    ///     Removes the open records with no rate that start with a known one. Such a record says nothing of its
    ///     own, and stored it would take the time of the known one. One that starts later is kept, and ends an open one.
    /// </summary>
    private static void RemoveUnknownsAtAKnownStart(List<TempBasal> tempBasals)
    {
        var knownStarts = tempBasals
            .Where(t => t.Rate is not null && RanForSomeTime(t))
            .Select(t => t.StartTimestamp)
            .ToHashSet();

        tempBasals.RemoveAll(t => t is { Rate: null, EndTimestamp: null } && knownStarts.Contains(t.StartTimestamp));
    }

    /// <summary>
    ///     Calculate end times for TempBasal records based on consecutive records.
    ///     When a new basal delivery starts, the previous one ends.
    /// </summary>
    /// <param name="joined">Records with an end of their own that stand for a rate event, so each still ends the one before it.</param>
    private static void CalculateTempBasalEndTimes(List<TempBasal> tempBasals, HashSet<TempBasal> joined)
    {
        var rateChanges = tempBasals
            .Where(t => (!t.EndTimestamp.HasValue || joined.Contains(t)) && t.StartTimestamp > DateTime.MinValue)
            .OrderBy(t => t.StartTimestamp)
            .ToList();

        for (var i = 0; i < rateChanges.Count - 1; i++)
            rateChanges[i].EndTimestamp ??= rateChanges[i + 1].StartTimestamp;

        // An open last record stays open: it is the current active state
    }
}
