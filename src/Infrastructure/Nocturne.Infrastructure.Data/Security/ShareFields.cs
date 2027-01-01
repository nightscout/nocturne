using System.Buffers;
using System.Collections.Frozen;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Security;

/// <summary>
/// Takes off a stored record what a public share may not have of it, a therapy setting: the scheduled basal rate, the
/// insulin sensitivity, the carb ratio, the glucose target and the name of a profile. <see cref="ShareRlsPolicy"/>
/// decides which rows a share reads, and this what it gets of each, so every read serves a share the same
/// (<see cref="Interceptors.ShareFieldInterceptor"/>).
/// </summary>
/// <remarks>
/// <para>
/// An uploader can send either under a name of its own. So of the fields no column holds a share gets only those listed
/// here, each checked in the source of the app that sends it, and an unlisted one is left out with all it holds. The
/// lists name fields at any depth. Left out on purpose: the <c>reason</c> and console text of an oref algorithm, which
/// say "setting current basal of 1.2 as temp"; its <c>insulinReq</c>, since it sets a temp to the scheduled rate and
/// twice that; the preferences OpenAPS and AAPS send along; a raw pump value, which can be a percentage; and a
/// superbolus, which is two hours of the scheduled rate. What an algorithm or a bolus calculator works out from a
/// sensitivity, a ratio or a target goes with it, since the one follows from the other: <c>BGI</c>, <c>deviation</c>,
/// <c>expectedDelta</c>, <c>snoozeBG</c>, <c>carbsReq</c> (also where it met an alert), a recommended bolus, and the parts
/// and the total of a calculation. So does the <c>TDD</c>, from which Trio's dynamic sensitivity follows.
/// </para>
/// <para>
/// An estimate stays possible from what a share is meant to see: carbs and the bolus given for them tell the ratio, the
/// forecast and the insulin activity the sensitivity, the temp set for a forecast the scheduled rate, and under a
/// temporary target the <c>sensitivityRatio</c> can tell that target.
/// </para>
/// <para>
/// The <see cref="TempBasal.ScheduledRate"/> stays on the record, since the division of an extended bolus needs it. Who
/// serves one takes it off (<see cref="Mappers.TempBasalToTreatmentMapper.WithholdScheduledRate"/>). A query that selects
/// columns instead of a record passes this by, and must not serve a share one of them.
/// </para>
/// </remarks>
public static class ShareFields
{
    private const string Reason = "reason";
    private const string Dose = "dose";
    private const string BolusCalculatorResult = "bolusCalculatorResult";

    /// <summary>What a device status holds: Nightscout's own fields, then those of Loop, OpenAPS, AAPS, Trio, xDrip+ and the connectors.</summary>
    private static readonly FrozenSet<string> OfStatus = Names("""
        _id identifier app device date mills created_at srvModified srvCreated isValid utcOffset subject modifiedBy
        uploaderBattery isCharging uploader pump openaps loop xdripjs radioAdapter connect override cgm meter insulinPen mmtune
        battery batteryVoltage percent voltage temperature name type status timestamp clock time timeZone
        reservoir reservoir_display_override reservoir_level_override manufacturer model serial pumpID pumpMode secondsFromGMT
        bolusing suspended bolusIncrement iob bolusiob basaliob cob
        uploaded:openaps uploaded:pump uploaded:uploader-string uploaded:uploader-null uploaded:uploader-battery
        uploaded:uploader-charging uploaded:only-uploader-charging

        predicted startDate values recommendedTempBasal recommended enacted requested rate duration received
        recieved bolusVolume bolus tempBasal tempBasalAdjustment automaticDoseRecommendation notice version failureReason
        failureCode rileylinks signal radioFirmware bleFirmware connected state lastIdle rssi
        forecastError velocity measurementDuration velocityUnits active multiplier hardware frequency lastTuned
        firmwareVersion RSSI pumpRSSI RileyLinkBatteryVoltage

        suggested algorithm runningDynamicIsf bg tick temp units smb eventualBG
        deliverAt sensitivityRatio smbAllowed predBGs COB IOB ZT UAM aCOB minDelta minGuardBG minPredBG
        activity bolussnooze netbasalinsulin bolusinsulin hightempinsulin netInsulin extendedBolusInsulin
        iobWithZeroTemp lastBolusTime lastTemp started_at id dosingMode iobForecast watchBattery scanDetails setFreq usedDefault

        Version LastBolus LastBolusAmount TempBasalAbsoluteRate TempBasalStart TempBasalRemaining ExtendedBolusAbsoluteRate
        ExtendedBolusStart ExtendedBolusRemaining

        stateString voltagea voltageb resistance days
        sensorAge transmitterAge signalStrength calibrationStatus lastReading sensorState sessionTimeRemaining transmitterBattery
        batteryLevel testStripsRemaining clockStatus meterModel memoryUsage cartridgeRemaining lastInjection penModel insulinType
        needleAttached cartridgeExpiration
        calibStatus sensorDurationHours timeToNextCalibHours medicalDeviceBatteryLevelPercent medicalDeviceFamily conduitInRange
        conduitMedicalDeviceInRange conduitSensorInRange conduitBatteryStatus pumpCommunicationState gstCommunicationState
        firmwareRevision hardwareRevision softwareRevision reservoirLevelPercent
        """);

