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

    /// <summary>The carbs of each bolus, by the key of its event.</summary>
    internal Dictionary<string, double> BolusCarbMatches { get; } = [];

    /// <summary>The keys of the carb entries whose carbs a bolus stores.</summary>
    internal HashSet<string> JoinedCarbEntries { get; } = [];

    /// <summary>
    /// By the key of the event that stores carbs, the keys of the events an earlier sync can have stored them under:
    /// it saw the entry without its bolus, or with a bolus that mylife has deleted since.
    /// </summary>
    internal Dictionary<string, List<string>> OtherCarbPlaces { get; } = [];

    /// <param name="events">The events to map.</param>
    /// <param name="enableMealCarbConsolidation">Whether a carb entry beside a bolus is stored with it.</param>
    /// <param name="earlier">Events from before these.</param>
    /// <param name="later">Events from after these. They decide which bolus a carb entry belongs to, and nothing of the basals.</param>
    public static MyLifeContext Create(
        IReadOnlyCollection<MyLifeEvent> events,
        bool enableMealCarbConsolidation,
        IReadOnlyCollection<MyLifeEvent>? earlier = null,
        IReadOnlyCollection<MyLifeEvent>? later = null
    )
    {
        List<MyLifeEvent> all = [.. earlier ?? [], .. events];
        var amountsUnderARate = ReportedRateCover.AmountsOf(all);
        var context = new MyLifeContext(
            amountsUnderARate,
            Mappers.ManualProgramRates.Of(all.Where(ev => !amountsUnderARate.Contains(ev))));

        context.JoinCarbsToBoluses([.. all, .. later ?? []], enableMealCarbConsolidation);
        return context;
    }

    /// <remarks>
    /// A bolus takes an entry only when it stores the carbs, so not when its amount cannot be read. One of 0 U stores
    /// no bolus but does store the carbs, under its own id. Carbs that the bolus event names itself are stored
    /// whatever its amount, and stand for the entries beside it.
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
                && SourceNumber.TryParse(ev.Value, out var carbs))
                entries.Add(new CarbEntry(MyLifeMapperHelpers.BuildEventKey(ev), time, carbs));
        }

        entries = [.. entries.OrderBy(entry => entry.Time).ThenBy(entry => entry.Key, StringComparer.Ordinal)];
        // The boluses that name their carbs come first, so that no other takes the entry that repeats them.
        boluses =
        [
            .. boluses.OrderByDescending(bolus => bolus.NamesCarbs)
                .ThenBy(bolus => bolus.Time).ThenBy(bolus => bolus.Key, StringComparer.Ordinal),
        ];

        var taken = new HashSet<string>();
        if (enabled)
        {
            foreach (var bolus in boluses.Where(bolus => !bolus.Event.Deleted))
            {
                foreach (var entry in Take(bolus))
                {
                    if (!bolus.NamesCarbs)
                        BolusCarbMatches[bolus.Key] = entry.Carbs;
                    JoinedCarbEntries.Add(entry.Key);
                    AddOtherPlace(bolus.Key, entry.Key);
                }
            }
        }

        foreach (var bolus in boluses.Where(bolus => bolus.Event.Deleted || !(enabled || bolus.NamesCarbs)))
        {
            foreach (var entry in Take(bolus))
                AddOtherPlace(entry.Key, bolus.Key);
        }

        List<CarbEntry> Take(BolusEvent bolus)
        {
            List<CarbEntry> beside =
            [
                .. entries.Where(entry => !taken.Contains(entry.Key)
                    && Math.Abs(entry.Time - bolus.Time) <= MyLifeTimeConstants.CarbSuppressionWindowMs),
            ];
            if (!bolus.NamesCarbs)
            {
                beside = BolusHandler.AmountOf(bolus.Event) is null
                    ? []
                    : [.. beside.OrderBy(entry => Math.Abs(entry.Time - bolus.Time)).Take(1)];
            }

            taken.UnionWith(beside.Select(entry => entry.Key));
            return beside;
        }

        void AddOtherPlace(string key, string other)
        {
            if (!OtherCarbPlaces.TryGetValue(key, out var others))
                OtherCarbPlaces[key] = others = [];
            others.Add(other);
        }
    }

    private static bool NamesCarbs(MyLifeEvent bolus) =>
        MyLifeMapperHelpers.ResolveBolusCarbs(MyLifeMapperHelpers.ParseInfo(bolus.InformationFromDevice)) is > 0;

    private sealed record CarbEntry(string Key, long Time, double Carbs);

    private sealed record BolusEvent(MyLifeEvent Event, string Key, long Time, bool NamesCarbs);
}
