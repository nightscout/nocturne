using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A connector that is not sent reports carbs or insulin that a person enters or an app sends too. Reads show the
/// connector's copy, so what Nightscout has of the dose is the document of the hidden one.
/// </summary>
public abstract partial class WriteBackTreatmentsNightscoutIntegrationTests<TNightscout>
{
    private static readonly object[] DosesAndWhatThePumpReports =
    [
        ((double?)null, (double?)30, "carbs"), ((double?)2, (double?)30, "carbs"), ((double?)2, (double?)30, "insulin"),
        ((double?)2, (double?)30, "both"), ((double?)2, (double?)null, "insulin"),
    ];

    private Task ReportCarbsFromPumpAsync(double grams) => WithTenantScopeAsync(services =>
        services.GetRequiredService<ICarbIntakeRepository>().CreateAsync(
            new CarbIntake { Timestamp = _at.UtcDateTime.AddSeconds(5), Carbs = grams, LegacyId = "pump-carbs", DataSource = Pump, Device = Pump },
            WriteOrigin.Live));

    /// <summary>The ids of the bolus and the carbs the connector stored, or of those it did not.</summary>
    private async Task<(Guid? Bolus, Guid? Carbs)> StoredByAsync(bool thePump)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return (
            (await db.Boluses.SingleOrDefaultAsync(b => (b.DataSource == Pump) == thePump))?.Id,
            (await db.CarbIntakes.SingleOrDefaultAsync(c => (c.DataSource == Pump) == thePump))?.Id);
    }

    private async Task EditOverV4Async(string route, Guid id, string field, double value)
    {
        var row = JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v4/{route}/{id}"))!.AsObject();
        row[field] = value;
        await V4Async(HttpMethod.Put, $"{route}/{id}", row);
    }

    private async Task DeleteShownOverV1Async(string field)
    {
        var shown = (await StoredAsync(Treatments)).Should().ContainSingle(d => Number(d, field) > 0).Subject;
        await DeleteAsync($"/api/v1/treatments/{(string)shown["_id"]!}");
    }

    public static IEnumerable<object[]> DosesAPumpReportsToo() => Cross(
        ["v1 POST", "v4"],
        DosesAndWhatThePumpReports,
        ["v1", "v4"]);

    /// <summary>A change of either copy, or of the other half of the meal.</summary>
    [Theory]
    [MemberData(nameof(DosesAPumpReportsToo))]
    public async Task ADoseThatAPumpReportsToo_IsHeldAsItIsShown_AfterEachEdit(string over, (double?, double?, string) dose, string editedOver)
    {
        var (insulin, carbs, reported) = dose;
        if (reported != "carbs")
            await ReportFromPumpAsync(2);
        if (reported != "insulin")
            await ReportCarbsFromPumpAsync(30);

        await SendHereAsync(over, insulin, carbs, 7);
        await AssertTotalAsync(insulin ?? 0, carbs ?? 0);
        (await HeldAsync()).Should().ContainSingle();

        foreach (var (route, field, value) in new[] { (Carbs, "carbs", 45d), (Boluses, "insulin", 3d) })
        {
            if ((field == "carbs" ? carbs : insulin) is null)
                continue;
            if (editedOver == "v1")
                await EditDoseAsync(field, value);
            else
                await EditOverV4Async(route, await ShownAsync(field), field, value);
            if (field == "carbs")
                carbs = value;
            else
                insulin = value;
            await AssertTotalAsync(insulin ?? 0, carbs ?? 0);
        }

        // Of a hidden one, reads go on showing the other's amount.
        var (hiddenBolus, hiddenCarbs) = await StoredByAsync(thePump: false);
        if (reported != "insulin")
            await EditOverV4Async(Carbs, hiddenCarbs!.Value, "carbs", 50);
        if (reported != "carbs")
            await EditOverV4Async(Boluses, hiddenBolus!.Value, "insulin", 4);
        await AssertTotalAsync(insulin ?? 0, carbs ?? 0);

        async Task<Guid> ShownAsync(string field)
        {
            var (bolus, intake) = await StoredByAsync(thePump: reported == "both" || reported == field);
            return (field == "carbs" ? intake : bolus)!.Value;
        }
    }

    public static IEnumerable<object[]> DeletesOfADoseAPumpReportsToo() => Cross(
        ["v1 POST", "v4"],
        DosesAndWhatThePumpReports,
        ["shown over v1", "shown over v4", "own over v4", "other half over v4"])
        .Where(given => given is not [_, ValueTuple<double?, double?, string> dose, "other half over v4"] || dose is { Item1: not null, Item2: not null });

    [Theory]
    [MemberData(nameof(DeletesOfADoseAPumpReportsToo))]
    public async Task ADeleteOfADoseThatAPumpReportsToo_LeavesTheRestOfItsMeal(string over, (double?, double?, string) dose, string deleted)
    {
        var (insulin, carbs, reported) = dose;
        if (reported != "carbs")
            await ReportFromPumpAsync(2);
        if (reported != "insulin")
            await ReportCarbsFromPumpAsync(30);
        await SendHereAsync(over, insulin, carbs, 7);

        var takesInsulin = (reported == "insulin") != (deleted == "other half over v4");
        if (deleted == "shown over v1")
        {
            await DeleteShownOverV1Async(takesInsulin ? "insulin" : "carbs");
        }
        else
        {
            var (bolus, intake) = await StoredByAsync(thePump: deleted == "shown over v4");
            await DeleteAsync(takesInsulin ? $"/api/v4/{Boluses}/{bolus}" : $"/api/v4/{Carbs}/{intake}");
        }

        await AssertTotalAsync(takesInsulin ? 0 : insulin ?? 0, takesInsulin ? carbs ?? 0 : 0);
    }

    public static IEnumerable<object[]> ChangesByTheApp() => Cross(
        DosesAndWhatThePumpReports,
        ["insulin", "carbs", "delete"])
        .Where(given => given is not [ValueTuple<double?, double?, string> dose, string change]
            || change switch { "insulin" => dose.Item1 is not null, "carbs" => dose.Item2 is not null, _ => true });

    /// <summary>The app changes its upload, which Nocturne shows only the half of that no pump reports.</summary>
    [Theory]
    [MemberData(nameof(ChangesByTheApp))]
    public async Task AChangeByTheAppOfADoseThatAPumpReportsToo_LeavesWhatIsShown((double?, double?, string) dose, string change)
    {
        var (insulin, carbs, reported) = dose;
        if (reported != "carbs")
            await ReportFromPumpAsync(2);
        if (reported != "insulin")
            await ReportCarbsFromPumpAsync(30);
        await SendHereAsync("v1 POST", insulin, carbs, 7);

        if (change == "delete")
        {
            await DeleteAsync($"/api/v1/treatments/{_uploadId}");
            await AssertTotalAsync(0, 0);
            return;
        }

        await UploadAsync("v1 PUT", SentHere(
            change == "insulin" ? 3 : insulin, change == "carbs" ? 45 : carbs, _at.AddSeconds(7)));
        await AssertTotalAsync(
            change == "insulin" && reported == "carbs" ? 3 : insulin ?? 0,
            change == "carbs" && reported == "insulin" ? 45 : carbs ?? 0);
    }

    /// <summary>Nightscout holds the carbs from another app, and the pump connector reports them as well.</summary>
    [Theory]
    [InlineData("v1 POST", null)]
    [InlineData("v1 POST", 2d)]
    [InlineData("v4", null)]
    [InlineData("v4", 2d)]
    public async Task CarbsThatNightscoutHolds_AndAPumpReports_AreNotSentAgain(string over, double? insulin)
    {
        await PullAsync(null, 30);
        await ReportCarbsFromPumpAsync(30);

        await SendHereAsync(over, insulin, 30, 7);

        await AssertTotalAsync(insulin ?? 0, 30);
        if (insulin is null)
            return;

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        await DeleteAsync($"/api/v4/{Boluses}/{(await db.Boluses.SingleAsync()).Id}");
        await AssertTotalAsync(0, 30);
    }

    /// <summary>An app and a person both give the carbs the connector reports, and the app's document has them.</summary>
    [Fact]
    public async Task CarbsThatAnAppSentAlready_AreNotSentAgain()
    {
        await ReportCarbsFromPumpAsync(30);
        await SendHereAsync("v1 POST", null, 30, 7);

        await SendHereAsync("v4", 2, 30, 9);

        await AssertTotalAsync(2, 30);
    }

    /// <summary>What is written onto the connector's copy is on no record of the one that was sent.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(2d)]
    public async Task ANoteAndAnAbsorptionTimeAddedToWhatThePumpReports_ReachTheDocumentOfTheDose(double? insulin)
    {
        await ReportCarbsFromPumpAsync(30);
        await SendHereAsync("v4", insulin, 30, 7);

        var shown = (await StoredAsync(Treatments)).Should().ContainSingle(d => Number(d, "carbs") > 0).Subject;
        (shown["notes"], shown["absorptionTime"]) = ("lunch", 240);
        await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", shown);

        var held = await TreatmentUpstreamAsync();
        ((string?)held["notes"]).Should().Be("lunch");
        Number(held, "absorptionTime").Should().Be(240);
        await AssertTotalAsync(insulin ?? 0, 30);
    }

    [Theory]
    [InlineData("v1 POST", 2d, false)]
    [InlineData("v4", null, false)]
    [InlineData("v4", 2d, false)]
    [InlineData("v4", 2d, true)]
    public async Task AnotherTimeOfWhatThePumpReports_ReachesTheDocumentOfTheDose(string over, double? insulin, bool isTheBolusReportedToo)
    {
        if (isTheBolusReportedToo)
            await ReportFromPumpAsync(2);
        await ReportCarbsFromPumpAsync(30);
        await SendHereAsync(over, insulin, 30, 7);
        var later = _at.AddMinutes(3);

        var carbs = (await StoredByAsync(thePump: true)).Carbs!.Value;
        var row = JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v4/{Carbs}/{carbs}"))!.AsObject();
        row["timestamp"] = Iso(later);
        await V4Async(HttpMethod.Put, $"{Carbs}/{carbs}", row);

        await AssertTotalAsync(insulin ?? 0, 30);
        var held = (await TreatmentsUpstreamAsync()).Should().ContainSingle(d => Number(d, "carbs") > 0).Subject;
        DateTimeOffset.Parse((string)held["created_at"]!).Should().Be(later);
    }

    /// <summary>A note changes no amount and no time.</summary>
    [Theory]
    [InlineData("v1 POST", null, "carbs")]
    [InlineData("v4", null, "carbs")]
    [InlineData("v1 POST", 2d, "carbs")]
    [InlineData("v4", 2d, "carbs")]
    [InlineData("v1 POST", 2d, "insulin")]
    [InlineData("v4", 2d, "insulin")]
    public async Task ANoteAlone_AddedToADoseThatAPumpReportsToo_LeavesItThereOnce(string over, double? insulin, string noted)
    {
        await ReportCarbsFromPumpAsync(30);
        await SendHereAsync(over, insulin, 30, 7);

        var shown = (await StoredAsync(Treatments)).Should().ContainSingle(d => Number(d, noted) > 0).Subject;
        shown["notes"] = "lunch";
        await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", shown);

        await AssertTotalAsync(insulin ?? 0, 30);
        ((string?)(await TreatmentUpstreamAsync())["notes"]).Should().Be("lunch");
    }

    [Theory]
    [InlineData("v1 POST")]
    [InlineData("v4")]
    public async Task MoreCarbsInAMealWhoseCarbsAPumpReportsToo_AreHeldBesideThem(string over)
    {
        await ReportCarbsFromPumpAsync(30);
        await SendHereAsync(over, 2, 30, 7);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        await CreateV4Async(Carbs, And(CarbsOf(10, (await db.Boluses.SingleAsync()).CorrelationId), d => d["timestamp"] = Iso(_at.AddSeconds(7))));

        await AssertTotalAsync(2, 40);
    }

    [Fact]
    public async Task ABatchWithADoseThatAPumpReportsToo_SendsItsOtherChanges()
    {
        await ReportFromPumpAsync(2);
        var temp = MongoObjectId.NewObjectId();
        await UploadAsync("v1 POST", TempBasal(1));

        await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(SentHere(2, null, _at.AddSeconds(7)), TempBasal(2)));

        var held = await TreatmentsUpstreamAsync();
        held.Sum(d => DoseOf(d).Insulin).Should().Be(2);
        Number(held.Should().ContainSingle(d => (string?)d["eventType"] == "Temp Basal").Subject, "absolute").Should().Be(2);

        JsonObject TempBasal(double rate) => And(SentHere(null, null, _at.AddMinutes(-5)), d =>
            (d["_id"], d["identifier"], d["eventType"], d["absolute"], d["rate"], d["duration"]) = (temp, temp, "Temp Basal", rate, rate, 30));
    }

    /// <summary>The connector corrects its record, or takes it back after a person changed it.</summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData(2d, true)]
    [InlineData(null, false)]
    [InlineData(2d, false)]
    public async Task AChangeByTheConnector_OfWhatThePumpReports_ReachesTheDocumentOfTheDose(double? insulin, bool isACorrection)
    {
        await using var scope = OpenScope();
        var treatments = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments;
        (await treatments.PublishCarbIntakesAsync([FromThePump(30, "pump-carbs")], Pump, WriteOrigin.Live)).Should().BeTrue();
        await SendHereAsync("v4", insulin, 30, 7);

        if (isACorrection)
        {
            (await treatments.ReplaceChangedCarbIntakesAsync(
                [new ChangedRecord<CarbIntake>(["pump-carbs"], 30, FromThePump(31, "pump-carbs-corrected"))], Pump, WriteOrigin.Live)).Should().Be(1);
            await AssertTotalAsync(insulin ?? 0, 31);
            return;
        }

        await EditDoseAsync("carbs", 45);
        await AssertTotalAsync(insulin ?? 0, 45);
        await WithTenantScopeAsync(services => services.GetRequiredService<ITreatmentService>().DeleteFromSourceAsync(Pump, new HashSet<string> { "pump-carbs" }));
        await AssertTotalAsync(insulin ?? 0, 30);

        CarbIntake FromThePump(double grams, string key) => new()
        {
            Timestamp = _at.UtcDateTime.AddSeconds(5),
            Carbs = grams,
            LegacyId = key,
            SyncIdentifier = key,
            DataSource = Pump,
            Device = Pump,
        };
    }

    /// <summary>The carbs went in the document of a bolus the app sent, and in none of their own.</summary>
    [Fact]
    public async Task CarbsAddedToAnAppsBolus_StayInItsDocument_OnceThePumpTakesItsOwnBack()
    {
        await ReportCarbsFromPumpAsync(30);
        await SendHereAsync("v1 POST", 2, null, 7);
        Guid? group;
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            group = (await db.Boluses.SingleAsync()).CorrelationId;
        group.Should().NotBeNull();
        await CreateV4Async(Carbs, And(CarbsOf(30, group), d => d["timestamp"] = Iso(_at.AddSeconds(7))));
        await AssertTotalAsync(2, 30);
        await EditDoseAsync("carbs", 45);
        await AssertTotalAsync(2, 45);

        await WithTenantScopeAsync(services => services.GetRequiredService<ITreatmentService>().DeleteFromSourceAsync(Pump, new HashSet<string> { "pump-carbs" }));

        await AssertTotalAsync(2, 30);
    }
}
