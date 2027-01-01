using System.Linq.Expressions;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The rule for a field a person changed on a connector's record: it keeps the person's value whatever the
/// source sends for it later, and every other field follows the source.
/// </summary>
/// <remarks>
/// Who writes decides, by the audit actor. A person (<see cref="AuditContextExtensions.IsPerson"/>) marks the fields
/// they change in <see cref="IPersonEditedEntity.EditedFields"/>. A connector, or other work of the system, leaves the
/// marked fields as they are. An uploader's or an API client's write is neither: it is stored whole, and a marked field
/// it changes is no longer the person's. Of a night sent as a Nightscout activity, whoever sends it, only what an
/// activity can say is written (<see cref="TakeWhatAnActivityCannotSay"/>). A marked field that a later edit leaves out
/// keeps its value, since no sync would fill it again.
/// <para>
/// A field that no form lets a person change (a key, provenance, a link to another record or to a device, the UTC
/// offset, which a client can fill in by itself) is never marked, so it follows the source. Values that only mean
/// something together are one field.
/// </para>
/// </remarks>
public static class PersonEdits
{
    private static readonly Field<BolusEntity>[] BolusFields =
    [
        Time<BolusEntity>(),
        Of<BolusEntity, double>(nameof(Bolus.Insulin), e => e.Insulin, (e, v) => e.Insulin = v),
        Of<BolusEntity, double?>(nameof(Bolus.Programmed), e => e.Programmed, (e, v) => e.Programmed = v),
        Of<BolusEntity, double?>(nameof(Bolus.Delivered), e => e.Delivered, (e, v) => e.Delivered = v),
        Of<BolusEntity, string?>(nameof(Bolus.BolusType), e => e.BolusType, (e, v) => e.BolusType = v, UnlessLeftOut),
        Of<BolusEntity, (bool Automatic, string Kind)>(
            nameof(Bolus.Kind),
            e => (e.Automatic, e.BolusKind),
            (e, v) => (e.Automatic, e.BolusKind) = v,
            (before, after) => IsAlgorithm(before) != IsAlgorithm(after)) with
        {
            Properties = [nameof(BolusEntity.Automatic), nameof(BolusEntity.BolusKind)],
        },
        Of<BolusEntity, double?>(nameof(Bolus.Duration), e => e.Duration, (e, v) => e.Duration = v),
        Of<BolusEntity, double?>(
            nameof(Bolus.ImmediateInsulin), e => e.ImmediateInsulin, (e, v) => e.ImmediateInsulin = v, UnlessLeftOut),
        Of<BolusEntity, (string? Type, string? Context)>(
            nameof(Bolus.InsulinType),
            e => (e.InsulinType, e.InsulinContextJson),
            (e, v) => (e.InsulinType, e.InsulinContextJson) = v,
            IsAnotherInsulin,
            IsAnotherInsulin) with
        {
            Properties = [nameof(BolusEntity.InsulinType), nameof(BolusEntity.InsulinContextJson)],
        },
        Of<BolusEntity, double?>(nameof(Bolus.Unabsorbed), e => e.Unabsorbed, (e, v) => e.Unabsorbed = v, UnlessLeftOut),
    ];

    private static readonly Field<CarbIntakeEntity>[] CarbIntakeFields =
    [
        Time<CarbIntakeEntity>(),
        Of<CarbIntakeEntity, double>(nameof(CarbIntake.Carbs), e => e.Carbs, (e, v) => e.Carbs = v),
        Of<CarbIntakeEntity, double?>(nameof(CarbIntake.CarbTime), e => e.CarbTime, (e, v) => e.CarbTime = v),
        Of<CarbIntakeEntity, int?>(nameof(CarbIntake.AbsorptionTime), e => e.AbsorptionTime, (e, v) => e.AbsorptionTime = v),
        Of<CarbIntakeEntity, double?>(nameof(CarbIntake.FatGrams), e => e.FatGrams, (e, v) => e.FatGrams = v, UnlessLeftOut),
        Of<CarbIntakeEntity, double?>(nameof(CarbIntake.ProteinGrams), e => e.ProteinGrams, (e, v) => e.ProteinGrams = v, UnlessLeftOut),
    ];

    private static readonly Field<BGCheckEntity>[] BGCheckFields =
    [
        Time<BGCheckEntity>(),
        Of<BGCheckEntity, (double Glucose, string? Units)>(
            nameof(BGCheck.Glucose),
            e => (e.Glucose, e.Units),
            (e, v) => (e.Glucose, e.Units) = v,
            (before, after) => before.Glucose != after.Glucose || IsMmol(before.Units) != IsMmol(after.Units)) with
        {
            Properties = [nameof(BGCheckEntity.Glucose), nameof(BGCheckEntity.Units)],
        },
        Of<BGCheckEntity, string?>(
            nameof(BGCheck.GlucoseType), e => e.GlucoseType, (e, v) => e.GlucoseType = v,
            (before, after) => UnlessLeftOut(before ?? nameof(GlucoseType.Finger), after)),
    ];

    private static readonly Field<DeviceEventEntity>[] DeviceEventFields =
    [
        Time<DeviceEventEntity>(),
        Of<DeviceEventEntity, string>(nameof(DeviceEvent.EventType), e => e.EventType, (e, v) => e.EventType = v),
        Of<DeviceEventEntity, string?>(nameof(DeviceEvent.Notes), e => e.Notes, (e, v) => e.Notes = v, IsAnotherText),
    ];

    private static readonly Field<NoteEntity>[] NoteFields =
    [
        Time<NoteEntity>(),
        Of<NoteEntity, string>(nameof(Note.Text), e => e.Text, (e, v) => e.Text = v),
        Of<NoteEntity, string?>(nameof(Note.EventType), e => e.EventType, (e, v) => e.EventType = v, IsAnotherText),
        Of<NoteEntity, bool>(nameof(Note.IsAnnouncement), e => e.IsAnnouncement, (e, v) => e.IsAnnouncement = v),
    ];

    /// <remarks>
    /// <see cref="TempBasal.EndTimestamp"/> stands for the length: a span whose length a person set still follows its
    /// source to another start, and one whose start they set still takes the source's length. A length is compared to
    /// the second, since a client sends it in minutes, which seldom divide into the ticks it was stored with.
    /// </remarks>
    private static readonly Field<TempBasalEntity>[] TempBasalFields =
    [
        Of<TempBasalEntity, DateTime>(
            nameof(TempBasalEntity.Timestamp),
            e => e.Timestamp,
            (e, v) => (e.Timestamp, e.EndTimestamp) = (v, e.EndTimestamp + (v - e.Timestamp)),
            IsAnotherTime),
        Of<TempBasalEntity, TimeSpan?>(
            nameof(TempBasal.EndTimestamp),
            e => e.EndTimestamp - e.Timestamp,
            (e, v) => e.EndTimestamp = e.Timestamp + v,
            (before, after) => before is { } length && after is { } other
                ? (length - other).Duration() >= TimeSpan.FromSeconds(1)
                : before != after) with
        {
            Properties = [nameof(TempBasalEntity.Timestamp), nameof(TempBasalEntity.EndTimestamp)],
        },
        Of<TempBasalEntity, (double? Rate, double? Extended, double? Percent, bool FromSchedule, string Origin, string? Evidence)>(
            nameof(TempBasal.Rate),
            e => (e.Rate, e.ExtendedBolusRate, e.Percent, e.RateFromSchedule, e.Origin, e.OriginEvidence),
            (e, v) =>
            {
                if (e.Origin != v.Origin)
                    RestateOrigin(e, v.Origin);
                (e.Rate, e.ExtendedBolusRate, e.Percent, e.RateFromSchedule, e.Origin, e.OriginEvidence) = v;
            },
            // The rate over the schedule of an extended bolus moves with the schedule, which is no edit of the bolus.
            (before, after) => before.Origin != after.Origin || before.Extended != after.Extended
                || (after.Extended is null && before.Rate != after.Rate)) with
        {
            Properties =
            [
                nameof(TempBasalEntity.Rate), nameof(TempBasalEntity.ExtendedBolusRate), nameof(TempBasalEntity.Percent),
                nameof(TempBasalEntity.RateFromSchedule),
                nameof(TempBasalEntity.Origin), nameof(TempBasalEntity.OriginEvidence),
            ],
        },
    ];