    /// <summary>What a treatment holds: the keys Nocturne keeps one under, then the fields uploaders send.</summary>
    private static readonly FrozenSet<string> OfTreatment = Names("""
        uploadedRest fields dose boluscalc carbsOfItsOwn comboDose uploadedFoodType uploadedFoodPending preBolusMealId
        basalOrigin originEvidence id uuid NSCLIENT_ID identifier syncIdentifier eventType timestamp created_at date mills
        app device enteredBy isReadOnly isValid utcOffset subject modifiedBy notes note
        pumpId pumpType pumpSerial endId duration durationInMilliseconds originalDuration reason automatic type isBasalInsulin isSMB
        enteredinsulin splitNow splitExt relative isEmulatingTempBasal extendedEmulated rate absolute
        insulinType insulinInjections programmed unabsorbed bolusOrigin amount rawDuration raw_duration bolus
        isProgrammedByPumpUI isExternal isNonPumpInsulin temp
        carbs protein fat fpuID foodType absorptionTime userEnteredAt userLastModifiedAt preBolus
        glucose glucoseType units isAnnouncement location arrow sensorCode transmitterId mode

        bolusCalculatorResult version dateCreated bolusIOB wasBolusIOBUsed basalIOB
        wasBasalIOBUsed glucoseValue wasGlucoseUsed glucoseTrend wasTrendUsed cob
        wasCOBUsed wereCarbsUsed otherCorrection wasSuperbolusUsed wasTempTargetUsed percentageCorrection
        eventTime iob bg foods gi othercorrection
        _id name category subcategory portion portions unit energy quickpick hidden
        """);

