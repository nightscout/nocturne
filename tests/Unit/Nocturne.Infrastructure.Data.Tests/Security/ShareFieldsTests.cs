using System.ComponentModel.DataAnnotations.Schema;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Security;

namespace Nocturne.Infrastructure.Data.Tests.Security;

/// <summary>What a public share gets of the fields that no column of a record holds.</summary>
[Trait("Category", "Unit")]
public class ShareFieldsTests
{
    private const string Later = """{"laterApp":{"rate":1.2,"name":"Weekend"}}""";

    /// <summary>What an app sends, and the paths a share does not get: each says the scheduled rate or the profile, or can.</summary>
    public static TheoryData<string, string, string[]> Statuses => new()
    {
        {
            "AAPS pump",
            """
            {"Version":"3.4","LastBolus":"01.01. 10:00","LastBolusAmount":1.5,"TempBasalAbsoluteRate":0.6,"TempBasalStart":"01.01. 11:00",
             "TempBasalRemaining":20,"ExtendedBolusAbsoluteRate":1,"ExtendedBolusStart":"01.01. 11:00","ExtendedBolusRemaining":10,
             "TempBasalPercent":50,"BaseBasalRate":1.2,"ActiveProfile":"Weekend",
             "uploaded:pump":{"status":{"timestamp":"2026-01-01T10:00:00Z"}}}
            """,
            ["TempBasalPercent", "BaseBasalRate", "ActiveProfile"]
        },
        {
            "AAPS algorithm",
            """
            {"algorithm":"SMB","runningDynamicIsf":true,"timestamp":"2026-01-01T10:00:00Z","temp":"absolute","bg":120,"tick":"+2",
             "eventualBG":110,"targetBG":100,"insulinReq":0.1,"carbsReq":0,"carbsReqWithin":0,"units":0.1,
             "deliverAt":"2026-01-01T10:00:00Z","sensitivityRatio":1.1,"reason":"COB: 0; setting current basal of 1.2 as temp. ",
             "duration":30,"rate":1.2,"predBGs":{"IOB":[120,118],"ZT":[120,110],"UAM":[120,119],"COB":[120]},"COB":0,"IOB":0.5,
             "variable_sens":50,"isfMgdlForCarbs":50,"smbAllowed":true,"consoleLog":["Basal unchanged: 1.2"],"consoleError":["profile 1.2"]}
            """,
            ["reason", "insulinReq", "targetBG", "carbsReqWithin", "variable_sens", "isfMgdlForCarbs", "consoleLog", "consoleError"]
        },
        {
            "Trio",
            """
            {"id":"a","reason":"Temp 0.5 <= current basal 1.2U/hr","units":0.1,"insulinReq":0.1,"eventualBG":110,"sensitivityRatio":1,
             "rate":0.5,"duration":30,"IOB":0.5,"COB":0,"predBGs":{"IOB":[120]},"deliverAt":"2026-01-01T10:00:00Z","carbsReq":0,
             "temp":"absolute","bg":120,"reservoir":100,"ISF":50,"CR":10,"timestamp":"2026-01-01T10:00:00Z","TDD":30,
             "current_target":100,"minDelta":1,"expectedDelta":1,"minGuardBG":90,"minPredBG":90,"threshold":70,"received":true}
            """,
            ["reason", "insulinReq", "ISF", "CR", "current_target", "expectedDelta", "threshold", "TDD"]
        },
        {
            "Trio status",
            """
            {"uploaded:openaps":{"recommendedBolus":0.1,"dosingMode":"closed","iobForecast":{"iob":[1],"activity":[0.1]},
             "iob":{"activity":0.1,"netbasalinsulin":0.1,"bolusinsulin":1,"lastBolusTime":1,"time":"2026-01-01T10:00:00Z",
             "iobWithZeroTemp":{"iob":1,"basaliob":0.1,"bolusiob":1},"lastTemp":{"rate":0.5,"started_at":"x","date":1,"duration":30}}},
             "watchBattery":{"battery":50,"isCharging":true,"timestamp":"2026-01-01T10:00:00Z"}}
            """,
            ["uploaded:openaps.recommendedBolus"]
        },
        {
            "Loop",
            """
            {"name":"Loop","version":"3.8","timestamp":"2026-01-01T10:00:00Z","iob":{"timestamp":"x","iob":1,"basaliob":0.1},
             "cob":{"timestamp":"x","cob":10},"predicted":{"startDate":"x","values":[120,121]},
             "automaticDoseRecommendation":{"timestamp":"x","tempBasalAdjustment":{"rate":0.5,"duration":1800},"bolusVolume":0.1},
             "recommendedBolus":0.1,"enacted":{"rate":0.5,"duration":1800,"timestamp":"x","received":true,"bolusVolume":0.1},
             "failureReason":"pumpSuspended","failureCode":"1","rileylinks":[{"name":"R","state":"connected","version":"1","rssi":-60}],
             "currentCorrectionRange":{"minValue":100,"maxValue":110},"forecastError":{"velocity":1,"measurementDuration":1,"velocityUnits":"x"},
             "testingDetails":{"scheduledBasalRate":1.2},"algorithmExperiments":{"a":1.2}}
            """,
            ["testingDetails", "algorithmExperiments", "recommendedBolus", "currentCorrectionRange"]
        },
        {
            "what OpenAPS and AAPS send along",
            """
            {"mmtune":{"scanDetails":[["916.5",5,-70]],"setFreq":916.5,"timestamp":"x","usedDefault":false},
             "preferences":{"max_daily_basal":1.2},"configuration":{"syncedPrefs":{"profile":"Weekend"},"version":"3.4"}}
            """,
            ["preferences", "configuration"]
        },
        {
            "CareLink",
            """
            {"connect":{"conduitInRange":true,"conduitMedicalDeviceInRange":true,"conduitSensorInRange":true,"conduitBatteryStatus":"FULL",
             "pumpCommunicationState":true,"gstCommunicationState":true,"sensorState":"NO_ERROR_MESSAGE"},
             "cgm":{"manufacturer":"Medtronic","model":"G4","sensorState":"x","calibrationStatus":"x","sessionTimeRemaining":1,"transmitterBattery":90},
             "firmwareRevision":"1","hardwareRevision":"1","softwareRevision":"1","reservoirLevelPercent":50}
            """,
            []
        },
    };

