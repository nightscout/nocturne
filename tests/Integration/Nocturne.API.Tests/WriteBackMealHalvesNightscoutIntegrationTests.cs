using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>Meals v1 serves as one, whose bolus and carbs do not go to Nightscout as one document.</summary>
public abstract partial class WriteBackPulledRecordsNightscoutIntegrationTests<TNightscout>
{
    private const string Pump = "pump-connector";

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

    private static (double Insulin, double Carbs) DoseOf(JsonObject document) => (Number(document, "insulin") ?? 0, Number(document, "carbs") ?? 0);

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
    [InlineData("v1", "v1")]
    [InlineData("v1", "v4")]
    [InlineData("v4", "v1")]
    [InlineData("v4", "v4")]
    [InlineData("v3", "v3")]
    public async Task AnEditAndADelete_OfTheConnectorsHalf_LeaveWhatWasAdded(string added, string edited)
    {
        var group = await StoreFromPumpAsync(bolus: true);
        if (added == "v4")
            await CreateV4Async(Carbs, CarbsOf(20, group));
        else
            await EditServedAsync(added, "carbs", 20);
        var pump = (string)(await OneV4Async(Boluses))["id"]!;

        if (edited == "v4")
            await V4Async(HttpMethod.Put, $"{Boluses}/{pump}", BolusOf(5, group));
        else
            await EditServedAsync(edited, "insulin", 5);
        await AssertHeldAsync(5, 20);

        // The changed half was sent, so an edit of the other keeps it.
        await V4Async(HttpMethod.Put, $"{Carbs}/{(string)(await OneV4Async(Carbs))["id"]!}", CarbsOf(22, group));
        await AssertHeldAsync(5, 22);

        await DeleteAsync($"/api/v4/{Boluses}/{pump}");
        await AssertHeldAsync(0, 22);
        await SyncAsync();
        DoseOf(await OneServedAsync()).Should().Be((0, 22));
    }

    private async Task AssertHeldAsync(double insulin, double carbs)
    {
        var held = (await TreatmentsUpstreamAsync()).Select(DoseOf).ToList();
        (held.Sum(d => d.Insulin), held.Sum(d => d.Carbs)).Should().Be((insulin, carbs));
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    [InlineData("v4")]
    public async Task ADeleteOfTheConnectorsHalf_LeavesWhatWasAdded(string added)
    {
        var group = await StoreFromPumpAsync(bolus: true);
        if (added == "v4")
            await CreateV4Async(Carbs, CarbsOf(20, group));
        else
            await EditServedAsync(added, "carbs", 20);

        await DeleteAsync($"/api/v4/{Boluses}/{(string)(await OneV4Async(Boluses))["id"]!}");

        await AssertHeldAsync(0, 20);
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

    /// <summary>A half under the connector's id came alone, so a change of it in Nightscout does not take out the other.</summary>
    [Fact]
    public async Task AChangeInNightscout_OfAHalfUnderTheConnectorsId_LeavesTheConnectorsHalf()
    {
        await StoreFromPumpAsync(bolus: true);
        await EditServedAsync("v1", "carbs", 20);
        var held = await TreatmentUpstreamAsync();
        held["carbs"] = 30;
        if (IsOldest)
            await WriteUpstreamAsync(Treatments, Without(held, "_id"));
        else
            await SendAsync(Nightscout.Client, HttpMethod.Put, "/api/v1/treatments", held);

        await SyncAsync();

        Number(await OneServedAsync(), "insulin").Should().Be(6);
    }
}
