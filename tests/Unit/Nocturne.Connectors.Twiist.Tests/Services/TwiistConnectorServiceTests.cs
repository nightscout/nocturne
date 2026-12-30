using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Twiist.Configurations;
using Nocturne.Connectors.Twiist.Models;
using Nocturne.Connectors.Twiist.Services;
using Nocturne.Connectors.Twiist.Tests.Mappers;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.Twiist.Tests.Services;

public class TwiistConnectorServiceTests
{
    private const string PwdId = "7c4a6533-b8db-4cc4-823e-6ac9c99e07e5";

    [Fact]
    public async Task SyncDataAsync_AutoDiscoversSinglePatient_FetchesThatPackage()
    {
        var overviews = new List<TwiistOverview> { new() { PwdId = PwdId, PwdNickname = "Pat" } };
        var fixture = new ServiceFixture(responses: new()
        {
            [TwiistConstants.OverviewsPath] = Json(overviews),
            ["/package"] = Json(new TwiistPackage { PwdId = PwdId, Status = new TwiistStatus() })
        });

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        // The package was fetched for the auto-discovered id, not an empty path.
        fixture.RequestedPaths.Should().Contain(p => p.Contains($"/pwd/{PwdId}/package"));
    }

    [Theory]
    [InlineData("", ConnectorSyncReason.OtherPersonListed)]
    [InlineData(PwdId, null)]
    public async Task SyncDataAsync_WhenTheAccountFollowsAnotherPerson_ReadsNothingUnlessTheSettingsNameThem(
        string patientId, ConnectorSyncReason? expected)
    {
        var store = new InMemoryConnectorStateStore();
        store.Vendor[FollowedPerson.VendorStateKey] =
            JsonSerializer.SerializeToNode(new FollowedPerson(new ListedPerson("someone-else", "Ann"), null))!;
        var fixture = new ServiceFixture(
            responses: new()
            {
                [TwiistConstants.OverviewsPath] = Json(new List<TwiistOverview> { new() { PwdId = PwdId, PwdNickname = "Pat" } }),
                ["/package"] = Json(new TwiistPackage { PwdId = PwdId, Status = new TwiistStatus() }),
            },
            patientId: patientId,
            publisher: new StoringConnectorPublisher(store));

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Reason.Should().Be(expected);
        fixture.RequestedPaths.Any(p => p.Contains("/package")).Should().Be(expected is null);
    }