    /// <summary>Makes the uploaded fields the row keeps agree with <paramref name="origin"/>, as the edit that set it did.</summary>
    private static void RestateOrigin(TempBasalEntity row, string origin)
    {
        var kept = MapperHelpers.DeserializeJson<Dictionary<string, object?>>(row.AdditionalPropertiesJson);
        if (Enum.TryParse<TempBasalOrigin>(origin, out var stated) && TempBasalUploadedFields.Restate(kept, stated) is var fields)
            row.AdditionalPropertiesJson = fields is { Count: > 0 } ? JsonSerializer.Serialize(fields) : null;
    }

    private static readonly Field<BasalInjectionEntity>[] BasalInjectionFields =
    [
        Time<BasalInjectionEntity>(),
        Of<BasalInjectionEntity, double>(nameof(BasalInjection.Units), e => e.Units, (e, v) => e.Units = v),
        Of<BasalInjectionEntity, string?>(
            nameof(BasalInjection.InsulinContext),
            e => e.InsulinContextJson,
            (e, v) => e.InsulinContextJson = v,
            (before, after) => IsAnotherInsulin((null, before), (null, after)),
            (before, after) => IsAnotherInsulin((null, before), (null, after))) with
        {
            Properties = [nameof(BasalInjectionEntity.InsulinContextJson)],
        },
        Of<BasalInjectionEntity, string?>(
            nameof(BasalInjection.Notes), e => e.Notes, (e, v) => e.Notes = v, IsAnotherText),
    ];

    /// <remarks>
    /// The side of the sensor's range belongs to the value: a reading a person corrected would else still read LOW.
    /// </remarks>
    private static readonly Field<SensorGlucoseEntity>[] SensorGlucoseFields =
    [
        Time<SensorGlucoseEntity>(),
        Of<SensorGlucoseEntity, (double Mgdl, string? Processing, double? Smoothed, double? Unsmoothed, string? OutsideRange)>(
            nameof(SensorGlucose.Mgdl),
            e => (e.Mgdl, e.GlucoseProcessing, e.SmoothedMgdl, e.UnsmoothedMgdl, e.OutsideSensorRange),
            (e, v) => (e.Mgdl, e.GlucoseProcessing, e.SmoothedMgdl, e.UnsmoothedMgdl, e.OutsideSensorRange) = v,
            (before, after) => before.Mgdl != after.Mgdl || UnlessLeftOut(before.Smoothed, after.Smoothed)
                || UnlessLeftOut(before.Unsmoothed, after.Unsmoothed) || UnlessLeftOut(before.OutsideRange, after.OutsideRange)) with
        {
            Properties =
            [
                nameof(SensorGlucoseEntity.Mgdl), nameof(SensorGlucoseEntity.GlucoseProcessing),
                nameof(SensorGlucoseEntity.SmoothedMgdl), nameof(SensorGlucoseEntity.UnsmoothedMgdl),
                nameof(SensorGlucoseEntity.OutsideSensorRange),
            ],
        },
        Of<SensorGlucoseEntity, string?>(nameof(SensorGlucose.Direction), e => e.Direction, (e, v) => e.Direction = v, UnlessLeftOut),
        Of<SensorGlucoseEntity, double?>(nameof(SensorGlucose.TrendRate), e => e.TrendRate, (e, v) => e.TrendRate = v, UnlessLeftOut),
        Of<SensorGlucoseEntity, int?>(nameof(SensorGlucose.Noise), e => e.Noise, (e, v) => e.Noise = v, UnlessLeftOut),
        Of<SensorGlucoseEntity, double?>(nameof(SensorGlucose.Filtered), e => e.Filtered, (e, v) => e.Filtered = v, UnlessLeftOut),
        Of<SensorGlucoseEntity, double?>(nameof(SensorGlucose.Unfiltered), e => e.Unfiltered, (e, v) => e.Unfiltered = v, UnlessLeftOut),
        Of<SensorGlucoseEntity, double?>(nameof(SensorGlucose.Delta), e => e.Delta, (e, v) => e.Delta = v, UnlessLeftOut),
        Of<SensorGlucoseEntity, (string? Quality, string? Status)>(
            nameof(SensorGlucose.Quality),
            e => (e.Quality, e.SensorStatus),
            (e, v) => (e.Quality, e.SensorStatus) = v,
            (before, after) => UnlessLeftOut(before.Quality, after.Quality) || UnlessLeftOut(before.Status, after.Status)) with
        {
            Properties = [nameof(SensorGlucoseEntity.Quality), nameof(SensorGlucoseEntity.SensorStatus)],
        },
    ];

    private static readonly Field<MeterGlucoseEntity>[] MeterGlucoseFields =
    [
        Time<MeterGlucoseEntity>(),
        Of<MeterGlucoseEntity, double>(nameof(MeterGlucose.Mgdl), e => e.Mgdl, (e, v) => e.Mgdl = v),
    ];

    /// <remarks>The slope, the intercept and the scale are one formula, so an edit of one keeps the three.</remarks>
    private static readonly Field<CalibrationEntity>[] CalibrationFields =
    [
        Time<CalibrationEntity>(),
        Of<CalibrationEntity, (double? Slope, double? Intercept, double? Scale)>(
            nameof(Calibration.Slope),
            e => (e.Slope, e.Intercept, e.Scale),
            (e, v) => (e.Slope, e.Intercept, e.Scale) = v,
            (before, after) => UnlessLeftOut(before.Slope, after.Slope) || UnlessLeftOut(before.Intercept, after.Intercept)
                || UnlessLeftOut(before.Scale, after.Scale),
            fill: (before, after) => (after.Slope ?? before.Slope, after.Intercept ?? before.Intercept, after.Scale ?? before.Scale)) with
        {
            Properties = [nameof(CalibrationEntity.Slope), nameof(CalibrationEntity.Intercept), nameof(CalibrationEntity.Scale)],
        },
    ];

    /// <remarks>The recommended dose and its two parts are one field, since the parts add up to it. An edit
    /// that leaves out the whole changed a part, so the whole is made again: the stored one is a dose of the old parts.</remarks>
    private static readonly Field<BolusCalculationEntity>[] BolusCalculationFields =
    [
        Time<BolusCalculationEntity>(),
        Of<BolusCalculationEntity, (double? Glucose, string? Source)>(
            nameof(BolusCalculation.BloodGlucoseInput),
            e => (e.BloodGlucoseInput, e.BloodGlucoseInputSource),
            (e, v) => (e.BloodGlucoseInput, e.BloodGlucoseInputSource) = v,
            (before, after) => UnlessLeftOut(before.Glucose, after.Glucose) || UnlessLeftOut(before.Source, after.Source),
            fill: (before, after) => (after.Glucose ?? before.Glucose, after.Source ?? before.Source)) with
        {
            Properties = [nameof(BolusCalculationEntity.BloodGlucoseInput), nameof(BolusCalculationEntity.BloodGlucoseInputSource)],
        },
        Of<BolusCalculationEntity, double?>(nameof(BolusCalculation.CarbInput), e => e.CarbInput, (e, v) => e.CarbInput = v, UnlessLeftOut),
        Of<BolusCalculationEntity, double?>(
            nameof(BolusCalculation.InsulinOnBoard), e => e.InsulinOnBoard, (e, v) => e.InsulinOnBoard = v, UnlessLeftOut),
        Of<BolusCalculationEntity, (double? Whole, double? ForCorrection, double? ForCarbs)>(
            nameof(BolusCalculation.InsulinRecommendation),
            e => (e.InsulinRecommendation, e.InsulinRecommendationForCorrection, e.InsulinRecommendationForCarbs),
            (e, v) => (e.InsulinRecommendation, e.InsulinRecommendationForCorrection, e.InsulinRecommendationForCarbs) = v,
            (before, after) => UnlessLeftOut(before.Whole, after.Whole) || UnlessLeftOut(before.ForCorrection, after.ForCorrection)
                || UnlessLeftOut(before.ForCarbs, after.ForCarbs),
            fill: (before, after) =>
            {
                var (forCorrection, forCarbs) = (after.ForCorrection ?? before.ForCorrection, after.ForCarbs ?? before.ForCarbs);
                return (after.Whole ?? BolusCalculation.WholeRecommendation(forCarbs, forCorrection), forCorrection, forCarbs);
            }) with
        {
            Properties =
            [
                nameof(BolusCalculationEntity.InsulinRecommendation), nameof(BolusCalculationEntity.InsulinRecommendationForCorrection),
                nameof(BolusCalculationEntity.InsulinRecommendationForCarbs),
            ],
        },
        Of<BolusCalculationEntity, double?>(nameof(BolusCalculation.CarbRatio), e => e.CarbRatio, (e, v) => e.CarbRatio = v, UnlessLeftOut),
        Of<BolusCalculationEntity, string?>(
            nameof(BolusCalculation.CalculationType), e => e.CalculationType, (e, v) => e.CalculationType = v, UnlessLeftOut),
        Of<BolusCalculationEntity, double?>(
            nameof(BolusCalculation.InsulinProgrammed), e => e.InsulinProgrammed, (e, v) => e.InsulinProgrammed = v, UnlessLeftOut),
        Of<BolusCalculationEntity, double?>(
            nameof(BolusCalculation.EnteredInsulin), e => e.EnteredInsulin, (e, v) => e.EnteredInsulin = v, UnlessLeftOut),
        Of<BolusCalculationEntity, (double? Now, double? Extended)>(
            nameof(BolusCalculation.SplitNow),
            e => (e.SplitNow, e.SplitExt),
            (e, v) => (e.SplitNow, e.SplitExt) = v,
            (before, after) => UnlessLeftOut(before.Now, after.Now) || UnlessLeftOut(before.Extended, after.Extended),
            fill: (before, after) => (after.Now ?? before.Now, after.Extended ?? before.Extended)) with
        {
            Properties = [nameof(BolusCalculationEntity.SplitNow), nameof(BolusCalculationEntity.SplitExt)],
        },
        Of<BolusCalculationEntity, double?>(nameof(BolusCalculation.PreBolus), e => e.PreBolus, (e, v) => e.PreBolus = v, UnlessLeftOut),
    ];

