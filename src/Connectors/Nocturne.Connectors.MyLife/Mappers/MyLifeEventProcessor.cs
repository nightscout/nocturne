using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.MyLife.Mappers.Handlers;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.MyLife.Mappers;

/// <summary>
/// Processes MyLife events and maps them to granular models.
/// </summary>
public class MyLifeEventProcessor
{
    private static readonly IReadOnlyList<IMyLifeHandler> Handlers =
    [
        new BGCheckHandler(),
        new ProfileSwitchHandler(), // Must come before IndicationHandler
        new IndicationHandler(),
        new BolusHandler(),
        new CarbIntakeHandler(),
        new NoteHandler(),
        new PrimingHandler(),
        new DeviceEventHandler(),
    ];

    /// <summary>
    /// Maps MyLife events to SensorGlucose records.
    /// </summary>
    public IEnumerable<SensorGlucose> MapSensorGlucose(
        IEnumerable<MyLifeEvent> events)
    {
        return MyLifeSensorGlucoseMapper.Map(events);
    }

    /// <summary>
    /// Maps MyLife events to all record types (Bolus, CarbIntake, BGCheck, Note, DeviceEvent, etc.)
    /// </summary>
    public MyLifeResult MapRecords(
        IEnumerable<MyLifeEvent> events,
        bool enableMealCarbConsolidation)
    {
        var eventList = events.ToList();
        var context = MyLifeContext.Create(eventList, enableMealCarbConsolidation);

        return MapRecords(eventList, context);
    }

    /// <summary>
    /// Maps MyLife events using a pre-built context. This allows building context from a wider
    /// event set (e.g. for cross-month consolidation) while only iterating a subset for output.
    /// </summary>
    public MyLifeResult MapRecords(IReadOnlyList<MyLifeEvent> events, MyLifeContext context)
    {
        var result = new MyLifeResult();

        foreach (var ev in events)
        {
            if (BolusHandler.IsBolus(ev))
                result.BolusEvents.Add(BolusHandler.ServedRecordOf(ev));

            if (ev.Deleted) continue;

            result.UnreadDualBolusFields.UnionWith(BolusHandler.UnreadDualFields(ev));

            foreach (var handler in Handlers)
            {
                if (!handler.CanHandle(ev)) continue;

                var records = handler.Handle(ev, context);
                foreach (var record in records)
                {
                    result.Add(record);
                }

                break;
            }
        }

        result.DecompositionBatches.AddRange(context.DecompositionBatches);
        return result;
    }
}

/// <summary>
/// Result container for mapping operations, organizing records by type.
/// </summary>
public class MyLifeResult
{
    public List<DecompositionBatch> DecompositionBatches { get; } = [];
    public List<Bolus> Boluses { get; } = [];

    /// <summary>Every bolus event, the deleted ones included. One whose insulin could not be read is not among <see cref="Boluses"/>.</summary>
    public List<FeedRecord> BolusEvents { get; } = [];

    /// <inheritdoc cref="BolusHandler.UnreadDualFields"/>
    public SortedSet<string> UnreadDualBolusFields { get; } = new(StringComparer.Ordinal);

    public List<CarbIntake> CarbIntakes { get; } = [];
    public List<BGCheck> BGChecks { get; } = [];
    public List<BolusCalculation> BolusCalculations { get; } = [];
    public List<Note> Notes { get; } = [];
    public List<DeviceEvent> DeviceEvents { get; } = [];

    internal void Add(IV4Record record)
    {
        switch (record)
        {
            case Bolus bolus:
                Boluses.Add(bolus);
                break;
            case CarbIntake carbIntake:
                CarbIntakes.Add(carbIntake);
                break;
            case BGCheck bgCheck:
                BGChecks.Add(bgCheck);
                break;
            case BolusCalculation bolusCalculation:
                BolusCalculations.Add(bolusCalculation);
                break;
            case Note note:
                Notes.Add(note);
                break;
            case DeviceEvent deviceEvent:
                DeviceEvents.Add(deviceEvent);
                break;
        }
    }

    /// <summary>
    /// Gets all records as a flat list.
    /// </summary>
    public IEnumerable<IV4Record> AllRecords =>
        Boluses.Cast<IV4Record>()
            .Concat(CarbIntakes)
            .Concat(BGChecks)
            .Concat(BolusCalculations)
            .Concat(Notes)
            .Concat(DeviceEvents);

    /// <summary>
    /// Gets the total count of all records.
    /// </summary>
    public int TotalCount =>
        Boluses.Count +
        CarbIntakes.Count +
        BGChecks.Count +
        BolusCalculations.Count +
        Notes.Count +
        DeviceEvents.Count;
}
