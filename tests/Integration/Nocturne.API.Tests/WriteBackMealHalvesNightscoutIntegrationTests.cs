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
}
