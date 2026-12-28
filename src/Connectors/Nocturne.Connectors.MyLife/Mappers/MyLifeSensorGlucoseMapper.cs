using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.MyLife.Mappers;

/// <summary>
/// Maps MyLife glucose events to SensorGlucose records.
/// </summary>
internal sealed class MyLifeSensorGlucoseMapper
{
    internal static bool IsReading(MyLifeEvent ev) =>
        ev.EventTypeId is MyLifeEventType.Glucose or MyLifeEventType.ManualGlucoseAlt;

    internal static IEnumerable<SensorGlucose> Map(IEnumerable<MyLifeEvent> events)
    {
        var list = new List<SensorGlucose>();
        foreach (var ev in events)
        {
            if (ev.Deleted)
                continue;

            if (!IsReading(ev))
                continue;

            if (!SourceNumber.TryParse(ev.Value, out var value))
                continue;

            var sensorGlucose = MyLifeFactory.CreateSensorGlucose(ev, value);
            list.Add(sensorGlucose);
        }

        return list;
    }
}
