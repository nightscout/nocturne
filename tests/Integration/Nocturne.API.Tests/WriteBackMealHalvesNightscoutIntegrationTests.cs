using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>Meals v1 serves as one, whose bolus and carbs do not go to Nightscout as one document.</summary>
public abstract partial class WriteBackTreatmentsNightscoutIntegrationTests<TNightscout>
{
    private async Task<JsonObject> OneServedAsync()
    {
        var body = await AuthenticatedClient.GetStringAsync($"/api/v1/treatments.json?{AnyCreatedAt}&count=100");
        return JsonNode.Parse(body)!.AsArray().Should().ContainSingle().Subject!.AsObject();
    }

    private async Task AssertServedWholeAsync(double insulin, double carbs)
    {
        var served = await OneServedAsync();
        (Number(served, "insulin"), Number(served, "carbs")).Should().Be((insulin, carbs));
    }

    /// <summary>Changes one field of the treatment v1 serves, over v1's PUT or v3's PATCH.</summary>
    private async Task EditServedAsync(string api, string field, double value)
    {
        var served = await OneServedAsync();
        var id = (string)served["_id"]!;
        if (api == "v3")
        {
            await SendAsync(AuthenticatedClient, HttpMethod.Patch, $"/api/v3/treatments/{id}", new JsonObject { [field] = value });
            return;
        }

        served[field] = value;
        await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", served);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    public async Task AnEditOfAMeal_WhoseCarbsAnotherAppsDocumentHolds_WritesEachHalfToItsOwn(string api)
    {
        var document = And(Dated(_at), d =>
        {
            d["_id"] = MongoObjectId.NewObjectId();
            d["eventType"] = "Carb Correction";
            d["carbs"] = 25;
        });
        await WriteUpstreamAsync(Treatments, document);
        await SyncAsync();
        var group = Guid.Parse((string)(await OneV4Async(Carbs))["correlationId"]!);
        await CreateV4Async(Boluses, BolusOf(2.5, group));
        await AssertServedWholeAsync(2.5, 25);

        await EditServedAsync(api, "insulin", 3);
        await AssertHeldAsync(3, 25);
        await AssertServedWholeAsync(3, 25);

        await EditServedAsync(api, "carbs", 35);
        await AssertHeldAsync(3, 35);
        await AssertServedWholeAsync(3, 35);

        await SyncAsync();
        await AssertHeldAsync(3, 35);
        await AssertServedWholeAsync(3, 35);

        async Task AssertHeldAsync(double insulin, double carbs)
        {
            var held = await TreatmentsUpstreamAsync();
            held.Select(DoseOf).Should().BeEquivalentTo([(insulin, 0d), (0d, carbs)]);
            var ofCarbs = held.Single(d => DoseOf(d).Carbs > 0);
            ofCarbs["_id"]!.ToString().Should().Be(document["_id"]!.ToString());
            ofCarbs["eventType"]!.ToString().Should().Be("Carb Correction");
        }
    }

    private async Task<Guid> StoreFromPumpAsync(bool bolus)
    {
        var group = Guid.CreateVersion7();
        await using var scope = OpenScope();
        var treatments = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments;
        var stored = bolus
            ? await treatments.PublishBolusesAsync(
                [new Bolus { Id = Guid.CreateVersion7(), Timestamp = _at.UtcDateTime, Insulin = 6, DataSource = Pump, LegacyId = "pump-1", CorrelationId = group }],
                Pump, WriteOrigin.Live)
            : await treatments.PublishCarbIntakesAsync(
                [new CarbIntake { Id = Guid.CreateVersion7(), Timestamp = _at.UtcDateTime, Carbs = 40, DataSource = Pump, LegacyId = "pump-1", CorrelationId = group }],
                Pump, WriteOrigin.Live);
        stored.Should().BeTrue();
        return group;
    }

    [Theory]
    [InlineData("v1", true)]
    [InlineData("v1", false)]
    [InlineData("v3", true)]
    [InlineData("v3", false)]
    [InlineData("v4", true)]
    [InlineData("v4", false)]
    public async Task WhatIsAddedToAPumpConnectorsMeal_GoesUpWithoutTheConnectorsHalf(string api, bool pumpGaveTheBolus)
    {
        var group = await StoreFromPumpAsync(pumpGaveTheBolus);
        var (route, field) = pumpGaveTheBolus ? (Carbs, "carbs") : (Boluses, "insulin");
        JsonObject Added(double value) => pumpGaveTheBolus ? CarbsOf(value, group) : BolusOf(value, group);

        if (api == "v4")
            await CreateV4Async(route, Added(20));
        else
            await EditServedAsync(api, field, 20);
        await AssertOnlyAddedAsync(20);

        var added = (string)(await OneV4Async(route))["id"]!;
        if (api == "v4")
            await V4Async(HttpMethod.Put, $"{route}/{added}", Added(22));
        else
            await EditServedAsync(api, field, 22);
        await AssertOnlyAddedAsync(22);

        await SyncAsync();
        await AssertOnlyAddedAsync(22);

        await DeleteAsync($"/api/v4/{route}/{added}");
        (await TreatmentsUpstreamAsync()).Should().BeEmpty();
        DoseOf(await OneServedAsync()).Should().Be(pumpGaveTheBolus ? (6, 0) : (0, 40));

        async Task AssertOnlyAddedAsync(double value)
        {
            var sent = await TreatmentUpstreamAsync();
            DoseOf(sent).Should().Be(pumpGaveTheBolus ? (0, value) : (value, 0));
            sent["eventType"]!.ToString().Should().Be(pumpGaveTheBolus ? "Carb Correction" : "Correction Bolus");
            await AssertServedWholeAsync(pumpGaveTheBolus ? 6 : value, pumpGaveTheBolus ? value : 40);
        }
    }

    /// <summary>
    /// The connector's half changes and goes after the other was sent alone, under one id with it (v1, v3) or beside it
    /// (v4), and what was added is not lost from Nightscout by it.
    /// </summary>
    [Theory]
    [InlineData("v1", true)]
    [InlineData("v4", true)]
    [InlineData("v1", false)]
    [InlineData("v4", false)]
    public async Task WhatIsAddedToAPumpConnectorsMeal_GoesUpWithoutThePumpsCalculation(string api, bool pumpGaveTheBolus)
    {
        var group = await StoreFromPumpAsync(pumpGaveTheBolus);
        await WithTenantScopeAsync(services => services.GetRequiredService<IBolusCalculationRepository>().CreateAsync(
            new BolusCalculation { Timestamp = _at.UtcDateTime, CarbInput = 40, CarbRatio = 9, CorrelationId = group, LegacyId = "calculation-1", DataSource = Pump },
            WriteOrigin.Backfill));
        var (route, field) = pumpGaveTheBolus ? (Carbs, "carbs") : (Boluses, "insulin");

        if (api == "v4")
            await CreateV4Async(route, pumpGaveTheBolus ? CarbsOf(20, group) : BolusOf(20, group));
        else
            await EditServedAsync(api, field, 20);

        var sent = await TreatmentUpstreamAsync();
        DoseOf(sent).Should().Be(pumpGaveTheBolus ? (0, 20) : (20, 0));
        Number(sent, "CR").Should().BeNull();
        Number(await OneServedAsync(), "CR").Should().Be(9);

        await DeleteAsync($"/api/v4/{route}/{(await OneV4Async(route))["id"]}");
        (await TreatmentsUpstreamAsync()).Should().BeEmpty();
    }

    /// <summary>An app knows the carbs it added by their own id, which names them without the pump's bolus.</summary>
    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    public async Task CarbsAddedToAPumpsBolus_AreEditedAndDeletedByTheirOwnId_WithoutThePumpsInsulin(string api)
    {
        await CreateV4Async(Carbs, CarbsOf(20, await StoreFromPumpAsync(bolus: true)));
        var carbs = (string)(await OneV4Async(Carbs))["id"]!;

        if (api == "v3")
            await SendAsync(AuthenticatedClient, HttpMethod.Patch, $"/api/v3/treatments/{carbs}", new JsonObject { ["carbs"] = 25 });
        else
            await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", And(Dated(_at), d =>
            {
                d["_id"] = carbs;
                d["eventType"] = "Carb Correction";
                d["carbs"] = 25;
            }));
        DoseOf(await TreatmentUpstreamAsync()).Should().Be((0, 25));
        await AssertServedWholeAsync(6, 25);

