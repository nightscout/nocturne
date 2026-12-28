using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Parity.V2;

/// <summary>
/// Parity tests for /api/v2/properties endpoints.
/// V2 Properties API provides client properties and settings:
/// - GET /api/v2/properties - Get all properties
/// - GET /api/v2/properties/{path} - Get specific properties
/// </summary>
[Collection(ParityShards.One)]
public class PropertiesParityTests : ParityTestBase
{
    public PropertiesParityTests(ParityTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    protected override ComparisonOptions GetComparisonOptions() => Options;

    /// <summary>
    /// Nocturne computes iob activity from the resolved sensitivity, a default one with no profile,
    /// where Nightscout reports 0, and no client shows it. The dbsize sizes are those of each side's
    /// own database, and its budget is each side's own setting (Nightscout defaults to 496 MiB,
    /// Nocturne to 2048). The last digit of the ar2 avgLoss comes from the platform's log and pow, so
    /// it is compared by presence; <c>Ar2Tests</c> pins its value to Nightscout's. A device age's
    /// minutes are compared to within <see cref="ComparisonOptions.ReloadLagToleranceTable"/>.
    /// </summary>
    private static readonly ComparisonOptions Options = ComparisonOptions.Default.WithIgnoredFields(
        "serverTime",
        "serverTimeEpoch",
        "uptime",
        "lastUpdated"
    ).WithPresenceOnlyFields("activity", "totalDataSize", "maxSize", "dataSize", "avgLoss")
        .WithReloadLagTolerance();

    #region Helper Methods

    /// <summary>
    /// The pump property returns a whole device status, and Nocturne stores a status without
    /// these fields, so <c>/api/v1/devicestatus</c> serves it without them too: an OpenAPS
    /// command's <c>temp</c>, an OpenAPS IOB's <c>activity</c> and <c>time</c>, and Loop's
    /// <c>pumpID</c>, <c>suspended</c> and <c>bolusing</c>. No status, level or display reads them.
    /// </summary>
    private ComparisonOptions DeviceStatusPluginOptions() =>
        GetComparisonOptions().WithIgnoredFields("temp", "activity", "time", "pumpID", "suspended", "bolusing");

    private async Task SeedRawDeviceStatusAsync(params JsonObject[] statuses)
    {
        foreach (var status in statuses)
        {
            (await NightscoutClient.PostAsJsonAsync("/api/v1/devicestatus", status)).EnsureSuccessStatusCode();
            (await NocturneClient.PostAsJsonAsync("/api/v1/devicestatus", status)).EnsureSuccessStatusCode();
        }
    }

    private static string Iso(DateTimeOffset time) => time.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private static JsonObject LoopStatus(
        DateTimeOffset at, double? reservoir, int pumpBattery, bool failed,
        string manufacturer = "Medtronic", string model = "723", JsonObject? loopOverride = null,
        TimeSpan readingAge = default, double cob = 12.4, bool cobDated = true)
    {
        var loop = new JsonObject
        {
            ["name"] = "Loop",
            ["version"] = "3.4.1",
            ["timestamp"] = Iso(at),
            ["iob"] = new JsonObject { ["iob"] = 1.35, ["timestamp"] = Iso(at - readingAge) },
            ["cob"] = cobDated
                ? new JsonObject { ["cob"] = cob, ["timestamp"] = Iso(at - readingAge) }
                : new JsonObject { ["cob"] = cob },
            ["predicted"] = new JsonObject
            {
                ["startDate"] = Iso(at),
                ["values"] = new JsonArray(142, 145, 149, 152, 154, 155),
            },
            ["recommendedBolus"] = 0.0,
        };
        if (failed)
            loop["failureReason"] = "pumpDataTooOld";
        else
            loop["enacted"] = new JsonObject
            {
                ["rate"] = 0.85,
                ["duration"] = 30.0,
                ["timestamp"] = Iso(at),
                ["received"] = true,
                ["bolusVolume"] = 0.0,
            };

        var pump = new JsonObject
        {
            ["clock"] = Iso(at),
            ["pumpID"] = "123456",
            ["manufacturer"] = manufacturer,
            ["model"] = model,
            ["battery"] = new JsonObject { ["percent"] = pumpBattery },
            ["suspended"] = false,
            ["bolusing"] = false,
        };
        if (reservoir is { } units)
            pump["reservoir"] = units;

        var status = new JsonObject
        {
            ["device"] = "loop://iPhone",
            ["created_at"] = Iso(at),
            ["uploader"] = new JsonObject { ["name"] = "iPhone", ["battery"] = 64 },
            ["pump"] = pump,
            ["loop"] = loop,
        };
        if (loopOverride is not null)
            status["override"] = loopOverride;
        return status;
    }

    private static JsonObject OpenApsStatus(
        DateTimeOffset at, double reservoir, bool? received, string device = "openaps://samsung SM-G973F",
        TimeSpan commandAge = default, TimeSpan iobAge = default, bool commandHasCob = true, double? topLevelCob = null,
        double iob = 1.21, bool iobDated = true)
    {
        JsonObject Command(bool enacted)
        {
            var command = new JsonObject
            {
                ["temp"] = "absolute",
                ["bg"] = 156,
                ["tick"] = "+4",
                ["eventualBG"] = 171,
                ["targetBG"] = 100,
                ["insulinReq"] = 0.42,
                ["sensitivityRatio"] = 1.0,
                ["reason"] = "COB: 18, Dev: 21, BGI: -2.1, ISF: 50, CR: 10, Target: 100",
                ["IOB"] = 1.21,
                ["rate"] = 1.6,
                ["duration"] = 30,
                ["deliverAt"] = Iso(at),
                ["timestamp"] = Iso(at - commandAge),
                ["predBGs"] = new JsonObject
                {
                    ["IOB"] = new JsonArray(156, 159, 161, 162),
                    ["ZT"] = new JsonArray(156, 154, 151, 149),
                    ["COB"] = new JsonArray(156, 162, 168, 171),
                },
            };
            if (commandHasCob)
                command["COB"] = 18;
            if (enacted)
                command["received"] = received;
            return command;
        }

        var iobObject = new JsonObject
        {
            ["iob"] = iob,
            ["basaliob"] = 0.31,
            ["bolusiob"] = 0.9,
            ["activity"] = 0.0123,
        };
        if (iobDated)
            iobObject["time"] = Iso(at - iobAge);
        var openAps = new JsonObject
        {
            ["suggested"] = Command(enacted: false),
            ["iob"] = iobObject,
        };
        if (received is not null)
            openAps["enacted"] = Command(enacted: true);
        if (topLevelCob is { } cob)
            openAps["cob"] = cob;

        return new JsonObject
        {
            ["device"] = device,
            ["created_at"] = Iso(at),
            ["mills"] = at.ToUnixTimeMilliseconds(),
            ["uploaderBattery"] = 71,
            ["pump"] = new JsonObject
            {
                ["clock"] = Iso(at),
                ["reservoir"] = reservoir,
                ["battery"] = new JsonObject { ["percent"] = 18 },
                ["status"] = new JsonObject { ["status"] = "normal" },
            },
            ["openaps"] = openAps,
        };
    }

    #endregion

    #region GET /api/v2/properties

    [Fact]
    public async Task GetAllProperties_Empty_ReturnsSameShape()
    {
        await WaitForNightscoutEmptyAsync();
        await AssertGetParityAsync("/api/v2/properties");
    }

    [Fact]
    public async Task GetAllProperties_WithData_ReturnsSameShape()
    {
        // Seed some data so properties have values to compute
        await SeedEntrySequenceAsync(count: 5, startTime: Recently());
        await SeedTreatmentsAsync(FreshBolus("Meal Bolus", 1.0));

        await WaitForNightscoutReloadAsync("/api/v2/summary", sgvs: 5, treatments: 1);
        await AssertGetParityAsync("/api/v2/properties");
    }

    /// <summary>
    /// With a profile that sets the insulin action time, the iob and the bolus wizard calculate as
    /// Nightscout does, so nothing is exempted: the divergence of
    /// <see cref="GetAllProperties_WithData_ReturnsSameShape"/> is only the missing profile.
    /// </summary>
    [Fact]
    public async Task GetAllProperties_WithDataAndAProfile_ReturnsSameShape()
    {
        await SeedProfileForTestAsync(flat: true);
        await SeedEntrySequenceAsync(count: 5, startTime: Recently());
        await SeedTreatmentsAsync(FreshBolus("Meal Bolus", 1.0));

        await WaitForNightscoutReloadAsync("/api/v2/summary", sgvs: 5, treatments: 1);
        await AssertGetParityAsync("/api/v2/properties");
    }

    [Fact]
    public async Task GetAllProperties_Pretty_ReturnsSameShape()
    {
        await SeedEntrySequenceAsync(count: 3, startTime: Recently());

        await WaitForNightscoutReloadAsync("/api/v2/summary", sgvs: 3);
        await AssertGetParityAsync("/api/v2/properties?pretty=true");
    }

    #endregion

    #region GET /api/v2/properties/{path}

    [Fact]
    public async Task GetSpecificProperty_Iob_ReturnsSameShape()
    {
        // Seed insulin treatments for IOB calculation, and a profile that sets their DIA
        await SeedProfileForTestAsync(flat: true);
        await SeedTreatmentsAsync(
            FreshBolus("Correction Bolus", 0.5, secondsEarlier: 20),
            FreshBolus("Meal Bolus", 0.5));

        await WaitForNightscoutReloadAsync("/api/v2/summary", sgvs: 0, treatments: 2, withProfile: true);
        await AssertGetParityAsync("/api/v2/properties/iob");
    }

    [Fact]
    public async Task GetSpecificProperty_Cob_ReturnsSameShape()
    {
        // Seed treatments for COB calculation (Meal Bolus without carbs will have 0 COB)
        var treatments = new[]
        {
            TestDataFactory.CreateTreatment(
                eventType: "Meal Bolus",
                insulin: 5.0,
                timestamp: TestTimeProvider.GetTestTime().AddHours(-1)),
            TestDataFactory.CreateTreatment(
                eventType: "Carb Correction",
                insulin: 1.0,
                timestamp: TestTimeProvider.GetTestTime().AddMinutes(-30))
        };
        await SeedTreatmentsAsync(treatments);

        await WaitForNightscoutReloadAsync("/api/v2/summary", sgvs: 0, treatments: 2);
        await AssertGetParityAsync("/api/v2/properties/cob");
    }

    /// <summary>
    /// Nightscout's carbs start to absorb 20 minutes after they are eaten (<c>cobCalc</c> in
    /// <c>lib/plugins/cob.js</c>), and until then every value of the cob property holds still, so
    /// carbs eaten a minute ago read the same on both servers.
    /// </summary>
    [Fact]
    public async Task GetSpecificProperty_Cob_WithCarbsOnBoard_ReturnsSameShape()
    {
        await SeedProfileForTestAsync(flat: true);
        var carbs = TestDataFactory.CreateTreatment(
            eventType: "Carb Correction",
            timestamp: Recently().AddMinutes(-1));
        carbs.Insulin = null;
        carbs.Carbs = 30;
        await SeedTreatmentsAsync(carbs);

        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/cob",
            body => body?["cob"]?["cob"]?.GetValue<double>() == 30);
        await AssertGetParityAsync("/api/v2/properties/cob");
    }