    [Theory]
    [InlineData("[]", ConnectorSyncReason.TwiistFollowsNobody, "not following anyone")]
    [InlineData("null", ConnectorSyncReason.TwiistFollowsNobody, "not following anyone")]
    [InlineData("""[{"pwdId":null,"pwdNickname":"Sam"}]""", ConnectorSyncReason.FetchFailed, "no shared patient id")]
    public async Task SyncDataAsync_NobodyToRead_ReportsUnhealthyWithGuidance(
        string overviews, ConnectorSyncReason expected, string guidance)
    {
        var fixture = new ServiceFixture(responses: new()
        {
            [TwiistConstants.OverviewsPath] = FakeHttpHandler.Json(overviews)
        });

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain(guidance);
        result.Reason.Should().Be(expected);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, ConnectorSyncReason.FetchFailed)]
    [InlineData(HttpStatusCode.Forbidden, ConnectorSyncReason.AccessRefused)]
    public async Task SyncDataAsync_OverviewsRefused_ReportsFailureWithoutCredentialWording(
        HttpStatusCode status, ConnectorSyncReason expected)
    {
        // The overviews call failed after a sign-in Twiist accepted, so the
        // error must not send the tenant to re-enter a working password.
        var fixture = new ServiceFixture(responses: new()
        {
            [TwiistConstants.OverviewsPath] = new HttpResponseMessage(status)
        });

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle()
            .Which.Should().NotContain("password").And.NotContain("email");
        result.Reason.Should().Be(expected);
    }

    /// <summary>Which of the two to read is unknown, also when Twiist gives the id of only one.</summary>
    [Fact]
    public async Task SyncDataAsync_ASecondPersonHasNoId_ReadsNobody()
    {
        var fixture = new ServiceFixture(responses: new()
        {
            [TwiistConstants.OverviewsPath] = Json(new List<TwiistOverview>
            {
                new() { PwdId = PwdId, PwdNickname = "Pat" }, new() { PwdNickname = "Sam" },
            }),
            ["/package"] = Json(new TwiistPackage { PwdId = PwdId, Status = new TwiistStatus() })
        });

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Reason.Should().Be(ConnectorSyncReason.TwiistFollowsSeveral);
        fixture.RequestedPaths.Should().NotContain(p => p.Contains("/package"));
    }

    [Fact]
    public async Task SyncDataAsync_TheOnePersonIsListedTwice_ReadsThatPerson()
    {
        var pat = new TwiistOverview { PwdId = PwdId, PwdNickname = "Pat" };
        var fixture = new ServiceFixture(responses: new()
        {
            [TwiistConstants.OverviewsPath] = Json(new List<TwiistOverview> { pat, pat }),
            ["/package"] = Json(new TwiistPackage { PwdId = PwdId, Status = new TwiistStatus() })
        });

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        fixture.RequestedPaths.Should().Contain(p => p.Contains($"/pwd/{PwdId}/package"));
    }

    [Fact]
    public async Task SyncDataAsync_MultipleFollowedPatients_NamesNobodyInTheErrorOrTheLog()
    {
        var overviews = new List<TwiistOverview>
        {
            new() { PwdId = PwdId, PwdNickname = "Nickname-A" },
            new() { PwdId = "11111111-2222-3333-4444-555555555555", PwdNickname = "Nickname-B" },
            new() { PwdId = "22222222-2222-3333-4444-555555555555" }
        };
        var logger = new ListLogger<TwiistConnectorService>();
        var fixture = new ServiceFixture(responses: new()
        {
            [TwiistConstants.OverviewsPath] = Json(overviews)
        }, logger: logger);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle()
            .Which.Should().Contain("follows 3 people");
        result.Reason.Should().Be(ConnectorSyncReason.TwiistFollowsSeveral);
        logger.Text.Should().NotBeEmpty();
        result.Errors.Concat(logger.Text).Should().OnlyContain(text =>
            overviews.All(o => !text.Contains(o.PwdId!) && (o.PwdNickname == null || !text.Contains(o.PwdNickname))));
    }

    [Fact]
    public async Task SyncDataAsync_ReadsTheVendorsListOfFollowedPeople()
    {
        var fixture = new ServiceFixture(responses: new()
        {
            [TwiistConstants.OverviewsPath] = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$"""[{"pwdId":"{{PwdId.ToUpperInvariant()}}","pwdNickname":"Pat"}]""",
                    Encoding.UTF8, "application/json")
            },
            ["/package"] = Json(new TwiistPackage { PwdId = PwdId, Status = new TwiistStatus() })
        });

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        fixture.RequestedPaths.Should().HaveCount(2).And.Contain(p => p.EndsWith($"/pwd/{PwdId}/package"));
        fixture.Authorizations.Should().OnlyContain(a => a == "Bearer valid-token");
    }

    [Fact]
    public async Task SyncDataAsync_ConfiguredPatientId_SkipsOverviewDiscovery()
    {
        var fixture = new ServiceFixture(
            responses: new()
            {
                ["/package"] = Json(new TwiistPackage { PwdId = PwdId, Status = new TwiistStatus() })
            },
            patientId: PwdId);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        fixture.RequestedPaths.Should().NotContain(p => p.Contains(TwiistConstants.OverviewsPath));
        fixture.RequestedPaths.Should().Contain(p => p.Contains($"/pwd/{PwdId}/package"));
    }

    [Fact]
    public async Task SyncDataAsync_NarrowedRequest_SyncsOnlyTheRequestedType()
    {
        var fixture = new ServiceFixture(
            responses: new()
            {
                ["/package"] = Json(new TwiistPackage { PwdId = PwdId, Status = new TwiistStatus() })
            },
            patientId: PwdId);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.CarbIntake] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        // ItemsSynced carries a key per type the run looked at, so the untouched three must be absent.
        result.ItemsSynced.Keys.Should().Equal(SyncDataType.CarbIntake);
    }

    [Fact]
    public async Task SyncDataAsync_UnfilteredRequest_SyncsEveryEnabledType()
    {
        var fixture = new ServiceFixture(
            responses: new()
            {
                ["/package"] = Json(new TwiistPackage { PwdId = PwdId, Status = new TwiistStatus() })
            },
            patientId: PwdId);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest(), fixture.Config, CancellationToken.None);

        // Glucose is absent from an empty package either way: it bails before publishing when the
        // blob decodes to nothing, so it cannot tell a narrowed run from an unfiltered one.
        result.ItemsSynced.Keys.Should().Contain(
            [SyncDataType.Boluses, SyncDataType.CarbIntake, SyncDataType.TempBasals]);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, """{"message":"Validation failed (uuid v 4 is expected)"}""",
        ConnectorSyncReason.FetchFailed)]
    [InlineData(HttpStatusCode.Forbidden, "{}", ConnectorSyncReason.AccessRefused)]
    [InlineData(HttpStatusCode.OK, $$"""{"pwdId":"{{PwdId}}","status":null}""", ConnectorSyncReason.FetchFailed)]
    public async Task SyncDataAsync_NoPackage_ReportsUnhealthyWithItsCause(
        HttpStatusCode status, string body, ConnectorSyncReason expected)
    {
        var overviews = new List<TwiistOverview> { new() { PwdId = PwdId, PwdNickname = "Pat" } };
        var fixture = new ServiceFixture(responses: new()
        {
            [TwiistConstants.OverviewsPath] = Json(overviews),
            ["/package"] = FakeHttpHandler.Json(body, status)
        });

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain("no data");
        result.Reason.Should().Be(expected);
    }

    [Fact]
    public async Task SyncDataAsync_PackageRequestTimesOut_IsAFailedRunNotACancelledOne()
    {
        var fixture = new ServiceFixture(
            responses: new(), patientId: PwdId, timesOutOn: "/package");

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain("timed out");
        fixture.RequestedPaths.Should().HaveCountGreaterThan(1, "a timeout is retried before the run gives up");
    }

    [Fact]
    public async Task SyncDataAsync_CancelledRun_PropagatesTheCancellationRatherThanFailing()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = new ServiceFixture(
            responses: new(), patientId: PwdId, timesOutOn: "/package", cancellation: cancellation);

        var run = () => fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, cancellation.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task SyncDataAsync_SecondSyncOfTheSamePackage_StoresNoNewRow()
    {
        var at = new DateTime(2026, 6, 16, 22, 42, 0, DateTimeKind.Utc);
        var store = new StoringConnectorPublisher();
        var package = new TwiistPackage
        {
            PwdId = PwdId,
            Status = new TwiistStatus
            {
                Summary = new TwiistSummary { LastGlucoseTrend = "Flat" },
                Details = new TwiistDetails { BasalRateUnitsPerHour = "0.4" },
                GlucoseHistory = new TwiistRawBlob { Data = GlucoseBlob((at, 120), (at.AddMinutes(5), 124)) },
                InsulinDelivery = new TwiistRawBlob { Data = TwiistTempBasalMapperTests.BuildBlob((at, at.AddMinutes(5), 0.5)) },
                InsulinHistory =
                [
                    new() { Identifier = "dose-1", DoseType = "Bolus", StartDate = at, Value = 1.5m },
                    new() { DoseType = "Suspend", StartDate = at.AddMinutes(30) },
                    new() { DoseType = "Resume", StartDate = at.AddMinutes(50) },
                ],
                MealHistory = [new TwiistMeal { StartDate = at, Grams = 30m }],
            },
        };
        var fixture = new ServiceFixture(
            responses: new() { ["/package"] = Json(package) }, patientId: PwdId, publisher: store);
        var request = new SyncRequest
        {
            DataTypes = [SyncDataType.Glucose, SyncDataType.Boluses, SyncDataType.CarbIntake, SyncDataType.TempBasals],
        };

        await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);
        var stored = store.Stored.Keys.ToList();
        var offered = store.Offered;
        await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);

        stored.Select(k => k.Type).Distinct().Should().BeEquivalentTo(
            [nameof(SensorGlucose), nameof(Bolus), nameof(CarbIntake), nameof(TempBasal)]);
        stored.Should().HaveCount(2 + 1 + 1 + 2);
        store.Offered.Should().BeEquivalentTo(offered.ToDictionary(o => o.Key, o => o.Value * 2));
        store.Unkeyed.Should().BeEmpty();
        store.Stored.Keys.Should().BeEquivalentTo(stored);
    }

    [Fact]
    public async Task SyncDataAsync_TwoMealsWithOneStart_AreBothStored_AndTheStoredOneKeepsItsId()
    {
        var at = new DateTime(2026, 6, 16, 22, 35, 0, DateTimeKind.Utc);
        var first = new TwiistMeal { StartDate = at, AddedDate = at.AddMinutes(1), Grams = 30m };
        var second = new TwiistMeal { StartDate = at, AddedDate = at.AddMinutes(9), Grams = 15m };
        var store = new StoringConnectorPublisher();

        async Task<IReadOnlyList<(string Id, double Carbs)>> SyncAsync(params TwiistMeal[] meals)
        {
            var package = new TwiistPackage { PwdId = PwdId, Status = new TwiistStatus { MealHistory = [.. meals] } };
            var fixture = new ServiceFixture(
                responses: new() { ["/package"] = Json(package) }, patientId: PwdId, publisher: store);
            await fixture.Service.SyncDataAsync(
                new SyncRequest { DataTypes = [SyncDataType.CarbIntake] }, fixture.Config, CancellationToken.None);
            return [.. store.Stored.Select(row => (row.Key.Key, ((CarbIntake)row.Value).Carbs)).OrderBy(row => row.Key)];
        }

        (await SyncAsync(first)).Should().Equal(("twiist_meal_1781649300000", 30));

        (string, double)[] both = [("twiist_meal_1781649300000", 30), ("twiist_meal_1781649300000_2", 15)];
        (await SyncAsync(second, first)).Should().Equal(both);
        (await SyncAsync(first, second)).Should().Equal(both);
    }

    [Fact]
    public async Task SyncDataAsync_ASecondMealEnteredEarlierThanTheStoredOne_IsStoredBesideIt()
    {
        var at = new DateTime(2026, 6, 16, 22, 35, 0, DateTimeKind.Utc);
        var stored = new TwiistMeal { StartDate = at, AddedDate = at.AddMinutes(9), Grams = 15m };
        var late = new TwiistMeal { StartDate = at, AddedDate = at.AddMinutes(1), Grams = 30m };
        var store = new StoringConnectorPublisher();
        foreach (List<TwiistMeal> meals in new List<TwiistMeal>[] { [stored], [stored, late] })
        {
            var package = new TwiistPackage { PwdId = PwdId, Status = new TwiistStatus { MealHistory = meals } };
            var fixture = new ServiceFixture(
                responses: new() { ["/package"] = Json(package) }, patientId: PwdId, publisher: store);
            await fixture.Service.SyncDataAsync(
                new SyncRequest { DataTypes = [SyncDataType.CarbIntake] }, fixture.Config, CancellationToken.None);
        }

        store.Stored.Values.OfType<CarbIntake>().Select(meal => meal.Carbs).Should().BeEquivalentTo([15.0, 30.0]);
    }

    [Fact]
    public async Task SyncDataAsync_ABolusWithNoAmountStandsUntilASyncReadsIt()
    {
        var at = new DateTime(2026, 6, 16, 22, 35, 0, DateTimeKind.Utc);
        var store = new StoringConnectorPublisher();
        async Task<SyncResult> SyncAsync(decimal? units, SyncDataType type)
        {
            var package = new TwiistPackage
            {
                PwdId = PwdId,
                Status = new TwiistStatus
                {
                    InsulinHistory = [new() { Identifier = "dose-1", DoseType = "Bolus", StartDate = at, EndDate = at.AddMinutes(2), Value = units }],
                },
            };
            var fixture = new ServiceFixture(responses: new() { ["/package"] = Json(package) }, patientId: PwdId, publisher: store);
            return await fixture.Service.SyncDataAsync(new SyncRequest { DataTypes = [type] }, fixture.Config, CancellationToken.None);
        }

        (await SyncAsync(null, SyncDataType.Boluses)).DosesUnreadable.Should().Be(1);
        var standing = store.Unread.Standing.Values.Should().ContainSingle().Subject;
        (standing.Kind, standing.Key, standing.At).Should().Be((UnreadRecordKind.Insulin, "bolus:dose-1", at));

        await SyncAsync(0, SyncDataType.CarbIntake);
        store.Unread.Standing.Should().ContainSingle("a sync without boluses reads none");

        await SyncAsync(0, SyncDataType.Boluses);
        store.Unread.Standing.Should().BeEmpty();
    }

    private static readonly DateTime Day = new(2026, 6, 16, 0, 0, 0, DateTimeKind.Utc);

    private static TwiistMeal? Meal(double hour, int? grams, double? addedHour = null) =>
        new() { StartDate = Day.AddHours(hour), AddedDate = Day.AddHours(addedHour ?? hour).AddMinutes(1), Grams = grams };

    private static TwiistInsulinDose? Dose(double hour, string? id, string? type = "Bolus") =>
        new() { StartDate = Day.AddHours(hour), Identifier = id, DoseType = type, Value = 1m };

    private static async Task SyncHistoryAsync(
        StoringConnectorPublisher store, TwiistMeal?[] meals, TwiistInsulinDose?[] doses, string patientId = PwdId)
    {
        var package = new TwiistPackage
        {
            PwdId = PwdId,
            Status = new TwiistStatus { MealHistory = [.. meals.Select(meal => meal!)], InsulinHistory = [.. doses.Select(dose => dose!)] },
        };
        var fixture = new ServiceFixture(responses: new() { ["/package"] = Json(package) }, patientId: patientId, publisher: store);
        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake] }, fixture.Config, CancellationToken.None);
        result.Success.Should().Be(!store.FailDoses, string.Join("; ", result.Errors));
    }

    /// <summary>The meals left after a second package, as hours and grams.</summary>
    private static async Task<IEnumerable<(double Hour, double Carbs)>> MealsAfterAsync(
        TwiistMeal?[] first, TwiistMeal?[] second, params TwiistInsulinDose?[] doses)
    {
        var store = new StoringConnectorPublisher();
        await SyncHistoryAsync(store, first, []);
        await SyncHistoryAsync(store, second, doses);
        return store.Stored.Values.OfType<CarbIntake>().Select(meal => ((meal.Timestamp - Day).TotalHours, meal.Carbs)).Order();
    }

    [Fact]
    public async Task SyncDataAsync_AMealMovedInTwiist_CountsOnce() =>
        (await MealsAfterAsync([Meal(8, 20), Meal(12, 45)], [Meal(8, 20), Meal(12.5, 45, addedHour: 12)]))
            .Should().Equal((8, 20), (12.5, 45));

    [Fact]
    public async Task SyncDataAsync_TheNewestMealMovedEarlier_CountsOnce() =>
        (await MealsAfterAsync([Meal(8, 20), Meal(12, 45)], [Meal(8, 20), Meal(11.5, 45, addedHour: 12)]))
            .Should().Equal((8, 20), (11.5, 45));

    /// <summary>A newer dose shows that the package is newer than the meal.</summary>
    [Fact]
    public async Task SyncDataAsync_TheNewestMealDeleted_IsDeletedOnceADoseFollows()
    {
        (await MealsAfterAsync([Meal(8, 20), Meal(12, 45)], [Meal(8, 20)], Dose(11, "a"))).Should().Equal((8, 20), (12, 45));
        (await MealsAfterAsync([Meal(8, 20), Meal(12, 45)], [Meal(8, 20)], Dose(13, "a"))).Should().Equal((8, 20));
    }

    /// <summary>The package can have let go of a meal by the time it was entered at, which is before the time it starts at.</summary>
    [Fact]
    public async Task SyncDataAsync_AMealSoonAfterTheOldestOfThePackage_Stays() =>
        (await MealsAfterAsync([Meal(12, 20), Meal(12.5, 45, addedHour: 11.8)], [Meal(12, 20), Meal(18, 60)]))
            .Should().Equal((12, 20), (12.5, 45), (18, 60));

    [Fact]
    public async Task SyncDataAsync_AMealDeletedInTwiist_IsDeleted() =>
        (await MealsAfterAsync([Meal(8, 20), Meal(12, 45), Meal(18, 60)], [Meal(8, 20), Meal(18, 60)]))
            .Should().Equal((8, 20), (18, 60));

    [Fact]
    public async Task SyncDataAsync_OneOfTwoMealsOfOneStartDeleted_LeavesTheOther() =>
        (await MealsAfterAsync([Meal(8, 20), Meal(12, 45), Meal(12, 10, 13)], [Meal(8, 20), Meal(12, 10, 13)]))
            .Should().Equal((8, 20), (12, 10));

    [Fact]
    public async Task SyncDataAsync_AMealChangedToNothing_IsDeleted() =>
        (await MealsAfterAsync([Meal(8, 20), Meal(12, 45)], [Meal(8, 20), Meal(12, 0)]))
            .Should().Equal((8, 20));

    /// <summary>The package reaches back to its own first meal, and its last can be one that is older than what is stored.</summary>
    [Fact]
    public async Task SyncDataAsync_MealsOutsideThePackage_Stay()
    {
        var store = new StoringConnectorPublisher();
        await SyncHistoryAsync(store, [Meal(8, 20), Meal(12, 45), Meal(18, 60)], []);
        await SyncHistoryAsync(store, [Meal(12, 45)], []);
        await SyncHistoryAsync(store, [], []);

        store.StoredCount.Should().Be(3);
    }

    /// <summary>A meal entered in the evening for the morning says nothing of the meals between, which can be too old for the package.</summary>
    [Fact]
    public async Task SyncDataAsync_AMealEnteredLate_DoesNotReachBackPastTheOthers() =>
        (await MealsAfterAsync([Meal(10, 30), Meal(18, 60)], [Meal(8, 20, addedHour: 19), Meal(18, 60)]))
            .Should().Equal((8, 20), (10, 30), (18, 60));

    public static TheoryData<TwiistMeal?> UnreadableMeals => [null, Meal(12, null), new TwiistMeal { Grams = 45 }];

    [Theory]
    [MemberData(nameof(UnreadableMeals))]
    public async Task SyncDataAsync_AMealThatCannotBeRead_IsNotTakenForDeleted(TwiistMeal? unreadable) =>
        (await MealsAfterAsync([Meal(8, 20), Meal(12, 45), Meal(18, 60)], [Meal(8, 20), unreadable, Meal(18, 60)]))
            .Should().Contain((12, 45));

    [Fact]
    public async Task SyncDataAsync_ThePackageOfAnotherPerson_DeletesNothing()
    {
        var store = new StoringConnectorPublisher();
        await SyncHistoryAsync(store, [Meal(8, 20), Meal(12, 45)], [Dose(8, "a"), Dose(12, "b"), Dose(18, "c")]);
        for (var i = 0; i < 2; i++)
            await SyncHistoryAsync(store, [Meal(7, 5), Meal(19, 5)], [Dose(7, "x"), Dose(19, "y")], patientId: "other");

        store.StoredCount.Should().Be(5 + 4);
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheStoreTakesNoDose_DeletesNone()
    {
        var store = new StoringConnectorPublisher();
        await SyncHistoryAsync(store, [Meal(8, 20), Meal(12, 45)], [Dose(8, "a"), Dose(12, "b"), Dose(18, "c")]);
        store.FailDoses = true;
        await SyncHistoryAsync(store, [Meal(8, 20), Meal(12.5, 45)], [Dose(8, "a"), Dose(18, "c")]);

        store.StoredCount.Should().Be(5);
    }

    private static async Task<IEnumerable<string>> BolusesAfterAsync(TwiistInsulinDose?[] second, Action<Bolus>? edit = null)
    {
        var store = new StoringConnectorPublisher();
        await SyncHistoryAsync(store, [], [Dose(6, "a"), Dose(8, "b"), Dose(12, "c"), Dose(18, "d")]);
        foreach (var bolus in store.Stored.Values.OfType<Bolus>())
            edit?.Invoke(bolus);
        await SyncHistoryAsync(store, [], second);
        return store.Stored.Values.OfType<Bolus>().Select(bolus => bolus.LegacyId!["twiist_bolus_".Length..]).Order();
    }

    /// <summary>The history can reach further back for a suspension than for boluses, but always up to its last dose.</summary>
    [Fact]
    public async Task SyncDataAsync_ABolusDeletedInTwiist_IsDeleted_AndOneOlderThanItsBolusesStays()
    {
        (await BolusesAfterAsync([Dose(5, null, "Suspend"), Dose(8, "b"), Dose(18, "d")])).Should().Equal("a", "b", "d");
        (await BolusesAfterAsync([Dose(8, "b"), Dose(12, "c"), Dose(19, null, "Suspend")])).Should().Equal("a", "b", "c");
        (await BolusesAfterAsync([Dose(8, "b"), Dose(12, "c")])).Should().Equal("a", "b", "c", "d");
    }

    [Fact]
    public async Task SyncDataAsync_ABolusAPersonEdited_StaysWhenItIsDeletedInTwiist() =>
        (await BolusesAfterAsync([Dose(8, "b"), Dose(18, "d")], bolus => bolus.EditedFields = [nameof(Bolus.Insulin)]))
            .Should().Equal("a", "b", "c", "d");

    public static TheoryData<TwiistInsulinDose?> UnreadableDoses =>
        [null, Dose(12, "c", type: null), new TwiistInsulinDose { DoseType = "Bolus", Identifier = "c", Value = 1 }];

    [Theory]
    [MemberData(nameof(UnreadableDoses))]
    public async Task SyncDataAsync_ADoseThatCannotBeRead_IsNotTakenForDeleted(TwiistInsulinDose? unreadable) =>
        (await BolusesAfterAsync([Dose(8, "b"), unreadable, Dose(18, "d")])).Should().Contain("c");

    private static TwiistInsulinDose Unnamed(double hour, decimal? units, int seconds = 0) =>
        new() { StartDate = Day.AddHours(hour), EndDate = Day.AddHours(hour).AddSeconds(seconds), DoseType = "Bolus", Value = units };

    private static async Task<IEnumerable<(double Hour, double Units)>> UnnamedBolusesAfterAsync(params TwiistInsulinDose?[][] packages)
    {
        var store = new StoringConnectorPublisher();
        foreach (var doses in packages)
            await SyncHistoryAsync(store, [], doses);
        return store.Stored.Values.OfType<Bolus>().Select(bolus => ((bolus.Timestamp - Day).TotalHours, bolus.Insulin)).Order();
    }

    [Fact]
    public async Task SyncDataAsync_TwoBolusesOfOneStartWithoutIdentifier_AreBothStored_InAnyOrder() =>
        (await UnnamedBolusesAfterAsync(
                [Unnamed(8, 1), Unnamed(12, 4, 9)],
                [Unnamed(8, 1), Unnamed(12, 4, 9), Unnamed(12, 2, 3)],
                [Unnamed(8, 1), Unnamed(12, 2, 3), Unnamed(12, 4, 9)]))
            .Should().Equal((8, 1), (12, 2), (12, 4));

    [Fact]
    public async Task SyncDataAsync_OneOfTwoBolusesOfOneStartDeleted_LeavesTheOther() =>
        (await UnnamedBolusesAfterAsync(
                [Unnamed(8, 1), Unnamed(12, 4), Unnamed(12, 2, 3), Unnamed(18, 1)],
                [Unnamed(8, 1), Unnamed(12, 2, 3), Unnamed(18, 1)]))
            .Should().Equal((8, 1), (12, 2), (18, 1));

    /// <summary>Any stored bolus of its start time can be the one that gives no amount.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task SyncDataAsync_ABolusWithoutIdentifierOrAmount_IsNotTakenForDeleted(int? units) =>
        (await UnnamedBolusesAfterAsync(
                [Unnamed(8, 1), Unnamed(12, 4), Unnamed(12, 2, 3), Unnamed(18, 1)],
                [Unnamed(8, 1), Unnamed(12, 2, 3), Unnamed(12, units, 9), Unnamed(18, 1)]))
            .Should().Equal((8, 1), (12, 2), (12, 4), (18, 1));

    /// <summary>A dose with no identifier that now gives nothing can be another one of its start time.</summary>
    [Theory]
    [InlineData("dose-1", 2, 2.0)]
    [InlineData("dose-1", 0, null)]
    [InlineData(null, 2, 2.0)]
    [InlineData(null, 0, 5.0)]
    public async Task SyncDataAsync_ADoseAndAMealWithALaterAmount_AreCorrected(string? identifier, int later, double? insulin)
    {
        var at = new DateTime(2026, 6, 16, 22, 35, 0, DateTimeKind.Utc);
        var store = new StoringConnectorPublisher();
        foreach (var (units, meals) in new[] { (5m, new[] { 30m, 15m }), (later, [30m, 20m]) })
        {
            var package = new TwiistPackage
            {
                PwdId = PwdId,
                Status = new TwiistStatus
                {
                    InsulinHistory = [new() { Identifier = identifier, DoseType = "Bolus", StartDate = at, Value = units }],
                    MealHistory =
                    [
                        new() { StartDate = at, AddedDate = at, Grams = meals[0] },
                        new() { StartDate = at, AddedDate = at.AddMinutes(1), Grams = meals[1] },
                        new() { StartDate = at.AddHours(1), Grams = meals[1] },
                    ],
                },
            };
            var fixture = new ServiceFixture(
                responses: new() { ["/package"] = Json(package) }, patientId: PwdId, publisher: store);
            await fixture.Service.SyncDataAsync(
                new SyncRequest { DataTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake] },
                fixture.Config, CancellationToken.None);
        }

        store.Stored.Values.OfType<Bolus>().Select(b => b.Insulin).Should().Equal(insulin is { } left ? [left] : []);
        store.Stored.Values.OfType<CarbIntake>().OrderBy(c => c.Timestamp).ThenBy(c => c.LegacyId).Select(c => c.Carbs)
            .Should().Equal(30, 20, 20);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyncDataAsync_ReadsAnIntervalAgain_AndHandsItsRateToTheStoredOne(bool storeFails)
    {
        var at = new DateTime(2026, 6, 16, 22, 42, 0, DateTimeKind.Utc);
        var store = new StoringConnectorPublisher { FailCompletions = storeFails };
        var fixture = new ServiceFixture(
            responses: new()
            {
                ["/package"] = Json(new TwiistPackage
                {
                    PwdId = PwdId,
                    Status = new TwiistStatus
                    {
                        Details = new TwiistDetails { BasalRateUnitsPerHour = "0.4", ScheduledBasalRate = 9m },
                        InsulinDelivery = new TwiistRawBlob
                        {
                            Data = TwiistTempBasalMapperTests.BuildBlob((at, at.AddMinutes(5), -0.4)),
                        },
                    },
                }),
            },
            patientId: PwdId, publisher: store);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.TempBasals] }, fixture.Config, CancellationToken.None);

        store.TempBasalCompletions.Should().ContainSingle().Which.Should().ContainSingle()
            .Which.Should().Match<TempBasal>(basal => basal.Rate == 0 && basal.ScheduledRate == 0.4);
        store.TempBasalPublishes.Should().ContainSingle("a failed completion does not hold back the new intervals");
        store.SchedulesAsRead.Should().Equal(true);
        result.Success.Should().Be(!storeFails);
    }

    [Fact]
    public async Task SyncDataAsync_AResumeWithoutItsSuspend_IsHandedToTheStoredSuspension_WhichIsNotReconciled()
    {
        var at = new DateTime(2026, 6, 16, 22, 42, 0, DateTimeKind.Utc);
        var store = new StoringConnectorPublisher();
        var fixture = new ServiceFixture(
            responses: new()
            {
                ["/package"] = Json(new TwiistPackage
                {
                    PwdId = PwdId,
                    Status = new TwiistStatus
                    {
                        InsulinDelivery = new TwiistRawBlob
                        {
                            Data = TwiistTempBasalMapperTests.BuildBlob((at, at.AddMinutes(5), 0.5)),
                        },
                        InsulinHistory = [new() { DoseType = "Resume", StartDate = at.AddMinutes(20) }],
                    },
                }),
            },
            patientId: PwdId, publisher: store);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.TempBasals] }, fixture.Config, CancellationToken.None);

        store.Resumes.Should().Equal(at.AddMinutes(20));
        var positionOf = store.PositionReaders.Should().ContainSingle().Subject!;
        positionOf($"twiist_suspend_{at.AddMinutes(10).Ticks}").Should().NotBeNull();
        var interval = store.Stored.Keys.Should().ContainSingle(key => key.Type == nameof(TempBasal)).Subject.Key;
        positionOf(interval).Should().NotBeNull("a stored interval older than the blob is kept");
    }

    [Fact]
    public async Task SyncDataAsync_WithoutTheScheduledRate_DoesNotTakeTheOtherField()
    {
        var at = new DateTime(2026, 6, 16, 22, 42, 0, DateTimeKind.Utc);
        var store = new StoringConnectorPublisher();
        var fixture = new ServiceFixture(
            responses: new()
            {
                ["/package"] = Json(new TwiistPackage
                {
                    PwdId = PwdId,
                    Status = new TwiistStatus
                    {
                        Details = new TwiistDetails { ScheduledBasalRate = 0.4m },
                        InsulinDelivery = new TwiistRawBlob
                        {
                            Data = TwiistTempBasalMapperTests.BuildBlob((at, at.AddMinutes(5), 0.5)),
                        },
                    },
                }),
            },
            patientId: PwdId, publisher: store);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.TempBasals] }, fixture.Config, CancellationToken.None);

        store.Stored.Values.OfType<TempBasal>().Should().ContainSingle().Which.Rate.Should().BeNull();
    }

    private const string InsulinHistory =
        """
        [
          { "identifier": "dose-1", "doseType": "Bolus", "startDate": "2026-06-16T22:40:00Z",
            "endDate": "2026-06-16T22:41:00Z", "value": 1.35, "valueUnit": "U" },
          { "doseType": "Suspend", "startDate": "2026-06-16T22:50:00Z" },
          { "doseType": "Resume", "startDate": "2026-06-16T23:05:00Z" }
        ]
        """;

    private const string MealHistory =
        """
        [{ "startDate": "2026-06-16T22:35:00Z", "addedDate": "2026-06-16T23:10:00Z", "grams": 12.5, "absorptionTimeSeconds": 10800 }]
        """;

    /// <summary>
    /// The blobs are raw deflate over little-endian records that count seconds from 2008-01-01 UTC.
    /// Glucose: 123.45 at 22:47, 110 at 22:42, 0 at 22:37 and 38 at 22:32, newest first.
    /// Insulin delivery: +0.97 U/h over the scheduled rate from 22:42 to 22:47.
    /// </summary>
    private static string PackageJson(
        string glucoseBlob = "e+K/Q8nSgIFhh98OpR9aDAw9vjuUGIAgwWeH0g0+BgYA",
        string deliveryBlob = "2+G3Q+mJ/w6lRAYA",
        string summary = """{ "lastGlucoseTrend": "DoubleDown" }""",
        string insulinHistory = InsulinHistory,
        string mealHistory = MealHistory) =>
        $$"""
        {
          "pwdId": "{{PwdId}}",
          "status": {
            "summary": {{summary}},
            "details": { "basalRate_UnitsPerHour": "0.4" },
            "glucoseHistory": { "data": "{{glucoseBlob}}" },
            "insulinDelivery": { "data": "{{deliveryBlob}}" },
            "insulinHistory": {{insulinHistory}},
            "mealHistory": {{mealHistory}}
          }
        }
        """;

    private static async Task<(SyncResult Result, IReadOnlyCollection<object> Stored)> SyncPackageAsync(
        params HttpResponseMessage[] answers)
    {
        var store = new StoringConnectorPublisher();
        var fixture = new ServiceFixture(responses: new(), patientId: PwdId, publisher: store, packageAnswers: answers);

        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), fixture.Config, CancellationToken.None);

        return (result, [.. store.Stored.Values]);
    }

    [Fact]
    public async Task SyncDataAsync_ReadsTheVendorsPackage()
    {
        var (result, stored) = await SyncPackageAsync(FakeHttpHandler.Json(PackageJson()));

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        var at = new DateTime(2026, 6, 16, 22, 42, 0, DateTimeKind.Utc);
        stored.OfType<SensorGlucose>().OrderBy(sg => sg.Mills).Select(sg => (sg.Timestamp, sg.Mgdl, sg.Direction))
            .Should().Equal(
                [
                    (at.AddMinutes(-10), 38, GlucoseDirection.None),
                    (at, 110, GlucoseDirection.None),
                    (at.AddMinutes(5), 123.45, GlucoseDirection.DoubleDown),
                ],
                "a record of 0 is no reading, and the trend belongs to the newest one");
        var bolus = stored.OfType<Bolus>().Should().ContainSingle().Subject;
        (bolus.LegacyId, bolus.Insulin).Should().Be(("twiist_bolus_dose-1", 1.35));
        var meal = stored.OfType<CarbIntake>().Should().ContainSingle().Subject;
        (meal.Timestamp, meal.Carbs, meal.AbsorptionTime).Should().Be((at.AddMinutes(-7), 12.5, 180));
        stored.OfType<TempBasal>().Should().HaveCount(2);
        var suspension = stored.OfType<TempBasal>().Single(t => t.Origin == TempBasalOrigin.Suspended);
        (suspension.StartTimestamp, suspension.EndTimestamp).Should().Be((at.AddMinutes(8), at.AddMinutes(23)));
        var basal = stored.OfType<TempBasal>().Single(t => t.Origin == TempBasalOrigin.Algorithm);
        basal.StartTimestamp.Should().Be(at).And.BeIn(DateTimeKind.Utc);
        basal.EndTimestamp.Should().Be(at.AddMinutes(5)).And.BeIn(DateTimeKind.Utc);
        basal.Rate.Should().BeApproximately(1.37, 0.0001);
    }

    [Fact]
    public async Task SyncDataAsync_AMealWithoutAStart_StandsWhenItWasEntered()
    {
        var (_, stored) = await SyncPackageAsync(FakeHttpHandler.Json(
            PackageJson(mealHistory: """[{ "addedDate": "2026-06-16T23:10:00Z", "grams": 20 }]""")));

        stored.OfType<CarbIntake>().Should().ContainSingle()
            .Which.Timestamp.Should().Be(new DateTime(2026, 6, 16, 23, 10, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task SyncDataAsync_ASuspensionWithAnOffset_IsStoredInUtc()
    {
        var (_, stored) = await SyncPackageAsync(FakeHttpHandler.Json(PackageJson(insulinHistory:
            """
            [
              { "doseType": "Suspend", "startDate": "2026-06-16T18:50:00-04:00" },
              { "doseType": "Resume", "startDate": "2026-06-16T19:05:00-04:00" }
            ]
            """)));

        var at = new DateTime(2026, 6, 16, 22, 50, 0, DateTimeKind.Utc);
        var suspension = stored.OfType<TempBasal>().Single(t => t.Origin == TempBasalOrigin.Suspended);
        suspension.StartTimestamp.Should().Be(at).And.BeIn(DateTimeKind.Utc);
        suspension.EndTimestamp.Should().Be(at.AddMinutes(15)).And.BeIn(DateTimeKind.Utc);
    }

    [Fact]
    public async Task SyncDataAsync_ASingleReading_IsStoredWithItsTrend()
    {
        var at = new DateTime(2026, 6, 16, 22, 42, 0, DateTimeKind.Utc);
        var (_, stored) = await SyncPackageAsync(FakeHttpHandler.Json(PackageJson(glucoseBlob: GlucoseBlob((at, 110)))));

        stored.OfType<SensorGlucose>().Select(sg => (sg.Timestamp, sg.Mgdl, sg.Direction))
            .Should().Equal((at, 110, GlucoseDirection.DoubleDown));
    }

    [Theory]
    [InlineData(0, """{ "lastGlucoseTrend": "NotComputable" }""", 0)]
    [InlineData(110, "null", 1)]
    public async Task SyncDataAsync_WithoutAUsableReadingOrASummary_StillStoresTheInsulinAndMeals(
        double mgdl, string summary, int readings)
    {
        var at = new DateTime(2026, 6, 16, 22, 42, 0, DateTimeKind.Utc);
        var (result, stored) = await SyncPackageAsync(FakeHttpHandler.Json(
            PackageJson(glucoseBlob: GlucoseBlob((at, mgdl)), summary: summary)));

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        stored.OfType<SensorGlucose>().Should().HaveCount(readings);
        stored.OfType<Bolus>().Should().ContainSingle();
        stored.OfType<CarbIntake>().Should().ContainSingle();
        stored.OfType<TempBasal>().Should().HaveCount(2);
    }

    /// <summary>Not base64, base64 that is no deflate, three bytes, a stream cut off before its first byte of data, and one cut off in a record.</summary>
    [Theory]
    [InlineData(true, "%%%")]
    [InlineData(true, "////")]
    [InlineData(true, "Y2RiBgA=")]
    [InlineData(true, "FZJZrqUgAAVFERRl")]
    [InlineData(true, "2+G3Q+mJ/w==")]
    [InlineData(false, "%%%")]
    [InlineData(false, "////")]
    [InlineData(false, "Y2RiBgA=")]
    [InlineData(false, "FZJZrqUgAAVFERRl")]
    [InlineData(false, "2+G3Q+mJ/w==")]
    public async Task SyncDataAsync_ABlobThatCannotBeRead_IsAFailedRead_AndCostsNoOtherPart(
        bool glucose, string blob)
    {
        var (result, stored) = await SyncPackageAsync(FakeHttpHandler.Json(
            glucose ? PackageJson(glucoseBlob: blob) : PackageJson(deliveryBlob: blob)));

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.AnswerUnreadable);
        result.Errors.Should().ContainSingle().Which.Should().Contain(glucose ? "Glucose" : "TempBasals");
        result.ItemsSynced.ContainsKey(SyncDataType.Glucose).Should().Be(!glucose);
        stored.OfType<SensorGlucose>().Should().HaveCount(glucose ? 0 : 3);
        stored.OfType<Bolus>().Should().ContainSingle();
        stored.OfType<CarbIntake>().Should().ContainSingle();
        stored.OfType<TempBasal>().Select(t => t.Origin).Should().BeEquivalentTo(
            glucose ? [TempBasalOrigin.Algorithm, TempBasalOrigin.Suspended] : new[] { TempBasalOrigin.Suspended });
    }

    [Theory]
    [InlineData("insulinHistory")]
    [InlineData("mealHistory")]
    public async Task SyncDataAsync_ANullRecord_IsPassedOver(string part)
    {
        var (result, stored) = await SyncPackageAsync(FakeHttpHandler.Json(
            PackageJson().Replace($"\"{part}\": [", $"\"{part}\": [ null,")));

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        stored.OfType<SensorGlucose>().Should().HaveCount(3);
        stored.OfType<Bolus>().Should().ContainSingle();
        stored.OfType<CarbIntake>().Should().ContainSingle();
        stored.OfType<TempBasal>().Should().HaveCount(2);
    }

    [Fact]
    public async Task SyncDataAsync_ANullAmongTheFollowedPeople_IsPassedOver()
    {
        var fixture = new ServiceFixture(responses: new()
        {
            [TwiistConstants.OverviewsPath] = Json(new List<TwiistOverview?> { null, new() { PwdId = PwdId } }),
            ["/package"] = Json(new TwiistPackage { PwdId = PwdId, Status = new TwiistStatus() }),
        });

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
    }

    /// <summary>The suspension that a resume could end is stored, and the delivery after it may be what cannot be read.</summary>
    [Theory]
    [InlineData("Y2RiBgA=", false)]
    [InlineData("", true)]
    public async Task SyncDataAsync_WhenTheDeliveryCannotBeRead_AResumeEndsNoStoredSuspension(string blob, bool ends)
    {
        var store = new StoringConnectorPublisher();
        var json = PackageJson(deliveryBlob: blob).Replace("\"doseType\": \"Resume\", \"startDate\": \"2026-06-16T23:05:00Z\"",
            "\"doseType\": \"Resume\", \"startDate\": \"2026-06-16T22:41:00Z\"");
        var fixture = new ServiceFixture(
            responses: new(), patientId: PwdId, publisher: store, packageAnswers: [FakeHttpHandler.Json(json)]);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.TempBasals] }, fixture.Config, CancellationToken.None);

        store.Resumes.Should().Equal(ends ? new DateTime(2026, 6, 16, 22, 41, 0, DateTimeKind.Utc) : null);
        store.Stored.Values.OfType<TempBasal>().Should().ContainSingle(t => t.Origin == TempBasalOrigin.Suspended);
    }

    [Fact]
    public async Task SyncDataAsync_ThePackageIsBusyOnce_AsksAgain()
    {
        var (result, stored) = await SyncPackageAsync(
            FakeHttpHandler.Json("{}", HttpStatusCode.ServiceUnavailable), FakeHttpHandler.Json(PackageJson()));

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        stored.OfType<Bolus>().Should().ContainSingle();
    }

    private static string GlucoseBlob(params (DateTime At, double Mgdl)[] readings)
    {
        var raw = new byte[readings.Length * 8];
        for (var i = 0; i < readings.Length; i++)
        {
            var span = raw.AsSpan(i * 8);
            BinaryPrimitives.WriteUInt32LittleEndian(span, (uint)(readings[i].At - TwiistConstants.BlobEpoch).TotalSeconds);
            BinaryPrimitives.WriteUInt32LittleEndian(span[4..], (uint)(readings[i].Mgdl * 100));
        }

        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionMode.Compress, leaveOpen: true))
            deflate.Write(raw, 0, raw.Length);
        return Convert.ToBase64String(output.ToArray());
    }

    private static HttpResponseMessage Json<T>(T content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(content), Encoding.UTF8, "application/json")
    };

    private sealed class FakeTwiistAuthTokenProvider(string? token) : TwiistAuthTokenProvider(
        new HttpClient(),
        new ConnectorTokenCache(TimeProvider.System),
        new ConnectorServerResolver<TwiistConnectorConfiguration>(null, null, null),
        ResolvedTenant.Accessor(),
        NullLogger<TwiistAuthTokenProvider>.Instance,
        Mock.Of<IRetryDelayStrategy>(),
        Mock.Of<IConnectorConfigurationService>(), timeProvider: TimeProvider.System)
    {
        protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
            TwiistConnectorConfiguration config, CancellationToken cancellationToken) =>
            Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>(
                token is null ? (null, DateTime.MinValue, null) : (token, DateTime.UtcNow.AddHours(1), null));
    }

    private sealed class ServiceFixture
    {
        public TwiistConnectorService Service { get; }
        public TwiistConnectorConfiguration Config { get; }
        public IReadOnlyList<string> RequestedPaths => [.. _handler.Requests.Select(r => r.Uri!.PathAndQuery)];

        public IReadOnlyList<string?> Authorizations => [.. _handler.Requests.Select(r => r.Authorization)];

        private readonly FakeHttpHandler _handler = new();

        public ServiceFixture(
            Dictionary<string, HttpResponseMessage> responses,
            string? token = "valid-token",
            string patientId = "",
            string? timesOutOn = null,
            CancellationTokenSource? cancellation = null,
            IConnectorPublisher? publisher = null,
            HttpResponseMessage[]? packageAnswers = null,
            ILogger<TwiistConnectorService>? logger = null)
        {
            Config = new TwiistConnectorConfiguration
            {
                Username = "follower@example.com",
                Password = "pw",
                PatientId = patientId
            };

            if (timesOutOn is not null)
                _handler.On(timesOutOn, _ =>
                {
                    cancellation?.Cancel();
                    throw new TaskCanceledException("The request timed out.");
                });
            if (packageAnswers is not null)
                _handler.On("/package", packageAnswers);
            foreach (var (path, response) in responses)
                _handler.On(path, response);

            var httpClient = new HttpClient(_handler);
            if (publisher is null)
            {
                var mock = new Mock<IConnectorPublisher>();
                mock.Setup(p => p.IsAvailable).Returns(true);
                publisher = mock.Object;
            }

            Service = new TwiistConnectorService(
                httpClient,
                new ConnectorServerResolver<TwiistConnectorConfiguration>(null, null, null),
                logger ?? NullLogger<TwiistConnectorService>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                new FakeTwiistAuthTokenProvider(token),
                Mock.Of<IConnectorConfigurationService>(),
                TimeProvider.System,
                publisher);
        }
    }
}
