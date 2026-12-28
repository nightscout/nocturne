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

    /// <summary>Every readable carb entry with a bolus beside it, by its event, for <see cref="MealCarbs"/>.</summary>
    internal Dictionary<MyLifeEvent, MealEntry> MealEntries { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The last instant to store a record at, in the ticks of an event. Carbs take the time of a bolus up to it.</summary>
    internal long LastTicks { get; private init; }

    /// <param name="events">The events to map.</param>
    /// <param name="enableMealCarbConsolidation">Whether a carb entry beside a bolus is stored with it.</param>
    /// <param name="earlier">Events from before these.</param>
    /// <param name="later">Events from after these. They decide which bolus a carb entry belongs to, and nothing of the basals.</param>
    /// <param name="lastTicks"><inheritdoc cref="LastTicks" path="/summary"/></param>
    /// <param name="deletes">
    /// Whether this sync deletes the records of a deleted event, every one by default. Those of another stay stored, and
    /// so still hold the carbs of their meal.
    /// </param>
    public static MyLifeContext Create(
        IReadOnlyCollection<MyLifeEvent> events,
        bool enableMealCarbConsolidation,
        IReadOnlyCollection<MyLifeEvent>? earlier = null,
        IReadOnlyCollection<MyLifeEvent>? later = null,
        long lastTicks = long.MaxValue,
        Func<MyLifeEvent, bool>? deletes = null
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

        context.JoinCarbsToBoluses([.. all, .. later ?? []], enableMealCarbConsolidation, ev => ev.Deleted && deletes?.Invoke(ev) != false);
        return context;
    }

    /// <remarks>
    /// A bolus takes the closest entry, but not when its amount cannot be read. Carbs that the bolus event names itself
    /// are stored whatever its amount, and stand for all the entries beside it.
    /// </remarks>
    private void JoinCarbsToBoluses(IReadOnlyCollection<MyLifeEvent> events, bool enabled, Func<MyLifeEvent, bool> isGone)
    {
        // By time and key, so that every sync joins the same events the same way, in whatever order mylife sends them.
        var entries = new List<CarbEntry>();
        var boluses = new List<BolusEvent>();
        foreach (var ev in events)
        {
            var time = MyLifeMapperHelpers.ToUnixMilliseconds(ev.EventDateTime);
            if (BolusHandler.IsBolus(ev))
                boluses.Add(new BolusEvent(ev, MyLifeMapperHelpers.BuildEventKey(ev), time, NamesCarbs(ev)));
            else if (ev.EventTypeId == MyLifeEventType.CarbCorrection && SourceNumber.TryParse(ev.Value, out var carbs))
                entries.Add(new CarbEntry(ev, MyLifeMapperHelpers.BuildEventKey(ev), time, carbs));
        }

        // mylife can send an event both live and deleted. It is then live.
        var liveKeys = entries.Where(entry => !entry.Event.Deleted).Select(entry => entry.Key)
            .Concat(boluses.Where(bolus => !bolus.Event.Deleted).Select(bolus => bolus.Key)).ToHashSet();
        entries.RemoveAll(entry => entry.Event.Deleted && liveKeys.Contains(entry.Key));
        boluses.RemoveAll(bolus => bolus.Event.Deleted && liveKeys.Contains(bolus.Key));

        entries = [.. entries.OrderBy(entry => entry.Time).ThenBy(entry => entry.Key, StringComparer.Ordinal)];
        // The boluses that name their carbs come first, so that no other takes the entry that repeats them.
        boluses =
        [
            .. boluses.OrderByDescending(bolus => bolus.NamesCarbs)
                .ThenBy(bolus => bolus.Time).ThenBy(bolus => bolus.Key, StringComparer.Ordinal),
        ];

        var taken = new HashSet<string>();
        foreach (var bolus in boluses.Where(bolus => enabled && !bolus.Event.Deleted))
        {
            var beside = entries.Where(entry => !entry.Event.Deleted && !taken.Contains(entry.Key) && AreBeside(entry, bolus));
            if (!bolus.NamesCarbs)
            {
                beside = BolusHandler.AmountOf(bolus.Event) is null
                    ? []
                    : beside.OrderBy(entry => Math.Abs(entry.Time - bolus.Time)).Take(1);
            }

            foreach (var entry in beside.ToList())
            {
                taken.Add(entry.Key);
                BolusOfEntry[entry.Key] = bolus.Event;
                BolusesWithEntry.Add(bolus.Key);
                if (bolus.NamesCarbs)
                    RepeatedCarbEntries.Add(entry.Key);
            }
        }

        foreach (var entry in entries.DistinctBy(entry => entry.Key))
        {
            var joined = BolusOfEntry.GetValueOrDefault(entry.Key);
            List<MealBolus> holders =
            [
                .. boluses
                    .Where(bolus => AreBeside(entry, bolus) && CanHold(bolus, entry, joined))
                    .OrderByDescending(bolus => bolus.Event == joined)
                    .ThenBy(bolus => Math.Abs(entry.Time - bolus.Time))
                    .Select(bolus => new MealBolus(MyLifeFactory.TreatmentId(bolus.Key), bolus.NamesCarbs, isGone(bolus.Event)))
                    .Distinct(),
            ];
            if (holders.Count > 0)
                MealEntries[entry.Event] = new MealEntry(
                    MyLifeFactory.TreatmentId(entry.Key), entry.Carbs, isGone(entry.Event), holders);
        }

        // An entry repeats the carbs of one bolus. One that is deleted no longer says of which.
        bool CanHold(BolusEvent bolus, CarbEntry entry, MyLifeEvent? joined) =>
            !bolus.NamesCarbs || bolus.Event.Deleted || (enabled && (bolus.Event == joined || entry.Event.Deleted));

        static bool AreBeside(CarbEntry entry, BolusEvent bolus) =>
            Math.Abs(entry.Time - bolus.Time) <= MyLifeTimeConstants.CarbSuppressionWindowMs;
    }

    private static bool NamesCarbs(MyLifeEvent bolus) =>
        MyLifeMapperHelpers.ResolveBolusCarbs(MyLifeMapperHelpers.ParseInfo(bolus.InformationFromDevice)) is > 0;

    private sealed record CarbEntry(MyLifeEvent Event, string Key, long Time, double Carbs);

    private sealed record BolusEvent(MyLifeEvent Event, string Key, long Time, bool NamesCarbs);
}