        await DeleteAsync($"/api/{api}/treatments/{carbs}");
        (await TreatmentsUpstreamAsync()).Should().BeEmpty();
        DoseOf(await OneServedAsync()).Should().Be((6, 0));
    }

    /// <summary>The larger carbs are the meal's, so the first are served apart, under the id they share with the pump's bolus.</summary>
    [Fact]
    public async Task ACorrectionInNightscout_OfCarbsUnderThePumpsId_LeavesThePumpsBolus()
    {
        var group = await StoreFromPumpAsync(bolus: true);
        await EditServedAsync("v1", "carbs", 20);
        await CreateV4Async(Carbs, And(CarbsOf(40, group), d => d["timestamp"] = Iso(_at.AddMinutes(1))));
        var held = await TreatmentsUpstreamAsync();
        held.Select(DoseOf).Should().BeEquivalentTo([(0d, 20d), (0d, 40d)]);
        var corrected = held.Single(d => DoseOf(d).Carbs == 20);
        corrected["carbs"] = 25;
        if (IsOldest)
            await WriteUpstreamAsync(Treatments, Without(corrected, "_id"));
        else
            await SendAsync(Nightscout.Client, HttpMethod.Put, "/api/v1/treatments", corrected);

        await SyncAsync();

        Number(await OneV4Async(Boluses), "insulin").Should().Be(6);
        (await TreatmentsUpstreamAsync()).Sum(d => DoseOf(d).Insulin).Should().Be(0);
    }

    /// <summary>The carbs have the pump's id, and the pump's own bolus is not sent with their delete either.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CarbsUnderThePumpsId_LeaveNightscoutAlone_WhenTheyAreDeletedByTheirOwnId(bool withMore)
    {
        var group = await StoreFromPumpAsync(bolus: true);
        await EditServedAsync("v1", "carbs", 20);
        var carbs = (string)(await OneV4Async(Carbs))["id"]!;
        if (withMore)
            await CreateV4Async(Carbs, And(CarbsOf(40, group), d => d["timestamp"] = Iso(_at.AddMinutes(1))));

        await DeleteAsync($"/api/v1/treatments/{carbs}");

        (await HeldAsync()).Should().Equal(withMore ? [(0d, 40d)] : new (double, double)[] { });
    }

    /// <summary>An app sends its carbs of a pump's meal again with insulin, less than the pump gave or more.</summary>
    [Theory]
    [InlineData(3)]
    [InlineData(8)]
    public async Task ADoseSentWithCarbsOfAPumpsMeal_GoesUpWithThem_WithoutThePumpsBolus(double insulin)
    {
        var group = await StoreFromPumpAsync(bolus: true);
        var id = MongoObjectId.NewObjectId();
        await WithTenantScopeAsync(services => services.GetRequiredService<ICarbIntakeRepository>().CreateAsync(
            new CarbIntake { Timestamp = _at.UtcDateTime, Carbs = 15, CorrelationId = group, LegacyId = id, DataSource = "phone" }, WriteOrigin.Backfill));
        await V4Async(HttpMethod.Put, $"{Carbs}/{(await OneV4Async(Carbs))["id"]}", CarbsOf(20, group));
        DoseOf(await TreatmentUpstreamAsync()).Should().Be((0, 20));

        await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(And(Dated(_at), d =>
        {
            d["_id"] = id;
            d["eventType"] = "Meal Bolus";
            d["insulin"] = insulin;
            d["carbs"] = 20;
        })));

        var sent = (await TreatmentsUpstreamAsync()).Select(DoseOf).ToList();
        (sent.Sum(d => d.Insulin), sent.Sum(d => d.Carbs)).Should().Be((insulin, 20));
    }

    /// <summary>Up to 15.0.6 Nightscout refuses an edit of another app's document that changes its event type.</summary>
    [Fact]
    public async Task AnotherAppsCarbs_EditedIntoABolus_LeaveOneDocument()
    {
        var document = And(Dated(_at), d =>
        {
            d["_id"] = MongoObjectId.NewObjectId();
            d["eventType"] = "Carb Correction";
            d["carbs"] = 20;
        });
        await WriteUpstreamAsync(Treatments, document);
        await SyncAsync();

        await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", And(Dated(_at), d =>
        {
            d["_id"] = (string)document["_id"]!;
            d["eventType"] = "Correction Bolus";
            d["insulin"] = 2;
        }));

        DoseOf(await TreatmentUpstreamAsync()).Should().Be(IsOldest ? (0, 20) : (2, 0));
    }

    [Fact]
    public async Task ADeleteOfAPumpsCalculation_SendsNothingOfThePumps()
    {
        var group = await StoreFromPumpAsync(bolus: true);
        var calculation = await WithTenantScopeAsync(services => services.GetRequiredService<IBolusCalculationRepository>().CreateAsync(
            new BolusCalculation { Timestamp = _at.UtcDateTime, CarbInput = 40, CorrelationId = group, LegacyId = "calculation-1", DataSource = Pump },
            WriteOrigin.Backfill));

        await DeleteAsync($"/api/v1/treatments/{calculation.Id}");

        (await TreatmentsUpstreamAsync()).Should().BeEmpty();
        Number(await OneServedAsync(), "insulin").Should().Be(6);
    }

    [Fact]
    public async Task CarbsAddedToAPumpsBolus_ReplaceTheDocumentItsCalculationHadApart()
    {
        var group = Guid.CreateVersion7();
        await WithTenantScopeAsync(services => services.GetRequiredService<IBolusCalculationRepository>().CreateAsync(
            new BolusCalculation { Timestamp = _at.UtcDateTime, CarbInput = 40, CorrelationId = group, LegacyId = "calculation-1", DataSource = Pump },
            WriteOrigin.Backfill));
        await SetRatioAsync(await OneV4Async("insulin/calculations"), 12);
        Number(await TreatmentUpstreamAsync(), "carbs").Should().Be(20);
        await WithTenantScopeAsync(services => services.GetRequiredService<IBolusRepository>().CreateAsync(
            new Bolus { Timestamp = _at.UtcDateTime, Insulin = 6, CorrelationId = group, LegacyId = "bolus-1", DataSource = Pump }, WriteOrigin.Backfill));

        await CreateV4Async(Carbs, CarbsOf(25, group));

        DoseOf(await TreatmentUpstreamAsync()).Should().Be((0, 25));
    }

    [Theory]
    [InlineData("v1", "v1", true)]
    [InlineData("v1", "v4", true)]
    [InlineData("v4", "v1", true)]
    [InlineData("v4", "v4", true)]
    [InlineData("v3", "v3", true)]
    [InlineData("v1", "v1", false)]
    [InlineData("v1", "v4", false)]
    [InlineData("v4", "v1", false)]
    [InlineData("v4", "v4", false)]
    [InlineData("v3", "v3", false)]
    public async Task AnEditAndADelete_OfTheConnectorsHalf_LeaveWhatWasAdded(string added, string edited, bool pumpGaveTheBolus)
    {
        var group = await StoreFromPumpAsync(pumpGaveTheBolus);
        var (pumpRoute, addedRoute) = pumpGaveTheBolus ? (Boluses, Carbs) : (Carbs, Boluses);
        var (pumpField, addedField) = pumpGaveTheBolus ? ("insulin", "carbs") : ("carbs", "insulin");
        JsonObject Of(bool bolus, double value) => bolus ? BolusOf(value, group) : CarbsOf(value, group);
        Task HeldAsync(double pumps, double adds) => pumpGaveTheBolus ? AssertHeldAsync(pumps, adds) : AssertHeldAsync(adds, pumps);

        if (added == "v4")
            await CreateV4Async(addedRoute, Of(!pumpGaveTheBolus, 20));
        else
            await EditServedAsync(added, addedField, 20);
        var pump = (string)(await OneV4Async(pumpRoute))["id"]!;

        if (edited == "v4")
            await V4Async(HttpMethod.Put, $"{pumpRoute}/{pump}", Of(pumpGaveTheBolus, 5));
        else
            await EditServedAsync(edited, pumpField, 5);
        await HeldAsync(5, 20);

        // The changed half was sent, so an edit of the other keeps it.
        await V4Async(HttpMethod.Put, $"{addedRoute}/{(string)(await OneV4Async(addedRoute))["id"]!}", Of(!pumpGaveTheBolus, 22));
        await HeldAsync(5, 22);

        await DeleteAsync($"/api/v4/{pumpRoute}/{pump}");
        await HeldAsync(0, 22);
        await SyncAsync();
        DoseOf(await OneServedAsync()).Should().Be(pumpGaveTheBolus ? (0, 22) : (22, 0));
    }

    private async Task AssertHeldAsync(double insulin, double carbs)
    {
        var held = (await TreatmentsUpstreamAsync()).Select(DoseOf).ToList();
        (held.Sum(d => d.Insulin), held.Sum(d => d.Carbs)).Should().Be((insulin, carbs));
    }

    [Theory]
    [InlineData("v1", true)]
    [InlineData("v3", true)]
    [InlineData("v4", true)]
    [InlineData("v1", false)]
    [InlineData("v3", false)]
    [InlineData("v4", false)]
    public async Task ADeleteOfTheConnectorsHalf_LeavesWhatWasAdded(string added, bool pumpGaveTheBolus)
    {
        var group = await StoreFromPumpAsync(pumpGaveTheBolus);
        if (added == "v4")
            await CreateV4Async(pumpGaveTheBolus ? Carbs : Boluses, pumpGaveTheBolus ? CarbsOf(20, group) : BolusOf(20, group));
        else
            await EditServedAsync(added, pumpGaveTheBolus ? "carbs" : "insulin", 20);

        var pumpRoute = pumpGaveTheBolus ? Boluses : Carbs;
        await DeleteAsync($"/api/v4/{pumpRoute}/{(string)(await OneV4Async(pumpRoute))["id"]!}");

        await (pumpGaveTheBolus ? AssertHeldAsync(0, 20) : AssertHeldAsync(20, 0));
    }

    /// <summary>
    /// An API client changes one half of a connector's meal, which sends that half alone. The connector then changes the
    /// amount of the bolus and the sync keys of both rows in place, over the client's edit, which is no person's.
    /// Nightscout gets the change of the half it holds, and nothing of the other. So it is when the connector removes the
    /// bolus.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangeAConnectorMadeInPlace_ReachesOnlyTheHalfThatWasSent(bool sentTheBolus)
    {
        var group = Guid.CreateVersion7();
        Bolus Dose(string key, double units) => new()
        {
            Timestamp = _at.UtcDateTime,
            Insulin = units,
            DataSource = Pump,
            LegacyId = $"bolus-{key}",
            SyncIdentifier = $"bolus-{key}",
            CorrelationId = group,
        };
        CarbIntake Meal(string key) => new()
        {
            Timestamp = _at.UtcDateTime,
            Carbs = 40,
            DataSource = Pump,
            LegacyId = $"carbs-{key}",
            SyncIdentifier = $"carbs-{key}",
            CorrelationId = group,
        };
        await PublishAsync(async treatments => await treatments.PublishBolusesAsync([Dose("6", 6)], Pump, WriteOrigin.Live)
            && await treatments.PublishCarbIntakesAsync([Meal("6")], Pump, WriteOrigin.Live));
        if (sentTheBolus)
            await V4Async(HttpMethod.Put, $"{Boluses}/{(await OneV4Async(Boluses))["id"]}", And(BolusOf(6, group), d => d["programmed"] = 7));
        else
            await V4Async(HttpMethod.Put, $"{Carbs}/{(await OneV4Async(Carbs))["id"]}", CarbsOf(45, group));
        DoseOf(await TreatmentUpstreamAsync()).Should().Be(sentTheBolus ? (6, 0) : (0, 45));

        await PublishAsync(async treatments =>
            await treatments.ReplaceChangedCarbIntakesAsync(
                [new ChangedRecord<CarbIntake>(["carbs-6"], sentTheBolus ? 40 : 45, Meal("5"))], Pump, WriteOrigin.Live) == 1
            && await treatments.ReplaceChangedBolusesAsync(
                [new ChangedRecord<Bolus>(["bolus-6"], 6, Dose("5", 5))], Pump, WriteOrigin.Live) == 1);

        await AssertHeldAsync();
        await SyncAsync();
        await AssertHeldAsync();

        await PublishAsync(async treatments =>
            await treatments.DeleteUnchangedBolusesAsync(
                await treatments.GetStoredBolusesAsync(Pump, _at.UtcDateTime, _at.UtcDateTime), Pump) == 1);
        await SyncAsync();
        (await TreatmentsUpstreamAsync()).Select(DoseOf).Should().Equal(sentTheBolus ? [] : new[] { (0d, 40d) });
        DoseOf(await OneServedAsync()).Should().Be((0, 40));

        await PublishAsync(async treatments =>
            await treatments.DeleteUnchangedCarbIntakesAsync(
                await treatments.GetStoredCarbIntakesAsync(Pump, _at.UtcDateTime, _at.UtcDateTime), Pump) == 1);
        await SyncAsync();
        (await TreatmentsUpstreamAsync()).Should().BeEmpty();

        async Task AssertHeldAsync()
        {
            DoseOf(await TreatmentUpstreamAsync()).Should().Be(sentTheBolus ? (5, 0) : (0, 40));
            await AssertServedWholeAsync(5, 40);
        }

        async Task PublishAsync(Func<ITreatmentPublisher, Task<bool>> publish)
        {
            await using var scope = OpenScope();
            (await publish(scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments)).Should().BeTrue();
        }
    }

    /// <summary>An edit through v1 that leaves out a half takes it out of the meal.</summary>
    [Theory]
    [InlineData("v1", true)]
    [InlineData("v1", false)]
    [InlineData("v4", true)]
    [InlineData("v4", false)]
    public async Task AnEditThatLeavesOutWhatWasAdded_RemovesIt_AndSendsNothingOfTheConnectors(string added, bool pumpGaveTheBolus)
    {
        var group = await StoreFromPumpAsync(pumpGaveTheBolus);
        var field = pumpGaveTheBolus ? "carbs" : "insulin";
        if (added == "v4")
            await CreateV4Async(pumpGaveTheBolus ? Carbs : Boluses, pumpGaveTheBolus ? CarbsOf(20, group) : BolusOf(20, group));
        else
            await EditServedAsync("v1", field, 20);
        (await TreatmentsUpstreamAsync()).Should().ContainSingle();

        await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", Without(await OneServedAsync(), field));

        await AssertHeldAsync(0, 0);
        DoseOf(await OneServedAsync()).Should().Be(pumpGaveTheBolus ? (6, 0) : (0, 40));
    }

    /// <summary>A meal an earlier version sent whole, with the connector's half, under the id of its bolus.</summary>
    [Theory]
    [InlineData("deleted")]
    [InlineData("moved")]
    [InlineData("edited")]
    public async Task WhatWasAddedToAMealThatWasSentWhole_LeavesNothingBehind(string then)
    {
        var group = await StoreFromPumpAsync(bolus: true);
        _upstream.Refuses = _ => true;
        var carbs = await CreateV4Async(Carbs, CarbsOf(20, group));
        _upstream.Refuses = null;
        await using (var scope = OpenScope())
        {
            var whole = await scope.ServiceProvider.GetRequiredService<Nocturne.Core.Contracts.Treatments.ITreatmentService>()
                .GetTreatmentByIdAsync((string)(await OneServedAsync())["_id"]!);
            await scope.ServiceProvider.GetRequiredService<Nocturne.Core.Contracts.Events.ITreatmentUpstream>().OnCreatedAsync([whole!]);
        }

        await AssertHeldAsync(6, 20);

        if (then == "deleted")
            await DeleteAsync($"/api/v4/{Carbs}/{carbs}");
        else
            await V4Async(HttpMethod.Put, $"{Carbs}/{carbs}", then == "moved" ? CarbsOf(20, Guid.CreateVersion7()) : CarbsOf(25, group));

        await AssertHeldAsync(6, then switch { "deleted" => 0, "moved" => 20, _ => 25 });
    }

    /// <summary>
    /// The connector's half was never in Nightscout, so neither a change nor a delete there of the other takes it out.
    /// A change of a half that is stored under one id with it cannot be applied alone, as of a split preBolus meal.
    /// </summary>
    [Theory]
    [InlineData("v1", true, false)]
    [InlineData("v1", false, false)]
    [InlineData("v4", true, false)]
    [InlineData("v4", false, false)]
    [InlineData("v1", false, true)]
    [InlineData("v4", false, true)]
    [InlineData("v4", true, true)]
    public async Task AChangeInNightscout_OfWhatWasAdded_LeavesTheConnectorsHalf(string added, bool pumpGaveTheBolus, bool invalidated)
    {
        var group = await StoreFromPumpAsync(pumpGaveTheBolus);
        var field = pumpGaveTheBolus ? "carbs" : "insulin";
        if (added == "v4")
            await CreateV4Async(pumpGaveTheBolus ? Carbs : Boluses, pumpGaveTheBolus ? CarbsOf(20, group) : BolusOf(20, group));
        else
            await EditServedAsync("v1", field, 20);
        var held = await TreatmentUpstreamAsync();
        if (invalidated)
            held["isValid"] = false;
        else
            held[field] = 30;
        if (IsOldest)
            await WriteUpstreamAsync(Treatments, Without(held, "_id"));
        else
            await SendAsync(Nightscout.Client, HttpMethod.Put, "/api/v1/treatments", held);

        await SyncAsync();

        var served = await OneServedAsync();
        Number(served, pumpGaveTheBolus ? "insulin" : "carbs").Should().Be(pumpGaveTheBolus ? 6 : 40);
        if (added == "v4" && !invalidated)
            Number(served, field).Should().Be(30);
    }

    /// <summary>
    /// A bolus of a pump connector or an app in the group of carbs another app's document holds, neither of which Nocturne ever sent:
    /// carbs a person adds to them, and then takes out, change no other document.
    /// </summary>
    [Theory]
    [InlineData("deleted", true, Pump)]
    [InlineData("moved", true, Pump)]
    [InlineData("deleted", false, Pump)]
    [InlineData("moved", false, Pump)]
    [InlineData("deleted", true, OtherApp)]
    [InlineData("moved", true, OtherApp)]
    [InlineData("deleted", false, OtherApp)]
    [InlineData("moved", false, OtherApp)]
    public async Task ExtraCarbsOfABolusNeverSent_BesideCarbsOfAnotherAppsDocument_TakeOnlyTheirOwnDocumentWithThem(
        string then, bool pulled, string bolusSource)
    {
        var id = MongoObjectId.NewObjectId();
        var document = And(Dated(_at), d =>
        {
            d["_id"] = id;
            d["eventType"] = "Carb Correction";
            d["carbs"] = 25;
        });
        await WriteUpstreamAsync(Treatments, document);
        if (pulled)
        {
            await SyncAsync();
        }
        else
        {
            _upstream.Refuses = _ => true;
            await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(document.DeepClone()));
            _upstream.Refuses = null;
        }

        var group = Guid.Parse((string)(await OneV4Async(Carbs))["correlationId"]!);
        await using (var scope = OpenScope())
        {
            await scope.ServiceProvider.GetRequiredService<IBolusRepository>().CreateAsync(
                new Bolus { Timestamp = _at.UtcDateTime, Insulin = 4, DataSource = bolusSource, LegacyId = "bolus-1", CorrelationId = group },
                WriteOrigin.Backfill);
        }

        JsonObject Extra(Guid of) => And(CarbsOf(5, of), d => d["timestamp"] = Iso(_at.AddMinutes(5)));
        var extra = await CreateV4Async(Carbs, Extra(group));
        (await TreatmentsUpstreamAsync()).Select(DoseOf).Should().BeEquivalentTo([(0d, 25d), (0d, 5d)]);
        var sent = Sent.Count();

        if (then == "deleted")
            await DeleteAsync($"/api/v4/{Carbs}/{extra}");
        else
            await V4Async(HttpMethod.Put, $"{Carbs}/{extra}", Extra(Guid.CreateVersion7()));

        (await TreatmentsUpstreamAsync()).Select(DoseOf).Should().BeEquivalentTo(
            then == "deleted" ? new[] { (0d, 25d) } : [(0d, 25d), (0d, 5d)]);
        Sent.Count().Should().Be(then == "deleted" ? sent : sent + 1);
    }
}