    /// <remarks>
    /// A person sets the start, the end or both. An end they set stands for the length, so it follows the source to another
    /// start, and stays theirs when an app moves the span whole; with their start alone, the end is the one the source
    /// sends. An end another span gave the row (<see cref="StateSpanEntity.SupersededById"/>), or lost it, is no edit. The
    /// category owns the metadata whole, which means something else in another one.
    /// </remarks>
    private static readonly Field<StateSpanEntity>[] StateSpanFields =
    [
        Of<StateSpanEntity, DateTime>(
            nameof(V4RecordBase.Timestamp),
            e => e.StartTimestamp,
            (e, v) => (e.StartTimestamp, e.EndTimestamp) = (v, e.EndTimestamp < v ? v + (e.EndTimestamp - e.StartTimestamp) : e.EndTimestamp),
            IsAnotherTime) with
        {
            Properties = [nameof(StateSpanEntity.StartTimestamp)],
        },
        Of<StateSpanEntity, (TimeSpan? Length, DateTime? End, Guid? EndedBy)>(
            nameof(StateSpanEntity.EndTimestamp),
            e => (e.EndTimestamp - e.StartTimestamp, e.EndTimestamp, e.SupersededById),
            (e, v) => e.EndTimestamp = v.EndedBy is null ? e.StartTimestamp + v.Length : e.EndTimestamp,
            (before, after) => after.EndedBy is null && IsAnotherEnd(before.End, after.End) && !(before.EndedBy is not null && after.End is null),
            (before, after) => IsAnotherEnd(before.End, after.End) && IsAnotherLength(before.Length, after.Length)) with
        {
            Properties = [nameof(StateSpanEntity.EndTimestamp)],
            IsAlwaysSent = true,
        },
        Of<StateSpanEntity, string>(nameof(StateSpan.State), e => e.State, (e, v) => e.State = v),
        Of<StateSpanEntity, (string Category, string? Metadata)>(
            nameof(StateSpan.Category),
            e => (e.Category, e.MetadataJson),
            (e, v) => (e.Category, e.MetadataJson) = v,
            (before, after) => before.Category != after.Category,
            (before, after) => before.Category != after.Category) with
        {
            Properties = [nameof(StateSpanEntity.Category), nameof(StateSpanEntity.MetadataJson)],
        },
    ];

    /// <remarks>The creation time a body weight keeps as text is the time it was measured, so it goes with it.</remarks>
    private static readonly Field<BodyWeightEntity>[] BodyWeightFields =
    [
        Of<BodyWeightEntity, (long Mills, string? CreatedAt)>(
            nameof(V4RecordBase.Timestamp),
            e => (e.Mills, e.CreatedAt),
            (e, v) => (e.Mills, e.CreatedAt) = v,
            (before, after) => before.Mills != after.Mills,
            (before, after) => before.Mills != after.Mills) with
        {
            Properties = [nameof(BodyWeightEntity.Mills), nameof(BodyWeightEntity.CreatedAt)],
        },
        Of<BodyWeightEntity, decimal>(nameof(BodyWeight.WeightKg), e => e.WeightKg, (e, v) => e.WeightKg = v),
        Of<BodyWeightEntity, decimal?>(
            nameof(BodyWeight.BodyFatPercent), e => e.BodyFatPercent, (e, v) => e.BodyFatPercent = v, UnlessLeftOut),
        Of<BodyWeightEntity, decimal?>(nameof(BodyWeight.LeanMassKg), e => e.LeanMassKg, (e, v) => e.LeanMassKg = v, UnlessLeftOut),
    ];

    private static readonly Field<HeartRateEntity>[] HeartRateFields =
    [
        Of<HeartRateEntity, DateTime>(nameof(HeartRate.Timestamp), e => e.Timestamp, (e, v) => e.Timestamp = v, IsAnotherTime),
        Of<HeartRateEntity, int>(nameof(HeartRate.Bpm), e => e.Bpm, (e, v) => e.Bpm = v),
        Of<HeartRateEntity, int>(nameof(HeartRate.Accuracy), e => e.Accuracy, (e, v) => e.Accuracy = v, UnlessZero),
    ];

    private static readonly Field<StepCountEntity>[] StepCountFields =
    [
        Of<StepCountEntity, DateTime>(nameof(StepCount.Timestamp), e => e.Timestamp, (e, v) => e.Timestamp = v, IsAnotherTime),
        Of<StepCountEntity, int>(nameof(StepCount.Metric), e => e.Metric, (e, v) => e.Metric = v),
    ];

    private static readonly Field<FluidIntakeEntity>[] FluidIntakeFields =
    [
        Of<FluidIntakeEntity, DateTime>(nameof(FluidIntake.Timestamp), e => e.Timestamp, (e, v) => e.Timestamp = v, IsAnotherTime),
        Of<FluidIntakeEntity, decimal>(nameof(FluidIntake.VolumeMl), e => e.VolumeMl, (e, v) => e.VolumeMl = v),
    ];