    private static readonly JsonWriterOptions AsStored = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Takes off <paramref name="row"/>, read for a share, what no share may have.</summary>
    /// <remarks>The records of glucose alone keep every field: an uploader of readings knows no basal rate.</remarks>
    internal static void Withhold(object row)
    {
        switch (row)
        {
            case TempBasalEntity temp:
                (temp.Percent, temp.ReportedPercent) = (OfNoDelivery(temp.Percent), OfNoDelivery(temp.ReportedPercent));
                temp.RateFromSchedule = false;
                temp.AdditionalPropertiesJson = Served(temp.AdditionalPropertiesJson, OfTreatment);
                break;
            case PumpSnapshotEntity pump:
                (pump.ScheduledBasalRate, pump.ActiveProfileName) = (null, null);
                pump.AdditionalPropertiesJson = Served(pump.AdditionalPropertiesJson, OfStatus);
                break;
            case ApsSnapshotEntity aps:
                (aps.TargetBg, aps.RecommendedBolus) = (null, null);
                aps.SuggestedJson = Served(aps.SuggestedJson, OfStatus);
                aps.EnactedJson = Served(aps.EnactedJson, OfStatus);
                aps.LoopJson = Served(aps.LoopJson, OfStatus);
                aps.OverrideJson = Served(aps.OverrideJson, OfStatus);
                aps.AdditionalPropertiesJson = Served(aps.AdditionalPropertiesJson, OfStatus);
                break;
            case UploaderSnapshotEntity uploader:
                uploader.AdditionalPropertiesJson = Served(uploader.AdditionalPropertiesJson, OfStatus);
                break;
            case DeviceStatusExtrasEntity status:
                status.ExtrasJson = Served(status.ExtrasJson, OfStatus);
                break;
            case AlertInstanceEntity alert:
                alert.MetBy = AlertMetPoints.ToJson(
                    [.. AlertMetPoints.Read(alert.MetBy).Where(point => point.Kind != AlertConditionType.CarbsRequired)])?.GetRawText();
                break;
            case SensorGlucoseEntity or MeterGlucoseEntity or CalibrationEntity:
                break;
            case V4TimeSeriesEntityBase record:
                // The note of a switch names the profile.
                if (record is DeviceEventEntity { EventType: nameof(DeviceEventType.ProfileSwitch) } change)
                    change.Notes = null;
                if (record is BolusCalculationEntity calculation)
                {
                    (calculation.CarbRatio, calculation.InsulinRecommendation) = (null, null);
                    (calculation.InsulinRecommendationForCarbs, calculation.InsulinRecommendationForCorrection) = (null, null);
                }

                record.AdditionalPropertiesJson = Served(record.AdditionalPropertiesJson, OfTreatment);
                break;
        }
    }

    /// <summary>A percentage that stops the delivery says nothing of the scheduled rate, and can be all that tells it stopped.</summary>
    private static double? OfNoDelivery(double? percent) => percent <= -100 ? percent : null;

    /// <summary><paramref name="json"/> with the fields <paramref name="served"/> names alone, or null when it cannot be read.</summary>
    private static string? Served(string? json, FrozenSet<string> served)
    {
        if (string.IsNullOrEmpty(json))
            return json;

        try
        {
            var left = new ArrayBufferWriter<byte>(json.Length);
            using (var writer = new Utf8JsonWriter(left, AsStored))
            {
                var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json));
                if (!Copy(ref reader, writer, served))
                    return json;
            }

            return Encoding.UTF8.GetString(left.WrittenSpan);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Copies what is served, and says whether anything was left out or changed.</summary>
    private static bool Copy(ref Utf8JsonReader reader, Utf8JsonWriter writer, FrozenSet<string> served)
    {
        var changed = false;
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName:
                    var name = reader.GetString()!;
                    if (!served.Contains(name))
                    {
                        reader.Skip();
                        changed = true;
                        break;
                    }

                    if (name is not (Reason or Dose or BolusCalculatorResult))
                    {
                        writer.WritePropertyName(name);
                        break;
                    }

                    reader.Read();
                    var text = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                    reader.Skip();
                    var kept = name switch
                    {
                        Reason => TempBasalUploadedFields.IsSuspendReason(text) ? text : null,
                        Dose => text?.Contains('%') == true ? null : text,
                        _ => Served(text, served),
                    };
                    changed |= kept is null || kept != text;
                    if (kept is not null)
                        writer.WriteString(name, kept);
                    break;
                case JsonTokenType.StartObject:
                    writer.WriteStartObject();
                    break;
                case JsonTokenType.EndObject:
                    writer.WriteEndObject();
                    break;
                case JsonTokenType.StartArray:
                    writer.WriteStartArray();
                    break;
                case JsonTokenType.EndArray:
                    writer.WriteEndArray();
                    break;
                case JsonTokenType.String:
                    writer.WriteStringValue(reader.GetString());
                    break;
                default:
                    writer.WriteRawValue(reader.ValueSpan);
                    break;
            }
        }

        return changed;
    }

    private static FrozenSet<string> Names(string list) =>
        list.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToFrozenSet(StringComparer.Ordinal);
}