    [Theory]
    [MemberData(nameof(Statuses))]
    public void Of_what_an_app_sends_in_a_status_a_share_lacks_only_what_says_the_schedule(string app, string sent, string[] withheld)
    {
        var aps = new ApsSnapshotEntity { SuggestedJson = sent, EnactedJson = sent, LoopJson = sent, OverrideJson = sent, AdditionalPropertiesJson = sent };
        var pump = new PumpSnapshotEntity { AdditionalPropertiesJson = sent, ScheduledBasalRate = 1.2, ActiveProfileName = "Weekend" };
        var uploader = new UploaderSnapshotEntity { AdditionalPropertiesJson = sent };
        var status = new DeviceStatusExtrasEntity { ExtrasJson = sent };
        foreach (var row in new object[] { aps, pump, uploader, status })
            ShareFields.Withhold(row);

        pump.ScheduledBasalRate.Should().BeNull();
        pump.ActiveProfileName.Should().BeNull();
        string?[] served = [
            aps.SuggestedJson, aps.EnactedJson, aps.LoopJson, aps.OverrideJson, aps.AdditionalPropertiesJson,
            pump.AdditionalPropertiesJson, uploader.AdditionalPropertiesJson, status.ExtrasJson];
        foreach (var json in served)
            Missing(JsonNode.Parse(sent), JsonNode.Parse(json!)).Should().BeEquivalentTo(withheld, app);
    }

