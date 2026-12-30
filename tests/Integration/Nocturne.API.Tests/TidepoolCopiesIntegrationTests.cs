using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Tidepool.Configurations;
using Nocturne.Connectors.Tidepool.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>A dose or carb entry that several apps uploaded to Tidepool, from the connector through the store to what a person reads.</summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class TidepoolCopiesIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly DateTimeOffset _at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddMinutes(-20).ToUnixTimeMilliseconds());

    private JsonObject Bolus(string id, double units = 2, string subType = "normal", int millisLater = 0) => new()
    {
        ["id"] = id,
        ["type"] = "bolus",
        ["subType"] = subType,
        ["normal"] = units,
        ["time"] = _at.AddMilliseconds(millisLater).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
    };

    private JsonObject Food(string id, double carbs = 45, int secondsLater = 0) => new()
    {
        ["id"] = id,
        ["type"] = "food",
        ["nutrition"] = new JsonObject { ["carbohydrate"] = new JsonObject { ["net"] = carbs, ["units"] = "grams" } },
        ["time"] = _at.AddSeconds(secondsLater).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
    };

    private JsonObject Wizard(string id, double carbs = 45) => new()
    {
        ["id"] = id,
        ["type"] = "wizard",
        ["carbInput"] = carbs,
        ["time"] = _at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
    };

    /// <summary>The foods are a minute after the wizard, too far for the store to join them with it. <c>w4</c> has 0.4 g more.</summary>
    private Task SyncMealAsync(string ids) => SyncAsync(
        [Bolus("b1"), .. ids.Split(' ').Select(id => id[0] == 'w' ? Wizard(id, id == "w4" ? 45.4 : 45) : Food(id, secondsLater: 60))]);

    /// <summary>The sync deletes what Tidepool no longer has only when it knows since when it reads the account.</summary>
    private async Task ConfigureAsync()
    {
        await using var scope = OpenScope();
        await scope.ServiceProvider.GetRequiredService<IConnectorConfigurationRepository>()
            .SaveConfigurationAsync("tidepool", "{}", null, "test", CancellationToken.None);
    }

    [Theory]
    [InlineData("f1 f2 f3 w1 w2")]
    [InlineData("f1", "f1 w1", "f1 f2 w1 w2", "f1 f2 f3 w1 w2")]
    [InlineData("f1 f2 f3", "f1 f2 f3 w1 w2")]
    [InlineData("w1 w2", "f1 f2 w1 w2", "f1 f2 f3 w1 w2 w3")]
    [InlineData("w1", "f2 w1", "f1 f2 w1 w2")]
    [InlineData("f1 f2 w1", "f2 w1 w2", "w2", "f1 w2")]
    public async Task CopiesOfAFoodAndOfTheWizardItRepeats_CountOnce(params string[] reads)
    {
        await ConfigureAsync();
        foreach (var read in reads)
        {
            await SyncMealAsync(read);
            await ReconcileAsync();
            (await CarbsCountedAsync()).Should().Equal([45], $"of \"{read}\"");
        }
    }

    /// <summary>Stores 45 g under each id, as an earlier release did beside a wizard.</summary>
    private Task StoreAsync(string ids) => PublishAsync(store => store.Treatments.PublishCarbIntakesAsync(
        ids.Split(' ').Select(id => new CarbIntake
        {
            LegacyId = $"tidepool_{id}",
            SyncIdentifier = $"tidepool_{id}",
            Device = DataSources.TidepoolConnector,
            DataSource = DataSources.TidepoolConnector,
            Carbs = 45,
            Timestamp = _at.UtcDateTime.AddSeconds(id[0] == 'w' ? 0 : 60),
            CorrelationId = id[0] == 'w' ? new ConnectorLegacyIds("tidepool").GroupOf(id) : null,
        }),
        DataSources.TidepoolConnector, WriteOrigin.Live));

    /// <summary>The carbs a person sees at the time of a food or of the wizard.</summary>
    private async Task<JsonNode> ShownAsync(string id) => (await GetAsync("/api/v4/nutrition/carbs"))["data"]!.AsArray()
        .MinBy(row => Math.Abs((row!["timestamp"]!.GetValue<DateTimeOffset>() - _at).TotalSeconds - (id[0] == 'w' ? 0 : 60)))!;

    /// <summary>The person changed the wizard while the food counted too, so both stay.</summary>
    [Theory]
    [InlineData("f1 w1 w2")]
    [InlineData("f1 w1")]
    public async Task AFoodThatCountedBesideAnEditedWizard_Stays(string stored)
    {
        using var person = await SignedInAsync();
        await ConfigureAsync();
        await StoreAsync(stored);
        (await CarbsCountedAsync()).Should().Equal(45, 45);
        var wizard = await ShownAsync("w1");
        (await person.PutAsJsonAsync(
            $"/api/v4/nutrition/carbs/{wizard["id"]!.GetValue<string>()}",
            new JsonObject { ["timestamp"] = wizard["timestamp"]!.DeepClone(), ["carbs"] = 30 })).EnsureSuccessStatusCode();

        foreach (var read in new[] { "f1 w1 w2", "f1 w1 w2 w4" })
        {
            await SyncMealAsync(read);
            (await CarbsCountedAsync()).Should().Equal([30, 45], $"of \"{read}\"");
        }
    }

    /// <summary>
    /// An earlier release stored a copy of the food beside the wizard, and the person deletes either one. The other keeps
    /// counting while Tidepool gives and drops copies.
    /// </summary>
    [Theory]
    [InlineData("f2 w1", "f2", "f1 f2 w2", "f1 f2 w2")]
    [InlineData("f2 w1", "w1", "f2 f3 w1", "f3 w1")]
    [InlineData("f2 w1", "w1", "f3 w1", "f3 w1")]
    [InlineData("f1 f2 w2", "w2", "f2 w2 w3", "f2 w2 w3")]
    [InlineData("f2 w2", "w2", "f1 f2 w1 w2", "f1 w1 w2")]
    [InlineData("f1 w1", "w1", "f1 w1 w4", "f1 w1 w4")]
    public async Task WhatIsLeftOfAMealThatCountedTwice_Stays(string stored, string deleted, params string[] reads)
    {
        using var person = await SignedInAsync();
        await ConfigureAsync();
        await SyncAsync(Bolus("b1"));
        await StoreAsync(stored);
        (await CarbsCountedAsync()).Should().Equal(45, 45);
        var shown = await ShownAsync(deleted);
        (await person.DeleteAsync($"/api/v4/nutrition/carbs/{shown["id"]!.GetValue<string>()}")).EnsureSuccessStatusCode();

        foreach (var read in reads)
        {
            await SyncMealAsync(read);
            (await CarbsCountedAsync()).Should().Equal([45], $"of \"{read}\"");
        }
    }

    [Fact]
    public async Task AnEditedWizardThatGetsAnotherId_StandsForTheMeal()
    {
        using var person = await SignedInAsync();
        await ConfigureAsync();
        await SyncMealAsync("w1");
        var wizard = (await GetAsync("/api/v4/nutrition/carbs"))["data"]![0]!;
        (await person.PutAsJsonAsync(
            $"/api/v4/nutrition/carbs/{wizard["id"]!.GetValue<string>()}",
            new JsonObject { ["timestamp"] = wizard["timestamp"]!.DeepClone(), ["carbs"] = 30 })).EnsureSuccessStatusCode();

        foreach (var read in new[] { "f1 f2 w2", "f2 w2" })
        {
            await SyncMealAsync(read);
            (await CarbsCountedAsync()).Should().Equal([30], $"of \"{read}\"");
        }
    }

    /// <summary>The first sync stores the food or the wizard that the person then edits or deletes.</summary>
    [Theory]
    [InlineData("f1", true)]
    [InlineData("f1 f2", true)]
    [InlineData("w1", true)]
    [InlineData("f1", false)]
    [InlineData("f1 f2", false)]
    [InlineData("w1", false)]
    public async Task WhatAPersonDidToACopiedMeal_Stays(string first, bool delete)
    {
        using var person = await SignedInAsync();
        await ConfigureAsync();
        await SyncMealAsync(first);
        var carbs = (await GetAsync("/api/v4/nutrition/carbs"))["data"]!.AsArray().Should().ContainSingle().Which!;
        var url = $"/api/v4/nutrition/carbs/{carbs["id"]!.GetValue<string>()}";
        (delete
            ? await person.DeleteAsync(url)
            : await person.PutAsJsonAsync(url, new JsonObject { ["timestamp"] = carbs["timestamp"]!.DeepClone(), ["carbs"] = 30 }))
            .EnsureSuccessStatusCode();

        await SyncMealAsync("f1 f2 w1");
        await SyncMealAsync("f1 f2 f3 w1 w2 w4");

        (await CarbsCountedAsync()).Should().Equal(delete ? [] : [30]);
    }

    private async Task ChangeAsync(HttpClient person, JsonNode carbs, double grams, int minutesLater = 0) =>
        (await person.PutAsJsonAsync(
            $"/api/v4/nutrition/carbs/{carbs["id"]!.GetValue<string>()}",
            new JsonObject { ["timestamp"] = carbs["timestamp"]!.GetValue<DateTimeOffset>().AddMinutes(minutesLater), ["carbs"] = grams }))
        .EnsureSuccessStatusCode();

    private static async Task DeleteAsync(HttpClient person, JsonNode carbs) =>
        (await person.DeleteAsync($"/api/v4/nutrition/carbs/{carbs["id"]!.GetValue<string>()}")).EnsureSuccessStatusCode();

    /// <summary>Tidepool drops the records that the person deleted, and gives the meal under other ids.</summary>
    [Theory]
    [InlineData("f1", "w1", "w1 w2", "f2 w3")]
    [InlineData("f1", "f2 w1", "w1")]
    [InlineData("f1 f2", "w1", "f3 w2")]
    [InlineData("w1", "f1 w2", "f1", "f2")]
    [InlineData("w1", "f1", "f1 f2 w2 w3")]
    [InlineData("w1 w2", "f1", "f1 w3")]
    [InlineData("f1 w1", "f2", "f2 w2")]
    [InlineData("f1 w1", "w2", "f2 w2")]
    public async Task ADeletedMeal_StaysDeletedUnderAnotherId(string first, params string[] reads)
    {
        using var person = await SignedInAsync();
        await ConfigureAsync();
        await SyncMealAsync(first);
        await DeleteAsync(person, (await GetAsync("/api/v4/nutrition/carbs"))["data"]!.AsArray().Should().ContainSingle().Which!);

        foreach (var read in reads)
        {
            await SyncMealAsync(read);
            (await CarbsCountedAsync()).Should().BeEmpty($"of \"{read}\"");
        }
    }

    /// <summary>What the source gave says which meal it was, and not what the person made of it before they deleted it.</summary>
    [Theory]
    [InlineData("f1", "w1", 30, 0)]
    [InlineData("f1", "w1", 45, -60)]
    [InlineData("f1", "w1", 30, -60)]
    [InlineData("w1", "f1 w2", 30, 0)]
    [InlineData("w1", "f1", 30, -60)]
    public async Task AMealChangedAndThenDeleted_StaysDeletedUnderAnotherId(string first, string read, double grams, int minutesLater)
    {
        using var person = await SignedInAsync();
        await ConfigureAsync();
        await SyncMealAsync(first);
        var carbs = (await GetAsync("/api/v4/nutrition/carbs"))["data"]![0]!;
        await ChangeAsync(person, carbs, grams, minutesLater);
        await DeleteAsync(person, carbs);

        await SyncMealAsync(read);

        (await CarbsCountedAsync()).Should().BeEmpty();
    }

    /// <summary>The meal counted twice, and the person deleted one of the two. The other one counts under each id it gets.</summary>
    [Theory]
    [InlineData("f1 w1", "w1", "f2 w2", "f2 w2", "f3")]
    [InlineData("f1 w1", "w1", "f1 w2", "f2 w3")]
    [InlineData("f1 w1", "f1", "f2 w2", "f2 w2", "w3")]
    [InlineData("f1 w1", "f1", "f2 w1", "w1")]
    public async Task WhatIsLeftOfAMealThatCountedTwice_StaysUnderAnotherId(string stored, string deleted, params string[] reads)
    {
        using var person = await SignedInAsync();
        await ConfigureAsync();
        await SyncAsync(Bolus("b1"));
        await StoreAsync(stored);
        (await CarbsCountedAsync()).Should().Equal(45, 45);
        await DeleteAsync(person, await ShownAsync(deleted));

        foreach (var read in reads)
        {
            await SyncMealAsync(read);
            (await CarbsCountedAsync()).Should().Equal([45], $"of \"{read}\"");
        }
    }

    /// <summary>
    /// Two meals of the same carbs minutes apart. The person deletes the first, of which the other half is held back or comes
    /// later. The first reads, up to the bar, are before that.
    /// </summary>
    [Theory]
    [InlineData("w1@0 f1@60 f3@200", "|", "w1@0 f1@60 f3@200")]
    [InlineData("f1@0", "f1@0 w1@60 w2@240", "|", "f1@0 w1@60 w2@240")]
    [InlineData("w1@0 f1@60 f3@200", "|", "w1@0 f1@60 f4@200")]
    [InlineData("f1@0", "f1@0 w1@60 w2@240", "|", "f1@0 w1@60 w3@240")]
    [InlineData("w1@0 w2@140", "|", "w2@140", "w2@140 f3@200")]
    [InlineData("w1@0 w2@240", "|", "w1@0 w2@240 f1@60")]
    [InlineData("w1@0 w2@240", "|", "w2@240", "w2@240 f1@60")]
    [InlineData("f1@60 f2@330", "|", "f1@60 f2@330 w1@0")]
    [InlineData("f1@60 f2@330", "|", "f2@330", "f2@330 w1@0")]
    public async Task TheMealBesideADeletedOne_CountsOnce(params string[] reads)
    {
        async Task SyncAtAsync(string records) => await SyncAsync(
            [Bolus("b1"), Bolus("b2", units: 3, millisLater: 140_000), Bolus("b3", units: 4, millisLater: 240_000), .. records.Split(' ').Select(record =>
            {
                var (id, seconds) = (record.Split('@')[0], int.Parse(record.Split('@')[1]));
                var carbs = id[0] == 'w' ? Wizard(id) : Food(id);
                carbs["time"] = _at.AddSeconds(seconds).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                return carbs;
            })]);
        using var person = await SignedInAsync();
        await ConfigureAsync();
        foreach (var read in reads.TakeWhile(read => read != "|"))
            await SyncAtAsync(read);
        (await CarbsCountedAsync()).Should().Equal(45, 45);
        await DeleteAsync(person, (await GetAsync("/api/v4/nutrition/carbs"))["data"]!.AsArray().MinBy(row => row!["timestamp"]!.GetValue<DateTimeOffset>())!);

        foreach (var read in reads.SkipWhile(read => read != "|").Skip(1).Append(reads[^1]))
        {
            await SyncAtAsync(read);
            (await CarbsCountedAsync()).Should().Equal([45], $"of \"{read}\"");
        }
    }

    /// <summary>The half that the person kept is gone from Tidepool for a sync before it comes under another id.</summary>
    [Theory]
    [InlineData("w1", "f1", "f2")]
    [InlineData("w1", "f1", "f2 w2")]
    [InlineData("f1", "w1", "w2")]
    [InlineData("f1", "w1", "f2 w2")]
    public async Task WhatAPersonKeptOfAMealThatCountedTwice_CountsWhenItComesBack(string deleted, string kept, string later)
    {
        using var person = await SignedInAsync();
        await ConfigureAsync();
        await SyncAsync(Bolus("b1"));
        await StoreAsync("f1 w1");
        await DeleteAsync(person, await ShownAsync(deleted));
        await SyncMealAsync(kept);
        await SyncAsync(Bolus("b1"), Food("f9", carbs: 10, secondsLater: 900));
        (await CarbsCountedAsync()).Should().Equal(10);

        await SyncAsync([Bolus("b1"), .. later.Split(' ').Select(id => id[0] == 'w' ? Wizard(id) : Food(id, secondsLater: 60))]);
        await SyncAsync([Bolus("b1"), .. later.Split(' ').Select(id => id[0] == 'w' ? Wizard(id) : Food(id, secondsLater: 60))]);

        (await CarbsCountedAsync()).Should().Equal(45);
    }

    [Theory]
    [InlineData("f1", 45, 361)]
    [InlineData("f1", 30, 60)]
    [InlineData("f1", 45, 180)]
    [InlineData("w1", 30, 60)]
    [InlineData("w1", 45, 301)]
    public async Task ANewFoodAfterADeletedMeal_Counts(string first, double grams, int secondsLater)
    {
        using var person = await SignedInAsync();
        await ConfigureAsync();
        await SyncMealAsync(first);
        await DeleteAsync(person, (await GetAsync("/api/v4/nutrition/carbs"))["data"]![0]!);

        await SyncAsync(Bolus("b1"), Food("f9", grams, secondsLater));

        (await CarbsCountedAsync()).Should().Equal(grams);
    }

    [Fact]
    public async Task ADeletedMealThatIsRestored_DoesNotCountAgain_AndHoldsNothingBackBesideIt()
    {
        using var person = await SignedInAsync();
        await ConfigureAsync();
        await SyncMealAsync("f1");
        var carbs = (await GetAsync("/api/v4/nutrition/carbs"))["data"]![0]!;
        await DeleteAsync(person, carbs);
        await SyncMealAsync("w1");
        (await person.PostAsync($"/api/v4/nutrition/carbs/{carbs["id"]!.GetValue<string>()}/restore", null)).EnsureSuccessStatusCode();

        await SyncMealAsync("w1");
        await SyncMealAsync("w1");

        (await CarbsCountedAsync()).Should().Equal(45);
    }

    private async Task<HttpClient> SignedInAsync()
    {
        var handler = new HttpClientHandler();
        handler.CookieContainer.Add(
            Fixture.CookieOrigin,
            new Cookie(".Nocturne.AccessToken", await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId)));
        return Fixture.CreateHttpClient(handler);
    }

    private AsyncServiceScope OpenScope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:tidepool-copies");

    private async Task<T> PublishAsync<T>(Func<IConnectorPublisher, Task<T>> publish)
    {
        await using var scope = OpenScope();
        return await publish(scope.ServiceProvider.GetRequiredService<IConnectorPublisher>());
    }

    private async Task SyncAsync(params JsonObject[] records)
    {
        var handler = new Tidepool(records);
        var resolver = new ConnectorServerResolver<TidepoolConnectorConfiguration>(null, null, "api.tidepool.example");
        var result = await PublishAsync(store => new TidepoolConnectorService(
            new HttpClient(handler), resolver, NullLogger<TidepoolConnectorService>.Instance, Mock.Of<IRetryDelayStrategy>(),
            new TidepoolAuthTokenProvider(
                new HttpClient(handler), new ConnectorTokenCache(TimeProvider.System), resolver, ResolvedTenant.Accessor(),
                NullLogger<TidepoolAuthTokenProvider>.Instance, Mock.Of<IRetryDelayStrategy>(), TimeProvider.System),
            TimeProvider.System, store).SyncDataAsync(
                new SyncRequest { From = _at.UtcDateTime.AddDays(-1), To = DateTime.UtcNow, DataTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake] },
                new TidepoolConnectorConfiguration { Username = "user@example.com", Password = "secret" }, CancellationToken.None));
        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
    }

    /// <summary>The totals of a period without a reading are left out, and a dose on board needs an insulin.</summary>
    private async Task SetUpReadsAsync()
    {
        await SetPrimaryBolusInsulinAsync();
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/entries", Enumerable.Range(1, 12)
            .Select(i => new { type = "sgv", sgv = 100 + i, date = _at.AddMinutes(-5 * i).ToUnixTimeMilliseconds() }))).EnsureSuccessStatusCode();
    }

    private Task SyncNightscoutAsync(double? insulin = 2, double? carbs = null, int secondsLater = 0, string id = "5f00000000000000000000c1") => PublishAsync(store => store.Treatments.PublishTreatmentsAsync(
        [
            new Treatment
            {
                Id = id, EventType = carbs is null ? "Correction Bolus" : "Carb Correction",
                Mills = _at.AddSeconds(secondsLater).ToUnixTimeMilliseconds(), Insulin = insulin, Carbs = carbs,
                DataSource = DataSources.NightscoutConnector,
            },
        ],
        DataSources.NightscoutConnector, WriteOrigin.Live));

    private async Task<JsonNode> GetAsync(string url) => JsonNode.Parse(await AuthenticatedClient.GetStringAsync(url))!;

    private async Task<JsonNode> ShouldCountAsync(double units)
    {
        var stored = (await GetAsync("/api/v4/insulin/boluses"))["data"]!.AsArray();
        stored.Should().ContainSingle();
        stored[0]!["insulin"]!.GetValue<double>().Should().Be(units);
        (await GetAsync("/api/v1/treatments?count=10")).AsArray().Should().ContainSingle()
            .Which!["insulin"]!.GetValue<double>().Should().Be(units);
        (await GetAsync("/api/v3/treatments?limit=10"))["result"]!.AsArray().Should().ContainSingle();
        var delivery = (await GetAsync("/api/v4/statistics/periods"))["lastDay"]!["insulinDelivery"]!;
        (delivery["automaticBolus"]!.GetValue<double>() + delivery["manualBolus"]!.GetValue<double>()).Should().BeApproximately(units, 1e-9);
        (await GetAsync("/api/v1/iob"))["iob"]!.GetValue<double>().Should().BeInRange(0.6 * units, units);
        return stored[0]!;
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADoseSeveralAppsUploaded_CountsOnce_OverManySyncs(bool? nightscoutFirst)
    {
        await SetUpReadsAsync();
        JsonObject[] Copies() => [Bolus("c1", subType: "automated"), Bolus("c2"), Bolus("c3")];
        if (nightscoutFirst is true)
            await SyncNightscoutAsync();

        await SyncAsync(Copies());
        var counted = (await ShouldCountAsync(2))["id"]!.GetValue<string>();
        if (nightscoutFirst is false)
            await SyncNightscoutAsync();
        await SyncAsync(Copies());
        await SyncAsync([Bolus("c0"), .. Copies()]);

        (await ShouldCountAsync(2))["id"]!.GetValue<string>().Should().Be(counted);
    }

    [Fact]
    public async Task ADoseAMillisecondLaterOrOfAnotherSize_CountsBesideIt()
    {
        await SyncAsync(Bolus("c1"), Bolus("c2"), Bolus("c3", millisLater: 1), Bolus("c4", units: 2.05));

        (await GetAsync("/api/v4/insulin/boluses"))["data"]!.AsArray()
            .Select(b => b!["insulin"]!.GetValue<double>()).Should().BeEquivalentTo([2, 2, 2.05]);
    }

    private async Task<double[]> CountedAsync() =>
        [.. (await GetAsync("/api/v4/insulin/boluses"))["data"]!.AsArray().Select(b => b!["insulin"]!.GetValue<double>()).Order()];

    [Fact]
    public async Task ACopyTidepoolCorrects_IsADoseOfItsOwnAsLongAsTheAmountsDiffer()
    {
        await SyncAsync(Bolus("c1"), Bolus("c2", units: 1.3));
        (await CountedAsync()).Should().Equal(1.3, 2);

        await SyncAsync(Bolus("c1"), Bolus("c2"));
        await ReconcileAsync();
        (await CountedAsync()).Should().Equal(2);

        await SyncAsync(Bolus("c1", units: 0.5), Bolus("c2"));
        (await CountedAsync()).Should().Equal(0.5, 2);

        await SyncAsync(Bolus("c1", units: 0.5), Bolus("c2", units: 0.5));
        await ReconcileAsync();
        (await CountedAsync()).Should().Equal(0.5);

        await SyncAsync(Bolus("c1", units: 0.5), Bolus("c2", units: 0.5, millisLater: 60_000));
        (await CountedAsync()).Should().Equal(0.5, 0.5);

        await SyncAsync(Bolus("c1", units: 0.5), Bolus("c2", units: 0.5, millisLater: 60_000), Bolus("c3", units: 0.5, millisLater: 60_000));
        (await CountedAsync()).Should().Equal([0.5, 0.5], "the new copy is one of the dose at its corrected time");
    }

    /// <summary>The reconcile leaves links younger than its lag to a later pass, so they are made older first.</summary>
    private async Task ReconcileAsync()
    {
        await using (var connection = await OpenPostgresAsync())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE linked_records SET sys_created_at = sys_created_at - interval '5 minutes' WHERE tenant_id = @tenant";
            command.Parameters.AddWithValue("tenant", Fixture.TenantId);
            await command.ExecuteNonQueryAsync();
        }

        await using var scope = OpenScope();
        await scope.ServiceProvider.GetRequiredService<IDuplicateReconciler>()
            .ReconcileNewLinksAsync(5000, 10, skipBatchAfterFailures: null, CancellationToken.None);
    }

    [Fact]
    public async Task ALateCopy_StaysBehindACorrection_AndDoesNotBringADeletedDoseBack()
    {
        using var person = await SignedInAsync();
        await SyncAsync(Bolus("c1"));
        var id = (await GetAsync("/api/v4/insulin/boluses"))["data"]![0]!["id"]!.GetValue<string>();

        (await person.PutAsJsonAsync($"/api/v4/insulin/boluses/{id}", new JsonObject { ["timestamp"] = _at, ["insulin"] = 1 }))
            .EnsureSuccessStatusCode();
        await SyncAsync(Bolus("c1"), Bolus("c2"));
        (await CountedAsync()).Should().Equal(1);

        (await person.DeleteAsync($"/api/v4/insulin/boluses/{id}")).EnsureSuccessStatusCode();
        await SyncAsync(Bolus("c1"), Bolus("c2"), Bolus("c3"), Bolus("c4", units: 3));
        (await CountedAsync()).Should().Equal(3);

        (await person.PostAsync($"/api/v4/insulin/boluses/{id}/restore", null)).EnsureSuccessStatusCode();
        await SyncAsync(Bolus("c1"), Bolus("c2"), Bolus("c3"), Bolus("c4", units: 3));
        (await CountedAsync()).Should().Equal(1, 3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEditOrADelete_ActsOnTheDose_AlsoAfterTheNextSyncs(bool delete)
    {
        await SetUpReadsAsync();
        JsonObject[] Copies() => [Bolus("c1"), Bolus("c2"), Bolus("c3")];
        await SyncAsync(Copies());
        var id = (await ShouldCountAsync(2))["id"]!.GetValue<string>();
        using var person = await SignedInAsync();
        (delete
            ? await person.DeleteAsync($"/api/v4/insulin/boluses/{id}")
            : await person.PutAsJsonAsync($"/api/v4/insulin/boluses/{id}", new JsonObject { ["timestamp"] = _at, ["insulin"] = 1 }))
            .EnsureSuccessStatusCode();

        await SyncAsync(Copies());
        if (!delete)
            await SyncNightscoutAsync();
        await SyncAsync(Copies());

        if (delete)
            (await GetAsync("/api/v4/insulin/boluses"))["data"]!.AsArray().Should().BeEmpty();
        else
            (await ShouldCountAsync(1))["id"]!.GetValue<string>().Should().Be(id);
    }

    private async Task<double[]> CarbsCountedAsync() =>
        [.. (await GetAsync("/api/v4/nutrition/carbs"))["data"]!.AsArray().Select(c => c!["carbs"]!.GetValue<double>()).Order()];

    /// <summary>The clock of the other source is five minutes off, so only an exact match joins the two.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CarbsSeveralAppsUploaded_CountOnce_OverManySyncs(bool? nightscoutFirst)
    {
        await SetUpReadsAsync();
        JsonObject[] Copies() => [Food("c1"), Food("c2"), Food("c3")];
        Task Nightscout() => SyncNightscoutAsync(insulin: null, carbs: 45, secondsLater: -300);
        if (nightscoutFirst is true)
            await Nightscout();
        await SyncAsync(Copies());
        if (nightscoutFirst is false)
            await Nightscout();
        await SyncAsync([Food("c0"), .. Copies()]);

        (await CarbsCountedAsync()).Should().Equal(45);
        (await GetAsync("/api/v1/treatments?count=10")).AsArray().Should().ContainSingle()
            .Which!["carbs"]!.GetValue<double>().Should().Be(45);
        (await GetAsync("/api/v4/statistics/periods"))["lastDay"]!["treatmentSummary"]!["totals"]!["food"]!["carbs"]!
            .GetValue<double>().Should().Be(45);
    }

    [Fact]
    public async Task ALateCopyOfCarbs_StaysBehindACorrection_AndDoesNotBringDeletedCarbsBack()
    {
        using var person = await SignedInAsync();
        await SyncAsync(Food("c1"));
        var id = (await GetAsync("/api/v4/nutrition/carbs"))["data"]![0]!["id"]!.GetValue<string>();

        (await person.PutAsJsonAsync($"/api/v4/nutrition/carbs/{id}", new JsonObject { ["timestamp"] = _at, ["carbs"] = 20 }))
            .EnsureSuccessStatusCode();
        await SyncAsync(Food("c1"), Food("c2"));
        (await CarbsCountedAsync()).Should().Equal(20);

        (await person.DeleteAsync($"/api/v4/nutrition/carbs/{id}")).EnsureSuccessStatusCode();
        await SyncAsync(Food("c1"), Food("c2"), Food("c3"));
        (await CarbsCountedAsync()).Should().BeEmpty();

        await SyncAsync(Food("c1"), Food("c2"), Food("c3"), Food("c4", secondsLater: 10));
        (await CarbsCountedAsync()).Should().Equal([45], "carbs entered again seconds later are not the deleted ones");
    }

    [Fact]
    public async Task ACopyOfCarbsTidepoolCorrects_CountsAsLongAsTheAmountsDiffer()
    {
        await SyncNightscoutAsync(insulin: null, carbs: 45, secondsLater: -300);
        await SyncAsync(Food("c1"), Food("c2"));
        (await CarbsCountedAsync()).Should().Equal(45);

        await SyncAsync(Food("c1"), Food("c2", carbs: 20));
        (await CarbsCountedAsync()).Should().Equal(20, 45);

        await SyncAsync(Food("c1"), Food("c2"));
        await ReconcileAsync();
        (await CarbsCountedAsync()).Should().Equal(45);

        await SyncAsync(Food("c1"), Food("c2", secondsLater: 3600));
        (await CarbsCountedAsync()).Should().Equal(45, 45);
    }

    private async Task<(double Carbs, double Insulin)[]> MealsAsync(HttpClient? reader = null) =>
        [.. JsonNode.Parse(await (reader ?? AuthenticatedClient).GetStringAsync($"/api/v4/nutrition/meals?from={_at.AddHours(-1).UtcDateTime:o}&to={_at.AddHours(1).UtcDateTime:o}"))!.AsArray()
            .Select(meal => (meal!["totalCarbs"]!.GetValue<double>(), meal["totalInsulin"]!.GetValue<double>())).Order()];

    private async Task ShouldBeOneMealAsync(double carbs, double insulin)
    {
        (await MealsAsync()).Should().Equal((carbs, insulin));
        var served = (await GetAsync("/api/v1/treatments?count=10")).AsArray().Should().ContainSingle().Subject!;
        (served["carbs"]!.GetValue<double>(), served["insulin"]!.GetValue<double>()).Should().Be((carbs, insulin));
        (await CarbsCountedAsync()).Should().Equal(carbs);
        (await CountedAsync()).Should().Equal(insulin);
    }

    /// <summary>The copies of either half can come first, with ids before or after those that are stored.</summary>
    [Theory]
    [InlineData("b2", "c2", "b1 b2 b3", "c1 c2 c3")]
    [InlineData("b2 b3", "c2 c3", "b1 b2 b3", "c1 c2 c3")]
    [InlineData("b1 b2 b3", "", "b1 b2 b3", "c1 c2 c3")]
    [InlineData("b3", "", "b1 b3", "c1")]
    [InlineData("", "c3", "b1", "c1 c3")]
    [InlineData("b1", "c1 c2", "b1", "c1 c2")]
    public async Task AMealSeveralAppsUploaded_IsOneMeal(string firstBoluses, string firstFoods, string boluses, string foods)
    {
        static IEnumerable<string> Ids(string ids) => ids.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        JsonObject[] Records(string boluses, string foods) => [.. Ids(boluses).Select(id => Bolus(id)), .. Ids(foods).Select(id => Food(id))];

        await SyncAsync(Records(firstBoluses, firstFoods));
        await SyncAsync(Records(boluses, foods));
        await ShouldBeOneMealAsync(45, 2);

        await SyncAsync(Records(boluses, foods));
        await ShouldBeOneMealAsync(45, 2);
    }

    /// <summary>Neither sees the links between the copies that the owner's read could go by.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AShareAndAClampedMember_SeeTheMealOnce(bool share)
    {
        await SyncAsync(Bolus("b1"), Bolus("b2"), Bolus("b3"), Food("c1"), Food("c2"), Food("c3"));
        using var reader = share ? await ShareAsync() : await CreateHistoryClampedClientAsync();

        (await MealsAsync(reader)).Should().Equal((45, 2));
    }

    private async Task<HttpClient> ShareAsync()
    {
        using var owner = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
        var link = await (await owner.PostAsync("/api/v4/share/rotate", null)).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonNode>();
        (await owner.PutAsJsonAsync("/api/v4/share/scopes", new { scopes = new[] { Scope.TreatmentsRead } })).EnsureSuccessStatusCode();
        var client = Fixture.CreateApexClient();
        client.DefaultRequestHeaders.Host = new Uri(link!["url"]!.GetValue<string>()).Authority;
        return client;
    }

    [Fact]
    public async Task CopiesThatAnotherSourcesRecordsHide_AreOnceInTheirMeal()
    {
        await SyncNightscoutAsync();
        await SyncNightscoutAsync(insulin: null, carbs: 45, id: "5f00000000000000000000c2");
        await SyncAsync(Bolus("b1"), Bolus("b2"), Bolus("b3"), Food("c1"), Food("c2"), Food("c3"));

        (await CarbsCountedAsync()).Should().Equal(45);
        (await CountedAsync()).Should().Equal(2);
        (await MealsAsync()).Should().Equal((45, 0), (45, 2));
    }

    [Fact]
    public async Task ACopyOfTheFoodSecondsBeforeTheBolus_IsInItsMealToo()
    {
        await SyncAsync(Food("c1", secondsLater: -5));
        await SyncAsync(Food("c1", secondsLater: -5), Food("c2"), Bolus("b1"));

        await ShouldBeOneMealAsync(45, 2);
    }

    [Theory]
    [InlineData("v1 put")]
    [InlineData("v1 put without carbs")]
    [InlineData("v1 delete")]
    [InlineData("v4 delete of the carbs")]
    [InlineData("v4 delete of the bolus")]
    public async Task AChangeOfAMealWithCopies_IsOfTheWholeMeal_AlsoAfterTheNextSync(string change)
    {
        JsonObject[] Copies() => [Bolus("b1"), Bolus("b2"), Bolus("b3"), Food("c1"), Food("c2"), Food("c3")];
        await SyncAsync(Copies());
        await ShouldBeOneMealAsync(45, 2);
        using var person = await SignedInAsync();
        var served = (await GetAsync("/api/v1/treatments?count=10")).AsArray()[0]!.AsObject();
        var id = served["_id"]!.GetValue<string>();
        var put = served.DeepClone().AsObject();
        if (change == "v1 put")
            put["carbs"] = 50;
        else
            put.Remove("carbs");
        var response = change switch
        {
            "v1 put" or "v1 put without carbs" => await person.PutAsJsonAsync("/api/v1/treatments", put),
            "v1 delete" => await person.DeleteAsync($"/api/v1/treatments/{id}"),
            "v4 delete of the carbs" => await person.DeleteAsync(
                $"/api/v4/nutrition/carbs/{(await GetAsync("/api/v4/nutrition/carbs"))["data"]![0]!["id"]!.GetValue<string>()}"),
            _ => await person.DeleteAsync(
                $"/api/v4/insulin/boluses/{(await GetAsync("/api/v4/insulin/boluses"))["data"]![0]!["id"]!.GetValue<string>()}"),
        };
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());

        for (var sync = 0; sync < 2; sync++)
        {
            (await CarbsCountedAsync()).Should().Equal(change switch { "v1 put" => [50], "v4 delete of the bolus" => [45], _ => [] });
            (await CountedAsync()).Should().Equal(change is "v1 delete" or "v4 delete of the bolus" ? [] : [2]);
            (await MealsAsync()).Should().Equal(change switch { "v1 put" => [(50, 2)], "v4 delete of the bolus" => [(45, 0)], _ => [] });
            await SyncAsync(Copies());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALateCopyOfARecordThatWasMovedAndDeleted_DoesNotBringItBack(bool bolus)
    {
        JsonObject Record(string id) => bolus ? Bolus(id) : Food(id);
        var url = bolus ? "/api/v4/insulin/boluses" : "/api/v4/nutrition/carbs";
        async Task<int> CountAsync() => (await GetAsync(url))["data"]!.AsArray().Count;
        using var person = await SignedInAsync();
        await SyncAsync(Record("c1"));
        var id = (await GetAsync(url))["data"]![0]!["id"]!.GetValue<string>();
        foreach (var minutes in new[] { -60, -90 })
        {
            (await person.PutAsJsonAsync($"{url}/{id}", new JsonObject { ["timestamp"] = _at.AddMinutes(minutes), [bolus ? "insulin" : "carbs"] = bolus ? 2 : 45 }))
                .EnsureSuccessStatusCode();
        }
        (await person.DeleteAsync($"{url}/{id}")).EnsureSuccessStatusCode();

        await SyncAsync(Record("c1"), Record("c2"));
        (await CountAsync()).Should().Be(0);

        await SyncAsync(Record("c1"), Record("c2"), bolus ? Bolus("c3", units: 3) : Food("c3", carbs: 30));
        (await CountAsync()).Should().Be(1, "another amount is another record");
    }

    /// <summary>What a person moved to a time says nothing of what the source gives there.</summary>
    [Fact]
    public async Task ADoseAtTheTimeADeletedOneWasMovedTo_Counts()
    {
        using var person = await SignedInAsync();
        await SyncAsync(Bolus("c1"));
        var id = (await GetAsync("/api/v4/insulin/boluses"))["data"]![0]!["id"]!.GetValue<string>();
        (await person.PutAsJsonAsync($"/api/v4/insulin/boluses/{id}", new JsonObject { ["timestamp"] = _at.AddMinutes(-60), ["insulin"] = 2 }))
            .EnsureSuccessStatusCode();
        (await person.DeleteAsync($"/api/v4/insulin/boluses/{id}")).EnsureSuccessStatusCode();

        await SyncAsync(Bolus("c1"), Bolus("c2", millisLater: -3_600_000));

        (await CountedAsync()).Should().Equal(2);
    }

    private sealed class Tidepool(JsonObject[] records) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var login = request.RequestUri!.AbsolutePath == "/auth/login";
            var types = Uri.UnescapeDataString(request.RequestUri.Query).TrimStart('?').Split('&')
                .Where(part => part.StartsWith("type=", StringComparison.Ordinal)).SelectMany(part => part[5..].Split(','));
            var asked = new JsonArray([.. records.Where(r => types.Contains(r["type"]!.GetValue<string>())).Select(r => r.DeepClone())]);
            var answer = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(login ? """{"userid":"u1"}""" : asked.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            if (login)
                answer.Headers.Add(TidepoolConstants.Headers.SessionToken, "session-token");
            return Task.FromResult(answer);
        }
    }
}
