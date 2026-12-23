using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Mappers.Handlers;
using Nocturne.Connectors.MyLife.Mappers.Helpers;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.MyLife.Mappers;

/// <summary>
/// What the events say about each other: the carbs that belong to a bolus, and the basal events that
/// report the same delivery.
/// </summary>
public sealed class MyLifeContext
{
    private MyLifeContext(HashSet<MyLifeEvent> amountsUnderARate, Dictionary<MyLifeEvent, TempBasal> manualProgramRates)
    {
        AmountsUnderARate = amountsUnderARate;
        ManualProgramRates = manualProgramRates;
    }

    internal List<DecompositionBatch> DecompositionBatches { get; } = [];

    /// <summary>The basal amounts of time that a rate event covers (<see cref="ReportedRateCover"/>).</summary>
    internal HashSet<MyLifeEvent> AmountsUnderARate { get; }

    /// <summary>The basal events that report a temp basal program a person set, with that program (<see cref="Mappers.ManualProgramRates"/>).</summary>
    internal Dictionary<MyLifeEvent, TempBasal> ManualProgramRates { get; }

    /// <summary>The carbs of each bolus, by the key of its event.</summary>
    internal Dictionary<string, double> BolusCarbMatches { get; } = [];

    /// <summary>The keys of the carb entries whose carbs a bolus stores.</summary>
    internal HashSet<string> JoinedCarbEntries { get; } = [];

    /// <param name="events">The events to map.</param>
    /// <param name="enableMealCarbConsolidation">Whether a carb entry beside a bolus is stored with it.</param>
    /// <param name="earlier">Events from before these, which were mapped without them.</param>
    public static MyLifeContext Create(
        IReadOnlyCollection<MyLifeEvent> events,
        bool enableMealCarbConsolidation,
        IReadOnlyCollection<MyLifeEvent>? earlier = null
    )
    {
        earlier ??= [];
        List<MyLifeEvent> all = [.. earlier, .. events];
        var amountsUnderARate = ReportedRateCover.AmountsOf(all);
        var context = new MyLifeContext(
            amountsUnderARate,
            Mappers.ManualProgramRates.Of(all.Where(ev => !amountsUnderARate.Contains(ev))));

        if (enableMealCarbConsolidation)
            context.JoinCarbsToBoluses(events, earlier);

        return context;
    }

    /// <remarks>
    /// A bolus takes an entry only when it stores the carbs, so not when its amount cannot be read or when it was
    /// mapped before the entry was. One of 0 U stores no bolus but does store the carbs, under its own id. Carbs
    /// that the bolus event names itself are stored whatever its amount, and stand for the entries beside it.
    /// </remarks>
    private void JoinCarbsToBoluses(IReadOnlyCollection<MyLifeEvent> events, IReadOnlyCollection<MyLifeEvent> earlier)
    {
        var carbEntries = new List<CarbEntry>();
        foreach (var ev in events)
        {
            if (!ev.Deleted
                && ev.EventTypeId == MyLifeEventType.CarbCorrection
                && SourceNumber.TryParse(ev.Value, out var carbs))
                carbEntries.Add(new CarbEntry(
                    MyLifeMapperHelpers.BuildEventKey(ev),
                    MyLifeMapperHelpers.ToUnixMilliseconds(ev.EventDateTime),
                    carbs));
        }

        Join(earlier, mappedBefore: true);
        Join(events, mappedBefore: false);

        void Join(IReadOnlyCollection<MyLifeEvent> boluses, bool mappedBefore)
        {
            // The boluses that name their carbs come first, so that no other takes the entry that repeats them.
            var ordered = boluses
                .Where(ev => !ev.Deleted && BolusHandler.IsBolus(ev))
                .Select(ev => (Event: ev, NamesCarbs: NamesCarbs(ev)))
                .OrderByDescending(bolus => bolus.NamesCarbs);
            foreach (var (ev, namesCarbs) in ordered)
            {
                var time = MyLifeMapperHelpers.ToUnixMilliseconds(ev.EventDateTime);
                var beside = carbEntries.Where(c =>
                    Math.Abs(c.Time - time) <= MyLifeTimeConstants.CarbSuppressionWindowMs);

                if (namesCarbs)
                {
                    JoinedCarbEntries.UnionWith(beside.Select(c => c.Key));
                    continue;
                }

                if (mappedBefore || BolusHandler.AmountOf(ev) is null)
                    continue;

                var closest = beside
                    .Where(c => !JoinedCarbEntries.Contains(c.Key))
                    .MinBy(c => Math.Abs(c.Time - time));
                if (closest is null)
                    continue;

                BolusCarbMatches[MyLifeMapperHelpers.BuildEventKey(ev)] = closest.Carbs;
                JoinedCarbEntries.Add(closest.Key);
            }
        }
    }

    private static bool NamesCarbs(MyLifeEvent bolus) =>
        MyLifeMapperHelpers.ResolveBolusCarbs(MyLifeMapperHelpers.ParseInfo(bolus.InformationFromDevice)) is > 0;

    private sealed record CarbEntry(string Key, long Time, double Carbs);
}
