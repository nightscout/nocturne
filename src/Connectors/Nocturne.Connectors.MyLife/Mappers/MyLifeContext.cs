using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Mappers.Handlers;
using Nocturne.Connectors.MyLife.Mappers.Helpers;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models;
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

    /// <summary>
    /// The bolus each carb entry is grouped with, by the key of the entry. The carbs keep the id of the entry, so they are
    /// one record whichever sync reads the bolus.
    /// </summary>
    internal Dictionary<string, MyLifeEvent> BolusOfEntry { get; } = [];

    /// <summary>The keys of the boluses that <see cref="BolusOfEntry"/> names.</summary>
    internal HashSet<string> BolusesWithEntry { get; } = [];

    /// <summary>The keys of the carb entries that repeat the carbs a bolus names itself.</summary>
    internal HashSet<string> RepeatedCarbEntries { get; } = [];

    /// <summary>By the key of an entry, the boluses that can hold its carbs (<see cref="MealBolus"/>).</summary>
    internal Dictionary<string, List<(string Key, bool NamesCarbs)>> BolusesHoldingEntry { get; } = [];

    /// <summary>The last instant to store a record at, in the ticks of an event. Carbs take the time of a bolus up to it.</summary>
    internal long LastTicks { get; private init; }

    /// <param name="events">The events to map.</param>
    /// <param name="enableMealCarbConsolidation">Whether a carb entry beside a bolus is stored with it.</param>
    /// <param name="earlier">Events from before these.</param>
    /// <param name="later">Events from after these. They decide which bolus a carb entry belongs to, and nothing of the basals.</param>
    /// <param name="lastTicks"><inheritdoc cref="LastTicks" path="/summary"/></param>
    public static MyLifeContext Create(
        IReadOnlyCollection<MyLifeEvent> events,
        bool enableMealCarbConsolidation,
        IReadOnlyCollection<MyLifeEvent>? earlier = null,
        IReadOnlyCollection<MyLifeEvent>? later = null,
        long lastTicks = long.MaxValue
    )
    {
        List<MyLifeEvent> all = [.. earlier ?? [], .. events];
        var amountsUnderARate = ReportedRateCover.AmountsOf(all);
        var context = new MyLifeContext(
            amountsUnderARate,
            Mappers.ManualProgramRates.Of(all.Where(ev => !amountsUnderARate.Contains(ev))))
        {
            LastTicks = lastTicks,
        };

        context.JoinCarbsToBoluses([.. all, .. later ?? []], enableMealCarbConsolidation);
        return context;
    }

    /// <remarks>
    /// A bolus takes the closest entry, but not when its amount cannot be read. Carbs that the bolus event names itself
    /// are stored whatever its amount, and stand for all the entries beside it.
    /// </remarks>
    private void JoinCarbsToBoluses(IReadOnlyCollection<MyLifeEvent> events, bool enabled)
    {
        // By time and key, so that every sync joins the same events the same way, in whatever order mylife sends them.
        var entries = new List<CarbEntry>();
        var boluses = new List<BolusEvent>();
        foreach (var ev in events)
        {
            var time = MyLifeMapperHelpers.ToUnixMilliseconds(ev.EventDateTime);
            if (BolusHandler.IsBolus(ev))
                boluses.Add(new BolusEvent(ev, MyLifeMapperHelpers.BuildEventKey(ev), time, NamesCarbs(ev)));
            else if (!ev.Deleted
                && ev.EventTypeId == MyLifeEventType.CarbCorrection
                && SourceNumber.TryParse(ev.Value, out _))
                entries.Add(new CarbEntry(MyLifeMapperHelpers.BuildEventKey(ev), time));
        }

        entries = [.. entries.OrderBy(entry => entry.Time).ThenBy(entry => entry.Key, StringComparer.Ordinal)];
        // The boluses that name their carbs come first, so that no other takes the entry that repeats them.
        boluses =
        [
            .. boluses.OrderByDescending(bolus => bolus.NamesCarbs)
                .ThenBy(bolus => bolus.Time).ThenBy(bolus => bolus.Key, StringComparer.Ordinal),
        ];

        var live = boluses.Where(bolus => !bolus.Event.Deleted).ToList();
        var taken = new HashSet<string>();
        foreach (var bolus in live.Where(bolus => enabled || !bolus.NamesCarbs))
        {
            var beside = Beside(bolus).Where(entry => !taken.Contains(entry.Key));
            if (!bolus.NamesCarbs)
            {
                beside = BolusHandler.AmountOf(bolus.Event) is null
                    ? []
                    : beside.OrderBy(entry => Math.Abs(entry.Time - bolus.Time)).Take(1);
            }

            foreach (var entry in beside.ToList())
            {
                taken.Add(entry.Key);
                AddHolder(entry, bolus);
                if (!enabled)
                    continue;

                BolusOfEntry[entry.Key] = bolus.Event;
                BolusesWithEntry.Add(bolus.Key);
                if (bolus.NamesCarbs)
                    RepeatedCarbEntries.Add(entry.Key);
            }
        }

        var liveKeys = live.Select(bolus => bolus.Key).ToHashSet();
        foreach (var bolus in boluses.Where(bolus => bolus.Event.Deleted && !liveKeys.Contains(bolus.Key)))
        {
            foreach (var entry in Beside(bolus))
                AddHolder(entry, bolus);
        }

        IEnumerable<CarbEntry> Beside(BolusEvent bolus) =>
            entries.Where(entry => Math.Abs(entry.Time - bolus.Time) <= MyLifeTimeConstants.CarbSuppressionWindowMs);

        void AddHolder(CarbEntry entry, BolusEvent bolus)
        {
            if (!BolusesHoldingEntry.TryGetValue(entry.Key, out var holders))
                BolusesHoldingEntry[entry.Key] = holders = [];
            holders.Add((bolus.Key, bolus.NamesCarbs));
        }
    }

    private static bool NamesCarbs(MyLifeEvent bolus) =>
        MyLifeMapperHelpers.ResolveBolusCarbs(MyLifeMapperHelpers.ParseInfo(bolus.InformationFromDevice)) is > 0;

    private sealed record CarbEntry(string Key, long Time);

    private sealed record BolusEvent(MyLifeEvent Event, string Key, long Time, bool NamesCarbs);
}