    /// <summary>
    /// With a current device COB, <c>cobTotal</c> in 15.0.9 adds the COB calculated from the treatments as
    /// the number <c>treatmentCOB</c>, once the profile has a sensitivity and a carb ratio and there are
    /// treatments, and copies <c>device</c> and <c>mills</c> from the device status the COB came from.
    /// </summary>
    [Fact]
    public async Task GetSpecificProperty_Cob_WithADeviceCob_SendsTheTreatmentCobAsANumber()
    {
        await SeedProfileForTestAsync(flat: true);
        var carbs = TestDataFactory.CreateTreatment(
            eventType: "Carb Correction",
            timestamp: Recently().AddMinutes(-1));
        carbs.Insulin = null;
        carbs.Carbs = 30;
        await SeedTreatmentsAsync(carbs);
        await SeedRawDeviceStatusAsync(LoopStatus(DateTimeOffset.UtcNow.AddMinutes(-1), reservoir: 50, pumpBattery: 75, failed: false));

        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/cob",
            body => body?["cob"]?["treatmentCOB"]?.GetValue<double>() == 30);
        await AssertGetParityAsync("/api/v2/properties/cob", GetComparisonOptions().WithExactFields("mills"));
    }

    /// <summary>
    /// A device COB's <c>mills</c> is the time of the COB itself, which Loop uploads after the cycle
    /// that computed it, not the time of the status.
    /// </summary>
    [Fact]
    public async Task GetSpecificProperty_Cob_WithALoopCobComputedBeforeTheUpload_SendsTheCobTime()
    {
        await SeedRawDeviceStatusAsync(LoopStatus(
            DateTimeOffset.UtcNow.AddMinutes(-1), reservoir: 50, pumpBattery: 75, failed: false,
            readingAge: TimeSpan.FromMinutes(2)));

        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/cob",
            body => body?["cob"]?["mills"] is not null);
        await AssertGetParityAsync("/api/v2/properties/cob", GetComparisonOptions().WithExactFields("mills"));
    }

    [Fact]
    public async Task GetSpecificProperty_Cob_WithAnOpenApsCommandStampedBeforeTheUpload_SendsTheCommandTime()
    {
        await SeedRawDeviceStatusAsync(OpenApsStatus(
            DateTimeOffset.UtcNow.AddMinutes(-1), reservoir: 120, received: true, commandAge: TimeSpan.FromMinutes(2)));

        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/cob",
            body => body?["cob"]?["mills"] is not null);
        await AssertGetParityAsync("/api/v2/properties/cob", GetComparisonOptions().WithExactFields("mills"));
    }

    /// <summary>
    /// Of two device COBs in the window, Nightscout takes the one computed last, which is not always the one
    /// uploaded last.
    /// </summary>
    [Fact]
    public async Task GetSpecificProperty_Cob_WithTwoDeviceCobs_TakesTheOneComputedLast()
    {
        var now = DateTimeOffset.UtcNow;
        await SeedRawDeviceStatusAsync(
            LoopStatus(now.AddMinutes(-5), reservoir: 50, pumpBattery: 75, failed: false, cob: 22),
            LoopStatus(now.AddMinutes(-1), reservoir: 50, pumpBattery: 75, failed: false,
                readingAge: TimeSpan.FromMinutes(7), cob: 11));

        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/cob",
            body => body?["cob"]?["cob"]?.GetValue<double>() == 22);
        await AssertGetParityAsync("/api/v2/properties/cob", GetComparisonOptions().WithExactFields("mills"));
    }

    /// <summary>
    /// Nightscout drops a device COB computed more than ten minutes ago, though its status was uploaded a
    /// minute ago, and reads the treatments instead.
    /// </summary>
    [Fact]
    public async Task GetSpecificProperty_Cob_WithADeviceCobComputedOverTenMinutesAgo_ReadsTheTreatments()
    {
        await SeedProfileForTestAsync(flat: true);
        var carbs = TestDataFactory.CreateTreatment(
            eventType: "Carb Correction",
            timestamp: Recently().AddMinutes(-1));
        carbs.Insulin = null;
        carbs.Carbs = 30;
        await SeedTreatmentsAsync(carbs);
        await SeedRawDeviceStatusAsync(LoopStatus(
            DateTimeOffset.UtcNow.AddMinutes(-1), reservoir: 50, pumpBattery: 75, failed: false,
            readingAge: TimeSpan.FromMinutes(11)));

        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/cob",
            body => body?["cob"]?["cob"]?.GetValue<double>() == 30);
        await AssertGetParityAsync("/api/v2/properties/cob");
    }

    /// <summary>
    /// Nightscout reads an OpenAPS COB only from the <c>enacted</c> and <c>suggested</c> commands, so a COB
    /// that sits beside commands holding none is not a device COB.
    /// </summary>
    [Fact]
    public async Task GetSpecificProperty_Cob_WithAnOpenApsCobOutsideTheCommands_ReadsTheTreatments()
    {
        await SeedProfileForTestAsync(flat: true);
        var carbs = TestDataFactory.CreateTreatment(
            eventType: "Carb Correction",
            timestamp: Recently().AddMinutes(-1));
        carbs.Insulin = null;
        carbs.Carbs = 30;
        await SeedTreatmentsAsync(carbs);
        await SeedRawDeviceStatusAsync(OpenApsStatus(
            DateTimeOffset.UtcNow.AddMinutes(-1), reservoir: 120, received: true,
            commandAge: TimeSpan.FromMinutes(2), commandHasCob: false, topLevelCob: 40));

        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/cob",
            body => body?["cob"]?["cob"]?.GetValue<double>() == 30);
        await AssertGetParityAsync("/api/v2/properties/cob");
    }

    [Fact]
    public async Task GetSpecificProperty_Iob_WithAnOpenApsIobComputedBeforeTheUpload_SendsTheIobTime()
    {
        await SeedRawDeviceStatusAsync(OpenApsStatus(
            DateTimeOffset.UtcNow.AddMinutes(-1), reservoir: 120, received: true, iobAge: TimeSpan.FromMinutes(2)));

        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/iob",
            body => body?["iob"]?["mills"] is not null);
        await AssertGetParityAsync("/api/v2/properties/iob", GetComparisonOptions().WithExactFields("mills").WithValueFields("activity"));
    }

    /// <summary>
    /// Of two device IOBs in the window, Nightscout takes the one computed last, which is not always the one
    /// uploaded last.
    /// </summary>
    [Fact]
    public async Task GetSpecificProperty_Iob_WithTwoDeviceIobs_TakesTheOneComputedLast()
    {
        var now = DateTimeOffset.UtcNow;
        await SeedRawDeviceStatusAsync(
            OpenApsStatus(now.AddMinutes(-5), reservoir: 120, received: true, iob: 2.2),
            OpenApsStatus(now.AddMinutes(-1), reservoir: 120, received: true, iobAge: TimeSpan.FromMinutes(7), iob: 1.1));

        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/iob",
            body => body?["iob"]?["iob"]?.GetValue<double>() == 2.2);
        await AssertGetParityAsync("/api/v2/properties/iob", GetComparisonOptions().WithExactFields("mills").WithValueFields("activity"));
    }

    /// <summary>The case <see cref="Nocturne.Core.Clinical.Treatments.DeviceReportedValues"/> records as NIGHTSCOUT-COMPAT; Nocturne answers the dated IOB.</summary>
    [Fact]
    public async Task GetSpecificProperty_Iob_WithAnUndatedDeviceIobOfAnOlderStatus_TakesTheDatedOne()
    {
        var now = DateTimeOffset.UtcNow;
        await SeedRawDeviceStatusAsync(
            OpenApsStatus(now.AddMinutes(-20), reservoir: 120, received: true, iob: 1.1, iobDated: false),
            OpenApsStatus(now.AddMinutes(-5), reservoir: 120, received: true, iob: 2.2));

        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/iob",
            body => body?["iob"]?["iob"]?.GetValue<double>() == 2.2);
        await AssertGetParityAsync("/api/v2/properties/iob");

        var nocturne = await NocturneClient.GetFromJsonAsync<JsonNode>("/api/v2/properties/iob");
        Assert.Equal(2.2, nocturne?["iob"]?["iob"]?.GetValue<double>());
    }

    /// <summary>
    /// An undated Loop COB is dated by its status, in Nightscout 15.0.9 as in Nocturne, so the dated COB of the newer status holds.
    /// </summary>
    [Fact]
    public async Task GetSpecificProperty_Cob_WithAnUndatedDeviceCobOfAnOlderStatus_TakesTheDatedOne()
    {
        var now = DateTimeOffset.UtcNow;
        await SeedRawDeviceStatusAsync(
            LoopStatus(now.AddMinutes(-9), reservoir: 50, pumpBattery: 75, failed: false, cob: 22, cobDated: false),
            LoopStatus(now.AddMinutes(-3), reservoir: 50, pumpBattery: 75, failed: false, cob: 11));

        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/cob",
            body => body?["cob"]?["cob"]?.GetValue<double>() == 11);
        await AssertGetParityAsync("/api/v2/properties/cob");

        var nocturne = await NocturneClient.GetFromJsonAsync<JsonNode>("/api/v2/properties/cob");
        Assert.Equal(11, nocturne?["cob"]?["cob"]?.GetValue<double>());
    }

    [Fact]
    public async Task GetSpecificProperty_Iob_WithALoopIobComputedBeforeTheUpload_SendsTheDeviceAndIobTime()
    {
        await SeedRawDeviceStatusAsync(LoopStatus(
            DateTimeOffset.UtcNow.AddMinutes(-1), reservoir: 50, pumpBattery: 75, failed: false,
            readingAge: TimeSpan.FromMinutes(2)));

        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/iob",
            body => body?["iob"]?["mills"] is not null);
        await AssertGetParityAsync("/api/v2/properties/iob", GetComparisonOptions().WithExactFields("mills"));
    }

    /// <summary>
    /// With no device COB, the Care Portal result of 15.0.9 is the calculation alone: it has no
    /// <c>treatmentCOB</c> key.
    /// </summary>
    [Fact]
    public async Task GetSpecificProperty_Cob_WithNoDeviceCob_HasNoTreatmentCobKey()
    {
        await SeedProfileForTestAsync(flat: true);
        var carbs = TestDataFactory.CreateTreatment(
            eventType: "Carb Correction",
            timestamp: Recently().AddMinutes(-1));
        carbs.Insulin = null;
        carbs.Carbs = 30;
        await SeedTreatmentsAsync(carbs);

        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/cob",
            body => body?["cob"]?["cob"]?.GetValue<double>() == 30);
        await AssertGetParityAsync("/api/v2/properties/cob");

        var nocturne = await NocturneClient.GetFromJsonAsync<JsonNode>("/api/v2/properties/cob");
        Assert.NotNull(nocturne?["cob"]);
        Assert.Null(nocturne!["cob"]!["treatmentCOB"]);
    }

    /// <summary>With no treatments at all, 15.0.9 answers <c>{}</c>, not a COB of 0.</summary>
    [Fact]
    public async Task GetSpecificProperty_Cob_WithNoTreatments_IsAnEmptyObject()
    {
        await SeedProfileForTestAsync(flat: true);
        await WaitForNightscoutBodyAsync("/api/v2/summary", body => body?["profile"] is JsonObject { Count: > 0 });

        await AssertGetParityAsync("/api/v2/properties/cob");
    }

    [Fact]
    public async Task GetSpecificProperty_Basal_ReturnsSameShape()
    {
        await SeedProfileForTestAsync(flat: true);

        await WaitForNightscoutBodyAsync("/api/v2/summary", body => body?["profile"] is JsonObject { Count: > 0 });
        await AssertGetParityAsync("/api/v2/properties/basal");
    }

    /// <summary>
    /// An AAPS 3.x switch with its profile in <c>profileJson</c>, shifted +2 h and at 150%: Nightscout reads
    /// each hour's basal two hours later, so at any hour the basal is the entry two hours before it,
    /// scaled. The schedule changes every hour, so a lookup shifted the other way reads another value.
    /// </summary>
    [Fact]
    public async Task GetSpecificProperty_Basal_UnderAShiftedAapsSwitch_ReadsEachEntryTwoHoursLater()
    {
        var now = DateTimeOffset.UtcNow;
        static JsonArray Hourly(Func<int, double> value) =>
        [
            .. Enumerable.Range(0, 24).Select(h => (JsonNode)new JsonObject
            {
                ["time"] = $"{h:00}:00",
                ["timeAsSeconds"] = h * 3600,
                ["value"] = value(h),
            }),
        ];
        JsonObject Profile() => new()
        {
            ["dia"] = 3,
            ["carbs_hr"] = 20,
            ["delay"] = 20,
            ["timezone"] = "UTC",
            ["units"] = "mg/dL",
            ["basal"] = Hourly(h => (h + 1) * 0.25),
            ["carbratio"] = Hourly(_ => 10),
            ["sens"] = Hourly(_ => 100),
            ["target_low"] = Hourly(_ => 100),
            ["target_high"] = Hourly(_ => 180),
        };
        var store = new JsonObject
        {
            ["defaultProfile"] = "Hourly",
            ["startDate"] = Iso(now.AddDays(-1)),
            ["mills"] = now.AddDays(-1).ToUnixTimeMilliseconds(),
            ["units"] = "mg/dL",
            ["store"] = new JsonObject { ["Hourly"] = Profile() },
        };
        var profileSwitch = new JsonObject
        {
            ["eventType"] = "Profile Switch",
            ["created_at"] = Iso(now.AddMinutes(-10)),
            ["enteredBy"] = "openaps://AndroidAPS",
            ["profile"] = "Hourly (150%,2h)",
            ["originalProfileName"] = "Hourly",
            ["percentage"] = 150,
            ["timeshift"] = 7_200_000,
            ["duration"] = 0,
            ["profileJson"] = Profile().ToJsonString(),
        };
        foreach (var client in new[] { NightscoutClient, NocturneClient })
        {
            (await client.PostAsJsonAsync("/api/v1/profile", store)).EnsureSuccessStatusCode();
            (await client.PostAsJsonAsync("/api/v1/treatments", profileSwitch)).EnsureSuccessStatusCode();
        }

        static double Expected() => ((DateTimeOffset.FromUnixTimeMilliseconds(
            Nocturne.Core.Models.V4.ScheduleShift.NearestMinute(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
            .Hour + 22) % 24 + 1) * 0.25 * 150 / 100;
        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/basal",
            body => body?["basal"]?["current"]?["basal"]?.GetValue<double>() == Expected());
        double before, basal;
        do
        {
            before = Expected();
            var nocturne = await NocturneClient.GetFromJsonAsync<JsonObject>("/api/v2/properties/basal");
            basal = nocturne!["basal"]!["current"]!["basal"]!.GetValue<double>();
        } while (before != Expected());
        basal.Should().Be(before);
        await AssertGetParityAsync("/api/v2/properties/basal");
    }

    [Fact]
    public async Task GetSpecificProperty_Bwp_ReturnsSameShape()
    {
        // BWP (Bolus Wizard Preview) requires entries and profile
        await SeedProfileForTestAsync(flat: true);
        await SeedEntrySequenceAsync(count: 5, startTime: Recently());

        await WaitForNightscoutReloadAsync("/api/v2/summary", sgvs: 5, withProfile: true);
        await AssertGetParityAsync("/api/v2/properties/bwp");
    }

    /// <summary>
    /// 1 U on board at the profile's 100 mg/dL per U takes the last reading of 120 to an outcome of 20,
    /// below the low target of 100, so the preview carries <c>tempBasalAdjustment</c>, whose
    /// <c>thirtymin</c> and <c>onehour</c> are percentages of the scheduled basal.
    /// </summary>
    [Fact]
    public async Task GetSpecificProperty_Bwp_WithABolusOnBoard_ReturnsSameShape()
    {
        await SeedProfileForTestAsync(flat: true);
        await SeedEntrySequenceAsync(count: 5, startTime: Recently());
        await SeedTreatmentsAsync(FreshBolus("Meal Bolus", 1.0));

        await WaitForNightscoutReloadAsync("/api/v2/summary", sgvs: 5, treatments: 1, withProfile: true);
        await AssertGetParityAsync("/api/v2/properties/bwp");
    }

    [Fact]
    public async Task GetSpecificProperty_Cage_ReturnsSameShape()
    {
        // CAGE (Cannula Age) requires site change treatment
        var treatments = new[]
        {
            TestDataFactory.CreateTreatment(
                eventType: "Site Change",
                timestamp: TestTimeProvider.GetTestTime().AddDays(-2))
        };
        await SeedTreatmentsAsync(treatments);
        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/cage",
            body => body?["cage"]?["found"]?.GetValue<bool>() == true);

        await AssertGetParityAsync("/api/v2/properties/cage");
    }

    [Fact]
    public async Task GetMultipleProperties_CageAndIage_IgnoreAChangeDatedAhead()
    {
        var now = DateTimeOffset.UtcNow;
        await SeedTreatmentsAsync(
            TestDataFactory.CreateTreatment(eventType: "Site Change", timestamp: now.AddHours(-50)),
            TestDataFactory.CreateTreatment(eventType: "Insulin Change", timestamp: now.AddHours(-51)),
            TestDataFactory.CreateTreatment(eventType: "Site Change", timestamp: now.AddMinutes(30)),
            TestDataFactory.CreateTreatment(eventType: "Insulin Change", timestamp: now.AddMinutes(31)));
        await WaitForNightscoutBodyAsync("/api/v2/ddata/at", body => body?["treatments"]?.AsArray().Count == 4);

        await AssertGetParityAsync("/api/v2/properties/cage,iage");
    }

    [Fact]
    public async Task GetSpecificProperty_Bage_ReturnsSameShape()
    {
        await SeedTreatmentsAsync(TestDataFactory.CreateTreatment(
            eventType: "Pump Battery Change", timestamp: DateTimeOffset.UtcNow.AddHours(-75)));
        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/bage",
            body => body?["bage"]?["found"]?.GetValue<bool>() == true);

        await AssertGetParityAsync("/api/v2/properties/bage");
    }

    [Fact]
    public async Task GetSpecificProperty_Ar2_WithAnUrgentForecast_ReturnsSameShape()
    {
        var now = DateTimeOffset.UtcNow;
        await SeedEntriesAsync(
            [.. Enumerable.Range(0, 4).Select(i => TestDataFactory.CreateEntry(
                sgv: 70 + 12 * i, timestamp: now.AddMinutes(-1 - 5 * i)))]);
        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/ar2",
            body => body?["ar2"]?["level"]?.GetValue<int>() == 2);

        await AssertGetParityAsync("/api/v2/properties/ar2");
    }

    [Fact]
    public async Task GetSpecificProperty_PumpLoop_ForLoop_ReturnsSameShape()
    {
        var now = DateTimeOffset.UtcNow;
        await SeedRawDeviceStatusAsync(
            LoopStatus(now.AddMinutes(-7), reservoir: 9.5, pumpBattery: 75, failed: false),
            LoopStatus(now.AddMinutes(-2), reservoir: 86.25, pumpBattery: 75, failed: true));
        await WaitForNightscoutBodyAsync(
            "/api/v2/ddata/at",
            body => body?["devicestatus"]?.AsArray().Count == 2);

        await AssertGetParityAsync("/api/v2/properties/pump,loop,openaps", DeviceStatusPluginOptions());
    }

    [Fact]
    public async Task GetSpecificProperty_PumpOpenaps_ForOpenAps_ReturnsSameShape()
    {
        var now = DateTimeOffset.UtcNow;
        await SeedRawDeviceStatusAsync(
            OpenApsStatus(now.AddMinutes(-8), reservoir: 4.5, received: true),
            OpenApsStatus(now.AddMinutes(-3), reservoir: 120, received: false));
        await WaitForNightscoutBodyAsync(
            "/api/v2/ddata/at",
            body => body?["devicestatus"]?.AsArray().Count == 2);

        await AssertGetParityAsync("/api/v2/properties/pump,loop,openaps", DeviceStatusPluginOptions());
    }

    [Fact]
    public async Task GetSpecificProperty_PumpLoop_ForAnEnactingLoopOnOmnipodDash_ReturnsSameShape()
    {
        var now = DateTimeOffset.UtcNow;
        var loopOverride = new JsonObject
        {
            ["name"] = "Exercise",
            ["timestamp"] = Iso(now.AddMinutes(-2)),
            ["active"] = true,
            ["multiplier"] = 0.5,
            ["currentCorrectionRange"] = new JsonObject { ["minValue"] = 140.0, ["maxValue"] = 160.0 },
        };
        await SeedRawDeviceStatusAsync(
            LoopStatus(now.AddMinutes(-7), reservoir: null, pumpBattery: 25, failed: true, "Insulet", "Dash"),
            LoopStatus(now.AddMinutes(-2), reservoir: null, pumpBattery: 25, failed: false, "Insulet", "Dash", loopOverride));
        await WaitForNightscoutBodyAsync(
            "/api/v2/ddata/at",
            body => body?["devicestatus"]?.AsArray().Count == 2);

        await AssertGetParityAsync("/api/v2/properties/pump,loop,openaps", DeviceStatusPluginOptions());
    }

    [Fact]
    public async Task GetSpecificProperty_PumpOpenaps_ForAnEnactingOpenAps_ReturnsSameShape()
    {
        var now = DateTimeOffset.UtcNow;
        await SeedRawDeviceStatusAsync(
            OpenApsStatus(now.AddMinutes(-8), reservoir: 120, received: false),
            OpenApsStatus(now.AddMinutes(-3), reservoir: 120, received: true));
        await WaitForNightscoutBodyAsync(
            "/api/v2/ddata/at",
            body => body?["devicestatus"]?.AsArray().Count == 2);

        await AssertGetParityAsync("/api/v2/properties/pump,loop,openaps", DeviceStatusPluginOptions());
    }

    [Fact]
    public async Task GetSpecificProperty_PumpOpenaps_ForASuggestOnlyAaps_ReturnsSameShape()
    {
        var now = DateTimeOffset.UtcNow;
        await SeedRawDeviceStatusAsync(
            OpenApsStatus(now.AddMinutes(-25), reservoir: 120, received: true, device: "openaps://old-rig"),
            OpenApsStatus(now.AddMinutes(-20), reservoir: 120, received: true),
            OpenApsStatus(now.AddMinutes(-3), reservoir: 120, received: null));
        await WaitForNightscoutBodyAsync(
            "/api/v2/ddata/at",
            body => body?["devicestatus"]?.AsArray().Count == 3);

        await AssertGetParityAsync("/api/v2/properties/pump,loop,openaps", DeviceStatusPluginOptions());
    }

    [Fact]
    public async Task GetSpecificProperty_Sage_ReturnsSameShape()
    {
        // SAGE (Sensor Age) requires sensor start treatment
        var treatments = new[]
        {
            TestDataFactory.CreateTreatment(
                eventType: "Sensor Start",
                timestamp: TestTimeProvider.GetTestTime().AddDays(-5))
        };
        await SeedTreatmentsAsync(treatments);
        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/sage",
            body => body?["sage"]?["Sensor Start"]?["found"]?.GetValue<bool>() == true);

        await AssertGetParityAsync("/api/v2/properties/sage");
    }

    /// <summary>Nightscout keeps the age of a start that a later change replaced, beside <c>found: false</c>.</summary>
    [Fact]
    public async Task GetSpecificProperty_Sage_WithAChangeAfterTheStart_ReturnsSameShape()
    {
        await SeedTreatmentsAsync(
            TestDataFactory.CreateTreatment(eventType: "Sensor Start", timestamp: TestTimeProvider.GetTestTime().AddDays(-5)),
            TestDataFactory.CreateTreatment(eventType: "Sensor Change", timestamp: TestTimeProvider.GetTestTime().AddDays(-2)));
        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/sage",
            body => body?["sage"]?["Sensor Change"]?["found"]?.GetValue<bool>() == true
                && body["sage"]!["Sensor Start"]?["age"] is not null);

        await AssertGetParityAsync("/api/v2/properties/sage");
    }

    [Fact]
    public async Task GetSpecificProperty_Direction_OfAReadingWithoutOne_ReturnsSameShape()
    {
        var reading = TestDataFactory.CreateEntry(timestamp: Recently());
        reading.Direction = null;
        await SeedEntriesAsync(reading);
        await WaitForNightscoutReloadAsync("/api/v2/summary", sgvs: 1);

        await AssertGetParityAsync("/api/v2/properties/direction");
    }

    [Fact]
    public async Task GetSpecificProperty_Openaps_WithPredBgsSentAsAnArray_ReturnsSameShape()
    {
        var status = OpenApsStatus(DateTimeOffset.UtcNow.AddMinutes(-3), reservoir: 120, received: null);
        status["openaps"]!["suggested"]!["predBGs"] = new JsonArray(130, 131, 132);
        await SeedRawDeviceStatusAsync(status);
        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/openaps",
            body => body?["openaps"]?["lastPredBGs"]?["values"] is not null);

        await AssertGetParityAsync("/api/v2/properties/openaps", DeviceStatusPluginOptions());
    }

    [Fact]
    public async Task GetSpecificProperty_Iob_OfAPumpStatusWithConnect_ReturnsSameShape()
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-3);
        await SeedRawDeviceStatusAsync(new JsonObject
        {
            ["device"] = "connect://paradigm",
            ["created_at"] = Iso(at),
            ["pump"] = new JsonObject { ["iob"] = new JsonObject { ["bolusiob"] = 1.2 } },
            ["connect"] = new JsonObject { ["sensorState"] = "OK" },
        });
        await WaitForNightscoutBodyAsync(
            "/api/v2/properties/iob",
            body => body?["iob"]?["source"]?.GetValue<string>() == "MM Connect");

        await AssertGetParityAsync("/api/v2/properties/iob");
    }

    [Fact]
    public async Task GetMultipleProperties_CommaSeparated_ReturnsSameShape()
    {
        await SeedProfileForTestAsync(flat: true);
        await SeedEntrySequenceAsync(count: 5, startTime: Recently());
        await SeedTreatmentsAsync(FreshBolus("Correction Bolus", 1.0));

        await WaitForNightscoutReloadAsync("/api/v2/summary", sgvs: 5, treatments: 1, withProfile: true);
        await AssertGetParityAsync("/api/v2/properties/iob,cob,basal");
    }

    [Fact]
    public async Task GetSpecificProperty_Pretty_ReturnsSameShape()
    {
        await SeedEntrySequenceAsync(count: 3, startTime: Recently());

        await WaitForNightscoutReloadAsync("/api/v2/summary", sgvs: 3);
        await AssertGetParityAsync("/api/v2/properties/iob?pretty=true");
    }

    #endregion

    #region Error Cases

    [Fact]
    public async Task GetSpecificProperty_NonExistent_ReturnsSameShape()
    {
        await AssertGetParityAsync("/api/v2/properties/nonexistentproperty");
    }

    [Fact]
    public async Task GetSpecificProperty_EmptyPath_ReturnsSameShape()
    {
        await WaitForNightscoutEmptyAsync();
        await AssertGetParityAsync("/api/v2/properties/");
    }

    [Fact]
    public async Task GetMultipleProperties_SomeInvalid_ReturnsSameShape()
    {
        await SeedEntrySequenceAsync(count: 3, startTime: Recently());

        await WaitForNightscoutReloadAsync("/api/v2/summary", sgvs: 3);
        await AssertGetParityAsync("/api/v2/properties/iob,invalidprop,cob");
    }

    #endregion
}
