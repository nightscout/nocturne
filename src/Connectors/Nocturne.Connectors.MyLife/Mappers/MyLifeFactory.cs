using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.MyLife.Configurations;
using Nocturne.Connectors.MyLife.Mappers.Helpers;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.MyLife.Mappers;

/// <summary>
/// Factory for creating model instances from MyLife events.
/// Provides common initialization logic for all record types.
/// </summary>
internal static class MyLifeFactory
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<MyLifeConnectorConfiguration>();

    /// <summary>The legacy id of the records of the event with <paramref name="eventKey"/>, but for a glucose reading, a basal and an implied site change.</summary>
    internal static string TreatmentId(string eventKey) => LegacyIds.Of("treatment", eventKey);

    /// <summary>The legacy id of the site change that the needle priming with <paramref name="eventKey"/> implies.</summary>
    internal static string SiteChangeId(string eventKey) => $"{TreatmentId(eventKey)}-sitechange";

    /// <summary>The legacy id of the glucose reading of the event with <paramref name="eventKey"/>.</summary>
    internal static string ReadingId(string eventKey) => LegacyIds.Of("entry", eventKey);

    internal static T CreateBase<T>(MyLifeEvent ev)
        where T : IV4Record, new()
    {
        var timestamp = MyLifeMapperHelpers.FromInstantTicks(ev.EventDateTime);

        return new T
        {
            Timestamp = timestamp.UtcDateTime,
            LegacyId = TreatmentId(MyLifeMapperHelpers.BuildEventKey(ev)),
        };
    }

    internal static SensorGlucose CreateSensorGlucose(MyLifeEvent ev, double mgdl)
    {
        var timestamp = MyLifeMapperHelpers.FromInstantTicks(ev.EventDateTime);

        return new SensorGlucose
        {
            Timestamp = timestamp.UtcDateTime,
            LegacyId = ReadingId(MyLifeMapperHelpers.BuildEventKey(ev)),
            Mgdl = mgdl,
        };
    }

    internal static Bolus CreateBolus(
        MyLifeEvent ev,
        double insulin,
        Nocturne.Core.Models.V4.BolusType? bolusType = null,
        double? duration = null,
        Guid? correlationId = null
    )
    {
        var bolus = CreateBase<Bolus>(ev);
        bolus.Insulin = insulin;
        bolus.BolusType = bolusType;
        bolus.Duration = duration;
        bolus.CorrelationId = correlationId;
        return bolus;
    }

    internal static CarbIntake CreateCarbIntake(
        MyLifeEvent ev,
        double carbs,
        Guid? correlationId = null
    )
    {
        var carbIntake = CreateBase<CarbIntake>(ev);
        carbIntake.Carbs = carbs;
        carbIntake.CorrelationId = correlationId;
        return carbIntake;
    }

    internal static BGCheck CreateBGCheck(MyLifeEvent ev, double glucose)
    {
        var bgCheck = CreateBase<BGCheck>(ev);
        bgCheck.Glucose = glucose;
        bgCheck.GlucoseType = GlucoseType.Finger;
        bgCheck.Units = GlucoseUnit.MgDl;
        return bgCheck;
    }

    internal static Note CreateNote(
        MyLifeEvent ev,
        string text,
        string? eventType = null,
        bool isAnnouncement = false
    )
    {
        var note = CreateBase<Note>(ev);
        note.Text = text;
        note.EventType = eventType;
        note.IsAnnouncement = isAnnouncement;
        return note;
    }

    internal static DeviceEvent CreateDeviceEvent(
        MyLifeEvent ev,
        DeviceEventType eventType,
        string? notes = null
    )
    {
        var deviceEvent = CreateBase<DeviceEvent>(ev);
        deviceEvent.EventType = eventType;
        deviceEvent.Notes = notes;
        return deviceEvent;
    }

    internal static BolusCalculation CreateBolusCalculation(
        MyLifeEvent ev,
        double? bloodGlucoseInput = null,
        double? carbInput = null,
        double? insulinOnBoard = null,
        double? insulinRecommendationForCarbs = null,
        Guid? correlationId = null
    )
    {
        var calc = CreateBase<BolusCalculation>(ev);
        calc.BloodGlucoseInput = bloodGlucoseInput;
        calc.CarbInput = carbInput;
        calc.InsulinOnBoard = insulinOnBoard;
        calc.InsulinRecommendationForCarbs = insulinRecommendationForCarbs;
        calc.CorrelationId = correlationId;
        return calc;
    }
}
