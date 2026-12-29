using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>A kind of record a treatment is stored as.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TreatmentRecordKind>))]
public enum TreatmentRecordKind
{
    Bolus,
    Carbs,
    BgCheck,
    Note,
    DeviceEvent,
    BasalInjection,
    TempBasal,
    Override,
    TemporaryTarget,
}
