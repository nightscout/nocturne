using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Mappers.Helpers;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.MyLife.Mappers.Handlers;

/// <summary>
/// Handles MyLife carb correction events, creating CarbIntake records under the id of the event. Those of a meal have the
/// group and the time of its bolus. Entries that repeat the carbs a bolus names are left to <see cref="BolusHandler"/>.
/// </summary>
internal sealed class CarbIntakeHandler : IMyLifeHandler
{
    public bool CanHandle(MyLifeEvent ev)
    {
        return ev.EventTypeId == MyLifeEventType.CarbCorrection;
    }

    public IEnumerable<IV4Record> Handle(MyLifeEvent ev, MyLifeContext context) =>
        context.RepeatedCarbEntries.Contains(MyLifeMapperHelpers.BuildEventKey(ev)) || RecordOf(ev, context) is not { } record
            ? []
            : [record];

    /// <summary>The carbs of the entry, also when it repeats those of a bolus, or null when they cannot be read.</summary>
    internal static CarbIntake? RecordOf(MyLifeEvent ev, MyLifeContext context)
    {
        if (!SourceNumber.TryParse(ev.Value, out var carbs))
            return null;

        var bolus = context.BolusOfEntry.GetValueOrDefault(MyLifeMapperHelpers.BuildEventKey(ev));
        var record = MyLifeFactory.CreateCarbIntake(ev, carbs, bolus is null ? null : BolusHandler.GroupOf(bolus));
        if (bolus is not null && bolus.EventDateTime <= context.LastTicks)
            record.Timestamp = MyLifeMapperHelpers.FromInstantTicks(bolus.EventDateTime).UtcDateTime;
        return record;
    }
}
