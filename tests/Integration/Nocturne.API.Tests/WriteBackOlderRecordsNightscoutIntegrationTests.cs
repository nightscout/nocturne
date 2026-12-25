using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>An edit of a record that was pulled before Nocturne kept every field of its kind.</summary>
public abstract partial class WriteBackPulledRecordsNightscoutIntegrationTests<TNightscout>
{
    private JsonObject ComboBolus(double duration = 45) => And(Dated(_at), d =>
    {
        d["eventType"] = "Combo Bolus";
        d["insulin"] = 2;
        d["enteredinsulin"] = 5;
        d["splitNow"] = 40;
        d["splitExt"] = 60;
        d["relative"] = 1.5;
        d["duration"] = duration;
    });

    /// <summary>
    /// Makes the pulled rows what an earlier version stored: without the fields <paramref name="names"/> and without a
    /// record of what a bolus gave over time.
    /// </summary>
    private async Task ForgetAsync(double? bolusDuration, params string[] names)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        foreach (var bolus in await db.Boluses.AsTracking().ToListAsync())
        {
            bolus.Duration = bolusDuration;
            bolus.AdditionalPropertiesJson = Without(bolus.AdditionalPropertiesJson);
        }

        await db.TempBasals.ExecuteDeleteAsync();
        foreach (var note in await db.Notes.AsTracking().ToListAsync())
            note.AdditionalPropertiesJson = Without(note.AdditionalPropertiesJson);
        foreach (var carbs in await db.CarbIntakes.AsTracking().ToListAsync())
            carbs.AdditionalPropertiesJson = Without(carbs.AdditionalPropertiesJson);
        await db.SaveChangesAsync();

        string? Without(string? json)
        {
            if (json is null)
                return null;
            var kept = JsonNode.Parse(json)!.AsObject();
            foreach (var name in names.Append("uploadedRest"))
                kept.Remove(name);
            return kept.ToJsonString();
        }
    }

    private static readonly string[] ComboFields = ["enteredinsulin", "splitNow", "splitExt", "relative", "duration"];

    private static double?[] ComboOf(JsonObject document) => [.. ComboFields.Select(field => Number(document, field))];

    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    [InlineData("v4")]
    public async Task AnEditOfAnOlderComboBolus_KeepsTheLengthAndTheSplitNightscoutHolds(string api)
    {
        await WriteUpstreamAsync(Treatments, ComboBolus());
        await SyncAsync();
        await ForgetAsync(bolusDuration: null, ComboFields);

        await EditBolusAsync(api, 3);

        var held = await TreatmentUpstreamAsync();
        Number(held, "insulin").Should().Be(3);
        ComboOf(held).Should().Equal(5, 40, 60, 1.5, 45);
        await AssertPullsBackAsEchoAsync();

        await EditBolusAsync(api, 4);
        held = await TreatmentUpstreamAsync();
        Number(held, "insulin").Should().Be(4);
        ComboOf(held).Should().Equal(5, 40, 60, 1.5, 45);
    }

    private async Task EditBolusAsync(string api, double insulin)
    {
        if (api != "v4")
        {
            await EditServedAsync(api, "insulin", insulin);
            return;
        }

        var bolus = await OneV4Async(Boluses);
        bolus["insulin"] = insulin;
        await V4Async(HttpMethod.Put, $"{Boluses}/{bolus["id"]}", bolus.DeepClone());
    }

    [Fact]
    public async Task AnEditOfAnOlderBolus_KeepsTheFractionOfItsLength()
    {
        await WriteUpstreamAsync(Treatments, ComboBolus(duration: 45.4));
        await SyncAsync();
        await ForgetAsync(bolusDuration: 45.4, ComboFields);

        await EditServedAsync("v1", "insulin", 3);

        ComboOf(await TreatmentUpstreamAsync()).Should().Equal(5, 40, 60, 1.5, 45.4);
        await AssertPullsBackAsEchoAsync();
    }

    /// <summary>A record that is known to have had the fields has lost one because someone took it away.</summary>
    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    public async Task ASplitAnEditTakesAway_StaysAway(string api)
    {
        await WriteUpstreamAsync(Treatments, ComboBolus());
        await SyncAsync();
        var served = await OneServedAsync();
        var id = (string)served["_id"]!;

        if (api == "v1")
            await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", Without(Without(served, "splitNow"), "splitExt"));
        else
            await SendAsync(AuthenticatedClient, HttpMethod.Patch, $"/api/v3/treatments/{id}", new JsonObject { ["splitNow"] = null, ["splitExt"] = null });

        ComboOf(await TreatmentUpstreamAsync()).Should().Equal(5, null, null, 1.5, 45);
        await AssertPullsBackAsEchoAsync();
    }

    [Fact]
    public async Task ALengthAPersonTakesFromABolus_StaysAway()
    {
        await WriteUpstreamAsync(Treatments, ComboBolus());
        await SyncAsync();
        await ForgetAsync(bolusDuration: 45, ComboFields);
        var bolus = await OneV4Async(Boluses);
        bolus["duration"] = null;

        await V4Async(HttpMethod.Put, $"{Boluses}/{bolus["id"]}", bolus.DeepClone());

        ComboOf(await TreatmentUpstreamAsync()).Should().Equal(5, 40, 60, 1.5, 0);
        await AssertPullsBackAsEchoAsync();
    }

    [Theory]
    [InlineData("Note", "v1", true, 30)]
    [InlineData("Note", "v3", true, 30)]
    [InlineData("Note", "v1", false, 0)]
    [InlineData("Carb Correction", "v1", true, 30)]
    [InlineData("Carb Correction", "v3", true, 30)]
    [InlineData("Carb Correction", "v1", false, 0)]
    public async Task AnEditOfANoteOrCarbs_KeepsTheirLength_UnlessItTakesAwayOneNocturneKnew(string type, string api, bool older, double left)
    {
        await WriteUpstreamAsync(Treatments, And(Dated(_at), d =>
        {
            d["eventType"] = type;
            d["notes"] = "first";
            d["duration"] = 30;
            if (type != "Note")
                d["carbs"] = 20;
        }));
        await SyncAsync();
        if (older)
            await ForgetAsync(bolusDuration: null, "duration", "durationInMilliseconds");
        var served = await OneServedAsync();
        Number(served, "duration").Should().Be(older ? 0 : 30);

        if (api == "v3")
        {
            await SendAsync(AuthenticatedClient, HttpMethod.Patch, $"/api/v3/treatments/{served["_id"]}", new JsonObject { ["notes"] = "second" });
        }
        else
        {
            served["notes"] = "second";
            served["duration"] = 0;
            await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", served);
        }

        var held = await TreatmentUpstreamAsync();
        ((string?)held["notes"]).Should().Be("second");
        (Number(held, "duration") ?? 0).Should().Be(left);
        await AssertPullsBackAsEchoAsync();
    }
}