    [Fact]
    public void Of_a_treatment_a_share_lacks_the_profile_the_superbolus_and_the_raw_pump_value()
    {
        const string Sent = """
            {"syncIdentifier":"a","id":"b","uuid":"c","NSCLIENT_ID":"d","enteredBy":"e","device":"f","isReadOnly":true,"pumpId":1,
             "pumpType":"g","pumpSerial":"h","endId":1,"isValid":true,"type":"NORMAL","duration":30.5,"durationInMilliseconds":1830000,
             "notes":"a note","eventType":"Meal Bolus","timestamp":"2026-01-01T10:00:00Z","preBolusMealId":"i","uploadedFoodType":"j",
             "boluscalc":{"profile":"Weekend","isf":50,"ic":10,"insulincarbs":2,"insulinbg":0.5,"bgdiff":25,"insulincob":0.1,"iob":0.3,"foods":[{"name":"Bread","carbs":20,"portions":1}],"insulin":2},
             "uploadedRest":{"dose":"2/30","fields":{"isSMB":true,"insulinInjections":"[{\"insulin\":\"x\",\"units\":2}]","fpuID":"k",
              "foodType":"l","absorptionTime":180,"raw_rate":{"temp":"percent","rate":50},"rawRate":{"rate":50},"profile":"Weekend",
              "bolusCalculatorResult":"{\"isf\":50.0,\"ic\":10.0,\"targetBGLow\":90.0,\"targetBGHigh\":110.0,\"glucoseDifference\":20.0,\"glucoseInsulin\":0.4,\"trendInsulin\":0.1,\"cobInsulin\":0.2,\"carbsInsulin\":2.0,\"totalInsulin\":2.7,\"bolusIOB\":0.5,\"superbolusInsulin\":2.4,\"profileName\":\"Weekend\",\"note\":\"n\"}"}}}
            """;
        var bolus = new BolusEntity { AdditionalPropertiesJson = Sent };

        ShareFields.Withhold(bolus);

        var served = JsonNode.Parse(bolus.AdditionalPropertiesJson!)!;
        Missing(JsonNode.Parse(Sent), served).Should().BeEquivalentTo(
            "boluscalc.profile", "uploadedRest.fields.raw_rate", "uploadedRest.fields.rawRate", "uploadedRest.fields.profile",
            "boluscalc.isf", "boluscalc.ic", "boluscalc.insulincarbs", "boluscalc.insulinbg", "boluscalc.bgdiff", "boluscalc.insulincob", "boluscalc.insulin",
            "uploadedRest.fields.bolusCalculatorResult");
        ((string)served["uploadedRest"]!["fields"]!["bolusCalculatorResult"]!).Should().Be("""{"bolusIOB":0.5,"note":"n"}""");
    }

    [Theory]
    [InlineData(0.6, -50.0, null, null, null)]
    [InlineData(0.6, null, -50.0, null, null)]
    [InlineData(null, -50.0, null, null, null)]
    [InlineData(null, -99.9, null, null, null)]
    [InlineData(null, -100.0, null, -100.0, null)]
    [InlineData(0.0, null, -100.0, null, -100.0)]
    public void A_temp_basal_keeps_its_rate_and_loses_a_percentage_that_delivers(
        double? rate, double? percent, double? reported, double? servedPercent, double? servedReported)
    {
        var temp = new TempBasalEntity
        {
            Rate = rate,
            Percent = percent,
            ReportedPercent = reported,
            RateFromSchedule = true,
            AdditionalPropertiesJson = """{"reason":"current basal 1.2","uploadedRest":{"dose":"-50%/1800000","fields":{"rawDuration":1}}}""",
        };

        ShareFields.Withhold(temp);

        (temp.Rate, temp.Percent, temp.ReportedPercent, temp.RateFromSchedule).Should().Be((rate, servedPercent, servedReported, false));
        temp.AdditionalPropertiesJson.Should().Be("""{"uploadedRest":{"fields":{"rawDuration":1}}}""");
    }

    /// <summary>Each name an app gives a sensitivity, a carb ratio or a target, and each amount that follows from one.</summary>
    [Theory]
    [InlineData("ISF CR variable_sens isfMgdlForCarbs isf ic sens carb_ratio carbRatio sensitivity")]
    [InlineData("targetBG target_bg current_target threshold targetBGLow targetBGHigh min_bg max_bg targetTop targetBottom")]
    [InlineData("currentCorrectionRange minValue maxValue")]
    [InlineData("BGI deviation expectedDelta snoozeBG carbsReqWithin insulinReq insulinForManualBolus recommendedBolus mealAssist TDD")]
    [InlineData("glucoseDifference glucoseInsulin trendInsulin cobInsulin carbsInsulin totalInsulin superbolusInsulin insulin")]
    [InlineData("insulincob insulinbg bgdiff insulincarbs carbsneeded roundingcorrection")]
    public void A_share_gets_no_therapy_setting_by_any_name(string names)
    {
        var sent = new JsonObject(names.Split(' ').Select(name => KeyValuePair.Create(name, (JsonNode?)1))).ToJsonString();
        var aps = new ApsSnapshotEntity { SuggestedJson = sent, LoopJson = sent };
        var bolus = new BolusEntity { AdditionalPropertiesJson = sent };

        ShareFields.Withhold(aps);
        ShareFields.Withhold(bolus);

        new[] { aps.SuggestedJson, aps.LoopJson, bolus.AdditionalPropertiesJson }.Should().AllBe("{}");
    }

