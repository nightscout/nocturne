using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Nightscout.Services;

/// <summary>Which switches the records of a Nightscout treatment are stored by.</summary>
public static class NightscoutTreatmentSwitches
{
    /// <summary>The types of record a treatment holds. Treatments are read when one of them is on.</summary>
    public static readonly IReadOnlyList<SyncDataType> Types =
    [
        SyncDataType.Boluses, SyncDataType.CarbIntake, SyncDataType.ManualBG,
        SyncDataType.BolusCalculations, SyncDataType.Notes, SyncDataType.DeviceEvents
    ];

    /// <summary>
    ///     The switches that records of a treatment without one of their own go by. A temp basal is insulin, as a bolus is:
    ///     someone who takes the insulin of their pump from another source would have it twice. A profile switch changes the
    ///     profile in use. Any other record without a switch comes with every treatment that is read.
    /// </summary>
    private static readonly IReadOnlyDictionary<Type, SyncDataType> WithoutOwn = new Dictionary<Type, SyncDataType>
    {
        [typeof(TempBasal)] = SyncDataType.Boluses,
        [typeof(ProfileActivation)] = SyncDataType.Profiles,
    };

    /// <summary>The switches that decide which records of a treatment are stored.</summary>
    public static readonly IReadOnlyList<SyncDataType> All = [.. Types.Union(WithoutOwn.Values)];

    /// <inheritdoc cref="RecordSwitches.Of"/>
    public static IReadOnlyDictionary<Type, IReadOnlyList<SyncDataType>> Of(IReadOnlyCollection<SyncDataType> supported) =>
        RecordSwitches.Of(supported, WithoutOwn);

    /// <inheritdoc cref="RecordSwitches.Off"/>
    public static IReadOnlySet<Type> Off(IReadOnlyCollection<SyncDataType> supported, IReadOnlySet<SyncDataType> active) =>
        RecordSwitches.Off(supported, active, WithoutOwn);
}
