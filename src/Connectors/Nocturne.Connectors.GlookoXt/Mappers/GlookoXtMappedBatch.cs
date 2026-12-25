using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.GlookoXt.Mappers;

/// <summary>Everything one batch of Glooko XT records fans out into, one list per Nocturne record type.</summary>
public sealed class GlookoXtMappedBatch
{
    public List<SensorGlucose> SensorGlucose { get; } = [];
    public List<BGCheck> BGChecks { get; } = [];
    public List<Bolus> Boluses { get; } = [];
    public List<BolusCalculation> BolusCalculations { get; } = [];
    public List<BasalInjection> BasalInjections { get; } = [];
    public List<CarbIntake> CarbIntakes { get; } = [];
    public List<TempBasal> TempBasals { get; } = [];
    public List<DeviceEvent> DeviceEvents { get; } = [];
    public List<SystemEvent> SystemEvents { get; } = [];
    public List<StateSpan> StateSpans { get; } = [];
    public List<Profile> Profiles { get; } = [];
    public List<Note> Notes { get; } = [];

    /// <summary>
    ///     Pieces of pump modes that others cover, with no length. Only one that an earlier read stored is written, to take
    ///     its time back.
    /// </summary>
    public List<StateSpan> CoveredModes { get; } = [];

    /// <summary>How many records have no id or no time that reads, so what they hold is not known.</summary>
    public int Unreadable { get; internal set; }
}