    [Theory]
    [InlineData(nameof(AidAlgorithm.Loop))]
    [InlineData(nameof(AidAlgorithm.Trio))]
    public void Of_what_an_algorithm_worked_out_a_share_gets_the_forecast_and_not_the_target(string algorithm)
    {
        var aps = new ApsSnapshotEntity { AidAlgorithm = algorithm, TargetBg = 100, RecommendedBolus = 0.4, EventualBg = 130, Iob = 1.2, Cob = 20, SensitivityRatio = 1.1 };

        ShareFields.Withhold(aps);

        (aps.TargetBg, aps.RecommendedBolus).Should().Be((null, null));
        (aps.EventualBg, aps.Iob, aps.Cob, aps.SensitivityRatio).Should().Be((130, 1.2, 20, 1.1));
    }

    [Fact]
    public void Of_a_bolus_calculation_a_share_gets_what_went_in_and_was_given_and_not_what_the_settings_made_of_it()
    {
        var calculation = new BolusCalculationEntity
        {
            BloodGlucoseInput = 150,
            CarbInput = 20,
            InsulinOnBoard = 0.5,
            InsulinProgrammed = 2,
            EnteredInsulin = 2,
            CarbRatio = 10,
            InsulinRecommendation = 2.5,
            InsulinRecommendationForCarbs = 2,
            InsulinRecommendationForCorrection = 1,
        };

        ShareFields.Withhold(calculation);

        (calculation.BloodGlucoseInput, calculation.CarbInput, calculation.InsulinOnBoard, calculation.InsulinProgrammed, calculation.EnteredInsulin)
            .Should().Be((150, 20, 0.5, 2, 2));
        new[] { calculation.CarbRatio, calculation.InsulinRecommendation, calculation.InsulinRecommendationForCarbs, calculation.InsulinRecommendationForCorrection }
            .Should().AllSatisfy(value => value.Should().BeNull());
    }

    [Fact]
    public void The_reason_of_a_suspension_stays()
    {
        var temp = new TempBasalEntity { AdditionalPropertiesJson = """{"reason":"suspend"}""" };

        ShareFields.Withhold(temp);

        temp.AdditionalPropertiesJson.Should().Be("""{"reason":"suspend"}""");
    }

    [Theory]
    [InlineData(nameof(DeviceEventType.ProfileSwitch), null)]
    [InlineData(nameof(DeviceEventType.CannulaChange), "Profile: Weekend")]
    public void The_note_of_a_profile_switch_is_left_out(string kind, string? served)
    {
        var change = new DeviceEventEntity { EventType = kind, Notes = "Profile: Weekend" };

        ShareFields.Withhold(change);

        change.Notes.Should().Be(served);
    }

    [Theory]
    [InlineData("""{"bg":120,""")]
    [InlineData("not json")]
    public void What_cannot_be_read_is_left_out(string stored)
    {
        var aps = new ApsSnapshotEntity { SuggestedJson = stored };

        ShareFields.Withhold(aps);

        aps.SuggestedJson.Should().BeNull();
    }

    [Fact]
    public void Text_and_numbers_stay_as_stored()
    {
        const string Stored = """{"notes":"Brötchen \"warm\" & <süß>","carbs":12345678901234567890.10,"fat":1e-7,"protein":null,"isSMB":false}""";
        var carbs = new CarbIntakeEntity { AdditionalPropertiesJson = Stored[..^1] + ""","later":1}""" };

        ShareFields.Withhold(carbs);

        carbs.AdditionalPropertiesJson.Should().Be(Stored);
    }

    /// <summary>JSON of a shared table that a share gets whole: no uploader writes a rate or a profile's name there.</summary>
    private static readonly HashSet<string> Whole =
    [
        // Curves of glucose
        "ApsSnapshotEntity.PredictedDefaultJson", "ApsSnapshotEntity.PredictedIobJson", "ApsSnapshotEntity.PredictedZtJson",
        "ApsSnapshotEntity.PredictedCobJson", "ApsSnapshotEntity.PredictedUamJson",
        // The insulin a dose was given with
        "BolusEntity.InsulinContextJson", "TempBasalEntity.InsulinContextJson", "BasalInjectionEntity.InsulinContextJson",
        // Readings of glucose
        "SensorGlucoseEntity.AdditionalPropertiesJson", "MeterGlucoseEntity.AdditionalPropertiesJson", "CalibrationEntity.AdditionalPropertiesJson",
        "FoodEntity.AdditionalPropertiesJson", "ConnectorFoodEntryEntity.Nutrients",
        // What a person set an alert to
        "AlertRuleEntity.ConditionParams", "AlertRuleEntity.AutoResolveParams", "AlertRuleEntity.ClientConfiguration",
        "AlertRuleEntity.Renotify", "AlertRuleEntity.PreRepair",
        // The glucose, the forecast and the carbs that met an alert
        "AlertInstanceEntity.MetBy",
    ];

