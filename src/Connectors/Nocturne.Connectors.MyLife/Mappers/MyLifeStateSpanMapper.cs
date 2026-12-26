using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Mappers.Handlers;
using Nocturne.Connectors.MyLife.Mappers.Helpers;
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
        IEnumerable<MyLifeEvent> events
    )
    {
        var eventList = events.ToList();
        var context = MyLifeContext.Create(eventList, enableMealCarbConsolidation: false);

        return MapTempBasals(eventList, context);
    }

    /// <summary>
    ///     Maps MyLife events to TempBasal records using a pre-built context. This allows building
    ///     context from a wider event set (e.g. for cross-month consolidation) while only iterating
    ///     a subset for output.
    /// </summary>
    /// <param name="withoutRate">
    ///     Takes the events whose record has an unknown rate because their number could not be read, but for a temp
    ///     basal program that gives a percentage alone, and for an event whose time another record covers.
    /// </param>
    internal static IEnumerable<TempBasal> MapTempBasals(
        IReadOnlyList<MyLifeEvent> events,
        MyLifeContext context,
        ICollection<MyLifeEvent>? withoutRate = null
    )
    {
        var tempBasals = new List<TempBasal>();
        var programsWithoutRate = new List<TempBasal>();
        var reportedRates = new List<TempBasal>();
        var unknown = new List<(MyLifeEvent Event, TempBasal Record)>();

        // Of an event sent twice, the first copy would end where the second starts, and so have no length.
        foreach (var ev in events.Where(ev => !ev.Deleted).DistinctBy(MyLifeMapperHelpers.BuildEventKey))
        {
            if (context.AmountsUnderARate.Contains(ev))
                continue;

            foreach (var handler in Handlers)
            {
                if (!handler.CanHandleStateSpan(ev))
                    continue;

                var mapped = handler.HandleStateSpan(ev, context).ToList();
                if (!(ev.EventTypeId == MyLifeEventType.TempBasal && TempBasalHandler.GivesAPercentageAlone(ev)))
                    unknown.AddRange(mapped.Where(t => t.Rate is null).Select(t => (ev, t)));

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

        foreach (var (ev, record) in unknown.Where(u => u.Record.Rate is null && RanForSomeTime(u.Record) && tempBasals.Contains(u.Record)))
            withoutRate?.Add(ev);

        // Return sorted by StartTimestamp for consistent ordering
        return tempBasals.OrderBy(t => t.StartTimestamp);
    }

    /// <summary>
    ///     The basal events of <paramref name="events"/> from <paramref name="sinceTicks"/> to
    ///     <paramref name="endTicks"/>, those of <paramref name="withoutRate"/> that were
    ///     sent a number as unread, and the deleted ones of any age.
    /// </summary>
    internal static IReadOnlyList<FeedRecord> BasalRecordsOf(
        IReadOnlyCollection<MyLifeEvent> events, long sinceTicks, long endTicks, IReadOnlyCollection<MyLifeEvent> withoutRate)
    {
        const string feed = "basal";
        var basals = events.Where(ev => Handlers.Any(handler => handler.CanHandleStateSpan(ev))).ToList();
        return
        [
            .. basals.Where(ev => !ev.Deleted && ev.EventDateTime >= sinceTicks && ev.EventDateTime <= endTicks)
                .Select(ev => MyLifeMapperHelpers.ServedRecordOf(feed, ev, isUnread: withoutRate.Contains(ev) && IsSentANumber(ev))),
            .. MyLifeMapperHelpers.DeletedRecordsOf(feed, basals),
        ];
    }

    private static bool IsSentANumber(MyLifeEvent ev)
    {
        var info = MyLifeMapperHelpers.ParseInfo(ev.InformationFromDevice);
        if (ev.EventTypeId != MyLifeEventType.Basal && info is null)
            return !string.IsNullOrWhiteSpace(ev.InformationFromDevice);

        return ev.EventTypeId switch
        {
            MyLifeEventType.Basal => !string.IsNullOrWhiteSpace(ev.Value),
            MyLifeEventType.BasalRate => MyLifeMapperHelpers.IsSent(info, MyLifeJsonKeys.BasalRate),
            _ => MyLifeMapperHelpers.IsSent(info, MyLifeJsonKeys.ValueInUperH)
                || MyLifeMapperHelpers.IsSent(info, MyLifeJsonKeys.Percentage),
        };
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
    ///     The percentage goes in <see cref="TempBasal.ReportedPercent"/>: a record with a <see cref="TempBasal.Percent"/>
    ///     is served to Nightscout clients without its absolute rate, and they would work out another from their profile.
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
