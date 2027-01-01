using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>What the classes on the treatments of a person, an app and a pump write and look at in common.</summary>
public abstract class WriteBackTreatmentsTestBase<TNightscout>(
    ApiIntegrationTestFixture fixture, TNightscout nightscout, ITestOutputHelper output)
    : WriteBackNightscoutTestBase<TNightscout>(fixture, nightscout, output)
    where TNightscout : WriteBackFingerprintNightscout
{
    private protected const string TempBasal = TreatmentTypes.TempBasal;
    private protected const string TempBasals = "insulin/temp-basals";

    private protected readonly string _uploadId = MongoObjectId.NewObjectId();

    private protected JsonObject Uploaded(double insulin, double? carbs = null, bool? isValid = null) => And(Dated(_at), d =>
    {
        d["_id"] = _uploadId;
        d["identifier"] = _uploadId;
        d["app"] = OtherApp;
        d["date"] = _at.ToUnixTimeMilliseconds();
        d["eventType"] = carbs is null ? "Correction Bolus" : "Meal Bolus";
        d["insulin"] = insulin;
        if (carbs is not null)
            d["carbs"] = carbs;
        if (isValid is not null)
            d["isValid"] = isValid;
    });

    /// <summary>The dose of the document that stayed, with carbs, as another app reports it.</summary>
    private protected JsonObject MealOfALoop(string id, bool? isValid = null) => And(Uploaded(2, 30, isValid), d =>
    {
        var at = _at.AddSeconds(7);
        (d["_id"], d["identifier"], d["created_at"], d["date"]) = (id, id, Iso(at), at.ToUnixTimeMilliseconds());
        (d["app"], d["enteredBy"], d["data_source"]) = ("Loop", "loop://phone", DataSources.Loop);
    });

    /// <summary>Another copy of the dose is stored first, which reads serve in place of the one of the next meal.</summary>
    private protected async Task HideTheNextMealAsync(string behind)
    {
        if (behind == "app")
            await UploadAsync("v1 POST", Uploaded(2));
        if (behind == "pulled and pump")
        {
            await WriteUpstreamAsync(Treatments, Uploaded(2));
            await SyncAsync();
        }

        if (behind != "app")
            await ReportFromPumpAsync(2);
    }

    private protected JsonObject SentWithDose(string eventType, double insulin, double? carbs) => And(Dated(_at), d =>
    {
        d["_id"] = "6a1f0000000000000000d002";
        d["eventType"] = eventType;
        d["insulin"] = insulin;
        d["carbs"] = carbs;
        d["notes"] = "synthetic text";
        d["duration"] = 30;
        if (eventType == TempBasal)
            (d["absolute"], d["rate"], d["temp"]) = (1.2, 1.2, "absolute");
        if (eventType == TreatmentTypes.BgCheck)
            (d["glucose"], d["glucoseType"], d["units"]) = (120, "Finger", "mg/dl");
    });

    private protected Task UploadWithDoseAsync(string eventType, double insulin, double? carbs) => SendAsync(
        AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(SentWithDose(eventType, insulin, carbs)));

    /// <summary>Uploads over v1's POST or PUT, or v3's POST.</summary>
    private protected Task UploadAsync(string over, JsonObject document) => over switch
    {
        "v1 PUT" => SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", document),
        "v3 POST" => SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v3/treatments", Without(document, "_id")),
        _ => SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(document.DeepClone())),
    };

    private protected static readonly IReadOnlyDictionary<string, Action<JsonObject>> Records = new Dictionary<string, Action<JsonObject>>
    {
        ["Carb Correction"] = d => d["carbs"] = 30,
        ["Temp Basal"] = d => (d["absolute"], d["duration"]) = (1.5, 30),
        ["Temporary Target"] = d => (d["targetTop"], d["targetBottom"], d["duration"]) = (140, 120, 60),
        ["Temporary Override"] = d => (d["reason"], d["duration"]) = ("Running", 60),
        ["Profile Switch"] = d => d["profile"] = "Default",
        ["Note"] = d => d["notes"] = "out for a walk",
        ["BG Check"] = d => (d["glucose"], d["glucoseType"], d["units"]) = (120, "Finger", "mg/dl"),
        ["Site Change"] = d => d["notes"] = "left side",
        ["Correction Bolus"] = d => d["insulin"] = 2,
    };

    private protected JsonObject RecordOf(string eventType, bool? isValid = null) => And(Dated(_at), d =>
    {
        (d["_id"], d["identifier"], d["app"], d["date"], d["eventType"]) =
            (_uploadId, _uploadId, OtherApp, _at.ToUnixTimeMilliseconds(), eventType);
        Records[eventType](d);
        if (isValid is not null)
            d["isValid"] = isValid;
    });

    /// <summary>An app takes the record back over v1's or v3's POST, or as the classic socket's <c>dbUpdate</c> does.</summary>
    private protected async Task TakeBackAsync(string over, JsonObject document)
    {
        if (over != "socket")
        {
            await UploadAsync(over, document);
            return;
        }

        (await WithTenantScopeAsync(services => services.GetRequiredService<ITreatmentService>()
            .TakeBackTreatmentAsync((string)document["_id"]!))).Should().BeTrue();
    }

    private protected Task ReportFromPumpAsync(string eventType) => WithTenantScopeAsync(async services =>
    {
        var at = _at.UtcDateTime.AddSeconds(5);
        switch (eventType)
        {
            case "Correction Bolus":
                await services.GetRequiredService<IBolusRepository>().CreateAsync(
                    new Bolus { Timestamp = at, Insulin = 2, LegacyId = "pump-copy", DataSource = Pump, Device = Pump }, WriteOrigin.Live);
                break;
            case "Carb Correction":
                await services.GetRequiredService<ICarbIntakeRepository>().CreateAsync(
                    new CarbIntake { Timestamp = at, Carbs = 30, LegacyId = "pump-copy", DataSource = Pump, Device = Pump }, WriteOrigin.Live);
                break;
            default:
                await services.GetRequiredService<ITempBasalRepository>().CreateAsync(
                    new TempBasal
                    {
                        StartTimestamp = at,
                        EndTimestamp = at.AddMinutes(30),
                        Rate = 1.5,
                        Origin = TempBasalOrigin.Algorithm,
                        LegacyId = "pump-copy",
                        DataSource = Pump,
                        Device = Pump,
                    }, WriteOrigin.Live);
                break;
        }

        return true;
    });

    private protected async Task<T> PublishingAsync<T>(Func<IConnectorPublisher, Task<T>> publish)
    {
        await using var scope = OpenScope();
        return await publish(scope.ServiceProvider.GetRequiredService<IConnectorPublisher>());
    }

    private protected Task<int> CorrectByPumpAsync(string dose, double from, double to) => PublishingAsync(p => dose == "bolus"
        ? p.Treatments.ReplaceChangedBolusesAsync(
            [new(["pump-copy", $"pump-copy-{from}"], from, new Bolus { Timestamp = _at.UtcDateTime.AddSeconds(5), Insulin = to, SyncIdentifier = $"pump-copy-{to}", DataSource = Pump, Device = Pump })],
            Pump, WriteOrigin.Live)
        : p.Treatments.ReplaceChangedCarbIntakesAsync(
            [new(["pump-copy", $"pump-copy-{from}"], from, new CarbIntake { Timestamp = _at.UtcDateTime.AddSeconds(5), Carbs = to, SyncIdentifier = $"pump-copy-{to}", DataSource = Pump, Device = Pump })],
            Pump, WriteOrigin.Live));

    private protected async Task<Guid> BolusIdAsync(string legacyId)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.Boluses.Where(b => b.LegacyId == legacyId).Select(b => b.Id).SingleAsync();
    }

    private protected async Task AssertHeldAsync(double insulin, double carbs)
    {
        var held = (await TreatmentsUpstreamAsync()).Select(DoseOf).ToList();
        (held.Sum(d => d.Insulin), held.Sum(d => d.Carbs)).Should().Be((insulin, carbs));
    }

    private protected async Task AssertTotalAsync(double insulin, double carbs)
    {
        var (held, served) = (await HeldAsync(), (await StoredAsync(Treatments)).Select(DoseOf).ToList());
        (served.Sum(d => d.Insulin), served.Sum(d => d.Carbs)).Should().Be((insulin, carbs));
        (held.Sum(d => d.Insulin), held.Sum(d => d.Carbs)).Should().Be((insulin, carbs));
    }

    private protected Task EditCarbsAsync(JsonObject carbs, double grams) => V4Async(
        HttpMethod.Put, $"{Carbs}/{(string)carbs["id"]!}",
        And(CarbsOf(grams, Guid.Parse((string)carbs["correlationId"]!)), d => d["timestamp"] = Iso(_at.AddSeconds(7))));

    private protected async Task SetWriteBackAsync(bool on)
    {
        await using var scope = OpenScope();
        await scope.ServiceProvider.GetRequiredService<IConnectorConfigurationService>().SaveConfigurationAsync(
            Connector, JsonSerializer.SerializeToDocument(new { enabled = true, url = _upstream.Url, writeBackEnabled = on }));
    }
}