    /// <summary>A new JSON column of a table a share reads has to be filtered, or named in <see cref="Whole"/>.</summary>
    [Fact]
    public void Every_json_column_a_share_reads_leaves_out_a_field_nobody_checked()
    {
        var columns = SharedColumns(p => p.PropertyType == typeof(string)
            && (p.GetCustomAttribute<ColumnAttribute>()?.TypeName is "jsonb" or "json" || p.Name.EndsWith("Json", StringComparison.Ordinal)));

        columns.Should().Contain((typeof(PumpSnapshotEntity), typeof(PumpSnapshotEntity).GetProperty(nameof(PumpSnapshotEntity.AdditionalPropertiesJson))!));
        List<string> whole = [];
        foreach (var (entity, property) in columns)
        {
            var row = Activator.CreateInstance(entity)!;
            property.SetValue(row, Later);
            ShareFields.Withhold(row);
            if (property.GetValue(row) is not "{}")
                whole.Add($"{entity.Name}.{property.Name}");
        }

        whole.Should().BeEquivalentTo(Whole);
    }

    /// <summary>Columns of a shared table whose name sounds of a therapy setting, and that a share gets.</summary>
    private static readonly HashSet<string> Told =
    [
        // What was delivered or enacted, and not what was scheduled
        "TempBasalEntity.Rate", "TempBasalEntity.ExtendedBolusRate", "ApsSnapshotEntity.EnactedRate", "ApsSnapshotEntity.BasalIob",
        // Taken off where a record is served, see the remarks on ShareFields
        "TempBasalEntity.ScheduledRate",
        // How far the algorithm is from the sensitivity that is set, see the remarks on ShareFields
        "ApsSnapshotEntity.SensitivityRatio",
        // No insulin at all
        "PumpSnapshotEntity.BatteryPercent", "SensorStateReportEntity.TransmitterBatteryPercent", "SensorGlucoseEntity.TrendRate",
    ];

    /// <summary>A new column for a rate, a ratio, a target or a profile has to be withheld, or named in <see cref="Told"/>.</summary>
    [Fact]
    public void Every_column_that_sounds_of_a_therapy_setting_is_withheld_or_named()
    {
        List<string> told = [];
        foreach (var (entity, property) in SharedColumns(p => p.CanWrite
            && Regex.IsMatch(p.Name, "Basal|Rate(?!d)|Percent|Profile|Schedule|Recommend|Target|Ratio(?!n)|Sensitivity|Isf|Correction") && !p.Name.EndsWith("Json", StringComparison.Ordinal)))
        {
            var row = Activator.CreateInstance(entity)!;
            var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            property.SetValue(row, type == typeof(string) ? "Weekend" : type == typeof(bool) ? true : Convert.ChangeType(1, type));
            ShareFields.Withhold(row);
            if (property.GetValue(row) is not (null or false))
                told.Add($"{entity.Name}.{property.Name}");
        }

        told.Should().BeEquivalentTo(Told);
    }

    private static List<(Type Entity, PropertyInfo Property)> SharedColumns(Func<PropertyInfo, bool> which)
    {
        using var context = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>().UseNpgsql("Host=none").Options);
        var shared = ShareDataCategories.GovernedTables.Values.SelectMany(tables => tables).ToHashSet();
        return context.Model.GetEntityTypes()
            .Where(entity => entity.GetTableName() is { } table && shared.Contains(table))
            .SelectMany(entity => entity.ClrType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(which)
                .Select(p => (entity.ClrType, p)))
            .ToList();
    }

    /// <summary>The paths of <paramref name="sent"/> that <paramref name="served"/> lacks or has another value at.</summary>
    private static IEnumerable<string> Missing(JsonNode? sent, JsonNode? served)
    {
        if (sent is not JsonObject fields || served is not JsonObject left)
            return JsonNode.DeepEquals(sent, served) ? [] : [""];
        return fields.SelectMany(field => left.ContainsKey(field.Key)
            ? Missing(field.Value, left[field.Key]).Select(path => path.Length == 0 ? field.Key : $"{field.Key}.{path}")
            : [field.Key]);
    }
}
