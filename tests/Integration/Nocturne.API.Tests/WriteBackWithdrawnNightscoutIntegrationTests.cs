using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// What Nightscout holds once a connector no longer reports a temp basal or a reading, or corrects a dose while
/// Nightscout does not answer.
/// </summary>
public abstract partial class WriteBackTreatmentsNightscoutIntegrationTests<TNightscout>
{
    private TempBasal PumpBasal(string id, int seconds, double rate) => new()
    {
        StartTimestamp = _at.UtcDateTime.AddSeconds(seconds),
        EndTimestamp = _at.UtcDateTime.AddSeconds(seconds).AddMinutes(5),
        Rate = rate,
        Origin = TempBasalOrigin.Algorithm,
        LegacyId = id,
        DataSource = Pump,
        Device = Pump,
    };

    /// <summary>A sync of the pump's window around the stored temp basal, which it reports or not.</summary>
    private async Task SyncTheWindowAsync(params TempBasal[] stillReported) =>
        (await PublishingAsync(p => p.Treatments.PublishTempBasalsAsync(
            [PumpBasal("before", -3600, 0.5), .. stillReported, PumpBasal("after", 3600, 0.7)], Pump, WriteOrigin.Live))).Should().BeTrue();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATempBasalThatASyncNoLongerReports_LeavesNightscout(bool stillReported)
    {
        await SyncTheWindowAsync(PumpBasal("basal", 0, 1.5));
        (await TreatmentsUpstreamAsync()).Should().BeEmpty("a connector's own temp basal is not sent");
        var basal = (await StoredAsync(Treatments)).Single(d => (double?)d["absolute"] == 1.5);
        basal["absolute"] = 1.8;
        await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", basal);
        ((double?)(await TreatmentUpstreamAsync())["absolute"]).Should().Be(1.8);

        await SyncTheWindowAsync(stillReported ? [PumpBasal("basal", 0, 1.5)] : []);

        (await TreatmentsUpstreamAsync()).Should().HaveCount(stillReported ? 1 : 0);
        await SyncAsync();
        (await StoredAsync(Treatments)).Should().HaveCount(stillReported ? 3 : 2);
    }

    /// <summary>The app's document stayed since the pump still reported the temp basal, so it goes with the pump's.</summary>
    [Fact]
    public async Task ATempBasalThatASyncNoLongerReports_TakesTheDocumentThatStayedForItAlong()
    {
        await UploadAsync("v1 POST", RecordOf("Temp Basal"));
        await ReportFromPumpAsync("Temp Basal");
        await TakeBackAsync("v1 POST", RecordOf("Temp Basal", isValid: false));
        (await TreatmentsUpstreamAsync()).Should().ContainSingle();

        await SyncTheWindowAsync();

        (await TreatmentsUpstreamAsync()).Should().BeEmpty();
    }