    /// <remarks>
    /// The start, the end and the length are one field: with one of them from the source, a night could end before it starts.
    /// How the source detected the night is its own.
    /// </remarks>
    private static readonly Field<SleepSessionEntity>[] SleepSessionFields =
    [
        Of<SleepSessionEntity, (DateTime Start, DateTime End, long DurationMs)>(
            nameof(V4RecordBase.Timestamp),
            e => (e.StartTime, e.EndTime, e.DurationMs),
            (e, v) => (e.StartTime, e.EndTime, e.DurationMs) = v,
            (before, after) => IsAnotherTime(before.Start, after.Start) || IsAnotherEnd(before.End, after.End)
                || UnlessZero(before.DurationMs, after.DurationMs)) with
        {
            Properties =
            [
                nameof(SleepSessionEntity.StartTime), nameof(SleepSessionEntity.EndTime), nameof(SleepSessionEntity.DurationMs),
            ],
        },
        Of<SleepSessionEntity, string?>(nameof(SleepSession.Timezone), e => e.Timezone, (e, v) => e.Timezone = v, UnlessLeftOut),
        Of<SleepSessionEntity, string>(
            nameof(SleepSession.Type), e => e.Type, (e, v) => e.Type = v,
            (before, after) => before != after && after != nameof(SleepSessionType.Unknown)),
        Of<SleepSessionEntity, bool?>(nameof(SleepSession.IsMainSleep), e => e.IsMainSleep, (e, v) => e.IsMainSleep = v, UnlessLeftOut),
        Of<SleepSessionEntity, SleepTotals>(
            nameof(SleepSession.TotalSleepMs),
            TotalsOf,
            (e, v) => (e.TotalSleepMs, e.TotalAwakeMs, e.DeepSleepMs, e.LightSleepMs, e.RemSleepMs, e.SleepLatencyMs, e.Efficiency,
                e.RestlessPeriods) = v,
            IsAnotherTotal) with
        {
            Properties =
            [
                nameof(SleepSessionEntity.TotalSleepMs), nameof(SleepSessionEntity.TotalAwakeMs), nameof(SleepSessionEntity.DeepSleepMs),
                nameof(SleepSessionEntity.LightSleepMs), nameof(SleepSessionEntity.RemSleepMs), nameof(SleepSessionEntity.SleepLatencyMs),
                nameof(SleepSessionEntity.Efficiency), nameof(SleepSessionEntity.RestlessPeriods),
            ],
        },
        Of<SleepSessionEntity, short?>(nameof(SleepSession.SleepScore), e => e.SleepScore, (e, v) => e.SleepScore = v, UnlessLeftOut),
        Of<SleepSessionEntity, float?>(nameof(SleepSession.AvgHeartRate), e => e.AvgHeartRate, (e, v) => e.AvgHeartRate = v, UnlessLeftOut),
        Of<SleepSessionEntity, float?>(nameof(SleepSession.MinHeartRate), e => e.MinHeartRate, (e, v) => e.MinHeartRate = v, UnlessLeftOut),
        Of<SleepSessionEntity, float?>(nameof(SleepSession.AvgHrv), e => e.AvgHrv, (e, v) => e.AvgHrv = v, UnlessLeftOut),
        Of<SleepSessionEntity, float?>(
            nameof(SleepSession.AvgBreathRate), e => e.AvgBreathRate, (e, v) => e.AvgBreathRate = v, UnlessLeftOut),
        Of<SleepSessionEntity, float?>(nameof(SleepSession.AvgSpo2), e => e.AvgSpo2, (e, v) => e.AvgSpo2 = v, UnlessLeftOut),
        Of<SleepSessionEntity, ICollection<SleepStageEntity>>(
            nameof(SleepSession.Stages),
            e => e.Stages,
            (e, v) => e.Stages = [.. v.Select(stage => new SleepStageEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = stage.TenantId,
                SleepSessionId = e.Id,
                StartTime = stage.StartTime,
                EndTime = stage.EndTime,
                Stage = stage.Stage,
                Ordinal = stage.Ordinal,
            })],
            (before, after) => after.Count > 0 && AreOtherStages(before, after),
            AreOtherStages),
        Of<SleepSessionEntity, ICollection<SleepBiometricSampleEntity>>(
            nameof(SleepSession.BiometricSamples),
            e => e.BiometricSamples,
            (e, v) => e.BiometricSamples = [.. v.Select(sample => new SleepBiometricSampleEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = sample.TenantId,
                SleepSessionId = e.Id,
                Timestamp = sample.Timestamp,
                HeartRate = sample.HeartRate,
                Hrv = sample.Hrv,
                Spo2 = sample.Spo2,
                RespirationRate = sample.RespirationRate,
                Movement = sample.Movement,
            })],
            (before, after) => after.Count > 0 && AreOtherSamples(before, after),
            AreOtherSamples),
    ];

    private readonly record struct SleepTotals(
        long Asleep, long? Awake, long? Deep, long? Light, long? Rem, long? Latency, float? Efficiency, int? RestlessPeriods);

    private static SleepTotals TotalsOf(SleepSessionEntity night) => new(
        night.TotalSleepMs, night.TotalAwakeMs, night.DeepSleepMs, night.LightSleepMs, night.RemSleepMs, night.SleepLatencyMs,
        night.Efficiency, night.RestlessPeriods);

    private static bool IsAnotherTotal(SleepTotals before, SleepTotals after) =>
        UnlessLeftOut(before.Awake, after.Awake) || UnlessLeftOut(before.Deep, after.Deep) || UnlessLeftOut(before.Light, after.Light)
        || UnlessLeftOut(before.Rem, after.Rem) || UnlessLeftOut(before.Latency, after.Latency)
        || UnlessLeftOut(before.Efficiency, after.Efficiency) || UnlessLeftOut(before.RestlessPeriods, after.RestlessPeriods)
        || UnlessZero(before.Asleep, after.Asleep);

    private static bool AreOtherStages(ICollection<SleepStageEntity> before, ICollection<SleepStageEntity> after)
    {
        return !Read(before).SequenceEqual(Read(after));

        static IEnumerable<(DateTime, DateTime, string)> Read(IEnumerable<SleepStageEntity> stages) =>
            stages.OrderBy(s => s.Ordinal).ThenBy(s => s.StartTime)
                .Select(s => (RecordTime.AtMillisecond(s.StartTime), RecordTime.AtMillisecond(s.EndTime), s.Stage));
    }

    private static bool AreOtherSamples(
        ICollection<SleepBiometricSampleEntity> before, ICollection<SleepBiometricSampleEntity> after)
    {
        return !Read(before).SequenceEqual(Read(after));

        static IEnumerable<(DateTime, float?, float?, float?, float?, float?)> Read(IEnumerable<SleepBiometricSampleEntity> samples) =>
            samples.OrderBy(s => s.Timestamp)
                .Select(s => (RecordTime.AtMillisecond(s.Timestamp), s.HeartRate, s.Hrv, s.Spo2, s.RespirationRate, s.Movement));
    }

    private const string MetadataPrefix = nameof(StateSpan.Metadata) + "/";

    /// <summary>
    /// Keys that are never a person's: how long the span was uploaded or how it ended, which follow its times, and which
    /// record it came from, who sent it and when.
    /// </summary>
    private static readonly string[] MetadataOfTheSource =
    [
        StateSpanMetadataExtensions.UploadedDurationKey, UploadedLength.ExactKey, StateSpanMetadataExtensions.ExpiredEndKey,
        StateSpanMetadataExtensions.CollectionKey, StateSpanMetadataExtensions.OriginSourceKey, StateSpanMetadataExtensions.UtcOffsetKey,
        UploadedAppFields.EnteredByKey, ActivityStateSpanMapper.SleepActivityTypeKey, "createdAt", "dateString", "timestamp",
    ];

    /// <summary>Whether a client that sends the end in whole minutes and a start gives another one.</summary>
    private static bool IsAnotherEnd(DateTime? before, DateTime? after) =>
        before is { } end && after is { } other ? IsAnotherLength(end - other, TimeSpan.Zero) : before != after;

    /// <summary>As <see cref="IsAnotherEnd"/>, for the length.</summary>
    private static bool IsAnotherLength(TimeSpan? before, TimeSpan? after) =>
        before is { } length && after is { } other ? (length - other).Duration() >= TimeSpan.FromSeconds(1) : before != after;

    /// <summary>
    /// <see cref="StateSpanFields"/> and a field for each key of the metadata that <paramref name="metadata"/> or
    /// <paramref name="marks"/> name: an edit of a target's upper end leaves its reason to the source. A key with a comma
    /// cannot be kept in the list of names, so it follows the source.
    /// </summary>
    private static Field<StateSpanEntity>[] FieldsOf(string[]? marks, params ReadOnlySpan<string?> metadata) =>
        [.. StateSpanFields, .. MetadataFields<StateSpanEntity>(e => e.MetadataJson, (e, v) => e.MetadataJson = v, marks, metadata)];

    /// <summary><see cref="SleepSessionFields"/> and the metadata of a night, as <see cref="FieldsOf"/> reads that of a span.</summary>
    private static Field<SleepSessionEntity>[] SleepFieldsOf(string[]? marks, params ReadOnlySpan<string?> metadata) =>
        [.. SleepSessionFields, .. MetadataFields<SleepSessionEntity>(e => e.MetadataJson, (e, v) => e.MetadataJson = v, marks, metadata)];

    private static IEnumerable<Field<T>> MetadataFields<T>(
        Func<T, string?> read, Action<T, string?> write, string[]? marks, ReadOnlySpan<string?> metadata)
    {
        var keys = (marks ?? []).Where(IsOfMetadata).Select(mark => mark[MetadataPrefix.Length..]).ToHashSet(StringComparer.Ordinal);
        foreach (var json in metadata)
            keys.UnionWith(MetadataOf(json).Select(field => field.Key));
        return keys.Where(key => !MetadataOfTheSource.Contains(key) && !key.Contains(',')).Order(StringComparer.Ordinal)
            .Select(key => MetadataField(key, read, write));
    }

    private static bool IsOfMetadata(string field) => field.StartsWith(MetadataPrefix, StringComparison.Ordinal);

    private static Field<T> MetadataField<T>(string key, Func<T, string?> read, Action<T, string?> write) =>
        Of<T, string?>(
            MetadataPrefix + key,
            e => MetadataOf(read(e)).TryGetPropertyValue(key, out var value) ? value?.ToJsonString() ?? "null" : null,
            (e, v) =>
            {
                var fields = MetadataOf(read(e));
                fields.Remove(key);
                if (v is not null)
                    fields[key] = JsonNode.Parse(v);
                write(e, fields.Count == 0 ? null : fields.ToJsonString());
            },
            (before, after) => after is not null && IsAnotherValue(before, after),
            IsAnotherValue) with
        {
            Properties = [$"{nameof(StateSpanEntity.MetadataJson)}/{key}"],
        };

    private static JsonObject MetadataOf(string? json) => json is null ? [] : JsonNode.Parse(json) as JsonObject ?? [];

    private static bool IsAnotherValue(string? before, string? after) =>
        before is null || after is null ? before != after : !JsonNode.DeepEquals(JsonNode.Parse(before), JsonNode.Parse(after));

    /// <summary>
    /// Runs <paramref name="write"/>, which writes onto the stored <paramref name="row"/>, and settles the fields a
    /// person changed for <paramref name="writer"/>. A row that keeps no edits is only written.
    /// </summary>
    internal static void Write(object row, IAuditContext? writer, Action write)
    {
        switch (row)
        {
            case BolusEntity bolus: Write(bolus, BolusFields, writer, write); break;
            case CarbIntakeEntity carbIntake: Write(carbIntake, CarbIntakeFields, writer, write); break;
            case BGCheckEntity check: Write(check, BGCheckFields, writer, write); break;
            case DeviceEventEntity deviceEvent: Write(deviceEvent, DeviceEventFields, writer, write); break;
            case NoteEntity note: Write(note, NoteFields, writer, write); break;
            case TempBasalEntity tempBasal: Write(tempBasal, TempBasalFields, writer, write); break;
            case BasalInjectionEntity injection: Write(injection, BasalInjectionFields, writer, write); break;
            case SensorGlucoseEntity reading: Write(reading, SensorGlucoseFields, writer, write); break;
            case MeterGlucoseEntity reading: Write(reading, MeterGlucoseFields, writer, write); break;
            case CalibrationEntity calibration: Write(calibration, CalibrationFields, writer, write); break;
            case BolusCalculationEntity calculation: Write(calculation, BolusCalculationFields, writer, write); break;
            case BodyWeightEntity weight: Write(weight, BodyWeightFields, writer, write); break;
            case HeartRateEntity heartRate: Write(heartRate, HeartRateFields, writer, write); break;
            case StepCountEntity steps: Write(steps, StepCountFields, writer, write); break;
            case FluidIntakeEntity fluid: Write(fluid, FluidIntakeFields, writer, write); break;
            default: write(); break;
        }
    }

    /// <summary>
    /// <paramref name="replacement"/> as <paramref name="writer"/> would have written it onto
    /// <paramref name="stored"/>, with the edits it then holds: for a write that stores a new row in place of the
    /// one it changes.
    /// </summary>
    public static CarbIntake Onto(CarbIntake stored, CarbIntake replacement, IAuditContext? writer)
    {
        var row = CarbIntakeMapper.ToEntity(stored);
        Write(row, writer, () => CarbIntakeMapper.UpdateEntity(row, replacement));
        var written = CarbIntakeMapper.ToDomainModel(row);
        written.Id = replacement.Id;
        return written;
    }

    /// <summary>Whether a write of <paramref name="writer"/> leaves <paramref name="row"/> at the time a person gave it.</summary>
    internal static bool KeepsTime(object row, IAuditContext? writer) =>
        writer.IsSystemWriter()
        && row is IPersonEditedEntity { EditedFields: { } edited } && edited.Contains(nameof(V4RecordBase.Timestamp));

    /// <summary>
    /// Makes <paramref name="replacement"/>, the new row that takes the place of <paramref name="stored"/>, what
    /// <paramref name="writer"/> would have written onto it, with the edits it then holds.
    /// </summary>
    /// <param name="stored">Read with its stages and samples when <see cref="ReadsWhole"/> says so.</param>
    /// <param name="replacement">The row of <paramref name="sent"/>.</param>
    /// <param name="sent">The night as the writer sent it.</param>
    /// <param name="writer">Who writes.</param>
    internal static void Onto(SleepSessionEntity stored, SleepSessionEntity replacement, SleepSession sent, IAuditContext? writer)
    {
        if (!ReadsWhole(stored, sent, writer))
            return;

        // Of a deleted night only what a person changed comes back, not what its source measured.
        var isLive = stored.DeletedAt is null;
        if (sent is { SentAsActivity: true, SentWithoutLength: true }
            && (isLive || stored.EditedFields?.Contains(nameof(V4RecordBase.Timestamp)) == true))
        {
            replacement.EndTime = ActivityStateSpanMapper.EndOfKeptLength(replacement.StartTime, stored.StartTime, stored.EndTime);
            replacement.DurationMs = replacement.TotalSleepMs = stored.DurationMs;
        }
        if (sent.SentAsActivity && isLive)
            TakeWhatAnActivityCannotSay(stored, replacement);
        var fields = SleepFieldsOf(stored.EditedFields, stored.MetadataJson, replacement.MetadataJson);
        var row = new SleepSessionEntity { EditedFields = stored.EditedFields };
        CopyAll(stored, row);
        Write(row, fields, IsOfConnector(stored), writer, () => CopyAll(replacement, row));
        CopyAll(row, replacement);
        replacement.EditedFields = row.EditedFields;

        void CopyAll(SleepSessionEntity from, SleepSessionEntity to)
        {
            foreach (var field in fields)
                field.Copy(from, to);
        }
    }

    /// <summary>Whether a connector reads the night again. The Google Health and Oura imports store one with no data source.</summary>
    private static bool IsOfConnector(SleepSessionEntity night) =>
        DataSources.IsConnector(night.DataSource)
        || (string.IsNullOrEmpty(night.DataSource) && night.OriginalId is not null
            && night.Source is nameof(SleepSource.Google) or nameof(SleepSource.Oura));

    /// <summary>
    /// Gives <paramref name="edit"/>, a night sent as a Nightscout activity
    /// (<see cref="ActivityStateSpanMapper.ToSleepSession"/>), what an activity cannot say from <paramref name="stored"/>: it knows
    /// the times, whether the night is a nap, and the notes, and gives the time from start to end for the length and for
    /// the time asleep.
    /// </summary>
    private static void TakeWhatAnActivityCannotSay(SleepSessionEntity stored, SleepSessionEntity edit)
    {
        if (!IsAnotherTime(stored.StartTime, edit.StartTime) && !IsAnotherEnd(stored.EndTime, edit.EndTime))
            edit.DurationMs = stored.DurationMs;
        var saysTheKind = MetadataOf(edit.MetadataJson).ContainsKey(ActivityStateSpanMapper.SleepActivityTypeKey);
        if (!saysTheKind || (stored.Type == nameof(SleepSessionType.Nap)) == (edit.Type == nameof(SleepSessionType.Nap)))
            edit.Type = stored.Type;
        // A night that came as an activity has its length for the time asleep, which goes with the length.
        var asleepThroughout = new SleepTotals(stored.DurationMs, null, null, null, null, null, null, null);
        string[] taken =
        [
            .. TotalsOf(stored) == asleepThroughout ? [] : new[] { nameof(SleepSession.TotalSleepMs) },
            nameof(SleepSession.Timezone), nameof(SleepSession.IsMainSleep), nameof(SleepSession.SleepScore),
            nameof(SleepSession.AvgHeartRate), nameof(SleepSession.MinHeartRate), nameof(SleepSession.AvgHrv),
            nameof(SleepSession.AvgBreathRate), nameof(SleepSession.AvgSpo2), nameof(SleepSession.Stages),
            nameof(SleepSession.BiometricSamples),
        ];
        foreach (var field in SleepSessionFields.Where(field => taken.Contains(field.Name)))
            field.Copy(stored, edit);
        (edit.DetectionMethod, edit.SourceDevice, edit.SourceApp) = (stored.DetectionMethod, stored.SourceDevice, stored.SourceApp);

        var metadata = MetadataOf(edit.MetadataJson);
        foreach (var (key, value) in MetadataOf(stored.MetadataJson))
            if (!ActivityStateSpanMapper.SleepMetadataKeys.Contains(key))
                metadata.TryAdd(key, value?.DeepClone());
        edit.MetadataJson = metadata.Count == 0 ? null : metadata.ToJsonString();
    }

    /// <summary>
    /// Whether a write of <paramref name="writer"/> onto <paramref name="stored"/> sets or meets a person's edit, or leaves
    /// out what the night holds because it was sent as an activity.
    /// </summary>
    internal static bool ReadsWhole(SleepSessionEntity stored, SleepSession sent, IAuditContext? writer) =>
        (sent.SentAsActivity && stored.DeletedAt is null) || stored.EditedFields is not null || writer.IsPerson();

    /// <summary><see cref="Write(object, IAuditContext, Action)"/> for a write of <paramref name="sent"/> onto a time span.</summary>
    internal static void Write(StateSpanEntity row, StateSpan sent, IAuditContext? writer, Action write)
    {
        var (category, metadata) = (row.Category, row.MetadataJson);
        Write(row, FieldsOf(row.EditedFields, row.MetadataJson, StateSpanMapper.ToEntity(sent).MetadataJson), DataSources.IsConnector(row.Source), writer, () =>
        {
            write();
            metadata = row.MetadataJson;
        });
        var moved = row.Category != category;
        if (moved)
            row.MetadataJson = metadata;
        if ((moved || row.EditedFields?.Contains(nameof(StateSpan.Category)) == true) && row.EditedFields?.Any(IsOfMetadata) == true)
        {
            var kept = row.EditedFields.Where(field => !IsOfMetadata(field)).ToArray();
            row.EditedFields = kept.Length == 0 ? null : kept;
        }
    }

    /// <summary>
    /// <paramref name="sent"/> as <paramref name="writer"/>, who is no person, may write it onto <paramref name="row"/>,
    /// and whose the end then is. The end of a span is decided with its neighbours (<see cref="StateSpanSettlement"/>),
    /// so the fields a person holds are put into what is sent, not back onto the row.
    /// </summary>
    internal static (StateSpan Sent, SpanEndBy EndBy) Onto(StateSpanEntity row, StateSpan sent, IAuditContext? writer, SpanEndBy by)
    {
        if (row.EditedFields is null || writer.IsPerson())
            return (sent, by);

        var copy = StateSpanMapper.ToEntity(StateSpanMapper.ToDomainModel(row));
        (copy.EditedFields, copy.SupersededById) = (row.EditedFields, row.SupersededById);
        Write(copy, sent, writer, () =>
        {
            StateSpanMapper.UpdateEntity(copy, sent);
            (copy.Source, copy.EndTimestamp, copy.SupersededById) = (row.Source, sent.EndTimestamp, null);
        });
        row.EditedFields = copy.EditedFields;
        if (copy.EditedFields is not { } held)
            return (sent, by);

        var holdsLength = writer.IsSystemWriter() && held.Contains(nameof(StateSpanEntity.EndTimestamp));
        var written = StateSpanMapper.ToDomainModel(copy);
        (written.Id, written.RecordId, written.OpenedFromRecordAt) = (sent.Id, sent.RecordId, sent.OpenedFromRecordAt);
        (written.Source, written.OriginalId) = (sent.Source, sent.OriginalId);
        if (holdsLength && row.SupersededById is not null)
            written.EndTimestamp = row.EndTimestamp;
        if (written.EndTimestamp - written.StartTimestamp != sent.EndTimestamp - sent.StartTimestamp)
            written.Metadata = written.Metadata.WithoutUploadedLength();
        return (written, holdsLength ? SpanEndBy.Fold : by);
    }

    /// <summary>
    /// Runs <paramref name="write"/> a second time, on a context of its own, when a person's edit committed between its
    /// read of a row and its save (<see cref="IPersonEditedEntity"/>). A row of <typeparamref name="TRow"/> is written
    /// again for any other token of its own too. A write that failed after its commit (<see cref="CommittedWrite"/>) is not:
    /// the second would find nothing changed, and answer so.
    /// </summary>
    internal static async Task<TResult> AgainAsync<TRow, TResult>(Func<Task<TResult>> write)
    {
        try
        {
            return await write();
        }
        catch (DbUpdateConcurrencyException ex) when (ex.Entries.Any(entry => entry.Entity is TRow or IPersonEditedEntity)
            && !CommittedWrite.TryGet<object>(ex, out _))
        {
            return await write();
        }
    }

    /// <summary>
    /// Writes onto <paramref name="kept"/> the fields a person changed on <paramref name="copy"/>, a second row of the
    /// same record, and marks them there. A field a person changed on both keeps the value of <paramref name="kept"/>
    /// when <paramref name="keptIsLater"/> says so of the properties it is stored in. Of a time span only the marks are
    /// taken: its times are settled with its neighbours, and <see cref="Repositories.V4.StoredCopies"/> gives it the values.
    /// </summary>
    internal static void Take(object kept, object copy, Func<IReadOnlyList<string>, bool> keptIsLater)
    {
        switch (kept, copy)
        {
            case (BolusEntity row, BolusEntity from): Take(row, from, BolusFields, keptIsLater); break;
            case (CarbIntakeEntity row, CarbIntakeEntity from): Take(row, from, CarbIntakeFields, keptIsLater); break;
            case (BGCheckEntity row, BGCheckEntity from): Take(row, from, BGCheckFields, keptIsLater); break;
            case (DeviceEventEntity row, DeviceEventEntity from): Take(row, from, DeviceEventFields, keptIsLater); break;
            case (NoteEntity row, NoteEntity from): Take(row, from, NoteFields, keptIsLater); break;
            case (TempBasalEntity row, TempBasalEntity from): Take(row, from, TempBasalFields, keptIsLater); break;
            case (BasalInjectionEntity row, BasalInjectionEntity from): Take(row, from, BasalInjectionFields, keptIsLater); break;
            case (SensorGlucoseEntity row, SensorGlucoseEntity from): Take(row, from, SensorGlucoseFields, keptIsLater); break;
            case (MeterGlucoseEntity row, MeterGlucoseEntity from): Take(row, from, MeterGlucoseFields, keptIsLater); break;
            case (CalibrationEntity row, CalibrationEntity from): Take(row, from, CalibrationFields, keptIsLater); break;
            case (BolusCalculationEntity row, BolusCalculationEntity from): Take(row, from, BolusCalculationFields, keptIsLater); break;
            case (StateSpanEntity row, StateSpanEntity { EditedFields: { } edited }):
                row.EditedFields = [.. (row.EditedFields ?? []).Union(edited).Order(StringComparer.Ordinal)];
                break;
            case (StateSpanEntity, StateSpanEntity): break;
            default: throw new ArgumentException($"{kept.GetType().Name} and {copy.GetType().Name} keep no edits of one record.", nameof(kept));
        }
    }

    /// <summary>The properties that the marked fields of <paramref name="row"/> are stored in, as the audit log names them.</summary>
    internal static IReadOnlySet<string> PropertiesMarked(object row) => PropertiesOf(row, markedAlone: true);

    /// <summary>The fields a person can change on <paramref name="row"/>, each with the properties it is stored in.</summary>
    internal static IReadOnlyList<(string Name, IReadOnlyList<string> Properties)> EditableFields(object row)
    {
        return row switch
        {
            BolusEntity => Of(BolusFields),
            CarbIntakeEntity => Of(CarbIntakeFields),
            BGCheckEntity => Of(BGCheckFields),
            DeviceEventEntity => Of(DeviceEventFields),
            NoteEntity => Of(NoteFields),
            TempBasalEntity => Of(TempBasalFields),
            BasalInjectionEntity => Of(BasalInjectionFields),
            SensorGlucoseEntity => Of(SensorGlucoseFields),
            MeterGlucoseEntity => Of(MeterGlucoseFields),
            CalibrationEntity => Of(CalibrationFields),
            BolusCalculationEntity => Of(BolusCalculationFields),
            StateSpanEntity span => Of(FieldsOf(span.EditedFields)),
            _ => [],
        };

        static IReadOnlyList<(string, IReadOnlyList<string>)> Of<T>(Field<T>[] fields) => [.. fields.Select(f => (f.Name, f.Properties))];
    }

    private static IReadOnlySet<string> PropertiesOf(object row, bool markedAlone)
    {
        return row switch
        {
            BolusEntity bolus => Of(bolus, BolusFields),
            CarbIntakeEntity carbIntake => Of(carbIntake, CarbIntakeFields),
            BGCheckEntity check => Of(check, BGCheckFields),
            DeviceEventEntity deviceEvent => Of(deviceEvent, DeviceEventFields),
            NoteEntity note => Of(note, NoteFields),
            TempBasalEntity { EditedFields: { } edited } tempBasal when edited.Contains(nameof(TempBasalEntity.Timestamp)) =>
                Of(tempBasal, TempBasalFields).Append(nameof(TempBasalEntity.EndTimestamp)).ToHashSet(),
            TempBasalEntity tempBasal => Of(tempBasal, TempBasalFields),
            BasalInjectionEntity injection => Of(injection, BasalInjectionFields),
            SensorGlucoseEntity reading => Of(reading, SensorGlucoseFields),
            MeterGlucoseEntity reading => Of(reading, MeterGlucoseFields),
            CalibrationEntity calibration => Of(calibration, CalibrationFields),
            BolusCalculationEntity calculation => Of(calculation, BolusCalculationFields),
            StateSpanEntity span => Of(span, FieldsOf(span.EditedFields)),
            BodyWeightEntity weight => Of(weight, BodyWeightFields),
            HeartRateEntity heartRate => Of(heartRate, HeartRateFields),
            StepCountEntity steps => Of(steps, StepCountFields),
            FluidIntakeEntity fluid => Of(fluid, FluidIntakeFields),
            SleepSessionEntity night => Of(night, SleepFieldsOf(night.EditedFields)),
            _ => new HashSet<string>(),
        };

        HashSet<string> Of<T>(T row, Field<T>[] fields) where T : IPersonEditedEntity =>
            [.. fields.Where(f => !markedAlone || row.EditedFields?.Contains(f.Name) == true).SelectMany(f => f.Properties)];
    }

    /// <summary>The properties an audited update changed.</summary>
    internal static IReadOnlyList<string> PropertiesIn(string changesJson)
    {
        using var changes = JsonDocument.Parse(changesJson);
        return [.. changes.RootElement.EnumerateObject().Select(change => change.Name)];
    }

    /// <summary>
    /// Whether <paramref name="row"/>, which a person edited, may hold an edit that no mark names: the log names one
    /// (<paramref name="logged"/>, the properties persons changed), or let go of what was done to the row before
    /// <paramref name="auditedSince"/>.
    /// </summary>
    internal static bool MayHoldUnmarkedEdit<T>(T row, IEnumerable<string> logged, DateTime? auditedSince)
        where T : class, ISystemTimestamped
    {
        if (row is not IPersonEditedEntity || (row.SysCreatedAt < auditedSince && row.SysUpdatedAt > row.SysCreatedAt))
            return true;

        return logged.Intersect(PropertiesOf(row, markedAlone: false)).Except(PropertiesMarked(row)).Any();
    }

    private static void Take<T>(T kept, T copy, Field<T>[] fields, Func<IReadOnlyList<string>, bool> keptIsLater)
        where T : IPersonEditedEntity
    {
        var own = kept.EditedFields ?? [];
        var edited = copy.EditedFields ?? [];
        var taken = fields.Where(f => edited.Contains(f.Name) && !(own.Contains(f.Name) && keptIsLater(f.Properties))).ToList();
        if (taken.Count == 0)
            return;

        foreach (var field in taken)
            field.Copy(copy, kept);
        kept.EditedFields = [.. own.Union(taken.Select(f => f.Name)).Order(StringComparer.Ordinal)];
    }

    private static void Write<T>(T row, Field<T>[] fields, IAuditContext? writer, Action write)
        where T : IPersonEditedEntity, ISourcedEntity =>
        Write(row, fields, DataSources.IsConnector(row.DataSource), writer, write);

    private static void Write<T>(T row, Field<T>[] fields, bool ofConnector, IAuditContext? writer, Action write)
        where T : IPersonEditedEntity
    {
        var edited = row.EditedFields ?? [];
        var held = fields.Select(field => (Field: field, Value: field.Hold(row))).ToList();
        write();

        string[] changed = writer.IsSystemWriter()
            ? []
            : [.. held.Where(f => writer.IsPerson() ? f.Value.Edited() : f.Value.Differs()).Select(f => f.Field.Name)];
        foreach (var (field, value) in held)
            if (edited.Contains(field.Name) && !changed.Contains(field.Name) && (writer.IsSystemWriter() || !field.IsAlwaysSent))
                value.PutBack();

        if (!writer.IsPerson())
            edited = [.. edited.Except(changed)];
        else if (ofConnector)
        {
            foreach (var (field, value) in held)
                if (changed.Contains(field.Name))
                    value.Fill();
            edited = [.. edited.Union(changed).Order(StringComparer.Ordinal)];
        }

        if (!edited.SequenceEqual(row.EditedFields ?? []))
            row.EditedFields = edited.Length == 0 ? null : edited;
    }

    /// <summary>The time an edit replaced, read from the changes <see cref="MutationAuditInterceptor"/> records, or null when it kept the time.</summary>
    internal static DateTime? TimeReplacedBy(string changesJson) =>
        TimeReplacedBy(changesJson, nameof(V4RecordBase.Timestamp));

    /// <summary>The changes the audit log holds of people to the rows <paramref name="ids"/> of <typeparamref name="T"/>, oldest first.</summary>
    internal static async Task<List<(Guid Id, string ChangesJson)>> ChangesOfAsync<T>(
        NocturneDbContext context, Guid[] ids, CancellationToken ct) where T : class
    {
        var type = MutationAuditInterceptor.EntityName(typeof(T));
        return (await context.MutationAuditLog.AsNoTracking()
                .Where(a => a.EntityType == type && a.Action == "update" && a.EntityId != null && ids.Contains(a.EntityId.Value)
                    && a.ActorSubjectId != null && a.ChangesJson != null)
                .OrderBy(a => a.CreatedAt)
                .Select(a => new { Id = a.EntityId!.Value, a.ChangesJson })
                .ToListAsync(ct))
            .ConvertAll(a => (a.Id, a.ChangesJson!));
    }

    /// <summary>The text an edit replaced in <paramref name="property"/>, or null when it kept it.</summary>
    internal static string? TextReplacedBy(string changesJson, string property)
    {
        using var changes = JsonDocument.Parse(changesJson);
        return changes.RootElement.TryGetProperty(property, out var change) && change.TryGetProperty("old", out var old)
            ? old.GetString()
            : null;
    }

    /// <summary>As <see cref="TimeReplacedBy(string)"/>, for a table that keeps its time under <paramref name="time"/>.</summary>
    internal static DateTime? TimeReplacedBy(string changesJson, string time)
    {
        using var changes = JsonDocument.Parse(changesJson);
        return changes.RootElement.TryGetProperty(time, out var change)
               && change.TryGetProperty("old", out var old) && old.TryGetDateTime(out var at)
            ? DateTime.SpecifyKind(at, DateTimeKind.Utc)
            : null;
    }

    /// <summary>
    /// Whether an audited update of a bolus or carb intake changed a field that is a person's to change. A request of
    /// theirs can write others: a pump they add is stamped on every bolus it explains.
    /// </summary>
    internal static bool ChangesAPersonsField(Type entity, string changesJson)
    {
        using var changes = JsonDocument.Parse(changesJson);
        var properties = entity == typeof(BolusEntity) ? BolusFields.SelectMany(field => field.Properties)
            : entity == typeof(CarbIntakeEntity) ? CarbIntakeFields.SelectMany(field => field.Properties)
            : throw new ArgumentException($"The fields of {entity.Name} are not read here.", nameof(entity));
        return properties.Any(name => changes.RootElement.TryGetProperty(name, out _));
    }

    /// <summary>As <see cref="TimeReplacedBy(string)"/>, for the number <paramref name="property"/> held.</summary>
    internal static double? NumberReplacedBy(string changesJson, string property)
    {
        using var changes = JsonDocument.Parse(changesJson);
        return changes.RootElement.TryGetProperty(property, out var change)
               && change.TryGetProperty("old", out var old) && old.ValueKind == JsonValueKind.Number && old.TryGetDouble(out var number)
            ? number
            : null;
    }

    /// <summary>
    /// A filter for the rows whose time a person changed, or for the others. The names are stored as one text joined
    /// by commas, which the cast reads past its value converter.
    /// </summary>
    internal static Expression<Func<T, bool>> IsMoved<T>(bool moved) where T : class =>
        row => (("," + (string?)EF.Property<object?>(row, nameof(IPersonEditedEntity.EditedFields)) + ",")
            .Contains("," + nameof(V4RecordBase.Timestamp) + ",")) == moved;

    /// <summary>The credentials whose write <see cref="AuditContextExtensions.IsPerson"/> can take for a person's, as the audit log keeps them.</summary>
    internal static readonly string[] PersonAuthTypes =
        [.. Enum.GetValues<AuthType>().Where(AuditContextExtensions.IsPersonCredential).Select(type => type.ToString())];

    /// <summary>Whether the marks of a row name every edit of a person it holds.</summary>
    internal static bool MarksEveryEdit(Type entity) =>
        typeof(IPersonEditedEntity).IsAssignableFrom(entity) && !typeof(IPartlyMarkedEdits).IsAssignableFrom(entity);

    /// <summary>
    /// The rows that hold a person's edit, or the others. A table that does not mark every edit
    /// (<see cref="MarksEveryEdit"/>) is read from the audit log too, and
    /// a row of it stored before <paramref name="auditedSince"/> and changed since counts as edited: the log no longer
    /// holds all that was done to it. An update in the log counts when it changed a field that is a person's to change, or does not say what it changed: a pump
    /// they add is stamped in their request on every dose it explains.
    /// </summary>
    internal static IQueryable<T> WhereEdited<T>(
        this IQueryable<T> rows, NocturneDbContext context, bool edited, DateTime? auditedSince)
        where T : class, IIdentified, ISystemTimestamped
    {
        if (MarksEveryEdit(typeof(T)))
            return rows.Where(row => ((string?)EF.Property<object?>(row, nameof(IPersonEditedEntity.EditedFields)) != null) == edited);

        var type = MutationAuditInterceptor.EntityName(typeof(T));
        var since = auditedSince ?? DateTime.MinValue.ToUniversalTime();
        var edits = context.MutationAuditLog.Where(a =>
            a.EntityType == type && a.Action == "update" && a.ActorSubjectId != null && PersonAuthTypes.Contains(a.AuthType!));
        string[] fields = [.. PropertiesOf(Activator.CreateInstance<T>(), markedAlone: false)];
        if (fields.Length > 0 && context.Database.IsNpgsql())
            edits = edits.Where(a => a.ChangesJson == null || EF.Functions.JsonExistAny(a.ChangesJson, fields));
        return typeof(IPersonEditedEntity).IsAssignableFrom(typeof(T))
            ? rows.Where(row =>
                ((string?)EF.Property<object?>(row, nameof(IPersonEditedEntity.EditedFields)) != null
                    || (row.SysCreatedAt < since && row.SysUpdatedAt > row.SysCreatedAt)
                    || edits.Any(a => a.EntityId == row.Id)) == edited)
            : rows.Where(row =>
                ((row.SysCreatedAt < since && row.SysUpdatedAt > row.SysCreatedAt)
                    || edits.Any(a => a.EntityId == row.Id)) == edited);
    }

    /// <summary>
    /// The rows a person did anything to that the audit log holds, for a table whose edits replace the row, which the log
    /// keeps as a delete and not as an update.
    /// </summary>
    internal static IQueryable<T> WhereTouchedByPerson<T>(this IQueryable<T> rows, NocturneDbContext context)
        where T : class, IIdentified
    {
        var type = MutationAuditInterceptor.EntityName(typeof(T));
        return rows.Where(row => context.MutationAuditLog.Any(a =>
            a.EntityType == type && a.EntityId == row.Id && a.ActorSubjectId != null && PersonAuthTypes.Contains(a.AuthType!)));
    }

    private static Field<T> Time<T>() where T : V4TimeSeriesEntityBase =>
        Of<T, DateTime>(
            nameof(V4RecordBase.Timestamp), e => e.Timestamp, (e, v) => e.Timestamp = v, IsAnotherTime);

    private static bool IsAnotherTime(DateTime before, DateTime after) =>
        RecordTime.AtMillisecond(before) != RecordTime.AtMillisecond(after);

    /// <summary>
    /// Whether the value changed to another one, for a field that an edit of something else can leave out, which is not
    /// the person's change.
    /// </summary>
    private static bool UnlessLeftOut<TValue>(TValue before, TValue after) =>
        after is not null && !EqualityComparer<TValue>.Default.Equals(before, after);

    /// <summary><see cref="UnlessLeftOut"/> for a number that reads as zero when it is left out.</summary>
    private static bool UnlessZero<TNumber>(TNumber before, TNumber after) where TNumber : struct, INumber<TNumber> =>
        !TNumber.IsZero(after) && before != after;

    private static bool IsAnotherText(string? before, string? after) => (before ?? "") != (after ?? "");

    private static bool IsAlgorithm((bool Automatic, string Kind) bolus) =>
        bolus.Automatic || bolus.Kind == nameof(BolusKind.Algorithm);

    private static bool IsMmol(string? units) => units == nameof(GlucoseUnit.Mmol);

    /// <summary>
    /// With an insulin's settings, only another insulin is a change, or a name for one that had none: not newer
    /// settings or another spelling. An edit without them says which insulin by its type alone.
    /// </summary>
    private static bool IsAnotherInsulin((string? Type, string? Context) before, (string? Type, string? Context) after)
    {
        var stored = ContextOf(before.Context);
        if (ContextOf(after.Context) is { } context)
        {
            if (context.PatientInsulinId != stored?.PatientInsulinId)
                return true;
            if (stored.NamesAnInsulin() || TreatmentInsulinContext.IsInsulinName(before.Type))
                return false;
        }

        return (before.Type ?? "") != (after.Type ?? "");
    }

    private static TreatmentInsulinContext? ContextOf(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<TreatmentInsulinContext>(json);

    private static Field<T> Of<T, TValue>(
        string name, Func<T, TValue> read, Action<T, TValue> write, Func<TValue, TValue, bool>? edited = null,
        Func<TValue, TValue, bool>? differs = null, Func<TValue, TValue, TValue>? fill = null) =>
        new(name, row =>
        {
            var before = read(row);
            bool Differs() => differs?.Invoke(before, read(row)) ?? !EqualityComparer<TValue>.Default.Equals(before, read(row));
            return new HeldValue(
                edited is null ? Differs : () => edited(before, read(row)), Differs, () => write(row, before), () =>
                {
                    if (fill is not null)
                        write(row, fill(before, read(row)));
                });
        }, (from, to) => write(to, read(from)));

    /// <summary>
    /// A field a person can change; <c>Hold</c> takes its value from a row before a write, and <c>Copy</c> writes the
    /// value of its first row onto its second.
    /// </summary>
    private sealed record Field<T>(string Name, Func<T, HeldValue> Hold, Action<T, T> Copy)
    {
        /// <summary>The properties of the row the field is stored in, which the audit log names.</summary>
        public IReadOnlyList<string> Properties { get; init; } = [Name];

        /// <summary>Whether an edit of the row always says the value, so one that leaves it as it was does not leave it out.</summary>
        public bool IsAlwaysSent { get; init; }
    }

    /// <param name="Edited">Whether what the row holds now is an edit of the held value, had a person written it.</param>
    /// <param name="Differs">Whether the row holds anything else than the held value now.</param>
    /// <param name="PutBack">Writes the held value onto the row again.</param>
    /// <param name="Fill">
    /// Gives the parts of the value that an edit left out what they held before it. The field is the person's after
    /// it, so no sync would fill them again.
    /// </param>
    private sealed record HeldValue(Func<bool> Edited, Func<bool> Differs, Action PutBack, Action Fill);
}
