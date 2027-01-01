using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.WriteBack;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>What a person or an app writes through the v4 API reaches Nightscout as the treatment v1 serves it as.</summary>
public abstract partial class WriteBackTreatmentsNightscoutIntegrationTests<TNightscout>(
    ApiIntegrationTestFixture fixture, TNightscout nightscout, ITestOutputHelper output)
    : WriteBackNightscoutTestBase<TNightscout>(fixture, nightscout, output)
    where TNightscout : WriteBackFingerprintNightscout
{
    private const string DeviceEvents = "observations/device-events";

    public static TheoryData<string, string, string, double, double> V4Records => new()
    {
        { Boluses, "insulin", "insulin", 2.5, 3.5 },
        { Carbs, "carbs", "carbs", 25, 35 },
        { "observations/bg-checks", "glucose", "glucose", 120, 130 },
        { "insulin/temp-basals", "rate", "rate", 1.5, 0.5 },
    };

    [Theory]
    [MemberData(nameof(V4Records))]
    public async Task ARecordWrittenThroughV4_IsSentOnce_OnItsCreate_ItsEdit_AndItsDelete(
        string route, string field, string served, double first, double second)
    {
        JsonObject Body(double value) => V4(d =>
        {
            d[field] = value;
            if (field == "rate")
                d["durationMinutes"] = 30;
            if (field == "glucose")
                d["units"] = "MgDl";
        });
        var id = await CreateV4Async(route, Body(first));
        Number(await TreatmentUpstreamAsync(), served).Should().Be(first);
        Sent.Should().ContainSingle();
        await AssertPullsBackAsEchoAsync();

        await V4Async(HttpMethod.Put, $"{route}/{id}", Body(second));
        Number(await TreatmentUpstreamAsync(), served).Should().Be(second);
        Sent.Should().HaveCount(2);
        await AssertPullsBackAsEchoAsync();

        await DeleteAsync($"/api/v4/{route}/{id}");
        (await TreatmentsUpstreamAsync()).Should().BeEmpty();
        (await StoredAsync(Treatments)).Should().BeEmpty();
    }

    /// <summary>The caller cannot read back the dose it logged, which is sent all the same.</summary>
    [Fact]
    public async Task ADoseALimitedCredentialDatesBeforeItsDay_IsSent()
    {
        using var limited = await CreateHistoryClampedClientAsync();

        using var response = await limited.PostAsJsonAsync($"/api/v4/{Boluses}", And(BolusOf(2.5), d => d["timestamp"] = Iso(_at.AddHours(-30))));

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        Number(await TreatmentUpstreamAsync(), "insulin").Should().Be(2.5);
    }

    [Fact]
    public async Task ADeleteThroughV1_OfARecordWrittenThroughV4_RemovesItsCopy()
    {
        await CreateV4Async(Boluses, BolusOf(2.5));
        var id = (string)(await StoredAsync(Treatments)).Single()["_id"]!;

        await DeleteAsync($"/api/v1/treatments/{id}");

        (await StoredAsync(Treatments)).Should().BeEmpty();
        (await TreatmentsUpstreamAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ARestoreThroughV4_SendsTheRecordAgain()
    {
        var id = await CreateV4Async(Boluses, BolusOf(2.5));
        await DeleteAsync($"/api/v4/{Boluses}/{id}");
        (await TreatmentsUpstreamAsync()).Should().BeEmpty();

        await V4Async(HttpMethod.Post, $"{Boluses}/{id}/restore", new JsonObject());

        Number(await TreatmentUpstreamAsync(), "insulin").Should().Be(2.5);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AMealSavedInTwoRequests_IsOneDocument_AndTheDeleteOfAHalfLeavesTheOther(bool bolusFirst, bool deleteBolus)
    {
        var group = Guid.CreateVersion7();
        string bolus = "", carbs = "";
        if (bolusFirst)
            bolus = await CreateV4Async(Boluses, BolusOf(2.5, group));
        carbs = await CreateV4Async(Carbs, CarbsOf(25, group));
        if (!bolusFirst)
            bolus = await CreateV4Async(Boluses, BolusOf(2.5, group));

        var meal = await TreatmentUpstreamAsync();
        ((string?)meal["eventType"]).Should().Be("Meal Bolus");
        Number(meal, "insulin").Should().Be(2.5);
        Number(meal, "carbs").Should().Be(25);
        await AssertPullsBackAsEchoAsync();

        await DeleteAsync(deleteBolus ? $"/api/v4/{Boluses}/{bolus}" : $"/api/v4/{Carbs}/{carbs}");

        var half = await TreatmentUpstreamAsync();
        (Number(half, "insulin") ?? 0).Should().Be(deleteBolus ? 0 : 2.5);
        (Number(half, "carbs") ?? 0).Should().Be(deleteBolus ? 25 : 0);
        await AssertPullsBackAsEchoAsync();

        await DeleteAsync(deleteBolus ? $"/api/v4/{Carbs}/{carbs}" : $"/api/v4/{Boluses}/{bolus}");
        (await TreatmentsUpstreamAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task AMealSavedInOneRequest_IsSentOnce_AndItsEditToo()
    {
        await V4Async(HttpMethod.Post, "nutrition/meals", V4(d =>
        {
            d["insulin"] = 2.5;
            d["carbs"] = 25;
        }));

        var meal = await TreatmentUpstreamAsync();
        Number(meal, "insulin").Should().Be(2.5);
        Number(meal, "carbs").Should().Be(25);
        Sent.Should().ContainSingle();
        await AssertPullsBackAsEchoAsync();
    }

    [Fact]
    public async Task CarbsThatLeaveAMeal_GetADocumentOfTheirOwn_AndTheMealLosesThem()
    {
        var group = Guid.CreateVersion7();
        await CreateV4Async(Boluses, BolusOf(2.5, group));
        var carbs = await CreateV4Async(Carbs, CarbsOf(25, group));
        await TreatmentUpstreamAsync();

        await V4Async(HttpMethod.Put, $"{Carbs}/{carbs}", CarbsOf(25, Guid.CreateVersion7()));

        var documents = await TreatmentsUpstreamAsync();
        documents.Should().HaveCount(2);
        documents.Should().ContainSingle(d => Number(d, "insulin") == 2.5 && (Number(d, "carbs") ?? 0) == 0);
        documents.Should().ContainSingle(d => Number(d, "carbs") == 25 && (Number(d, "insulin") ?? 0) == 0);
        await AssertPullsBackAsEchoAsync();
    }

    [Fact]
    public async Task CarbsAnEditPutsInABolusesGroup_BecomeItsMeal()
    {
        var group = Guid.CreateVersion7();
        await CreateV4Async(Boluses, BolusOf(2.5, group));
        var carbs = await CreateV4Async(Carbs, CarbsOf(25));
        (await TreatmentsUpstreamAsync()).Should().HaveCount(2);

        await V4Async(HttpMethod.Put, $"{Carbs}/{carbs}", CarbsOf(25, group));

        var meal = await TreatmentUpstreamAsync();
        Number(meal, "insulin").Should().Be(2.5);
        Number(meal, "carbs").Should().Be(25);
        await AssertPullsBackAsEchoAsync();
    }

    [Fact]
    public async Task AnEditOfAWizardsBolus_LeavesItsInsulinUpstream()
    {
        var wizard = And(Dated(_at), d =>
        {
            d["eventType"] = "Bolus Wizard";
            d["insulin"] = 2;
            d["glucose"] = 180;
            d["units"] = "mg/dl";
        });
        await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(wizard));
        var bolus = await OneV4Async(Boluses);

        await V4Async(HttpMethod.Put, $"{Boluses}/{bolus["id"]}", BolusOf(3, Guid.Parse((string)bolus["correlationId"]!)));

        Number(await TreatmentUpstreamAsync(), "insulin").Should().Be(3);
    }

    /// <summary>A pump connector's bolus, carbs and calculation, each under an id of its own.</summary>
    private Task<BolusCalculation> StorePumpMealAsync(string carbsSource = "tandem") => WithTenantScopeAsync(async services =>
    {
        var group = Guid.CreateVersion7();
        await services.GetRequiredService<IBolusRepository>().CreateAsync(
            new Bolus { Timestamp = _at.UtcDateTime, Insulin = 2, CorrelationId = group, LegacyId = "bolus-1", DataSource = "tandem" }, WriteOrigin.Backfill);
        await services.GetRequiredService<ICarbIntakeRepository>().CreateAsync(
            new CarbIntake { Timestamp = _at.UtcDateTime, Carbs = 20, CorrelationId = group, LegacyId = "carbs-1", DataSource = carbsSource }, WriteOrigin.Backfill);
        return await services.GetRequiredService<IBolusCalculationRepository>().CreateAsync(
            new BolusCalculation { Timestamp = _at.UtcDateTime, CarbInput = 20, CorrelationId = group, LegacyId = "calc-1", DataSource = "tandem" }, WriteOrigin.Backfill);
    });

    private Task SetRatioAsync(JsonObject calculation, double ratio) =>
        V4Async(HttpMethod.Put, $"insulin/calculations/{calculation["id"]}", V4(d =>
        {
            d["carbInput"] = 20;
            d["carbRatio"] = ratio;
        }));

    [Fact]
    public async Task ACalculationSentWhileItWasServedApart_LosesItsDocumentToTheDoseThatTakesItIn()
    {
        await StorePumpMealAsync();
        var bolus = await OneV4Async(Boluses);
        var carbs = await OneV4Async(Carbs);
        await DeleteAsync($"/api/v4/{Boluses}/{bolus["id"]}");
        await DeleteAsync($"/api/v4/{Carbs}/{carbs["id"]}");
        await SetRatioAsync(await OneV4Async("insulin/calculations"), 12);
        var apart = await TreatmentUpstreamAsync();
        ((string?)apart["eventType"]).Should().Be("Bolus Wizard");
        (Number(apart, "carbs") ?? 0).Should().Be(0);

        await V4Async(HttpMethod.Post, $"{Carbs}/{carbs["id"]}/restore", new JsonObject());
        await V4Async(HttpMethod.Post, $"{Boluses}/{bolus["id"]}/restore", new JsonObject());

        var meal = await TreatmentUpstreamAsync();
        (Number(meal, "insulin"), Number(meal, "carbs"), Number(meal, "CR")).Should().Be((2, 20, 12));
        await AssertPullsBackAsEchoAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APumpMealDeletedHalfByHalf_LeavesNoCarbsOfItsCalculationUpstream(bool bolusFirst)
    {
        await StorePumpMealAsync();
        var bolus = await OneV4Async(Boluses);
        var carbs = await OneV4Async(Carbs);
        await V4Async(HttpMethod.Put, $"{Boluses}/{bolus["id"]}", BolusOf(3, Guid.Parse((string)bolus["correlationId"]!)));
        Number(await TreatmentUpstreamAsync(), "carbs").Should().Be(20);

        string[] halves = [$"/api/v4/{Boluses}/{bolus["id"]}", $"/api/v4/{Carbs}/{carbs["id"]}"];
        foreach (var half in bolusFirst ? halves : halves.Reverse())
            await DeleteAsync(half);

        (await TreatmentsUpstreamAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWizardWhoseDosesAreDeleted_LosesItsInsulinAndCarbsUpstream_UntilTheyAreRestored(bool bolusFirst)
    {
        var wizard = And(Dated(_at), d =>
        {
            d["eventType"] = "Bolus Wizard";
            d["insulin"] = 2;
            d["carbs"] = 20;
            d["CR"] = 9;
        });
        await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(wizard));
        string[] doses = [$"{Boluses}/{(await OneV4Async(Boluses))["id"]}", $"{Carbs}/{(await OneV4Async(Carbs))["id"]}"];
        if (!bolusFirst)
            Array.Reverse(doses);

        foreach (var dose in doses)
            await DeleteAsync($"/api/v4/{dose}");

        var left = await TreatmentUpstreamAsync();
        (Number(left, "insulin") ?? 0, Number(left, "carbs") ?? 0, Number(left, "CR")).Should().Be((0, 0, 9));
        await AssertPullsBackAsEchoAsync();

        foreach (var dose in doses)
            await V4Async(HttpMethod.Post, $"{dose}/restore", new JsonObject());

        var restored = await TreatmentUpstreamAsync();
        (Number(restored, "insulin"), Number(restored, "carbs"), Number(restored, "CR")).Should().Be((2, 20, 9));
        await AssertPullsBackAsEchoAsync();
    }

    [Fact]
    public async Task AWizardWhoseBolusMovesToAnotherGroup_KeepsItsInsulinUpstream()
    {
        var wizard = And(Dated(_at), d =>
        {
            d["eventType"] = "Bolus Wizard";
            d["insulin"] = 2;
            d["CR"] = 9;
        });
        await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(wizard));
        var moved = await OneV4Async(Boluses);
        await V4Async(HttpMethod.Post, Boluses, And(BolusOf(5, Guid.Parse((string)moved["correlationId"]!)), d => d["timestamp"] = Iso(_at.AddMinutes(1))));

        await V4Async(HttpMethod.Put, $"{Boluses}/{moved["id"]}", BolusOf(3, Guid.CreateVersion7()));

        (await TreatmentsUpstreamAsync()).Select(d => Number(d, "insulin")).Should().BeEquivalentTo(new double?[] { 3, 5 });
    }

    [Fact]
    public async Task AnEditOfABolusWhoseCarbsKeepADocument_KeepsItsCalculationUpstream()
    {
        await StorePumpMealAsync(carbsSource: DataSources.NightscoutConnector);
        await SetRatioAsync(await OneV4Async("insulin/calculations"), 12);
        var bolus = await OneV4Async(Boluses);

        await V4Async(HttpMethod.Put, $"{Boluses}/{bolus["id"]}", BolusOf(3, Guid.Parse((string)bolus["correlationId"]!)));

        var sent = await TreatmentUpstreamAsync();
        (Number(sent, "insulin"), Number(sent, "carbs"), Number(sent, "CR")).Should().Be((3, null, 12));
    }

    /// <summary>The calculation is served with its dose, so an edit of it sends the dose's document and none of its own.</summary>
    [Theory]
    [InlineData("Bolus Wizard", null)]
    [InlineData("Meal Bolus", "pump")]
    public async Task AnEditOfADosesCalculation_IsSentInTheDocumentOfTheDose(string type, string? connector)
    {
        if (connector is null)
        {
            var wizard = And(Dated(_at), d =>
            {
                d["eventType"] = type;
                d["insulin"] = 2;
                d["carbs"] = 20;
                d["CR"] = 9;
            });
            await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(wizard));
        }
        else
        {
            await StorePumpMealAsync();
        }

        await SetRatioAsync(await OneV4Async("insulin/calculations"), 11);

        var sent = await TreatmentUpstreamAsync();
        ((string?)sent["eventType"]).Should().Be(type);
        (Number(sent, "insulin"), Number(sent, "carbs"), Number(sent, "CR")).Should().Be((2, 20, 11));
        await AssertPullsBackAsEchoAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    public async Task AMealUnderOneId_WhoseHalvesAnEditParts_KeepsBothDosesUpstream(int carbsLater)
    {
        var meal = And(Dated(_at), d =>
        {
            d["_id"] = MongoObjectId.NewObjectId();
            d["eventType"] = "Meal Bolus";
            d["insulin"] = 2;
            d["carbs"] = 25;
        });
        await WriteUpstreamAsync(Treatments, meal);
        await SyncAsync();
        var (bolus, carbs) = ((string)(await OneV4Async(Boluses))["id"]!, (string)(await OneV4Async(Carbs))["id"]!);

        await V4Async(HttpMethod.Put, $"{Boluses}/{bolus}", BolusOf(3, Guid.CreateVersion7()));
        await V4Async(HttpMethod.Put, $"{Carbs}/{carbs}", And(CarbsOf(35, Guid.CreateVersion7()), d => d["timestamp"] = Iso(_at.AddMinutes(carbsLater))));

        var held = await TreatmentsUpstreamAsync();
        held.Should().HaveCount(carbsLater == 0 ? 1 : 2);
        held.Sum(d => Number(d, "insulin") ?? 0).Should().Be(3);
        held.Sum(d => Number(d, "carbs") ?? 0).Should().Be(35);
        await AssertPullsBackAsEchoAsync();
        (await OneV4Async(Boluses))["insulin"]!.GetValue<double>().Should().Be(3);
        (await OneV4Async(Carbs))["carbs"]!.GetValue<double>().Should().Be(35);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABolusAddedToCarbsAnotherAppWrote_LeavesTheirDocument_AndCountsNothingTwice(bool pulled)
    {
        var document = And(Dated(_at), d =>
        {
            d["_id"] = MongoObjectId.NewObjectId();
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

        var carbs = await OneV4Async(Carbs);
        var group = Guid.Parse((string)carbs["correlationId"]!);

        var bolus = await CreateV4Async(Boluses, BolusOf(2.5, group));
        await V4Async(HttpMethod.Put, $"{Boluses}/{bolus}", BolusOf(3, group));
        await SyncAsync();

        var held = await TreatmentsUpstreamAsync();
        held.Should().HaveCount(2);
        held.Should().ContainSingle(d => (string?)d["_id"] == (string?)document["_id"]).Which["carbs"]!.GetValue<double>().Should().Be(25);
        held.Sum(d => Number(d, "insulin") ?? 0).Should().Be(3);
        held.Sum(d => Number(d, "carbs") ?? 0).Should().Be(25);
        (await OneV4Async(Carbs))["carbs"]!.GetValue<double>().Should().Be(25);

        await V4Async(HttpMethod.Put, $"{Carbs}/{carbs["id"]}", CarbsOf(35, group));
        held = await TreatmentsUpstreamAsync();
        held.Should().HaveCount(2);
        held.Sum(d => Number(d, "insulin") ?? 0).Should().Be(3);
        held.Sum(d => Number(d, "carbs") ?? 0).Should().Be(35);

        await DeleteAsync($"/api/v4/{Boluses}/{bolus}");
        Number(await TreatmentUpstreamAsync(), "carbs").Should().Be(35);
    }

    /// <summary>Another app's extended bolus of 1.5 U over 90 minutes, pulled. Answers its group.</summary>
    private async Task<Guid> PullExtendedBolusAsync(int? grams = null)
    {
        await WriteUpstreamAsync(Treatments, And(Dated(_at), d =>
        {
            d["_id"] = MongoObjectId.NewObjectId();
            d["eventType"] = "Combo Bolus";
            d["enteredBy"] = "openaps://AndroidAPS";
            d["enteredinsulin"] = 1.5;
            d["splitNow"] = 0;
            d["splitExt"] = 100;
            d["relative"] = 1;
            d["duration"] = 90;
            if (grams is not null)
                d["carbs"] = grams;
        }));
        await SyncAsync();
        return Guid.Parse((string)(await OneV4Async("insulin/temp-basals"))["correlationId"]!);
    }

    /// <summary>The length is of the extended part, which upstream has in its own document.</summary>
    [Fact]
    public async Task AnEditOfTheExtendedPartOfSuchAMeal_ReachesTheDocumentThatHoldsIt()
    {
        await CreateV4Async(Boluses, BolusOf(3, await PullExtendedBolusAsync()));
        var id = (string)(await StoredAsync(Treatments)).Should().ContainSingle().Subject["_id"]!;

        await SendAsync(AuthenticatedClient, HttpMethod.Patch, $"/api/v3/treatments/{id}", new JsonObject { ["duration"] = 60 });

        var documents = await TreatmentsUpstreamAsync();
        documents.Should().HaveCount(2);
        Number(documents.Should().ContainSingle(d => (Number(d, "relative") ?? 0) > 0).Subject, "duration").Should().Be(60);
        documents.Sum(d => Number(d, "insulin") ?? 0).Should().Be(3);
        await AssertPullsBackAsEchoAsync();
    }

    /// <summary>AAPS's extended bolus is a document of its own upstream, with or without carbs, so its insulin goes up with no other.</summary>
    [Theory]
    [InlineData(Carbs, null, false)]
    [InlineData(Carbs, null, true)]
    [InlineData(Boluses, null, false)]
    [InlineData(Boluses, null, true)]
    [InlineData(Boluses, 25, false)]
    public async Task ADoseAPersonAddsToAPulledExtendedBolus_IsSentWithoutIt(string route, int? grams, bool editThroughV3)
    {
        var group = await PullExtendedBolusAsync(grams);

        await CreateV4Async(route, route == Carbs ? CarbsOf(30, group) : BolusOf(3, group));
        if (editThroughV3)
        {
            var id = (string)(await StoredAsync(Treatments)).Should().ContainSingle().Subject["_id"]!;
            await SendAsync(AuthenticatedClient, HttpMethod.Patch, $"/api/v3/treatments/{id}", new JsonObject { ["notes"] = "synthetic text" });
        }

        var documents = await TreatmentsUpstreamAsync();
        documents.Should().HaveCount(2);
        documents.Should().ContainSingle(d => (Number(d, "relative") ?? 0) > 0)
            .Which["enteredBy"]!.ToString().Should().Be("openaps://AndroidAPS");
        documents.Sum(d => Number(d, "insulin") ?? 0).Should().Be(route == Carbs ? 0 : 3);
        documents.Sum(d => Number(d, "carbs") ?? 0).Should().Be(route == Carbs ? 30 : grams ?? 0);

        await SyncAsync();
        (await OneV4Async("insulin/temp-basals"))["extendedBolusRate"]!.GetValue<double>().Should().Be(1);
    }

    /// <summary>The meal's document names both, so its carbs stay in it when they are served with another bolus.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CarbsOfAMealUnderOneId_MovedToAnotherBolus_AreLostFromNeither(bool pulled)
    {
        var meal = And(Dated(_at), d =>
        {
            d["_id"] = MongoObjectId.NewObjectId();
            d["eventType"] = "Meal Bolus";
            d["insulin"] = 2;
            d["carbs"] = 25;
        });
        if (pulled)
        {
            await WriteUpstreamAsync(Treatments, meal);
            await SyncAsync();
        }
        else
        {
            await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(meal));
        }

        var original = await OneV4Async(Boluses);
        var carbs = (string)(await OneV4Async(Carbs))["id"]!;
        var group = Guid.CreateVersion7();
        var other = await CreateV4Async(Boluses, And(BolusOf(4, group), d => d["timestamp"] = Iso(_at.AddMinutes(30))));

        await V4Async(HttpMethod.Put, $"{Carbs}/{carbs}", CarbsOf(25, group));
        await AssertHoldsBothAsync(4);
        await V4Async(HttpMethod.Put, $"{Boluses}/{other}", And(BolusOf(5, group), d => d["timestamp"] = Iso(_at.AddMinutes(30))));
        await AssertHoldsBothAsync(5);
        await V4Async(HttpMethod.Put, $"{Boluses}/{original["id"]}", BolusOf(3, Guid.Parse((string)original["correlationId"]!)));
        await AssertHoldsBothAsync(5, 3);
        _upstream.Writes.Should().NotContain(w => w.Method == "DELETE");

        await DeleteAsync($"/api/v4/{Boluses}/{original["id"]}");
        var left = await TreatmentsUpstreamAsync();
        left.Sum(d => Number(d, "insulin") ?? 0).Should().Be(5);
        left.Sum(d => Number(d, "carbs") ?? 0).Should().Be(25);

        async Task AssertHoldsBothAsync(double units, double originalUnits = 2)
        {
            var held = await TreatmentsUpstreamAsync();
            held.Should().HaveCount(2);
            held.Should().ContainSingle(d => Number(d, "insulin") == originalUnits).Which["carbs"]!.GetValue<double>().Should().Be(25);
            held.Should().ContainSingle(d => Number(d, "insulin") == units && (Number(d, "carbs") ?? 0) == 0);
        }
    }

    /// <summary>The larger bolus of a group is served with its carbs, which stay here also when it is the person's.</summary>
    [Theory]
    [InlineData(1, 1.5)]
    [InlineData(7, 8)]
    public async Task ABolusAPersonAddsToAPumpConnectorsMeal_IsSentWithoutIt(double units, double edited)
    {
        var group = Guid.CreateVersion7();
        await using (var scope = OpenScope())
        {
            var treatments = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments;
            (await treatments.PublishBolusesAsync(
                [new Bolus { Id = Guid.CreateVersion7(), Timestamp = _at.UtcDateTime, Insulin = 6, DataSource = Pump, LegacyId = "pump-1", CorrelationId = group }],
                Pump, WriteOrigin.Live)).Should().BeTrue();
            (await treatments.PublishCarbIntakesAsync(
                [new CarbIntake { Id = Guid.CreateVersion7(), Timestamp = _at.UtcDateTime, Carbs = 40, DataSource = Pump, LegacyId = "pump-2", CorrelationId = group }],
                Pump, WriteOrigin.Live)).Should().BeTrue();
        }

        var bolus = await CreateV4Async(Boluses, BolusOf(units, group));
        await V4Async(HttpMethod.Put, $"{Boluses}/{bolus}", BolusOf(edited, group));

        var sent = await TreatmentUpstreamAsync();
        Number(sent, "insulin").Should().Be(edited);
        (Number(sent, "carbs") ?? 0).Should().Be(0);

        await DeleteAsync($"/api/v4/{Boluses}/{bolus}");
        (await TreatmentsUpstreamAsync()).Should().BeEmpty();
    }

    /// <summary>The extended part stays here with the bolus its connector stored, or alone when nothing was given at once.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CarbsAPersonAddsToAConnectorsComboBolus_AreSentWithoutItsExtendedPart(bool withBolus)
    {
        const string remote = DataSources.NocturneRemoteConnector;
        var group = Guid.CreateVersion7();
        await using (var scope = OpenScope())
        {
            var treatments = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments;
            if (withBolus)
                (await treatments.PublishBolusesAsync(
                    [new Bolus { Id = Guid.CreateVersion7(), Timestamp = _at.UtcDateTime, Insulin = 1.2, DataSource = remote, LegacyId = "combo-1", CorrelationId = group }],
                    remote, WriteOrigin.Live)).Should().BeTrue();
            (await treatments.PublishTempBasalsAsync(
                [
                    new TempBasal
                    {
                        Id = Guid.CreateVersion7(), StartTimestamp = _at.UtcDateTime, EndTimestamp = _at.UtcDateTime.AddHours(1), Rate = 0.8,
                        ExtendedBolusRate = 0.8, Origin = TempBasalOrigin.ExtendedBolus, DataSource = remote, LegacyId = "combo-1", CorrelationId = group,
                    },
                ],
                remote, WriteOrigin.Live)).Should().BeTrue();
        }

        await CreateV4Async(Carbs, CarbsOf(30, group));

        var sent = await TreatmentUpstreamAsync();
        Number(sent, "carbs").Should().Be(30);
        (Number(sent, "insulin") ?? 0).Should().Be(0);
        (Number(sent, "relative") ?? 0).Should().Be(0);
        (Number((await StoredAsync(Treatments)).Should().ContainSingle().Subject, "relative") ?? 0).Should().Be(0.8);
    }

    /// <summary>
    /// The carbs were served with another bolus, and the document that still holds them is the deleted one's. Up to
    /// 15.0.6 it has to go first when it is of the same time and event type.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public async Task ADeleteOfTheBolusMovedCarbsCameFrom_WhoseRewriteNightscoutRefused_LeavesThem(int minutes)
    {
        var meal = And(Dated(_at), d =>
        {
            d["eventType"] = "Meal Bolus";
            d["insulin"] = 2;
            d["carbs"] = 25;
        });
        await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(meal));
        var original = (string)(await OneV4Async(Boluses))["id"]!;
        var carbs = (string)(await OneV4Async(Carbs))["id"]!;
        var group = Guid.CreateVersion7();
        await CreateV4Async(Boluses, And(BolusOf(4, group), d => d["timestamp"] = Iso(_at.AddMinutes(minutes))));
        await V4Async(HttpMethod.Put, $"{Carbs}/{carbs}", CarbsOf(25, group));
        _upstream.Refuses = write => write.Method != "DELETE";

        await DeleteAsync($"/api/v4/{Boluses}/{original}");

        (await TreatmentsUpstreamAsync()).Sum(d => Number(d, "carbs") ?? 0).Should().Be(IsOldest && minutes == 0 ? 0 : 25);
    }

    [Fact]
    public async Task AMealDeletedAndRestoredHalfByHalfAtOnce_IsWholeAgain()
    {
        var group = Guid.CreateVersion7();
        var bolus = await CreateV4Async(Boluses, BolusOf(4, group));
        var carbs = await CreateV4Async(Carbs, CarbsOf(45, group));
        await V4Async(HttpMethod.Post, $"{Carbs}/{carbs}/foods", new JsonObject { ["carbs"] = 45, ["note"] = "rice" });
        var stored = (await StoredAsync(Treatments)).Should().ContainSingle().Subject;

        await Task.WhenAll(DeleteAsync($"/api/v4/{Boluses}/{bolus}"), DeleteAsync($"/api/v4/{Carbs}/{carbs}"));
        (await StoredAsync(Treatments)).Should().BeEmpty();
        (await TreatmentsUpstreamAsync()).Should().BeEmpty();

        await Task.WhenAll(
            V4Async(HttpMethod.Post, $"{Boluses}/{bolus}/restore", new JsonObject()),
            V4Async(HttpMethod.Post, $"{Carbs}/{carbs}/restore", new JsonObject()));

        var restored = (await StoredAsync(Treatments)).Should().ContainSingle().Subject;
        foreach (var field in (string[])["_id", "eventType", "insulin", "carbs", "foodType", "created_at"])
            (restored[field]?.ToJsonString()).Should().Be(stored[field]?.ToJsonString(), field);
        var meal = await TreatmentUpstreamAsync();
        ((string?)meal["eventType"]).Should().Be("Meal Bolus");
        Number(meal, "insulin").Should().Be(4);
        Number(meal, "carbs").Should().Be(45);
        await AssertPullsBackAsEchoAsync();
    }

    /// <summary>
    /// The bolus's document is still on its way when the carbs commit, and lands after whatever the carbs' request sends
    /// meanwhile.
    /// </summary>
    [Fact]
    public async Task AMealSavedInTwoRequestsAtOnce_IsOneDocumentOfBoth()
    {
        var group = Guid.CreateVersion7();
        var (first, second) = (new TaskCompletionSource(), new TaskCompletionSource());
        _upstream.WhileWriting = async _ =>
        {
            if (!first.TrySetResult())
            {
                second.TrySetResult();
                return;
            }

            await Task.WhenAny(second.Task, Task.Delay(TimeSpan.FromSeconds(2)));
            await Task.Delay(TimeSpan.FromMilliseconds(500));
        };

        var bolus = CreateV4Async(Boluses, BolusOf(2.5, group));
        await first.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await CreateV4Async(Carbs, CarbsOf(25, group));
        await bolus;

        var meal = await TreatmentUpstreamAsync();
        Number(meal, "insulin").Should().Be(2.5);
        Number(meal, "carbs").Should().Be(25);
    }

    [Fact]
    public async Task AHalfWhoseRewriteNightscoutRefused_StaysInTheMealsDocument()
    {
        var group = Guid.CreateVersion7();
        var bolus = await CreateV4Async(Boluses, BolusOf(2.5, group));
        await CreateV4Async(Carbs, CarbsOf(25, group));
        _upstream.Refuses = write => write.Method != "DELETE";

        await DeleteAsync($"/api/v4/{Boluses}/{bolus}");

        Number(await TreatmentUpstreamAsync(), "carbs").Should().Be(25);
    }

    [Fact]
    public async Task ANightscoutThatHangs_HoldsNoSaveForLong_AndGetsItLater()
    {
        var released = new TaskCompletionSource();
        _upstream.WhileWriting = _ => released.Task;
        UpstreamSendsHandler.TakeAnswersAsTheyCome();

        var bolus = await CreateV4Async(Boluses, BolusOf(2.5)).WaitAsync(TimeSpan.FromSeconds(20));
        released.Task.IsCompleted.Should().BeFalse();
        released.SetResult();

        // Sends go one at a time, so this one also waits for the first to be done with the database.
        await V4Async(HttpMethod.Put, $"{Boluses}/{bolus}", BolusOf(3.5));

        Sent.Select(w => Number(JsonNode.Parse(w.Body) is JsonArray sent ? sent[0]!.AsObject() : JsonNode.Parse(w.Body)!.AsObject(), "insulin"))
            .Should().Equal(2.5, 3.5);
    }

    /// <summary>The answer comes before Nightscout has the delete, and a pull between the two reads the old document.</summary>
    [Fact]
    public async Task ADeleteThatNightscoutIsSlowToTake_StillReachesIt()
    {
        var bolus = await CreateV4Async(Boluses, BolusOf(2.5));
        var (taken, released) = (new TaskCompletionSource(), new TaskCompletionSource());
        _upstream.WhileWriting = _ =>
        {
            taken.TrySetResult();
            return released.Task;
        };

        await DeleteLeavingTheSendAsync();
        await taken.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await SyncAsync();
        (await HeldAsync()).Should().Equal((2.5, 0));
        (await StoredAsync(Treatments)).Should().BeEmpty();
        released.SetResult();
        await DetachedUpstreamSend.EndedAsync(Fixture.TenantId);

        (await HeldAsync()).Should().BeEmpty();
        await SyncAsync();
        (await StoredAsync(Treatments)).Should().BeEmpty();

        async Task DeleteLeavingTheSendAsync()
        {
            UpstreamSendsHandler.TakeAnswersAsTheyCome();
            await DeleteAsync($"/api/v4/{Boluses}/{bolus}");
        }
    }

    /// <summary>A look at Nightscout after a write is a look at what the write sent, however long that took.</summary>
    [Fact]
    public async Task AWriteOfATest_HasReachedNightscout_WhenItReturns()
    {
        _upstream.WhileWriting = _ => Task.Delay(TimeSpan.FromSeconds(6));

        await CreateV4Async(Boluses, BolusOf(2.5));

        (await HeldAsync()).Should().Equal((2.5, 0));
    }

    [Fact]
    public async Task AnEditThroughV4_OfAPulledRecord_IsSentOnceOverIt_AndItsDeleteRemovesIt()
    {
        await WriteUpstreamAsync(Treatments, Treatments.Document(_at, 2.5));
        await SyncAsync();
        _upstream.Writes.Should().BeEmpty();
        var id = (string)JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v4/{Boluses}"))!["data"]!.AsArray().Single()!["id"]!;

        await V4Async(HttpMethod.Put, $"{Boluses}/{id}", BolusOf(3.5));

        var edited = await TreatmentUpstreamAsync();
        Number(edited, "insulin").Should().Be(3.5);
        ((string?)edited["enteredBy"]).Should().Be(OtherApp);
        Sent.Should().ContainSingle();
        await AssertPullsBackAsEchoAsync();

        await DeleteAsync($"/api/v4/{Boluses}/{id}");
        (await TreatmentsUpstreamAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("SiteChange", "Site Change")]
    [InlineData("ReservoirChange", "Reservoir Change")]
    public async Task ADeviceEventAPersonLogged_IsSent_AndItsDeleteBySyncIdRemovesIt(string type, string served)
    {
        var body = V4(d =>
        {
            d["eventType"] = type;
            d["dataSource"] = "phone";
            d["syncIdentifier"] = "change-1";
        });
        await CreateV4Async(DeviceEvents, body);

        ((string?)(await TreatmentUpstreamAsync())["eventType"]).Should().Be(served);
        await AssertPullsBackAsEchoAsync();

        await DeleteAsync($"/api/v4/{DeviceEvents}/by-sync-id?dataSource=phone&syncIdentifier=change-1");
        (await TreatmentsUpstreamAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task TheSiteOfADeviceEvent_IsSentWithIt()
    {
        var change = await CreateV4Async(DeviceEvents, V4(d => d["eventType"] = "SiteChange"));
        ((await TreatmentUpstreamAsync())["location"]).Should().BeNull();

        const string sites = "observations/site-placements";
        var site = await CreateV4Async(sites, new JsonObject { ["kind"] = "InfusionSite", ["zone"] = "Back Left Buttock", ["deviceEventId"] = change });
        await AssertSentAsServedAsync("Back Left Buttock");

        await V4Async(HttpMethod.Put, $"{sites}/{site}", new JsonObject { ["zone"] = "Back Right Buttock" });
        await AssertSentAsServedAsync("Back Right Buttock");

        await DeleteAsync($"/api/v4/{sites}/{site}");
        await AssertSentAsServedAsync(null);

        async Task AssertSentAsServedAsync(string? location)
        {
            ((string?)(await StoredAsync(Treatments)).Single()["location"]).Should().Be(location);
            ((string?)(await TreatmentUpstreamAsync())["location"]).Should().Be(location);
        }
    }

    [Fact]
    public async Task AReservoirFill_IsSent_AndASpotReadingIsNot()
    {
        JsonObject Report(string kind, int minutes) => V4(d =>
        {
            d["units"] = 200;
            d["kind"] = kind;
        }, minutes);
        await V4Async(HttpMethod.Post, "reservoir/reports", Report("Reading", 0));
        _upstream.Writes.Should().BeEmpty();

        await V4Async(HttpMethod.Post, "reservoir/reports", Report("Fill", 5));

        ((string?)(await TreatmentUpstreamAsync())["eventType"]).Should().Be("Reservoir Change");
    }

    /// <summary>What a connector stores and what Nocturne inferred are written in no v4 action, or not by a person.</summary>
    [Fact]
    public async Task AConnectorsRecords_AndAnInferredDeviceEvent_StayHere()
    {
        await using var scope = OpenScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>();
        (await publisher.Treatments.PublishBolusesAsync(
            [new Bolus { Id = Guid.CreateVersion7(), Timestamp = _at.UtcDateTime, Insulin = 2.5, DataSource = "pump-connector", LegacyId = "pump-1" }],
            "pump-connector", WriteOrigin.Live)).Should().BeTrue();
        var inferred = await scope.ServiceProvider.GetRequiredService<IDeviceEventRepository>().CreateAsync(
            new DeviceEvent { Timestamp = _at.UtcDateTime, EventType = DeviceEventType.SiteChange, IsInferred = true }, WriteOrigin.Live);

        await V4Async(HttpMethod.Put, $"{DeviceEvents}/{inferred.Id}", V4(d =>
        {
            d["eventType"] = "SiteChange";
            d["notes"] = "left";
        }));

        (await StoredAsync(Treatments)).Should().NotBeEmpty();
        _upstream.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task ATreatmentsSpanEditedAndDeletedThroughV4_IsSentAsTheTreatmentItIs()
    {
        var kind = Kinds["target"];
        await UploadAsync(kind, 40);
        Guid row;
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            row = db.StateSpans.Single().Id;

        await V4Async(HttpMethod.Put, $"state-spans/{row}", new JsonObject { ["endMills"] = _at.AddMinutes(20).ToUnixTimeMilliseconds() });

        (await OneUpstreamAsync(kind)).Should().Be(20);
        await AssertPullsBackAsEchoAsync();

        await DeleteAsync($"/api/v4/state-spans/{row}");
        (await UpstreamAsync(kind)).Should().BeEmpty();
    }

    [Fact]
    public async Task TheFoodsOfAPersonsCarbs_AreSentWithThem()
    {
        var carbs = await CreateV4Async(Carbs, CarbsOf(25));

        await V4Async(HttpMethod.Post, $"{Carbs}/{carbs}/foods", new JsonObject { ["carbs"] = 25, ["note"] = "porridge" });

        var sent = await TreatmentUpstreamAsync();
        Number(sent, "carbs").Should().Be(25);
        ((string?)sent["foodType"]).Should().Be("porridge");
        await AssertPullsBackAsEchoAsync();
    }

    [Fact]
    public async Task AFoodMatchAPersonAccepts_IsSentWithTheCarbs()
    {
        var carbs = await CreateV4Async(Carbs, CarbsOf(25));
        var food = new FoodEntity { Id = Guid.CreateVersion7(), Type = "food", Name = "Porridge", Portion = 100, Unit = "g", Carbs = 25 };
        var entry = new ConnectorFoodEntryEntity
        {
            Id = Guid.CreateVersion7(),
            ConnectorSource = "food-log",
            ExternalEntryId = "1",
            ExternalFoodId = "1",
            FoodId = food.Id,
            ConsumedAt = _at,
            MealName = "Breakfast",
            Carbs = 25,
            Servings = 1,
        };
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            db.AddRange(food, entry);
            await db.SaveChangesAsync();
        }

        await V4Async(HttpMethod.Post, "meal-matching/accept", new JsonObject
        {
            ["foodEntryId"] = entry.Id.ToString(),
            ["carbIntakeId"] = carbs,
            ["carbs"] = 25,
            ["timeOffsetMinutes"] = 0,
        });

        ((string?)(await TreatmentUpstreamAsync())["foodType"]).Should().Be("Porridge");
        await AssertPullsBackAsEchoAsync();
    }

    private async Task SetWriteBackAsync(bool on)
    {
        await using var scope = OpenScope();
        await scope.ServiceProvider.GetRequiredService<IConnectorConfigurationService>().SaveConfigurationAsync(
            Connector, JsonSerializer.SerializeToDocument(new { enabled = true, url = _upstream.Url, writeBackEnabled = on }));
    }

    [Fact]
    public async Task ARecordWrittenWhileWriteBackIsOff_IsNotDeletedUpstream()
    {
        await SetWriteBackAsync(false);
        var id = await CreateV4Async(Boluses, BolusOf(2.5));
        await SetWriteBackAsync(true);

        await DeleteAsync($"/api/v4/{Boluses}/{id}");

        _upstream.Writes.Should().BeEmpty();
    }
}

[Collection(ApiIntegrationShards.Nine)]
public sealed class WriteBackTreatmentsPinnedNightscoutIntegrationTests(
    ApiIntegrationTestFixture fixture, PinnedWriteBackFingerprintNightscout nightscout, ITestOutputHelper output)
    : WriteBackTreatmentsNightscoutIntegrationTests<PinnedWriteBackFingerprintNightscout>(fixture, nightscout, output);

[Collection(ApiIntegrationShards.Eleven)]
public sealed class WriteBackTreatmentsOldestNightscoutIntegrationTests(
    ApiIntegrationTestFixture fixture, OldestWriteBackNightscout nightscout, ITestOutputHelper output)
    : WriteBackTreatmentsNightscoutIntegrationTests<OldestWriteBackNightscout>(fixture, nightscout, output);