    private async Task ReadFromSensorAsync(double mgdl)
    {
        (await PublishingAsync(p => p.Glucose.PublishSensorGlucoseAsync(
            [new SensorGlucose { Timestamp = _at.UtcDateTime, Mgdl = mgdl, LegacyId = "reading", DataSource = Pump, Device = Pump }],
            Pump, WriteOrigin.Live))).Should().BeTrue();
        (await OneUpstreamAsync(Kinds["sgv"])).Should().Be(mgdl);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task AReadingThatAConnectorDeletes_LeavesNightscout(bool edited, bool removalRefused)
    {
        var readings = Kinds["sgv"];
        await ReadFromSensorAsync(120);
        if (edited)
        {
            await EditAsync(readings, 130);
            (await OneUpstreamAsync(readings)).Should().Be(130);
        }

        if (removalRefused)
            _upstream.Refuses = write => write.Method == "DELETE";

        (await PublishingAsync(p => p.Glucose.DeleteEntriesAsync(Pump, new HashSet<string> { "reading" }))).Should().Be(1);

        _upstream.Refuses = null;
        (await UpstreamAsync(readings)).Should().HaveCount(removalRefused ? 1 : 0);
        await SyncAsync();
        (await StoredAsync(readings)).Should().BeEmpty("the document is what Nocturne had sent");

        if (!removalRefused)
            await ReadFromSensorAsync(125);
    }

    [Fact]
    public async Task AReadingGoneAtTheNocturneItWasCopiedFrom_LeavesNightscout()
    {
        await ReadFromSensorAsync(120);

        (await PublishingAsync(p => p.Copied.DeleteAsync<SensorGlucose>(Pump, ["reading"]))).Should().Be(1);

        (await UpstreamAsync(Kinds["sgv"])).Should().BeEmpty();
    }

    [Fact]
    public async Task ADoseGoneAtTheNocturneItWasCopiedFrom_TakesTheDocumentThatStayedForItAlong()
    {
        await UploadAsync("v1 POST", Uploaded(2));
        await ReportFromPumpAsync(2);
        await TakeBackAsync("v1 POST", Uploaded(2, isValid: false));
        (await HeldAsync()).Should().Equal((2, 0));

        (await PublishingAsync(p => p.Copied.DeleteAsync<Bolus>(Pump, ["pump-copy"]))).Should().Be(1);

        (await HeldAsync()).Should().BeEmpty();
    }

    private Task<int> CorrectByPumpAsync(string dose, double from, double to) => PublishingAsync(p => dose == "bolus"
        ? p.Treatments.ReplaceChangedBolusesAsync(
            [new(["pump-copy", $"pump-copy-{from}"], from, new Bolus { Timestamp = _at.UtcDateTime.AddSeconds(5), Insulin = to, SyncIdentifier = $"pump-copy-{to}", DataSource = Pump, Device = Pump })],
            Pump, WriteOrigin.Live)
        : p.Treatments.ReplaceChangedCarbIntakesAsync(
            [new(["pump-copy", $"pump-copy-{from}"], from, new CarbIntake { Timestamp = _at.UtcDateTime.AddSeconds(5), Carbs = to, SyncIdentifier = $"pump-copy-{to}", DataSource = Pump, Device = Pump })],
            Pump, WriteOrigin.Live));

    public static IEnumerable<object[]> ACorrectionNightscoutDoesNotTake_LeavesNoSecondDose_Cases => Cross(
        ["bolus", "carbs"],
        ["v1", "v4", "its connector", "deleted"]);

    /// <summary>
    /// An app takes back a dose that a pump still reports, and the pump corrects it while Nightscout is down. The app's
    /// document is that of the pump's dose from then on, whatever comes next.
    /// </summary>
    [Theory]
    [MemberData(nameof(ACorrectionNightscoutDoesNotTake_LeavesNoSecondDose_Cases))]
    public async Task ACorrectionNightscoutDoesNotTake_LeavesNoSecondDose(string dose, string then)
    {
        var bolus = dose == "bolus";
        var eventType = bolus ? "Correction Bolus" : "Carb Correction";
        (double, double) Of(double amount) => bolus ? (amount, 0) : (0, amount);
        var (first, corrected, last) = bolus ? (2, 3, 4) : (30, 40, 50);
        await UploadAsync("v1 POST", RecordOf(eventType));
        await ReportFromPumpAsync(eventType);
        await TakeBackAsync("v1 POST", RecordOf(eventType, isValid: false));
        (await HeldAsync()).Should().Equal(Of(first));

        _upstream.Refuses = _ => true;
        (await CorrectByPumpAsync(dose, first, corrected)).Should().Be(1);
        _upstream.Refuses = null;
        (await HeldAsync()).Should().Equal(Of(first));

        switch (then)
        {
            case "v1":
                var served = await OneServedAsync();
                served[bolus ? "insulin" : "carbs"] = last;
                await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", served);
                break;
            case "v4":
                var route = bolus ? Boluses : "nutrition/carbs";
                await V4Async(HttpMethod.Put, $"{route}/{(string)(await OneV4Async(route))["id"]!}", bolus ? BolusOf(last) : CarbsOf(last));
                break;
            case "its connector":
                (await CorrectByPumpAsync(dose, corrected, last)).Should().Be(1);
                break;
        }

        if (then != "deleted")
        {
            (await HeldAsync()).Should().Equal(Of(last));
            await SyncAsync();
            (await HeldAsync()).Should().Equal(Of(last));
            DoseOf(await OneServedAsync()).Should().Be(Of(last));
        }

        await DeleteTheOneStoredAsync(Treatments);
        (await HeldAsync()).Should().BeEmpty();
    }

    /// <summary>The app sends its dose again, which is another dose than the one the pump has corrected.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ADoseSentAgainAfterThePumpCorrectedItsOwn_IsInNightscoutBesideThePumps(bool correctionRefused, bool thenEdited)
    {
        await UploadAsync("v1 POST", RecordOf("Correction Bolus"));
        await ReportFromPumpAsync("Correction Bolus");
        await TakeBackAsync("v1 POST", RecordOf("Correction Bolus", isValid: false));
        if (correctionRefused)
            _upstream.Refuses = _ => true;
        (await CorrectByPumpAsync("bolus", 2, 3)).Should().Be(1);
        _upstream.Refuses = null;
        if (thenEdited)
            await EditAsync(Treatments, 4);

        await UploadAsync("v1 POST", RecordOf("Correction Bolus"));

        var ofThePump = thenEdited ? 4d : 3d;
        (await StoredAsync(Treatments)).Select(DoseOf).Should().BeEquivalentTo([(ofThePump, 0d), (2d, 0d)]);
        (await HeldAsync()).Should().BeEquivalentTo([(ofThePump, 0d), (2d, 0d)]);
    }

    /// <summary>
    /// The app sends the dose the pump has corrected under a new id, so it is the same dose. Its document takes the place of
    /// the one that a lost send had left, and goes with the last report of the dose.
    /// </summary>
    [Fact]
    public async Task ADoseSentUnderANewIdAfterALostCorrection_IsInNightscoutOnce()
    {
        await UploadAsync("v1 POST", RecordOf("Correction Bolus"));
        await ReportFromPumpAsync("Correction Bolus");
        await TakeBackAsync("v1 POST", RecordOf("Correction Bolus", isValid: false));
        _upstream.Refuses = _ => true;
        (await CorrectByPumpAsync("bolus", 2, 3)).Should().Be(1);
        _upstream.Refuses = null;

        await UploadAsync("v1 POST", DoseUnderANewId(3));

        (await StoredAsync(Treatments)).Select(DoseOf).Should().Equal((3d, 0d));
        (await HeldAsync()).Should().Equal((3, 0));
        await DeleteTheOneStoredAsync(Treatments);
        (await HeldAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// Another app reports the dose the pump corrected, before Nightscout answers again. The pump then takes its report
    /// back, and what is left is the dose of that app. Or the first app sends its own again, and each dose is there once.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADoseAPumpWithdrawsAfterALostCorrection_LeavesTheOtherAppsAlone(bool sentAgain)
    {
        await UploadAsync("v1 POST", RecordOf("Correction Bolus"));
        await ReportFromPumpAsync("Correction Bolus");
        await UploadAsync("v1 POST", DoseUnderANewId(3));
        await TakeBackAsync("v1 POST", RecordOf("Correction Bolus", isValid: false));
        _upstream.Refuses = _ => true;
        (await CorrectByPumpAsync("bolus", 2, 3)).Should().Be(1);
        _upstream.Refuses = null;
        (await StoredAsync(Treatments)).Should().ContainSingle();
        if (sentAgain)
        {
            await UploadAsync("v1 POST", RecordOf("Correction Bolus"));
            (await StoredAsync(Treatments)).Select(DoseOf).Should().BeEquivalentTo([(3d, 0d), (2d, 0d)]);
            (await HeldAsync()).Should().BeEquivalentTo([(3d, 0d), (2d, 0d)]);
            return;
        }

        (await PublishingAsync(p => p.Treatments.DeleteBolusesAsync(Pump, new HashSet<string> { "pump-copy" }))).Should().Be(1);

        (await HeldAsync()).Should().Equal((3, 0));
        (await StoredAsync(Treatments)).Select(DoseOf).Should().Equal((3d, 0d));
    }

    /// <summary>A delete too large to announce row by row takes the documents of its rows along too.</summary>
    [Fact]
    public async Task ManyDosesDeletedAtOnce_LeaveNightscout()
    {
        const int count = 510;
        (await PublishingAsync(p => p.Treatments.PublishBolusesAsync(
            Enumerable.Range(1, count).Select(i => new Bolus { Timestamp = _at.UtcDateTime.AddMinutes(-3 * i), Insulin = 1, LegacyId = $"many-{i}", DataSource = Pump, Device = Pump }),
            Pump, WriteOrigin.Backfill))).Should().BeTrue();
        await ReportFromPumpAsync("Correction Bolus");
        await V4Async(HttpMethod.Put, $"{Boluses}/{(await BolusIdAsync("pump-copy"))}", BolusOf(3));
        (await HeldAsync()).Should().Equal((3, 0));

        (await PublishingAsync(p => p.Treatments.DeleteBolusesAsync(
            Pump, Enumerable.Range(1, count).Select(i => $"many-{i}").Append("pump-copy").ToHashSet()))).Should().Be(count + 1);

        (await HeldAsync()).Should().BeEmpty();
    }

    private JsonObject DoseUnderANewId(double units) => And(RecordOf("Correction Bolus"), d =>
    {
        var id = MongoObjectId.NewObjectId();
        // Up to 15.0.6 Nightscout holds one document of a time and type.
        var at = _at.AddSeconds(7);
        (d["_id"], d["identifier"], d["insulin"], d["created_at"], d["date"]) = (id, id, units, Iso(at), at.ToUnixTimeMilliseconds());
    });

    private async Task<Guid> BolusIdAsync(string legacyId)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.Boluses.Where(b => b.LegacyId == legacyId).Select(b => b.Id).SingleAsync();
    }

    /// <summary>The pump's dose is sent and the removal of the app's document is refused. The next change of the dose removes it.</summary>
    [Fact]
    public async Task ADocumentThatNightscoutDoesNotRemove_GoesWithTheNextChangeOfTheDose()
    {
        await UploadAsync("v1 POST", RecordOf("Correction Bolus"));
        await ReportFromPumpAsync("Correction Bolus");
        await TakeBackAsync("v1 POST", RecordOf("Correction Bolus", isValid: false));
        _upstream.Refuses = write => write.Method == "DELETE";
        (await CorrectByPumpAsync("bolus", 2, 3)).Should().Be(1);
        _upstream.Refuses = null;

        await EditAsync(Treatments, 4);

        (await HeldAsync()).Should().Equal((4, 0));
    }
}
