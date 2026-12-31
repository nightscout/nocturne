using Nocturne.API.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Authorization;

/// <summary>
/// The scope that reads each record type a source's latest records list: the one its own v4 read requires. A type
/// that is not here is not listed.
/// </summary>
/// <remarks>State spans have one scope for each category, so <see cref="StateSpanReadScopeGuard"/> decides them.</remarks>
internal static class RecordReadScopes
{
    public static readonly IReadOnlyDictionary<Type, LatestRecordType> Types = new Dictionary<Type, LatestRecordType>
    {
        [typeof(SensorGlucose)] = LatestRecordType.SensorGlucose,
        [typeof(MeterGlucose)] = LatestRecordType.MeterGlucose,
        [typeof(Calibration)] = LatestRecordType.Calibration,
        [typeof(Bolus)] = LatestRecordType.Bolus,
        [typeof(CarbIntake)] = LatestRecordType.CarbIntake,
        [typeof(BolusCalculation)] = LatestRecordType.BolusCalculation,
        [typeof(DeviceEvent)] = LatestRecordType.DeviceEvent,
        [typeof(BGCheck)] = LatestRecordType.BGCheck,
        [typeof(Note)] = LatestRecordType.Note,
        [typeof(ApsSnapshot)] = LatestRecordType.ApsSnapshot,
        [typeof(PumpSnapshot)] = LatestRecordType.PumpSnapshot,
        [typeof(UploaderSnapshot)] = LatestRecordType.UploaderSnapshot,
        [typeof(SensorStateReport)] = LatestRecordType.SensorStateReport,
        [typeof(DeviceStatusExtras)] = LatestRecordType.DeviceStatusExtras,
        [typeof(TempBasal)] = LatestRecordType.TempBasal,
        [typeof(BasalInjection)] = LatestRecordType.BasalInjection,
        [typeof(StateSpan)] = LatestRecordType.StateSpan,
        [typeof(ProfileActivation)] = LatestRecordType.ProfileActivation,
        [typeof(HeartRate)] = LatestRecordType.HeartRate,
        [typeof(StepCount)] = LatestRecordType.StepCount,
        [typeof(FluidIntake)] = LatestRecordType.FluidIntake,
        [typeof(BodyWeight)] = LatestRecordType.BodyWeight,
    };

    public static readonly IReadOnlyDictionary<LatestRecordType, string> Scopes = new Dictionary<LatestRecordType, string>
    {
        [LatestRecordType.SensorGlucose] = Scope.GlucoseRead,
        [LatestRecordType.MeterGlucose] = Scope.GlucoseRead,
        [LatestRecordType.Calibration] = Scope.GlucoseRead,
        [LatestRecordType.BGCheck] = Scope.GlucoseRead,
        [LatestRecordType.Bolus] = Scope.TreatmentsRead,
        [LatestRecordType.CarbIntake] = Scope.TreatmentsRead,
        [LatestRecordType.BolusCalculation] = Scope.TreatmentsRead,
        [LatestRecordType.Note] = Scope.TreatmentsRead,
        [LatestRecordType.TempBasal] = Scope.TreatmentsRead,
        [LatestRecordType.BasalInjection] = Scope.TreatmentsRead,
        [LatestRecordType.DeviceEvent] = Scope.DevicesRead,
        [LatestRecordType.ApsSnapshot] = Scope.DevicesRead,
        [LatestRecordType.PumpSnapshot] = Scope.DevicesRead,
        [LatestRecordType.UploaderSnapshot] = Scope.DevicesRead,
        [LatestRecordType.SensorStateReport] = Scope.DevicesRead,
        [LatestRecordType.DeviceStatusExtras] = Scope.DevicesRead,
        [LatestRecordType.ProfileActivation] = Scope.TherapyRead,
        [LatestRecordType.BodyWeight] = Scope.TherapyRead,
        [LatestRecordType.HeartRate] = Scope.HeartRateRead,
        [LatestRecordType.StepCount] = Scope.StepCountRead,
        [LatestRecordType.FluidIntake] = Scope.FoodRead,
    };

    public static ReadableRecords ReadableBy(IReadOnlySet<string> grantedScopes)
    {
        var categories = StateSpanReadScopeGuard.ReadableCategories(grantedScopes);
        return new ReadableRecords(
            Types
                .Where(t => t.Value == LatestRecordType.StateSpan
                    ? categories.Count > 0
                    : Scopes.TryGetValue(t.Value, out var scope) && Scope.Satisfies(grantedScopes, scope))
                .Select(t => t.Key)
                .ToHashSet(),
            [.. categories.Select(c => c.ToString())]);
    }

    /// <summary>Whether <see cref="ReadableBy"/> leaves out nothing.</summary>
    public static bool IsEverything(ReadableRecords readable) =>
        readable.Models.Count == Types.Count && readable.SpanCategories.Count == Enum.GetValues<StateSpanCategory>().Length;
}
