using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Castle.DynamicProxy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Xunit;
using Xunit.Abstractions;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The Nightscout connector, publishing into the real store, against a Nightscout 15.0.8
/// (<see cref="FakeNightscoutTreatments"/>). An override is first imported by a ranged sync, as a
/// re-import does, with a recent treatment beside it so the open-ended sync after it crawls only the
/// last minutes and reconciles only the last day. A change to the old override then reaches the store
/// only through the read of open spans by id.
/// </summary>
[Collection(ApiIntegrationShards.Ten)]
[Trait("Category", "Integration")]
public class NightscoutConnectorFollowsEditsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly FakeNightscoutTreatments _upstream = new("15.0.8");
    private readonly InMemoryConnectorStateStore _state = new();
    private readonly RecordLookups _lookups = new();
    private bool _refusesBatches;
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow.AddDays(-3).AddMinutes(-Random.Shared.Next(0, 600));
    private readonly NightscoutConnectorConfiguration _config = new()
    {
        Url = $"https://{Guid.NewGuid():N}.nightscout.example",
        ApiSecret = "integration-secret-0001",
    };

    private AsyncServiceScope OpenScope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:nightscout-follows-edits");

    private async Task<SyncResult> SyncAsync(SyncRequest request)
    {
        await using var scope = OpenScope();
        var store = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>();

        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose).Returns(store.Glucose);
        publisher.Setup(p => p.Treatments).Returns(_refusesBatches
            ? new ProxyGenerator().CreateInterfaceProxyWithTarget(store.Treatments, new RefusesRecentBatches())
            : store.Treatments);
        publisher.Setup(p => p.Device).Returns(store.Device);
        publisher.Setup(p => p.Metadata).Returns(store.Metadata);
        publisher.Setup(p => p.State).Returns(_state);

        var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
        registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());

        var connector = new NightscoutConnectorService(
            new HttpClient(_upstream),
            Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
            NullLogger<NightscoutConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            registration.Object,
            _lookups,
            SettableTenantAccessor.Resolved(),
            TimeProvider.System,
            publisher.Object);
        return await connector.SyncDataAsync(request, _config, CancellationToken.None);
    }

    /// <summary>Imports what the upstream holds by a ranged sync from before <see cref="_started"/>, which reads no open spans.</summary>
    private async Task ImportAsync()
    {
        await CrawlAsync();
        _upstream.IdReads.Should().BeEmpty();
    }

    /// <summary>The types whose records a treatment holds, so no other collection is read.</summary>
    private static readonly IReadOnlyList<SyncDataType> TreatmentTypes = NightscoutTreatmentSwitches.All;

    private async Task CrawlAsync() =>
        (await SyncAsync(new SyncRequest
        {
            From = _started.UtcDateTime.AddHours(-1),
            To = DateTime.UtcNow,
            DataTypes = [.. TreatmentTypes],
        })).Success.Should().BeTrue();

    private async Task<SyncResult> CatchUpAsync()
    {
        var result = await SyncAsync(new SyncRequest { DataTypes = [.. TreatmentTypes] });
        result.Success.Should().BeTrue();
        return result;
    }

    private string AddCarbs(DateTimeOffset at)
    {
        var id = MongoObjectId.NewObjectId();
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = "Carb Correction";
            t["carbs"] = 12;
            t["enteredBy"] = "Loop";
        });
        return id;
    }

    private string AddRecentCarbs() => AddCarbs(DateTimeOffset.UtcNow.AddMinutes(-5));

    private static void Indefinite(JsonObject t)
    {
        t["eventType"] = "Temporary Override";
        t["enteredBy"] = "Loop";
        t["reason"] = "Pre-Meal";
        t["durationType"] = "indefinite";
    }

    private static void Ended(JsonObject t)
    {
        t.Remove("durationType");
        t["duration"] = 4320;
    }

    private string AddOverride()
    {
        var id = MongoObjectId.NewObjectId();
        _upstream.Add(id, _started, Indefinite);
        return id;
    }

    private Task<List<JsonObject>> ServedAtStartAsync() => ServedNearAsync(_started);

    /// <summary>Every treatment the v1 read serves within a second of <paramref name="at"/>.</summary>
    private async Task<List<JsonObject>> ServedNearAsync(DateTimeOffset at)
    {
        var from = at.AddSeconds(-1).UtcDateTime.ToString("o");
        var to = at.AddSeconds(1).UtcDateTime.ToString("o");
        var served = await AuthenticatedClient.GetFromJsonAsync<JsonArray>(
            $"/api/v1/treatments?count=50&find[created_at][$gte]={Uri.EscapeDataString(from)}&find[created_at][$lte]={Uri.EscapeDataString(to)}");
        return served!.Select(t => t!.AsObject()).ToList();
    }

    /// <summary>
    /// The only treatment the crawl reads again is the newest, which the store serves under an id of
    /// its own. The delete pass must still find the source's ids in what it served, or it has no
    /// treatment to prove the lookup with.
    /// </summary>
    [Fact]
    public async Task A_treatment_deleted_upstream_is_deleted_when_the_store_has_renamed_every_one_the_crawl_read()
    {
        var gone = DateTimeOffset.UtcNow.AddHours(-3);
        var goneId = AddCarbs(gone);
        AddRecentCarbs();
        await ImportAsync();
        (await ServedNearAsync(gone)).Should().ContainSingle();

        _upstream.Remove(goneId);
        await CatchUpAsync();

        (await ServedNearAsync(gone)).Should().BeEmpty();
    }

    /// <summary>A person signs in and moves the carbs stored under <paramref name="id"/>.</summary>
    private async Task MoveByPersonAsync(string id, TimeSpan by)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var row = await db.CarbIntakes.AsNoTracking().SingleAsync(c => c.LegacyId == id);
        using var client = await SignedInAsync();
        var response = await client.PutAsJsonAsync(
            $"/api/v4/nutrition/carbs/{row.Id}", new { timestamp = row.Timestamp + by, carbs = row.Carbs });
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task<HttpClient> SignedInAsync()
    {
        var handler = new HttpClientHandler();
        handler.CookieContainer.Add(Fixture.CookieOrigin, new System.Net.Cookie(
            ".Nocturne.AccessToken", await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId)));
        return Fixture.CreateHttpClient(handler);
    }

    private async Task<bool> HoldsCarbsAsync(string id)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.CarbIntakes.AnyAsync(c => c.LegacyId == id);
    }

    [Theory]
    [InlineData(-10)]
    [InlineData(10)]
    public async Task A_treatment_deleted_upstream_is_deleted_whatever_time_a_person_gave_it(int days)
    {
        var goneId = AddCarbs(DateTimeOffset.UtcNow.AddHours(-3));
        var keptId = AddCarbs(DateTimeOffset.UtcNow.AddHours(-2));
        AddRecentCarbs();
        await ImportAsync();
        await MoveByPersonAsync(goneId, TimeSpan.FromDays(days));
        await MoveByPersonAsync(keptId, TimeSpan.FromDays(days));

        _upstream.Remove(goneId);
        await CatchUpAsync();

        (await HoldsCarbsAsync(goneId)).Should().BeFalse();
        (await HoldsCarbsAsync(keptId)).Should().BeTrue();
    }

    /// <summary>
    /// A person corrects the times of treatments of days ago after their import. The source still holds them, under ids
    /// that a find on 15.0.8 cannot reach, and they do not count as missing beside one that is.
    /// </summary>
    [Fact]
    public async Task Treatments_from_before_the_window_a_person_moved_stay_and_do_not_stop_a_delete()
    {
        var old = Enumerable.Range(0, 4).Select(i =>
        {
            var id = MongoObjectId.NewObjectId();
            _upstream.Add(id, _started.AddMinutes(i), t => (t["eventType"], t["carbs"]) = ("Carb Correction", 12), asObjectId: false);
            return id;
        }).ToList();
        var goneId = AddCarbs(DateTimeOffset.UtcNow.AddHours(-3));
        AddRecentCarbs();
        await ImportAsync();
        foreach (var id in old)
            await MoveByPersonAsync(id, TimeSpan.FromHours(3));

        _upstream.Remove(goneId);
        await CatchUpAsync();

        (await HoldsCarbsAsync(goneId)).Should().BeFalse();
        foreach (var id in old)
            (await HoldsCarbsAsync(id)).Should().BeTrue();
    }

    /// <summary>
    /// The newest treatment is the canary and is looked up once, by its <c>_id</c> as the source served
    /// it. One the source served is never looked up as missing, whichever id the store has since given
    /// it. Only the treatment the source deleted is, by each field it can be found under, near its stored time and
    /// then at any date.
    /// </summary>
    [Fact]
    public async Task A_treatment_the_source_served_is_not_looked_up_as_missing_and_the_one_it_deleted_is()
    {
        var gone = DateTimeOffset.UtcNow.AddHours(-3);
        var goneId = AddCarbs(gone);
        AddCarbs(DateTimeOffset.UtcNow.AddHours(-2));
        var recent = AddRecentCarbs();
        await ImportAsync();

        _upstream.Remove(goneId);
        await CatchUpAsync();

        (await ServedNearAsync(gone)).Should().BeEmpty();
        _upstream.IdReads.Select(read => read[(read.LastIndexOf('&') + 1)..]).Should().Equal(
            $"find[_id]={recent}", $"find[_id]={goneId}", $"find[id]={goneId}", $"find[identifier][$in][0]={goneId}",
            $"find[_id][$regex]=^({goneId})$", $"find[id]={goneId}", $"find[identifier][$in][0]={goneId}");
    }

    /// <summary>A meal of three hours ago, stored, with the hourly full check done, so the next catch-up reads 12 hours.</summary>
    private async Task<string> StoreMealAsync()
    {
        var id = AddMeal(DateTimeOffset.UtcNow.AddHours(-3));
        AddRecentCarbs();
        await ImportAsync();
        await CatchUpAsync();
        _state.Resume.Should().ContainKey("TreatmentsFullReconcile");
        return id;
    }

    /// <summary>
    /// Every record of the meal moves in place, in the sync that first misses it. The move of 5 hours is a control: the
    /// crawl reads a time after now and needs no lookup.
    /// </summary>
    [Theory]
    [InlineData(-12)]
    [InlineData(-20)]
    [InlineData(-400)]
    [InlineData(5)]
    public async Task A_treatment_moved_out_of_the_window_takes_its_rows_to_its_new_time(int hours)
    {
        var id = await StoreMealAsync();
        var before = await DosesAsync(id);

        _upstream.Edit(id, t => MoveBy(t, TimeSpan.FromHours(hours)));
        await CatchUpAsync();

        var moved = await DosesAsync(id);
        moved.Boluses.Should().ContainSingle().And.Equal(before.Boluses[0] with { At = before.Boluses[0].At.AddHours(hours) });
        moved.Carbs.Should().ContainSingle().And.Equal(before.Carbs[0] with { At = before.Carbs[0].At.AddHours(hours) });
        _upstream.Writes.Should().BeEmpty();
    }

    /// <summary>A corrected clock moves more meals than a sync may delete. Each dose keeps its row, and none is stored twice.</summary>
    [Fact]
    public async Task Many_treatments_moved_out_of_the_window_take_their_rows_to_their_new_time()
    {
        var newest = DateTimeOffset.UtcNow.AddHours(-3);
        string[] ids = [.. Enumerable.Range(0, 12).Select(i => AddMeal(newest.AddMinutes(-10 * i)))];
        AddRecentCarbs();
        await ImportAsync();
        await CatchUpAsync();
        var before = new Dictionary<string, (List<StoredDose> Boluses, List<StoredDose> Carbs, List<StoredDose> TempBasals)>();
        foreach (var id in ids)
            before[id] = await DosesAsync(id);

        foreach (var id in ids)
            _upstream.Edit(id, t => MoveBy(t, TimeSpan.FromHours(-40)));
        await CatchUpAsync();

        foreach (var id in ids)
        {
            var moved = await DosesAsync(id);
            moved.Boluses.Should().ContainSingle().And.Equal(before[id].Boluses[0] with { At = before[id].Boluses[0].At.AddHours(-40) });
            moved.Carbs.Should().ContainSingle().And.Equal(before[id].Carbs[0] with { At = before[id].Carbs[0].At.AddHours(-40) });
        }

        (await BolusesAsync()).Should().HaveCount(ids.Length);
        _upstream.Writes.Should().BeEmpty();
    }

    /// <summary>One edit moves the meal out of the window and makes its insulin unreadable.</summary>
    [Fact]
    public async Task A_treatment_moved_out_of_the_window_with_a_dose_that_cannot_be_read_keeps_that_dose()
    {
        var id = await StoreMealAsync();
        var before = await DosesAsync(id);

        _upstream.Edit(id, t =>
        {
            t["insulin"] = "2,5";
            MoveBy(t, TimeSpan.FromHours(-40));
        });
        (await CatchUpAsync()).DosesUnreadable.Should().Be(1);

        var after = await DosesAsync(id);
        after.Boluses.Should().ContainSingle().And.Equal(before.Boluses);
        after.Carbs.Should().ContainSingle().And.Equal(before.Carbs[0] with { At = before.Carbs[0].At.AddHours(-40) });
    }

    /// <summary>The carbs are still stored, so the moved meal is looked up, found and written.</summary>
    [Fact]
    public async Task A_bolus_the_user_deleted_stays_deleted_when_the_rest_of_its_meal_moves()
    {
        var id = await StoreMealAsync();
        var before = await DosesAsync(id);
        (await AuthenticatedClient.DeleteAsync($"/api/v4/insulin/boluses/{before.Boluses.Single().Id}"))
            .IsSuccessStatusCode.Should().BeTrue();

        _upstream.Edit(id, t => MoveBy(t, TimeSpan.FromHours(-40)));
        await CatchUpAsync();

        _upstream.IdReads.Should().Contain($"count=1&find[_id]={id}");
        var after = await DosesAsync(id);
        after.Boluses.Should().BeEmpty();
        after.Carbs.Should().ContainSingle().And.Equal(before.Carbs[0] with { At = before.Carbs[0].At.AddHours(-40) });
    }

    private const string HashedKey = "pump-history-42";

    /// <summary>
    /// A treatment of three hours ago stored under <paramref name="key"/>, which its document names only by the hash
    /// write-back sends. A key that is not an ObjectId is looked up only beside a treatment that has another such key,
    /// so the recent carbs carry one.
    /// </summary>
    /// <returns>The document's <c>_id</c>.</returns>
    private async Task<string> StoreUnderHashedKeyAsync(
        string eventType, double? carbs, string? syncIdentifier = null, string key = HashedKey)
    {
        const string source = "nightscout-connector";
        var at = DateTimeOffset.UtcNow.AddHours(-3);
        await using (var scope = OpenScope())
        {
            var stored = new Treatment
            {
                Id = key,
                EventType = eventType,
                Insulin = 2,
                Carbs = carbs,
                CreatedAt = at.ToString("O"),
                DataSource = source,
                SyncIdentifier = syncIdentifier,
            };
            (await scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments
                .PublishTreatmentsAsync([stored], source, WriteOrigin.Live)).Should().BeTrue();
        }

        var id = MongoObjectId.NewObjectId();
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = eventType;
            t["insulin"] = 2;
            if (carbs is not null)
                t["carbs"] = carbs;
            if (syncIdentifier is not null)
                t["syncIdentifier"] = syncIdentifier;
            t["enteredBy"] = "Loop";
            t["identifier"] = MongoObjectId.Coerce(key);
        });
        _upstream.Edit(AddRecentCarbs(), t => t["id"] = Guid.NewGuid().ToString());
        await ImportAsync();
        return id;
    }

    /// <summary>The hash of the last key looks like the start of a uuid.</summary>
    [Theory]
    [InlineData(-40, HashedKey)]
    [InlineData(40, HashedKey)]
    [InlineData(-40, "pump-history-55")]
    public async Task A_bolus_its_document_names_by_a_hash_is_stored_once_after_a_move(int hours, string key)
    {
        var id = await StoreUnderHashedKeyAsync("Correction Bolus", carbs: null, key: key);
        var before = (await BolusesAsync()).Should().ContainSingle().Subject;
        before.LegacyId.Should().Be(key);

        _upstream.Edit(id, t => MoveBy(t, TimeSpan.FromHours(hours)));
        for (var sync = 0; sync < 2; sync++)
        {
            await CatchUpAsync();
            (await BolusesAsync()).Should().Equal((key, before.At.AddHours(hours)));
        }
    }

    [Fact]
    public async Task Another_moved_treatment_of_the_same_read_does_not_keep_a_hash_from_moving_its_row()
    {
        var other = AddRecentCarbs();
        var id = await StoreUnderHashedKeyAsync("Correction Bolus", carbs: null);
        var bolus = (await BolusesAsync()).Should().ContainSingle().Subject;
        var carbs = (await DosesAsync(other)).Carbs.Should().ContainSingle().Subject;

        _upstream.Edit(other, t => MoveBy(t, TimeSpan.FromDays(-10)));
        _upstream.Edit(id, t => MoveBy(t, TimeSpan.FromHours(-40)));
        await CatchUpAsync();

        (await BolusesAsync()).Should().Equal((HashedKey, bolus.At.AddHours(-40)));
        (await DosesAsync(other)).Carbs.Should().Equal(carbs with { At = carbs.At.AddDays(-10) });
    }

    [Fact]
    public async Task A_bolus_the_user_deleted_under_a_hashed_key_stays_deleted_when_the_crawl_reads_its_moved_meal()
    {
        var id = await StoreUnderHashedKeyAsync("Meal Bolus", carbs: 30);
        var before = await DosesAsync(HashedKey);
        (await AuthenticatedClient.DeleteAsync($"/api/v4/insulin/boluses/{before.Boluses.Single().Id}"))
            .IsSuccessStatusCode.Should().BeTrue();

        _upstream.Edit(id, t => MoveBy(t, TimeSpan.FromHours(40)));
        for (var sync = 0; sync < 2; sync++)
        {
            await CatchUpAsync();
            (await BolusesAsync()).Should().BeEmpty();
            (await DosesAsync(HashedKey)).Carbs.Should().ContainSingle()
                .And.Equal(before.Carbs[0] with { At = before.Carbs[0].At.AddHours(40) });
            (await DosesAsync(id)).Carbs.Should().BeEmpty();
        }
    }

    /// <summary>
    /// The bolus can be found by its <c>syncIdentifier</c> as well as by its key, the bolus calculation and the carbs only
    /// by the key.
    /// </summary>
    [Fact]
    public async Task Carbs_added_in_the_move_of_a_bolus_with_a_sync_identifier_are_stored_once()
    {
        var id = await StoreUnderHashedKeyAsync("Bolus Wizard", carbs: null, syncIdentifier: "sync-42");
        var before = (await BolusesAsync()).Should().ContainSingle().Subject;

        _upstream.Edit(id, t =>
        {
            MoveBy(t, TimeSpan.FromHours(40));
            t["carbs"] = 30;
        });
        for (var sync = 0; sync < 2; sync++)
        {
            await CatchUpAsync();
            (await BolusesAsync()).Should().ContainSingle().Which.At.Should().Be(before.At.AddHours(40));
            StoredDose[] carbs = [.. (await DosesAsync(HashedKey)).Carbs, .. (await DosesAsync(id)).Carbs];
            carbs.Should().ContainSingle().Which.Amount.Should().Be(30);
        }
    }

    /// <summary>
    /// A bolus of 2 U and 30 g stored three days ago under <see cref="HashedKey"/>, which a person has moved in Nightscout
    /// to an hour ago. No other treatment lies near the old time.
    /// </summary>
    /// <returns>The document's <c>_id</c> and its new time.</returns>
    private async Task<(string Id, DateTime At)> StoreMealMovedByThreeDaysAsync(string source = NightscoutSource)
    {
        await PublishMealAsync(HashedKey, _started, source);
        var id = MongoObjectId.NewObjectId();
        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds());
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = "Meal Bolus";
            t["insulin"] = 2;
            t["carbs"] = 30;
            t["enteredBy"] = "Loop";
            t["identifier"] = MongoObjectId.Coerce(HashedKey);
        });
        return (id, at.UtcDateTime);
    }

    private const string NightscoutSource = "nightscout-connector";

    private Task PublishMealAsync(string id, DateTimeOffset at, string source = NightscoutSource) =>
        PublishAsync(MealOf(id, at, source));

    private async Task PublishAsync(Treatment treatment)
    {
        await using var scope = OpenScope();
        (await scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishTreatmentsAsync([treatment], treatment.DataSource!, WriteOrigin.Live)).Should().BeTrue();
    }

    private static Treatment MealOf(string id, DateTimeOffset at, string source) => new()
    {
        Id = id,
        EventType = "Meal Bolus",
        Insulin = 2,
        Carbs = 30,
        CreatedAt = at.ToString("O"),
        DataSource = source,
    };

    /// <summary>Reads the last hours again as a sync with dates does, which does not reach the old time.</summary>
    private async Task ReadLastHoursAsync() =>
        (await SyncAsync(new SyncRequest
        {
            From = DateTime.UtcNow.AddHours(-2),
            To = DateTime.UtcNow,
            DataTypes = [.. TreatmentTypes],
        })).Success.Should().BeTrue();

    /// <summary>The meal is stored once, under its key and at <paramref name="at"/>.</summary>
    private async Task<(StoredDose Bolus, StoredDose Carbs)> TheMealAsync(string id, DateTime at, double carbs = 30)
    {
        (await BolusesAsync()).Should().Equal((HashedKey, at));
        var stored = await DosesAsync(HashedKey);
        stored.Carbs.Should().ContainSingle().Which.Should().Match<StoredDose>(c => c.At == at && c.Amount == carbs);
        (await DosesAsync(id)).Carbs.Should().BeEmpty();
        return (stored.Boluses.Single(), stored.Carbs.Single());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_treatment_with_a_hashed_key_that_moves_by_three_days_is_stored_once(bool withDates)
    {
        var (id, at) = await StoreMealMovedByThreeDaysAsync();
        var before = await DosesAsync(HashedKey);

        await (withDates ? ReadLastHoursAsync() : CatchUpAsync());

        var (bolus, carbs) = await TheMealAsync(id, at);
        bolus.Id.Should().Be(before.Boluses.Single().Id);
        carbs.Id.Should().Be(before.Carbs.Single().Id);
    }

    [Fact]
    public async Task An_edit_that_moves_a_record_Nocturne_sent_by_three_days_reaches_that_record()
    {
        var (id, at) = await StoreMealMovedByThreeDaysAsync("manual");
        await using (var scope = OpenScope())
        {
            await scope.ServiceProvider.GetRequiredService<IWriteBackSentRecords>().RecordSentAsync(
                [new WriteBackSentRecord(HashedKey, null, [WriteBackFingerprint.Of(MealOf(HashedKey, _started, "manual"))])]);
        }

        await ReadLastHoursAsync();

        var (bolus, carbs) = await TheMealAsync(id, at);
        bolus.Source.Should().Be("manual");
        carbs.Source.Should().Be("manual");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_dose_a_person_deleted_does_not_come_back_after_a_move_of_three_days(bool copyStoredSince)
    {
        var (id, at) = await StoreMealMovedByThreeDaysAsync();
        await DeleteBolusAsync((await DosesAsync(HashedKey)).Boluses.Single().Id);
        if (copyStoredSince)
            await PublishMealAsync(id, at);

        await ReadLastHoursAsync();

        (await BolusesAsync()).Should().BeEmpty();
        (await DosesAsync(HashedKey)).Carbs.Should().ContainSingle().Which.At.Should().Be(at);
        (await DosesAsync(id)).Carbs.Should().BeEmpty();
    }

    private async Task DeleteBolusAsync(Guid id) =>
        (await AuthenticatedClient.DeleteAsync($"/api/v4/insulin/boluses/{id}")).IsSuccessStatusCode.Should().BeTrue();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_treatment_stored_twice_is_joined_when_it_is_read_again(bool withDates)
    {
        var (id, at) = await StoreMealMovedByThreeDaysAsync();
        await PublishMealAsync(id, at);
        (await BolusesAsync()).Should().HaveCount(2);

        for (var sync = 0; sync < 2; sync++)
        {
            await (withDates ? ReadLastHoursAsync() : CatchUpAsync());
            await TheMealAsync(id, at);
        }
        _upstream.Writes.Should().BeEmpty();
    }

    /// <summary>The record under the key holds the document already, so nothing but the copy is written.</summary>
    [Fact]
    public async Task The_copy_of_a_treatment_that_did_not_change_is_joined_by_the_next_catch_up()
    {
        var (id, at) = await StoreMealMovedByThreeDaysAsync();
        await CatchUpAsync();
        await PublishMealAsync(id, at);
        (await BolusesAsync()).Should().HaveCount(2);

        await CatchUpAsync();

        await TheMealAsync(id, at);
    }

    /// <summary>The person deleted one of the two doses they saw. The other one is the dose.</summary>
    [Fact]
    public async Task A_person_who_deleted_the_old_one_of_two_copies_keeps_the_new_one()
    {
        var (id, at) = await StoreMealMovedByThreeDaysAsync();
        await PublishMealAsync(id, at);
        await DeleteBolusAsync((await DosesAsync(HashedKey)).Boluses.Single().Id);

        for (var sync = 0; sync < 2; sync++)
        {
            await ReadLastHoursAsync();
            await TheMealAsync(id, at);
        }
    }

    [Fact]
    public async Task Carbs_a_person_corrected_after_they_deleted_the_old_ones_stay()
    {
        var (id, at) = await StoreMealMovedByThreeDaysAsync();
        (await AuthenticatedClient.DeleteAsync($"/api/v4/nutrition/carbs/{(await DosesAsync(HashedKey)).Carbs.Single().Id}"))
            .IsSuccessStatusCode.Should().BeTrue();
        await PublishMealAsync(id, at);
        await CorrectCarbsAsync(id, 45);

        await ReadLastHoursAsync();

        await TheMealAsync(id, at, carbs: 45);
    }

    [Fact]
    public async Task A_treatment_whose_key_only_a_row_the_system_deleted_holds_updates_its_live_row()
    {
        var (id, at) = await StoreMealMovedByThreeDaysAsync();
        await PublishMealAsync(id, at.AddMinutes(-7));
        await DeleteFromSourceAsync(HashedKey);
        var live = await DosesAsync(id);

        await ReadLastHoursAsync();

        var (bolus, carbs) = await TheMealAsync(id, at);
        bolus.Id.Should().Be(live.Boluses.Single().Id);
        carbs.Id.Should().Be(live.Carbs.Single().Id);
    }

    private async Task CorrectCarbsAsync(string id, double carbs)
    {
        using var client = await SignedInAsync();
        var row = (await DosesAsync(id)).Carbs.Single();
        var response = await client.PutAsJsonAsync($"/api/v4/nutrition/carbs/{row.Id}", new { timestamp = row.At, carbs });
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task AddFoodAsync(string id, string note)
    {
        using var client = await SignedInAsync();
        var row = (await DosesAsync(id)).Carbs.Single();
        var response = await client.PostAsJsonAsync($"/api/v4/nutrition/carbs/{row.Id}/foods", new { portions = 1, carbs = 5, note });
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task<List<string?>> FoodsAsync(Guid carbs)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.TreatmentFoods.Where(f => f.CarbIntakeId == carbs).Select(f => f.Note).ToListAsync();
    }

    [Fact]
    public async Task The_row_that_stays_takes_what_a_person_corrected_on_the_copy()
    {
        var (id, at) = await StoreMealMovedByThreeDaysAsync();
        await PublishMealAsync(id, at);
        await CorrectCarbsAsync(id, 45);
        await AddFoodAsync(id, "bread");

        for (var sync = 0; sync < 2; sync++)
        {
            await ReadLastHoursAsync();
            var (_, carbs) = await TheMealAsync(id, at, carbs: 45);
            (await FoodsAsync(carbs.Id)).Should().Equal("bread");
        }

        var restorable = await AuthenticatedClient.GetStringAsync("/api/v4/treatment-log/deleted?limit=1000");
        restorable.Should().NotContain(id, "a restored copy would count the meal twice");
    }

    [Theory]
    [InlineData(true, 45, "bread")]
    [InlineData(false, 20, "rice")]
    public async Task Of_two_corrected_rows_the_later_correction_counts(bool copyIsLater, double expected, string food)
    {
        var (id, at) = await StoreMealMovedByThreeDaysAsync();
        await PublishMealAsync(id, at);
        async Task CorrectCopyAsync() { await CorrectCarbsAsync(id, 45); await AddFoodAsync(id, "bread"); }
        if (!copyIsLater)
            await CorrectCopyAsync();
        await CorrectCarbsAsync(HashedKey, 20);
        await AddFoodAsync(HashedKey, "rice");
        if (copyIsLater)
            await CorrectCopyAsync();

        await ReadLastHoursAsync();

        var (_, carbs) = await TheMealAsync(id, at, expected);
        (await FoodsAsync(carbs.Id)).Should().Equal(food);
    }

    /// <summary>A withdrawn food entry names its meal, so that a later import matches it again.</summary>
    [Theory]
    [InlineData(ConnectorFoodEntryStatus.Matched)]
    [InlineData(ConnectorFoodEntryStatus.Deleted)]
    public async Task A_food_entry_that_names_the_copy_names_the_row_that_stays(ConnectorFoodEntryStatus status)
    {
        var (id, at) = await StoreMealMovedByThreeDaysAsync();
        await PublishMealAsync(id, at);
        await AddFoodAsync(id, "bread");
        var entry = Guid.CreateVersion7();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            db.ConnectorFoodEntries.Add(new ConnectorFoodEntryEntity
            {
                Id = entry,
                TenantId = Fixture.TenantId,
                ConnectorSource = "myfitnesspal-connector",
                ExternalEntryId = entry.ToString(),
                ConsumedAt = at,
                Carbs = 5,
                Status = status,
                MatchedCarbIntakeId = (await DosesAsync(id)).Carbs.Single().Id,
            });
            await db.SaveChangesAsync();
        }

        await ReadLastHoursAsync();

        var (_, carbs) = await TheMealAsync(id, at);
        await using var check = Fixture.CreateDbContext(Fixture.TenantId);
        (await check.ConnectorFoodEntries.SingleAsync(e => e.Id == entry)).MatchedCarbIntakeId.Should().Be(carbs.Id);
    }

    private const int PreBolusMinutes = 15;

    /// <summary>
    /// Splits the meal <paramref name="id"/> as Nightscout does when it is sent with a <c>preBolus</c>: the carbs leave
    /// the document.
    /// </summary>
    /// <returns>Adds the document Nightscout puts the carbs in, which names the meal by nothing but its time.</returns>
    private Func<string> SplitUpstream(string id)
    {
        var at = default(DateTimeOffset);
        _upstream.Edit(id, t =>
        {
            t["preBolus"] = PreBolusMinutes;
            t.Remove("carbs");
            at = DateTimeOffset.Parse((string)t["created_at"]!).AddMinutes(PreBolusMinutes);
        });
        return () =>
        {
            var carbsId = MongoObjectId.NewObjectId();
            _upstream.Add(carbsId, at, t =>
            {
                t["eventType"] = "Meal Bolus";
                t["carbs"] = 30;
            });
            return carbsId;
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_meal_that_was_split_upstream_keeps_its_carbs_once(bool mealReadAgainWithItsCarbs)
    {
        var id = await StoreMealAsync();
        var before = await DosesAsync(id);
        await CorrectCarbsAsync(id, 45);
        var addCarbs = SplitUpstream(id);

        for (var sync = 0; sync < 2; sync++)
        {
            await CatchUpAsync();
            var waiting = await DosesAsync(id);
            waiting.Boluses.Should().ContainSingle();
            waiting.Carbs.Should().ContainSingle().Which.Amount.Should().Be(45);
        }

        var carbsId = addCarbs();
        if (mealReadAgainWithItsCarbs)
            _upstream.Edit(id, t => t["insulin"] = 2.5);
        await CatchUpAsync();

        var split = await DosesAsync(id);
        split.Boluses.Should().ContainSingle().Which.Id.Should().Be(before.Boluses.Single().Id);
        split.Carbs.Should().BeEmpty();
        (await DosesAsync(carbsId)).Carbs.Should().ContainSingle().Which.Should().Match<StoredDose>(
            c => c.Amount == 45 && c.At == before.Carbs[0].At.AddMinutes(PreBolusMinutes));
    }

    [Fact]
    public async Task A_meal_split_upstream_after_its_carbs_document_was_stored_loses_its_own_carbs()
    {
        var id = await StoreMealAsync();
        var carbsId = SplitUpstream(id)();

        await CatchUpAsync();

        (await DosesAsync(id)).Carbs.Should().BeEmpty();
        (await DosesAsync(carbsId)).Carbs.Should().ContainSingle().Which.Amount.Should().Be(30);
    }

    /// <summary>With no <c>preBolus</c> nothing splits the meal, so carbs that left the document are carbs that were taken out.</summary>
    [Fact]
    public async Task Carbs_taken_out_of_a_meal_upstream_go()
    {
        var id = await StoreMealAsync();
        _upstream.Edit(id, t => t.Remove("carbs"));

        await CatchUpAsync();

        var stored = await DosesAsync(id);
        stored.Boluses.Should().ContainSingle();
        stored.Carbs.Should().BeEmpty();
    }

    /// <summary>Nightscout holds the meal as Nocturne sent it, so the insulin changed in Nocturne since stays.</summary>
    [Fact]
    public async Task The_copy_of_a_record_Nocturne_sent_goes_when_only_that_record_is_read_again()
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds());
        var changed = MealOf(HashedKey, at, "manual");
        changed.Insulin = 3;
        await PublishAsync(changed);
        await using (var scope = OpenScope())
        {
            await scope.ServiceProvider.GetRequiredService<IWriteBackSentRecords>().RecordSentAsync(
                [new WriteBackSentRecord(HashedKey, null, [WriteBackFingerprint.Of(MealOf(HashedKey, at, "manual"))])]);
        }

        var id = MongoObjectId.NewObjectId();
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = "Meal Bolus";
            t["insulin"] = 2;
            t["carbs"] = 30;
            t["identifier"] = MongoObjectId.Coerce(HashedKey);
        });
        // The next crawl starts at these, so it leaves the meal to the comparison of the recent hours.
        AddRecentCarbs();
        await CatchUpAsync();
        await PublishMealAsync(id, at.AddHours(-5));

        await CatchUpAsync();

        var (bolus, _) = await TheMealAsync(id, at.UtcDateTime);
        bolus.Amount.Should().Be(3);
    }

    private static Treatment NoteOf(string id, DateTimeOffset at, string notes) => new()
    {
        Id = id,
        EventType = "Note",
        Notes = notes,
        CreatedAt = at.ToString("O"),
        DataSource = NightscoutSource,
    };

    /// <summary>An edit from before notes marked what a person changed is read from the audit log.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_note_a_person_corrected_on_the_copy_keeps_the_correction(bool marked)
    {
        var id = MongoObjectId.NewObjectId();
        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds());
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = "Note";
            t["notes"] = "walk";
            t["identifier"] = MongoObjectId.Coerce(HashedKey);
        });
        await PublishAsync(NoteOf(HashedKey, _started, "walk"));
        await PublishAsync(NoteOf(id, at, "walk"));
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var copy = await db.Notes.AsNoTracking().SingleAsync(n => n.LegacyId == id);
        using (var client = await SignedInAsync())
        {
            (await client.PutAsJsonAsync(
                    $"/api/v4/observations/notes/{copy.Id}", new { timestamp = copy.Timestamp, text = "walk of an hour", eventType = "Note" }))
                .IsSuccessStatusCode.Should().BeTrue();
        }
        if (!marked)
            await db.Notes.ExecuteUpdateAsync(n => n.SetProperty(e => e.EditedFields, (string[]?)null));

        await ReadLastHoursAsync();

        (await db.Notes.AsNoTracking().ToListAsync()).Should().ContainSingle().Which.Should().Match<NoteEntity>(
            n => n.LegacyId == HashedKey && n.Text == "walk of an hour" && n.Timestamp == at.UtcDateTime);
    }

    [Theory]
    [InlineData("Temp Basal")]
    [InlineData("BG Check")]
    [InlineData("Site Change")]
    [InlineData("Pump Suspend")]
    [InlineData("Temporary Override")]
    [InlineData("Temporary Target")]
    [InlineData("Profile Switch")]
    public async Task A_treatment_of_any_kind_stored_twice_is_joined(string eventType)
    {
        var id = MongoObjectId.NewObjectId();
        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds());
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = eventType;
            t["duration"] = 30;
            t["absolute"] = 1.5;
            t["glucose"] = 100;
            t["units"] = "mg/dl";
            t["targetTop"] = 110;
            t["targetBottom"] = 100;
            t["profile"] = "Default";
            t["identifier"] = MongoObjectId.Coerce(HashedKey);
        });
        Treatment Stored(string legacyId, DateTimeOffset storedAt) => new()
        {
            Id = legacyId,
            EventType = eventType,
            Duration = 30,
            Absolute = 1.5,
            Glucose = 100,
            Units = "mg/dl",
            TargetTop = 110,
            TargetBottom = 100,
            Profile = "Default",
            CreatedAt = storedAt.ToString("O"),
            DataSource = NightscoutSource,
        };
        await PublishAsync(Stored(HashedKey, _started));
        await PublishAsync(Stored(id, at));

        for (var sync = 0; sync < 2; sync++)
        {
            await CatchUpAsync();
            (await LiveAsync()).Should().Equal((HashedKey, at.UtcDateTime));
        }
    }

    /// <summary>The second copy is no record that the source took back: the one it is joined with takes the move.</summary>
    [Fact]
    public async Task An_override_stored_twice_is_joined_when_a_person_moved_the_second_copy()
    {
        var id = MongoObjectId.NewObjectId();
        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds());
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = "Temporary Override";
            t["duration"] = 30;
            t["identifier"] = MongoObjectId.Coerce(HashedKey);
        });
        Treatment Stored(string legacyId, DateTimeOffset storedAt) => new()
        {
            Id = legacyId,
            EventType = "Temporary Override",
            Duration = 30,
            CreatedAt = storedAt.ToString("O"),
            DataSource = NightscoutSource,
        };
        await PublishAsync(Stored(HashedKey, _started));
        await PublishAsync(Stored(id, at));
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var copy = await db.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == id);
        await PutAsync($"/api/v4/state-spans/{copy.Id}", new { category = nameof(StateSpanCategory.Exercise), state = "Moved" });

        for (var sync = 0; sync < 2; sync++)
        {
            await CatchUpAsync();
            (await db.StateSpans.AsNoTracking().Select(s => new { s.LegacyId, s.Category }).ToListAsync())
                .Should().Equal(new { LegacyId = (string?)HashedKey, Category = nameof(StateSpanCategory.Exercise) });
        }
    }

    /// <summary>The key and time of every live treatment row of the tenant, less the suspension a pump event opened.</summary>
    private async Task<List<(string? LegacyId, DateTime At)>> LiveAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var live = new List<(string? LegacyId, DateTime At)>();
        async Task ReadAsync<T>(IQueryable<T> table) where T : class, IObservationTimestamped, ILegacyIdentified =>
            live.AddRange((await table.AsNoTracking().ToListAsync()).Select(r => (r.LegacyId, r.Timestamp)));
        await ReadAsync(db.TempBasals);
        await ReadAsync(db.BGChecks);
        await ReadAsync(db.DeviceEvents);
        await ReadAsync(db.ProfileActivations);
        live.AddRange((await db.StateSpans.AsNoTracking().ToListAsync())
            .Where(s => s.LegacyId?.StartsWith(PumpSuspensionSpanKeys.DeviceEventPrefix) != true)
            .Select(s => (s.LegacyId, s.StartTimestamp)));
        (await db.StateSpans.AsNoTracking().Where(s => s.Category == nameof(StateSpanCategory.PumpMode)).ToListAsync())
            .Should().HaveCountLessThan(2, "one suspend opens one suspension");
        return live;
    }

    private async Task PutAsync(string path, object body)
    {
        using var client = await SignedInAsync();
        var response = await client.PutAsJsonAsync(path, body);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task DeleteFromSourceAsync(string id)
    {
        await using var scope = OpenScope();
        await scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments
            .DeleteTreatmentsAsync(NightscoutSource, new HashSet<string> { id });
    }

    /// <summary>Writes the document of <see cref="StoreMealMovedByThreeDaysAsync"/> as an import does, which removes nothing.</summary>
    private async Task ImportMealAsync(string id, DateTimeOffset at)
    {
        await using var scope = OpenScope();
        var meal = MealOf(id, at, NightscoutSource);
        meal.UpstreamIdentifier = MongoObjectId.Coerce(HashedKey);
        using var import = NightscoutImport.Begin();
        (await scope.ServiceProvider.GetRequiredService<ITreatmentService>().CreateTreatmentsAsync([meal], WriteOrigin.Backfill))
            .Rejected.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_import_of_a_treatment_stored_twice_adds_no_dose_at_its_time(bool onlyTheCopyIsLive)
    {
        var (id, at) = await StoreMealMovedByThreeDaysAsync();
        await PublishMealAsync(id, at);
        if (onlyTheCopyIsLive)
            await DeleteFromSourceAsync(HashedKey);

        await ImportMealAsync(id, at);

        (await BolusesAsync()).Where(b => b.At == at).Should().ContainSingle();
        (await BolusesAsync()).Should().HaveCount(onlyTheCopyIsLive ? 1 : 2);
    }

    /// <summary>Its rows keep nothing that says which version of the document they hold.</summary>
    [Fact]
    public async Task The_copy_stays_beside_a_record_that_may_hold_an_older_version()
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds());
        var id = MongoObjectId.NewObjectId();
        await PublishAsync(MealOf(HashedKey, at, "manual"));
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            (await db.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.WrittenLive, true))).Should().Be(1);
            await db.CarbIntakes.ExecuteUpdateAsync(s => s.SetProperty(c => c.WrittenLive, true));
        }
        var corrected = MealOf(id, at, NightscoutSource);
        corrected.Insulin = 3;
        await PublishAsync(corrected);
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = "Meal Bolus";
            t["insulin"] = 3;
            t["carbs"] = 30;
            t["identifier"] = MongoObjectId.Coerce(HashedKey);
        });

        await ReadLastHoursAsync();
        await CatchUpAsync();

        (await DosesAsync(id)).Boluses.Should().ContainSingle().Which.Amount.Should().Be(3);
    }

    /// <summary>The copy holds the amount Nightscout corrected. The record does not say that its own is older.</summary>
    [Fact]
    public async Task A_record_that_keeps_no_fingerprint_takes_the_document_before_its_copy_goes()
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds());
        var id = MongoObjectId.NewObjectId();
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = "Meal Bolus";
            t["insulin"] = 3;
            t["carbs"] = 30;
            t["identifier"] = MongoObjectId.Coerce(HashedKey);
        });
        AddRecentCarbs();
        await CatchUpAsync();
        await PublishMealAsync(HashedKey, at);
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            await db.Boluses.Where(b => b.LegacyId == HashedKey)
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.UpstreamFingerprint, (string?)null));
            await db.CarbIntakes.Where(c => c.LegacyId == HashedKey)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.UpstreamFingerprint, (string?)null));
        }
        var corrected = MealOf(id, at, NightscoutSource);
        corrected.Insulin = 3;
        await PublishAsync(corrected);

        await CatchUpAsync();

        var (bolus, _) = await TheMealAsync(id, at.UtcDateTime);
        bolus.Amount.Should().Be(3);
    }

    [Fact]
    public async Task Two_copies_of_one_key_do_not_stop_a_sync()
    {
        var (id, at) = await StoreMealMovedByThreeDaysAsync();
        var other = MongoObjectId.NewObjectId();
        _upstream.Add(other, at.AddMinutes(-3), t =>
        {
            t["eventType"] = "Meal Bolus";
            t["insulin"] = 2;
            t["carbs"] = 30;
            t["identifier"] = MongoObjectId.Coerce(HashedKey);
        });
        await PublishMealAsync(id, at);
        await PublishMealAsync(other, at.AddMinutes(-3));
        await DeleteFromSourceAsync(HashedKey);

        await ReadLastHoursAsync();

        (await BolusesAsync()).Should().ContainSingle().Which.LegacyId.Should().Be(HashedKey);
    }

    /// <summary>The time is corrected last on the old row, the amount last on the copy.</summary>
    [Fact]
    public async Task The_later_correction_counts_for_each_value()
    {
        var (id, at) = await StoreMealMovedByThreeDaysAsync();
        await PublishMealAsync(id, at);
        await CorrectCarbsAsync(HashedKey, 20);
        await CorrectCarbsAsync(id, 45);
        await MoveByPersonAsync(HashedKey, TimeSpan.FromHours(1));

        await ReadLastHoursAsync();

        (await DosesAsync(HashedKey)).Carbs.Should().ContainSingle().Which.Amount.Should().Be(45);
        (await DosesAsync(id)).Carbs.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Of_two_corrected_notes_the_later_correction_counts(bool copyIsLater)
    {
        var id = MongoObjectId.NewObjectId();
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = "Note";
            t["notes"] = "walk";
            t["identifier"] = MongoObjectId.Coerce(HashedKey);
        });
        await PublishAsync(NoteOf(HashedKey, _started, "walk"));
        await PublishAsync(NoteOf(id, at, "walk"));
        foreach (var key in copyIsLater ? new[] { HashedKey, id } : [id, HashedKey])
        {
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            var note = await db.Notes.AsNoTracking().SingleAsync(n => n.LegacyId == key);
            await PutAsync($"/api/v4/observations/notes/{note.Id}", new { timestamp = note.Timestamp, text = $"corrected {key}", eventType = "Note" });
        }

        await ReadLastHoursAsync();

        await using var after = Fixture.CreateDbContext(Fixture.TenantId);
        (await after.Notes.AsNoTracking().ToListAsync()).Should().ContainSingle()
            .Which.Text.Should().Be($"corrected {(copyIsLater ? id : HashedKey)}");
    }

    [Fact]
    public async Task A_suspend_whose_time_a_person_corrected_on_the_copy_takes_its_suspension_along()
    {
        var id = MongoObjectId.NewObjectId();
        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds());
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = "Pump Suspend";
            t["identifier"] = MongoObjectId.Coerce(HashedKey);
        });
        Treatment SuspendOf(string key, DateTimeOffset when) =>
            new() { Id = key, EventType = "Pump Suspend", CreatedAt = when.ToString("O"), DataSource = NightscoutSource };
        await PublishAsync(SuspendOf(HashedKey, _started));
        await PublishAsync(SuspendOf(id, at));
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var copy = await db.DeviceEvents.AsNoTracking().SingleAsync(e => e.LegacyId == id);
        var corrected = at.AddMinutes(-20);
        await PutAsync($"/api/v4/observations/device-events/{copy.Id}", new { timestamp = corrected, eventType = copy.EventType });

        await ReadLastHoursAsync();

        (await db.DeviceEvents.AsNoTracking().ToListAsync()).Should().ContainSingle()
            .Which.Timestamp.Should().Be(corrected.UtcDateTime);
        (await db.StateSpans.AsNoTracking().ToListAsync()).Should().ContainSingle()
            .Which.StartTimestamp.Should().Be(corrected.UtcDateTime);
    }

    /// <summary>The document names a site too, so the row that stays has one of its own.</summary>
    [Fact]
    public async Task The_site_a_person_set_on_the_copy_stays()
    {
        var id = MongoObjectId.NewObjectId();
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = "Site Change";
            t["location"] = "Left Arm";
            t["identifier"] = MongoObjectId.Coerce(HashedKey);
        });
        Treatment ChangeOf(string key, DateTimeOffset when) => new()
        {
            Id = key,
            EventType = "Site Change",
            Location = "Left Arm",
            CreatedAt = when.ToString("O"),
            DataSource = NightscoutSource,
        };
        await PublishAsync(ChangeOf(HashedKey, _started));
        await PublishAsync(ChangeOf(id, at));
        await using (var scope = OpenScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync())
        {
            var copy = await db.DeviceEvents.AsNoTracking().SingleAsync(e => e.LegacyId == id);
            var site = await db.SitePlacements.SingleAsync(p => p.DeviceEventId == copy.Id);
            (site.BodySite, site.RawBodySite) = (nameof(BodySite.FrontRightUpperAbdomen), "Abdomen");
            site.Notes = "a lump";
            await db.SaveChangesAsync();
            db.MutationAuditLog.Add(new MutationAuditLogEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = Fixture.TenantId,
                EntityType = "SitePlacement",
                EntityId = site.Id,
                Action = "update",
                ActorSubjectId = Fixture.OwnerSubjectId,
                AuthType = nameof(AuthType.SessionCookie),
                ChangesJson = "{}",
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        await ReadLastHoursAsync();

        await using var after = Fixture.CreateDbContext(Fixture.TenantId);
        var kept = await after.DeviceEvents.AsNoTracking().SingleAsync();
        var stays = await after.SitePlacements.AsNoTracking().SingleAsync(p => p.DeviceEventId == kept.Id);
        (stays.BodySite, stays.Notes, stays.EditedByUser).Should().Be((nameof(BodySite.FrontRightUpperAbdomen), "a lump", true));
    }

    /// <summary>Only the carbs of a meal that left its document wait for another one.</summary>
    [Fact]
    public async Task Carbs_at_the_time_a_whole_meal_would_be_split_at_take_nothing_from_it()
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeMilliseconds());
        var whole = AddMeal(at);
        _upstream.Edit(whole, t => t["preBolus"] = PreBolusMinutes);
        AddRecentCarbs();
        await ImportAsync();
        var other = MongoObjectId.NewObjectId();
        _upstream.Add(other, at.AddMinutes(PreBolusMinutes), t =>
        {
            t["eventType"] = "Meal Bolus";
            t["carbs"] = 10;
        });

        await CatchUpAsync();

        (await DosesAsync(whole)).Carbs.Should().ContainSingle().Which.Amount.Should().Be(30);
        (await DosesAsync(other)).Carbs.Should().ContainSingle().Which.Amount.Should().Be(10);
    }

    [Fact]
    public async Task A_meal_Nocturne_sent_that_was_split_upstream_keeps_its_carbs_once()
    {
        var (id, _) = await StoreMealMovedByThreeDaysAsync("manual");
        await using (var scope = OpenScope())
        {
            await scope.ServiceProvider.GetRequiredService<IWriteBackSentRecords>().RecordSentAsync(
                [new WriteBackSentRecord(HashedKey, null, [WriteBackFingerprint.Of(MealOf(HashedKey, _started, "manual"))])]);
        }
        var addCarbs = SplitUpstream(id);
        await ReadLastHoursAsync();
        (await DosesAsync(HashedKey)).Carbs.Should().ContainSingle();

        var carbsId = addCarbs();
        await ReadLastHoursAsync();

        (await DosesAsync(HashedKey)).Carbs.Should().BeEmpty();
        (await DosesAsync(HashedKey)).Boluses.Should().ContainSingle().Which.Source.Should().Be("manual");
        (await DosesAsync(carbsId)).Carbs.Should().ContainSingle().Which.Amount.Should().Be(30);
    }

    /// <summary>
    /// A person corrects one or both times of an interval on the old row or on the copy, after the source moved it. A
    /// corrected end alone is a corrected length, which counts from the start the document has. A correction from before the
    /// table marked them is in the audit log alone.
    /// </summary>
    [Theory]
    [InlineData("Temp Basal", false, false, true)]
    [InlineData("Temp Basal", false, false, false)]
    [InlineData("Temp Basal", false, true, true)]
    [InlineData("Temp Basal", false, true, false)]
    [InlineData("Temp Basal", true, false, true)]
    [InlineData("Temp Basal", true, false, false)]
    [InlineData("Temp Basal", true, true, true)]
    [InlineData("Temp Basal", true, true, false)]
    [InlineData("Temporary Override", false, false, true)]
    [InlineData("Temporary Override", false, false, false)]
    [InlineData("Temporary Override", false, true, true)]
    [InlineData("Temporary Override", false, true, false)]
    [InlineData("Temporary Override", true, false, true)]
    [InlineData("Temporary Override", true, false, false)]
    [InlineData("Temporary Override", true, true, true)]
    [InlineData("Temporary Override", true, true, false)]
    public async Task An_interval_a_person_corrected_keeps_a_length_a_person_gave_it(string eventType, bool onCopy, bool startToo, bool marked)
    {
        var id = MongoObjectId.NewObjectId();
        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds());
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = eventType;
            t["duration"] = 30;
            t["absolute"] = 1.5;
            t["identifier"] = MongoObjectId.Coerce(HashedKey);
        });
        Treatment IntervalOf(string key, DateTimeOffset when) => new()
        {
            Id = key,
            EventType = eventType,
            Duration = 30,
            Absolute = 1.5,
            CreatedAt = when.ToString("O"),
            DataSource = NightscoutSource,
        };
        await PublishAsync(IntervalOf(HashedKey, _started));
        await PublishAsync(IntervalOf(id, at));
        var before = (await IntervalsAsync()).Single(i => i.LegacyId == (onCopy ? id : HashedKey));
        var (start, end) = (startToo ? before.Start.AddMinutes(5) : before.Start, before.Start.AddMinutes(10));
        await CorrectAsPersonAsync(eventType == "Temp Basal" ? "TempBasal" : "StateSpan", before.Id, startToo ? start : null, end, marked);

        await ReadLastHoursAsync();

        var kept = (await IntervalsAsync()).Should().ContainSingle().Subject;
        kept.LegacyId.Should().Be(HashedKey);
        (kept.Start, kept.End).Should().Be(startToo ? (start, end) : (at.UtcDateTime, at.UtcDateTime.AddMinutes(10)));
    }

    /// <summary>The override before the joined one runs until the start the person gave, not until the one it had when it was stored.</summary>
    [Fact]
    public async Task A_start_a_person_gave_the_copy_of_an_override_ends_the_one_before_it_there()
    {
        var id = MongoObjectId.NewObjectId();
        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds());
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = "Temporary Override";
            t["duration"] = 30;
            t["identifier"] = MongoObjectId.Coerce(HashedKey);
        });
        Treatment OverrideOf(string key, DateTimeOffset when, double? minutes) => new()
        {
            Id = key,
            EventType = "Temporary Override",
            Duration = minutes,
            DurationType = minutes is null ? "indefinite" : null,
            CreatedAt = when.ToString("O"),
            DataSource = NightscoutSource,
        };
        var before = MongoObjectId.NewObjectId();
        await PublishAsync(OverrideOf(before, _started.AddHours(-1), null));
        await PublishAsync(OverrideOf(HashedKey, _started, 30));
        (await IntervalsAsync()).Single(i => i.LegacyId == before).End.Should().Be(RecordTime.AtMillisecond(_started.UtcDateTime));
        await PublishAsync(OverrideOf(id, at, 30));
        var copy = (await IntervalsAsync()).Single(i => i.LegacyId == id);
        await PutAsync($"/api/v4/state-spans/{id}", new { startMills = at.AddMinutes(20).ToUnixTimeMilliseconds() });

        await ReadLastHoursAsync();

        var stored = await IntervalsAsync();
        stored.Should().HaveCount(2);
        stored.Single(i => i.LegacyId == HashedKey).Start.Should().Be(copy.Start.AddMinutes(20));
        stored.Single(i => i.LegacyId == before).End.Should().Be(copy.Start.AddMinutes(20));
    }

    /// <summary>A temp basal moved whole follows the length its source gives it later.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_temp_basal_of_which_a_person_set_the_start_alone_takes_the_length_of_the_document(bool onCopy)
    {
        var id = MongoObjectId.NewObjectId();
        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds());
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = "Temp Basal";
            t["duration"] = 45;
            t["absolute"] = 1.5;
            t["identifier"] = MongoObjectId.Coerce(HashedKey);
        });
        Treatment BasalOf(string key, DateTimeOffset when) => new()
        {
            Id = key,
            EventType = "Temp Basal",
            Duration = 30,
            Absolute = 1.5,
            CreatedAt = when.ToString("O"),
            DataSource = NightscoutSource,
        };
        await PublishAsync(BasalOf(HashedKey, _started));
        await PublishAsync(BasalOf(id, at));
        var stored = (await IntervalsAsync()).Single(i => i.LegacyId == (onCopy ? id : HashedKey));
        await PutAsync($"/api/v4/insulin/temp-basals/{stored.Id}", new
        {
            timestamp = stored.Start.AddMinutes(5),
            durationMinutes = 30,
            rate = 1.5,
        });

        await ReadLastHoursAsync();

        var kept = (await IntervalsAsync()).Should().ContainSingle().Subject;
        (kept.Start, kept.End).Should().Be((stored.Start.AddMinutes(5), stored.Start.AddMinutes(50)));
    }

    /// <summary>
    /// A span keeps its target range and its uploaded length in one JSON column, which each edit writes whole. The document
    /// has moved a field of its own meanwhile, which a correction of another field leaves alone.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_target_a_person_corrected_and_ended_early_keeps_both_corrections(bool onCopy)
    {
        var id = MongoObjectId.NewObjectId();
        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds());
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = "Temporary Target";
            t["duration"] = 30;
            t["targetTop"] = 120;
            t["targetBottom"] = 100;
            t["reason"] = "Activity";
            t["identifier"] = MongoObjectId.Coerce(HashedKey);
        });
        Treatment TargetOf(string key, DateTimeOffset when, string reason) => new()
        {
            Id = key,
            EventType = "Temporary Target",
            Duration = 30,
            TargetTop = 120,
            TargetBottom = 100,
            Reason = reason,
            CreatedAt = when.ToString("O"),
            DataSource = NightscoutSource,
        };
        await PublishAsync(TargetOf(HashedKey, _started, "Eating Soon"));
        await PublishAsync(TargetOf(id, at, "Activity"));
        var key = onCopy ? id : HashedKey;
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            var span = await db.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == key);
            var metadata = JsonNode.Parse(span.MetadataJson!)!.AsObject();
            metadata["targetTop"] = 140;
            await PutAsync($"/api/v4/state-spans/{span.Id}", new
            {
                metadata,
                endMills = new DateTimeOffset(span.StartTimestamp).AddMinutes(10).ToUnixTimeMilliseconds(),
            });
        }

        await ReadLastHoursAsync();

        var kept = (await IntervalsAsync()).Should().ContainSingle().Subject;
        (kept.LegacyId, kept.Start, kept.End).Should().Be((HashedKey, at.UtcDateTime, at.UtcDateTime.AddMinutes(10)));
        var served = (await ServedNearAsync(at)).Should().ContainSingle().Subject;
        ((double)served["targetTop"]!).Should().Be(140);
        ((double)served["targetBottom"]!).Should().Be(100);
        ((double)served["duration"]!).Should().Be(10);
        ((string)served["reason"]!).Should().Be("Activity");
    }

    /// <summary>The source moved the temp basal again after the correction, which the audit log still holds.</summary>
    [Fact]
    public async Task A_correction_the_source_wrote_over_does_not_hold_back_a_later_move()
    {
        var id = MongoObjectId.NewObjectId();
        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds());
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = "Temp Basal";
            t["duration"] = 30;
            t["absolute"] = 1.5;
            t["identifier"] = MongoObjectId.Coerce(HashedKey);
        });
        Treatment BasalOf(string key, DateTimeOffset when) => new()
        {
            Id = key,
            EventType = "Temp Basal",
            Duration = 30,
            Absolute = 1.5,
            CreatedAt = when.ToString("O"),
            DataSource = NightscoutSource,
        };
        await PublishAsync(BasalOf(HashedKey, _started));
        var stored = (await IntervalsAsync()).Single();
        await CorrectAsPersonAsync("TempBasal", stored.Id, stored.Start.AddMinutes(5), stored.Start.AddMinutes(20), marked: false);
        await PublishAsync(BasalOf(HashedKey, _started.AddHours(2)));
        await PublishAsync(BasalOf(id, at));

        await ReadLastHoursAsync();

        (await IntervalsAsync()).Should().ContainSingle().Which.Should().Match<(Guid Id, string? LegacyId, DateTime Start, DateTime? End)>(
            i => i.Start == at.UtcDateTime && i.End == at.UtcDateTime.AddMinutes(30));
    }

    private async Task<List<(Guid Id, string? LegacyId, DateTime Start, DateTime? End)>> IntervalsAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return
        [
            .. (await db.TempBasals.AsNoTracking().ToListAsync()).Select(t => (t.Id, t.LegacyId, t.Timestamp, t.EndTimestamp)),
            .. (await db.StateSpans.AsNoTracking().ToListAsync()).Select(s => (s.Id, s.LegacyId, s.StartTimestamp, s.EndTimestamp)),
        ];
    }

    /// <summary>
    /// Writes the times, the audit row and the marks that a person's edit through the API leaves. One made before the table
    /// had marks is without them.
    /// </summary>
    private async Task CorrectAsPersonAsync(string type, Guid row, DateTime? start, DateTime end, bool marked = true)
    {
        await using var scope = OpenScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
        var changes = new Dictionary<string, object> { ["EndTimestamp"] = new { @new = end } };
        if (type == "TempBasal")
        {
            var stored = await db.TempBasals.SingleAsync(t => t.Id == row);
            stored.EndTimestamp = end;
            if (start is { } from)
                (stored.Timestamp, changes["Timestamp"]) = (from, new { @new = from });
            if (marked)
                stored.EditedFields = start is null ? ["EndTimestamp"] : ["EndTimestamp", "Timestamp"];
        }
        else
        {
            var stored = await db.StateSpans.SingleAsync(s => s.Id == row);
            stored.EndTimestamp = end;
            if (start is { } from)
                (stored.StartTimestamp, changes["StartTimestamp"]) = (from, new { @new = from });
            if (marked)
                stored.EditedFields = start is null ? ["EndTimestamp"] : ["EndTimestamp", "Timestamp"];
        }
        db.MutationAuditLog.Add(new MutationAuditLogEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Fixture.TenantId,
            EntityType = type,
            EntityId = row,
            Action = "update",
            ActorSubjectId = Fixture.OwnerSubjectId,
            AuthType = nameof(AuthType.SessionCookie),
            ChangesJson = System.Text.Json.JsonSerializer.Serialize(changes),
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_split_meal_whose_bolus_a_person_changed_gives_its_carbs_up_once(bool deleted)
    {
        var id = await StoreMealAsync();
        var addCarbs = SplitUpstream(id);
        await CatchUpAsync();
        var bolus = (await DosesAsync(id)).Boluses.Single();
        if (deleted)
            await DeleteBolusAsync(bolus.Id);
        else
            await PutAsync($"/api/v4/insulin/boluses/{bolus.Id}", new { timestamp = bolus.At.AddMinutes(-20), insulin = 2 });

        var carbsId = addCarbs();
        await CatchUpAsync();

        (await DosesAsync(id)).Carbs.Should().BeEmpty();
        (await DosesAsync(carbsId)).Carbs.Should().ContainSingle();
    }

    /// <summary>The parts lie under two ids, so the import puts them under one, which removes nothing.</summary>
    [Fact]
    public async Task An_import_of_a_treatment_whose_parts_have_two_ids_stores_each_part_once()
    {
        var (id, at) = await StoreMealMovedByThreeDaysAsync();
        await PublishMealAsync(id, at);
        await using (var scope = OpenScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync())
        {
            await db.Boluses.Where(b => b.LegacyId == id).ExecuteUpdateAsync(s => s.SetProperty(b => b.DeletedAt, DateTime.UtcNow));
            await db.CarbIntakes.Where(c => c.LegacyId == HashedKey).ExecuteUpdateAsync(s => s.SetProperty(c => c.DeletedAt, DateTime.UtcNow));
        }

        await ImportMealAsync(id, at);

        await TheMealAsync(id, at);
    }

    /// <summary>Every live bolus of the tenant, whatever id it is stored under.</summary>
    private async Task<List<(string? LegacyId, DateTime At)>> BolusesAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return [.. (await db.Boluses.AsNoTracking().ToListAsync()).Select(b => (b.LegacyId, b.Timestamp))];
    }

    [Theory]
    [InlineData("Note")]
    [InlineData("Announcement")]
    public async Task The_doses_of_a_note_stored_without_them_come_with_a_sync_of_the_date_range(string eventType)
    {
        var id = MongoObjectId.NewObjectId();
        _upstream.Add(id, _started, t => (t["eventType"], t["notes"], t["insulin"], t["carbs"]) = (eventType, "n", 2, 12));
        await ImportAsync();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            await db.Boluses.IgnoreQueryFilters().Where(b => b.LegacyId == id).ExecuteDeleteAsync();
            await db.CarbIntakes.IgnoreQueryFilters().Where(c => c.LegacyId == id).ExecuteDeleteAsync();
        }

        await CrawlAsync();

        var (boluses, carbs, _) = await DosesAsync(id);
        (boluses.Should().ContainSingle().Subject.Amount, carbs.Should().ContainSingle().Subject.Amount).Should().Be((2, 12));
        (await ServedAtStartAsync()).Should().ContainSingle();
    }

    private sealed record StoredDose(Guid Id, double? Amount, DateTime At, string? Source);

    /// <summary>The live bolus, carbs and temp basal rows stored under <paramref name="id"/>.</summary>
    private async Task<(List<StoredDose> Boluses, List<StoredDose> Carbs, List<StoredDose> TempBasals)> DosesAsync(string id)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var boluses = await db.Boluses.AsNoTracking().Where(b => b.LegacyId == id).ToListAsync();
        var carbs = await db.CarbIntakes.AsNoTracking().Where(c => c.LegacyId == id).ToListAsync();
        var tempBasals = await db.TempBasals.AsNoTracking().Where(t => t.LegacyId == id).ToListAsync();
        return (
            [.. boluses.Select(b => new StoredDose(b.Id, b.Insulin, b.Timestamp, b.DataSource))],
            [.. carbs.Select(c => new StoredDose(c.Id, c.Carbs, c.Timestamp, c.DataSource))],
            [.. tempBasals.Select(t => new StoredDose(t.Id, t.Rate, t.Timestamp, t.DataSource))]);
    }

    private string AddMeal(DateTimeOffset at)
    {
        var id = MongoObjectId.NewObjectId();
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = "Meal Bolus";
            t["insulin"] = 2;
            t["carbs"] = 30;
            t["enteredBy"] = "Loop";
        });
        return id;
    }

    private static void MoveBy(JsonObject treatment, TimeSpan by) =>
        treatment["created_at"] = DateTimeOffset.Parse((string)treatment["created_at"]!).Add(by).UtcDateTime
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    /// <summary>
    /// The bolus stays as it is while the carbs of the same document take their new value and time, and a later
    /// version with a dose that can be read updates that bolus.
    /// </summary>
    [Theory]
    [InlineData("\"2,5\"")]
    [InlineData("""{"units":2.5}""")]
    [InlineData("[2.5]")]
    public async Task A_meal_whose_insulin_cannot_be_read_keeps_its_bolus_until_a_version_that_can(string insulin)
    {
        var id = AddMeal(DateTimeOffset.UtcNow.AddHours(-3));
        AddRecentCarbs();
        await ImportAsync();
        var before = await DosesAsync(id);
        before.Boluses.Should().ContainSingle().Which.Amount.Should().Be(2);

        _upstream.Edit(id, t =>
        {
            t["insulin"] = JsonNode.Parse(insulin);
            t["carbs"] = 45;
            MoveBy(t, TimeSpan.FromMinutes(20));
        });
        for (var sync = 0; sync < 2; sync++)
        {
            (await CatchUpAsync()).DosesUnreadable.Should().Be(1);

            var kept = await DosesAsync(id);
            kept.Boluses.Should().Equal(before.Boluses);
            kept.Carbs.Should().Equal(before.Carbs[0] with { Amount = 45, At = before.Carbs[0].At.AddMinutes(20) });
        }

        _upstream.Edit(id, t => t["insulin"] = 2.5);
        (await CatchUpAsync()).DosesUnreadable.Should().Be(0);

        (await DosesAsync(id)).Boluses.Should().Equal(
            before.Boluses[0] with { Amount = 2.5, At = before.Boluses[0].At.AddMinutes(20) });
    }

    [Fact]
    public async Task A_treatment_deleted_upstream_takes_the_dose_that_was_kept_at_its_old_time()
    {
        var id = AddMeal(DateTimeOffset.UtcNow.AddHours(-3));
        AddRecentCarbs();
        await ImportAsync();
        _upstream.Edit(id, t =>
        {
            t["insulin"] = "2,5";
            MoveBy(t, TimeSpan.FromMinutes(20));
        });
        await CatchUpAsync();
        (await DosesAsync(id)).Boluses.Should().ContainSingle();

        _upstream.Remove(id);
        await CatchUpAsync();

        var after = await DosesAsync(id);
        after.Boluses.Should().BeEmpty();
        after.Carbs.Should().BeEmpty();
    }

    private static readonly TimeSpan OldTime = TimeSpan.FromHours(-2);

    /// <summary>
    /// A meal of <see cref="OldTime"/> whose bolus is kept there while its document, with insulin that cannot be read,
    /// is 18 hours older.
    /// </summary>
    private async Task<string> KeepBolusFarFromItsDocumentAsync()
    {
        var id = AddMeal(DateTimeOffset.UtcNow.Add(OldTime));
        AddRecentCarbs();
        await ImportAsync();
        _upstream.Edit(id, t =>
        {
            t["insulin"] = "2,5";
            MoveBy(t, TimeSpan.FromHours(-18));
        });
        await CatchUpAsync();
        (await DosesAsync(id)).Boluses.Should().ContainSingle();
        return id;
    }

    /// <summary>The write gives the document's treatment another id, so the row has to be found by the one it is stored under.</summary>
    [Fact]
    public async Task The_sync_that_writes_a_document_records_the_dose_it_keeps()
    {
        var id = await KeepBolusFarFromItsDocumentAsync();

        KeptDosesRecorded().Should().Contain(id);
    }

    [Fact]
    public async Task A_kept_dose_stays_recorded_when_its_document_is_written_again()
    {
        var id = await KeepBolusFarFromItsDocumentAsync();

        _upstream.Edit(id, t => t["carbs"] = 45);
        _state.Resume.Remove("TreatmentsFullReconcile");
        await CatchUpAsync();

        (await DosesAsync(id)).Carbs.Should().ContainSingle().Which.Amount.Should().Be(45);
        KeptDosesRecorded().Should().Contain(id);
    }

    private string KeptDosesRecorded() => _state.Vendor.Should().ContainKey("KeptDoses").WhoseValue!.ToJsonString();

    /// <summary>The document is out of the window and out of reach of a lookup around the bolus, but the source holds it.</summary>
    [Fact]
    public async Task A_kept_dose_stays_when_its_document_leaves_the_window()
    {
        var id = await KeepBolusFarFromItsDocumentAsync();
        var kept = (await DosesAsync(id)).Boluses;

        _upstream.Edit(id, t => MoveBy(t, TimeSpan.FromHours(-20)));
        await CatchUpAsync();

        (await DosesAsync(id)).Boluses.Should().Equal(kept);
        _upstream.IdReads.Should().Contain($"count=1&find[_id]={id}");
    }

    [Fact]
    public async Task A_kept_dose_far_from_its_document_goes_when_the_document_is_deleted()
    {
        var id = await KeepBolusFarFromItsDocumentAsync();

        _upstream.Remove(id);
        await CatchUpAsync();

        var after = await DosesAsync(id);
        after.Boluses.Should().BeEmpty();
        after.Carbs.Should().BeEmpty();
        _state.Vendor.Should().NotContainKey("KeptDoses");
    }

    /// <summary>
    /// A bolus stored before the window, which is the only row of a document that is in it with insulin that cannot be
    /// read.
    /// </summary>
    private async Task<string> KeepBolusBeforeTheWindowAsync()
    {
        var id = MongoObjectId.NewObjectId();
        _upstream.Add(id, DateTimeOffset.UtcNow.AddHours(-40), t => Correction(t, 2));
        AddRecentCarbs();
        await ImportAsync();
        _upstream.Edit(id, t =>
        {
            t["insulin"] = "2,5";
            MoveBy(t, TimeSpan.FromHours(37));
        });
        await CatchUpAsync();
        (await DosesAsync(id)).Boluses.Should().ContainSingle().Which.Amount.Should().Be(2);
        return id;
    }

    private static void Correction(JsonObject treatment, double insulin)
    {
        treatment["eventType"] = "Correction Bolus";
        treatment["insulin"] = insulin;
        treatment["enteredBy"] = "Loop";
    }

    [Fact]
    public async Task A_dose_kept_before_the_window_goes_when_its_document_is_deleted()
    {
        var id = await KeepBolusBeforeTheWindowAsync();

        _upstream.Remove(id);
        await CatchUpAsync();

        (await DosesAsync(id)).Boluses.Should().BeEmpty();
        _state.Vendor.Should().NotContainKey("KeptDoses");
    }

    [Fact]
    public async Task A_dose_kept_before_the_window_stays_when_its_document_moves_again()
    {
        var id = await KeepBolusBeforeTheWindowAsync();
        var kept = (await DosesAsync(id)).Boluses;

        _upstream.Edit(id, t => MoveBy(t, TimeSpan.FromHours(-60)));
        await CatchUpAsync();

        (await DosesAsync(id)).Boluses.Should().Equal(kept);
    }

    /// <summary>The bolus stays while the lookup fails, and goes once the source answers it.</summary>
    [Theory]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task A_kept_dose_stays_while_a_lookup_by_id_is_refused(HttpStatusCode status)
    {
        var id = await KeepBolusBeforeTheWindowAsync();

        _upstream.Remove(id);
        _upstream.IdReadAnswer = status;
        await SyncAsync(new SyncRequest { DataTypes = [.. TreatmentTypes] });
        (await DosesAsync(id)).Boluses.Should().ContainSingle();

        _upstream.IdReadAnswer = null;
        await CatchUpAsync();
        (await DosesAsync(id)).Boluses.Should().BeEmpty();
    }

    /// <summary>Only the second find for the document fails, by its <c>_id</c> as a string; the source answers the first and the canary.</summary>
    [Fact]
    public async Task A_kept_dose_stays_while_the_request_for_its_document_fails()
    {
        var id = await KeepBolusFarFromItsDocumentAsync();

        _upstream.Remove(id);
        _upstream.FailsWithBadGateway = query => query.Contains($"find[_id][$regex]=^({id})$", StringComparison.Ordinal);
        await CatchUpAsync();
        (await DosesAsync(id)).Boluses.Should().ContainSingle();

        _upstream.FailsWithBadGateway = null;
        await CatchUpAsync();
        (await DosesAsync(id)).Boluses.Should().BeEmpty();
    }

    [Theory]
    [InlineData("absolute")]
    [InlineData("rate")]
    public async Task A_temp_basal_whose_rate_cannot_be_read_keeps_the_stored_rate(string field)
    {
        var id = MongoObjectId.NewObjectId();
        _upstream.Add(id, DateTimeOffset.UtcNow.AddHours(-3), t =>
        {
            t["eventType"] = "Temp Basal";
            t["duration"] = 30;
            t[field] = 0.8;
            t["enteredBy"] = "Loop";
        });
        AddRecentCarbs();
        await ImportAsync();
        var before = (await DosesAsync(id)).TempBasals;
        before.Should().ContainSingle().Which.Amount.Should().Be(0.8);

        _upstream.Edit(id, t => t[field] = "0,8");
        await CatchUpAsync();

        (await DosesAsync(id)).TempBasals.Should().Equal(before);
    }

    [Fact]
    public async Task A_temp_basal_changed_to_a_bolus_is_replaced_once_its_insulin_can_be_read()
    {
        var id = MongoObjectId.NewObjectId();
        _upstream.Add(id, DateTimeOffset.UtcNow.AddHours(-3), t =>
        {
            t["eventType"] = "Temp Basal";
            t["duration"] = 30;
            t["absolute"] = 0.8;
            t["enteredBy"] = "Loop";
        });
        AddRecentCarbs();
        await ImportAsync();
        var before = (await DosesAsync(id)).TempBasals;

        _upstream.Edit(id, t =>
        {
            t["eventType"] = "Correction Bolus";
            t["insulin"] = "2,5";
            t.Remove("absolute");
            t.Remove("duration");
        });
        await CatchUpAsync();
        var kept = await DosesAsync(id);
        kept.TempBasals.Should().ContainSingle().And.Equal(before);
        kept.Boluses.Should().BeEmpty();

        _upstream.Edit(id, t => t["insulin"] = 2.5);
        await CatchUpAsync();

        var corrected = await DosesAsync(id);
        corrected.TempBasals.Should().BeEmpty();
        corrected.Boluses.Should().ContainSingle().Which.Amount.Should().Be(2.5);
    }

    [Fact]
    public async Task A_treatment_first_pulled_with_a_dose_that_cannot_be_read_stores_no_zero_in_its_place()
    {
        var id = AddMeal(DateTimeOffset.UtcNow.AddHours(-3));
        _upstream.Edit(id, t =>
        {
            t["insulin"] = "2,5";
            t["carbs"] = 0;
        });
        AddRecentCarbs();

        await ImportAsync();

        var stored = await DosesAsync(id);
        stored.Boluses.Should().BeEmpty();
        stored.Carbs.Should().BeEmpty();
    }

    private string AddTrioOverride(DateTimeOffset start, int duration)
    {
        var id = MongoObjectId.NewObjectId();
        _upstream.Add(id, start, t =>
        {
            t["eventType"] = "Exercise";
            t["enteredBy"] = "Trio";
            t["notes"] = "Walk";
            t["duration"] = duration;
        });
        return id;
    }

    [Theory]
    [InlineData(43200)]
    [InlineData(4315)]
    [Trait("Compatibility", "TrioSync")]
    public async Task Trio_replaces_an_override_under_a_new_id_at_the_original_start(int duration)
    {
        var start = DateTimeOffset.UtcNow.AddHours(-72);
        var id = AddTrioOverride(start, duration);
        AddRecentCarbs();
        await ImportAsync();
        (await ServedNearAsync(start)).Should().ContainSingle().Which["duration"]!.GetValue<double>().Should().Be(duration);

        await CatchUpAsync();
        _upstream.Remove(id);
        AddTrioOverride(start, 4290);
        await CatchUpAsync();

        (await ServedNearAsync(start)).Should().ContainSingle().Which["duration"]!.GetValue<double>().Should().Be(4290);
        _upstream.Writes.Should().BeEmpty();
    }

    [Fact]
    [Trait("Compatibility", "TrioSync")]
    public async Task An_unreliable_lookup_leaves_the_original_until_the_replacement_is_confirmed()
    {
        const int duration = 4315;
        var start = DateTimeOffset.UtcNow.AddHours(-72);
        var id = AddTrioOverride(start, duration);
        var canary = AddRecentCarbs();
        await ImportAsync();
        _upstream.Remove(id);
        AddTrioOverride(start, 4200);
        _upstream.FindsNothing = query => query.Contains(canary);
        await CatchUpAsync();
        (await ServedNearAsync(start)).Should().ContainSingle().Which["duration"]!.GetValue<double>().Should().Be(duration);

        _upstream.FindsNothing = null;
        await CatchUpAsync();
        (await ServedNearAsync(start)).Should().ContainSingle().Which["duration"]!.GetValue<double>().Should().Be(4200);
        _upstream.Writes.Should().BeEmpty();
    }

    [Fact]
    [Trait("Compatibility", "TrioSync")]
    public async Task A_sync_between_Trio_delete_and_repost_checks_the_original_start_again()
    {
        var id = AddTrioOverride(_started, 43200);
        AddRecentCarbs();
        await ImportAsync();
        await CatchUpAsync();
        _upstream.Remove(id);
        AddCarbs(_started);
        AddTrioOverride(_started.AddSeconds(1), 60);
        await CatchUpAsync();
        (await ServedAtStartAsync()).Should().BeEmpty();

        AddTrioOverride(_started, 4200);
        await CatchUpAsync();
        (await ServedAtStartAsync()).Should().ContainSingle().Which["duration"]!.GetValue<double>().Should().Be(4200);
        _upstream.Writes.Should().BeEmpty();
    }

    /// <summary>
    /// The length a person gave the override in Nocturne differs from the one Nightscout still has, which is no edit
    /// made there. One that is made there later is followed.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Compatibility", "TrioSync")]
    public async Task A_Trio_override_a_person_ended_stays_ended_until_the_source_changes_it(bool changes)
    {
        var length = Math.Floor((DateTimeOffset.UtcNow - _started).TotalMinutes) - 1;
        var id = AddTrioOverride(_started, 43200);
        AddRecentCarbs();
        await ImportAsync();
        await CatchUpAsync();
        var ended = await AuthenticatedClient.PutAsJsonAsync(
            $"/api/v4/state-spans/{id}", new { endMills = _started.AddMinutes(length).ToUnixTimeMilliseconds() });
        ended.StatusCode.Should().Be(HttpStatusCode.OK, await ended.Content.ReadAsStringAsync());

        await CatchUpAsync();
        await CatchUpAsync();
        (await ServedAtStartAsync()).Should().ContainSingle().Which["duration"]!.GetValue<double>().Should().BeApproximately(length, 0.01);

        if (!changes)
            return;
        _upstream.Edit(id, t => t["duration"] = 3000);
        await CatchUpAsync();
        (await ServedAtStartAsync()).Should().ContainSingle().Which["duration"]!.GetValue<double>().Should().BeApproximately(3000, 0.01);
    }

    [Fact]
    [Trait("Compatibility", "TrioSync")]
    public async Task A_ranged_reimport_repairs_a_Trio_override_stored_without_duration()
    {
        var id = AddTrioOverride(_started, 0);
        AddRecentCarbs();
        await ImportAsync();
        (await ServedAtStartAsync()).Should().ContainSingle().Which["duration"]!.GetValue<double>().Should().Be(0);

        _upstream.Edit(id, t => t["duration"] = 45);
        await ImportAsync();
        (await ServedAtStartAsync()).Should().ContainSingle().Which["duration"]!.GetValue<double>().Should().Be(45);
    }

    [Fact]
    public async Task An_override_ended_upstream_days_after_it_began_is_served_with_its_duration()
    {
        var id = AddOverride();
        AddRecentCarbs();
        await ImportAsync();
        (await ServedAtStartAsync()).Should().ContainSingle().Which["durationType"]!.GetValue<string>().Should().Be("indefinite");

        _upstream.Edit(id, Ended);
        await CatchUpAsync();

        _upstream.IdReads.Should().Contain(read => read.Contains($"find[_id][$in][0]={id}"));
        var served = (await ServedAtStartAsync()).Should().ContainSingle().Subject;
        served["eventType"]!.GetValue<string>().Should().Be("Temporary Override");
        served["duration"]!.GetValue<double>().Should().BeApproximately(4320, 0.001);
        served.ContainsKey("durationType").Should().BeFalse();

        var reads = _upstream.IdReads.Count();
        await CatchUpAsync();
        _upstream.IdReads.Should().HaveCount(reads, "an override with a duration is no longer open");
    }

    /// <summary>
    /// An indefinite override a later one replaced: the store closes its span at the next one's start,
    /// but serves it as indefinite until the source gives it a duration.
    /// </summary>
    [Fact]
    public async Task An_override_a_later_one_replaced_is_served_with_the_duration_it_is_given()
    {
        var id = AddOverride();
        _upstream.Add(MongoObjectId.NewObjectId(), _started.AddHours(2), Indefinite);
        AddRecentCarbs();
        await ImportAsync();
        (await ServedAtStartAsync()).Should().ContainSingle().Which["durationType"]!.GetValue<string>().Should().Be("indefinite");

        _upstream.Edit(id, t =>
        {
            t.Remove("durationType");
            t["duration"] = 120;
        });
        await CatchUpAsync();

        var served = (await ServedAtStartAsync()).Should().ContainSingle().Subject;
        served["duration"]!.GetValue<double>().Should().BeApproximately(120, 0.001);
        served.ContainsKey("durationType").Should().BeFalse();
    }

    /// <summary>
    /// More open overrides than one sync reads. The next sync goes on from the position the last one
    /// kept, through a start two of them share, so the store's order and the position read back from
    /// the connector state agree to the tick.
    /// </summary>
    [Fact]
    public async Task Open_overrides_past_one_sync_are_read_by_the_next_from_where_it_stopped()
    {
        const int perSync = NightscoutConnectorServiceBase<NightscoutConnectorConfiguration>.OpenSpansPerSync;
        var ids = Enumerable.Range(0, perSync + 2).Select(i => $"6a0000000000000000{i:x6}").ToList();
        for (var i = 0; i < ids.Count; i++)
            _upstream.Add(ids[i], _started.AddMinutes(i == perSync ? perSync - 1 : i), Indefinite);
        AddRecentCarbs();
        await ImportAsync();

        await CatchUpAsync();
        var first = _upstream.IdReads.Should().ContainSingle().Subject;
        await CatchUpAsync();
        var second = _upstream.IdReads.Skip(1).Should().ContainSingle().Subject;

        ids.Take(perSync).Should().OnlyContain(id => first.Contains(id));
        ids.Skip(perSync).Should().OnlyContain(id => !first.Contains(id));
        second.Should().Contain($"find[_id][$in][0]={ids[perSync]}").And.Contain($"find[_id][$in][1]={ids[perSync + 1]}");
        second.Should().NotContain("[$in][2]");
        _state.Vendor.Should().NotContainKey("OpenSpansRecheckedThrough", "the newest were read");
    }

    private static void Target(JsonObject t)
    {
        t["eventType"] = "Temporary Target";
        t["enteredBy"] = "AndroidAPS";
        t["targetTop"] = 140;
        t["targetBottom"] = 140;
        t["units"] = "mg/dl";
        t["duration"] = 120;
    }

    private static void FiniteOverride(JsonObject t)
    {
        t["eventType"] = "Temporary Override";
        t["enteredBy"] = "Loop";
        t["duration"] = 120;
    }

    private string AddClosed(bool target, DateTimeOffset at)
    {
        var id = MongoObjectId.NewObjectId();
        _upstream.Add(id, at, target ? Target : FiniteOverride);
        return id;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_closed_span_of_days_ago_is_served_with_the_duration_the_source_gave_it_later(bool target)
    {
        var id = AddClosed(target, _started);
        AddRecentCarbs();
        await ImportAsync();
        (await ServedAtStartAsync()).Should().ContainSingle().Which["duration"]!.GetValue<double>().Should().BeApproximately(120, 0.001);

        _upstream.Edit(id, t => t["duration"] = 30);
        await CatchUpAsync();

        (await ServedAtStartAsync()).Should().ContainSingle().Which["duration"]!.GetValue<double>().Should().BeApproximately(30, 0.001);
        _upstream.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_closed_span_the_source_marked_invalid_later_is_no_longer_served()
    {
        var id = AddClosed(target: true, _started);
        AddRecentCarbs();
        await ImportAsync();

        _upstream.Edit(id, t => t["isValid"] = false);
        await CatchUpAsync();

        (await ServedAtStartAsync()).Should().BeEmpty();
    }

    /// <summary>A span is paged by one of the two queries: the closed one only with an end, in the window asked for.</summary>
    [Fact]
    public async Task The_store_pages_a_span_as_open_or_as_closed_and_not_as_both()
    {
        var open = AddOverride();
        var target = AddClosed(target: true, _started.AddHours(1));
        var finite = AddClosed(target: false, _started.AddHours(5));
        var running = MongoObjectId.NewObjectId();
        _upstream.Add(running, _started.AddHours(9), Indefinite);
        AddRecentCarbs();
        await ImportAsync();

        await using var scope = OpenScope();
        var treatments = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments;
        async Task<List<StoredTreatmentKey>> ClosedAsync(DateTimeOffset from, DateTimeOffset before, StoredTreatmentKey? after = null) =>
            [.. await treatments.GetClosedSpanTreatmentsAsync(
                "nightscout-connector", from.UtcDateTime, before.UtcDateTime, after, 10, CancellationToken.None)];

        (await treatments.GetOpenSpanTreatmentsAsync("nightscout-connector", null, 10, CancellationToken.None))
            .Select(s => s.LegacyId).Should().Equal(open, running);
        var closed = await ClosedAsync(_started, _started.AddHours(10));
        closed.Select(s => s.LegacyId).Should().Equal(target, finite);
        (await ClosedAsync(_started, _started.AddHours(10), closed[0])).Select(s => s.LegacyId).Should().Equal(finite);
        (await ClosedAsync(_started, _started.AddHours(4))).Select(s => s.LegacyId).Should().Equal(target);
        (await ClosedAsync(_started.AddHours(4), _started.AddHours(10))).Select(s => s.LegacyId).Should().Equal(finite);
    }

    [Fact]
    public async Task The_store_says_which_open_spans_have_no_end_yet()
    {
        var replaced = AddOverride();
        var running = MongoObjectId.NewObjectId();
        _upstream.Add(running, _started.AddHours(2), Indefinite);
        AddRecentCarbs();
        await ImportAsync();

        await using var scope = OpenScope();
        var open = await scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments
            .GetOpenSpanTreatmentsAsync("nightscout-connector", null, 10, CancellationToken.None);

        open.Select(span => (span.LegacyId, span.Running)).Should().Equal((replaced, false), (running, true));
        open.Should().OnlyContain(span => span.Fingerprinted);
    }

    [Fact]
    public async Task An_override_the_source_marked_invalid_is_no_longer_served()
    {
        var id = AddOverride();
        AddRecentCarbs();
        await ImportAsync();
        (await ServedAtStartAsync()).Should().ContainSingle();

        _upstream.Edit(id, t => t["isValid"] = false);
        await CatchUpAsync();

        (await ServedAtStartAsync()).Should().BeEmpty();
    }

    private string AddOfType(string eventType, DateTimeOffset at)
    {
        var id = MongoObjectId.NewObjectId();
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = eventType;
            t["enteredBy"] = "AndroidAPS";
            switch (eventType)
            {
                case "Correction Bolus":
                    t["insulin"] = 2;
                    break;
                case "Meal Bolus":
                    t["insulin"] = 2;
                    t["carbs"] = 30;
                    break;
                case "Carb Correction":
                    t["carbs"] = 30;
                    break;
                case "Temp Basal":
                    t["absolute"] = 0.8;
                    t["duration"] = 30;
                    break;
                case "Temporary Target":
                    t["targetTop"] = 140;
                    t["targetBottom"] = 140;
                    t["units"] = "mg/dl";
                    t["duration"] = 45;
                    break;
                case "Profile Switch":
                    t["profile"] = "Default";
                    t["duration"] = 45;
                    break;
                case "Temporary Override" or "Exercise":
                    t["duration"] = 45;
                    break;
            }
        });
        return id;
    }

    private sealed record StoredRow(Guid Id, DateTime? DeletedAt);

    /// <summary>Every row stored under <paramref name="id"/>, deleted ones included, less the suspension a pump event opened.</summary>
    private async Task<List<StoredRow>> RowsAsync(string id)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var rows = new List<StoredRow>();
        async Task ReadAsync<T>(IQueryable<T> table) where T : class, ILegacyIdentified =>
            rows.AddRange(await table.IgnoreQueryFilters().AsNoTracking()
                .Where(r => r.TenantId == Fixture.TenantId && r.LegacyId == id)
                .Select(r => new StoredRow(r.Id, r.DeletedAt))
                .ToListAsync());

        await ReadAsync(db.Boluses);
        await ReadAsync(db.CarbIntakes);
        await ReadAsync(db.TempBasals);
        await ReadAsync(db.DeviceEvents);
        await ReadAsync(db.ProfileActivations);
        await ReadAsync(db.StateSpans.Where(s => s.Category != nameof(StateSpanCategory.PumpMode)));
        return [.. rows.OrderBy(r => r.Id)];
    }

    private async Task CatchUpInFullAsync()
    {
        _state.Resume.Remove("TreatmentsFullReconcile");
        await CatchUpAsync();
    }

    /// <summary>
    /// The edit changes nothing but <c>isValid</c>, on a treatment the crawl does not read again. A span with a
    /// duration is not one of the open spans, which are read by id.
    /// </summary>
    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Meal Bolus")]
    [InlineData("Carb Correction")]
    [InlineData("Temp Basal")]
    [InlineData("Temporary Target")]
    [InlineData("Temporary Override")]
    [InlineData("Exercise")]
    [InlineData("Profile Switch")]
    [InlineData("Pump Suspend")]
    [InlineData("Pump Resume")]
    public async Task A_treatment_the_source_marked_invalid_is_deleted_and_not_written_again(string eventType)
    {
        var at = DateTimeOffset.UtcNow.AddHours(-3);
        var id = AddOfType(eventType, at);
        AddRecentCarbs();
        await ImportAsync();
        (await ServedNearAsync(at)).Should().ContainSingle();

        _upstream.Edit(id, t => t["isValid"] = false);
        await CatchUpInFullAsync();

        (await ServedNearAsync(at)).Should().BeEmpty();
        var deleted = await RowsAsync(id);
        deleted.Should().NotBeEmpty().And.OnlyContain(r => r.DeletedAt != null);

        await CatchUpInFullAsync();
        (await RowsAsync(id)).Should().Equal(deleted);
    }

    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Temp Basal")]
    [InlineData("Temporary Target")]
    [InlineData("Profile Switch")]
    [InlineData("Pump Suspend")]
    [InlineData("Pump Resume")]
    public async Task A_treatment_the_source_marks_valid_again_comes_back(string eventType)
    {
        var at = DateTimeOffset.UtcNow.AddHours(-3);
        var id = AddOfType(eventType, at);
        AddRecentCarbs();
        await ImportAsync();
        _upstream.Edit(id, t => t["isValid"] = false);
        await CatchUpInFullAsync();
        (await ServedNearAsync(at)).Should().BeEmpty();

        _upstream.Edit(id, t => t["isValid"] = true);
        await CatchUpInFullAsync();

        (await ServedNearAsync(at)).Should().ContainSingle();
    }

    [Fact]
    public async Task An_override_gone_from_the_source_is_no_longer_served()
    {
        var id = AddOverride();
        AddRecentCarbs();
        await ImportAsync();
        (await ServedAtStartAsync()).Should().ContainSingle();

        _upstream.Remove(id);
        await CatchUpAsync();

        (await ServedAtStartAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_override_the_user_deleted_stays_deleted_when_it_ends_upstream()
    {
        var id = AddOverride();
        AddRecentCarbs();
        await ImportAsync();
        (await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{id}")).IsSuccessStatusCode.Should().BeTrue();
        (await ServedAtStartAsync()).Should().BeEmpty();

        _upstream.Edit(id, Ended);
        await CatchUpAsync();

        _upstream.IdReads.Should().BeEmpty("a deleted override is not open");
        (await ServedAtStartAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// The user's own override, as write-back left it upstream on 15.0.7 and later: under a
    /// <c>_id</c> the upstream minted, with the override's key as <c>identifier</c>. Its import is
    /// recognised as the echo and stores nothing, so the connector holds no open span for it, and an
    /// end given to the copy upstream is not read back as a second override.
    /// </summary>
    [Fact]
    public async Task An_override_written_back_is_not_stored_again_when_its_copy_ends_upstream()
    {
        var key = MongoObjectId.NewObjectId();
        var created = _started.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[]
        {
            new { _id = key, eventType = "Temporary Override", created_at = created, durationType = "indefinite", reason = "Exercise", enteredBy = "nocturne" },
        })).IsSuccessStatusCode.Should().BeTrue();

        var copy = MongoObjectId.NewObjectId();
        _upstream.Add(copy, _started, t =>
        {
            Indefinite(t);
            t["identifier"] = key;
            t["reason"] = "Exercise";
            t["enteredBy"] = "nocturne";
        });
        AddRecentCarbs();
        await ImportAsync();

        _upstream.Edit(copy, Ended);
        await CatchUpAsync();
        await CatchUpAsync();

        _upstream.IdReads.Should().NotContain(read => read.Contains(copy) || read.Contains(key),
            "only the connector's own spans are read again");
        var served = (await ServedAtStartAsync()).Should().ContainSingle().Subject;
        served["reason"]!.GetValue<string>().Should().Be("Exercise");
        served["durationType"]!.GetValue<string>().Should().Be("indefinite");
    }

    /// <summary>Refuses every recent publish of more than one treatment, so the connector sends each alone.</summary>
    private sealed class RefusesRecentBatches : IInterceptor
    {
        public void Intercept(Castle.DynamicProxy.IInvocation invocation)
        {
            if (invocation.Method.Name == nameof(ITreatmentPublisher.PublishRecentTreatmentsAsync)
                && ((IEnumerable<Treatment>)invocation.Arguments[0]!).Count() > 1)
                invocation.ReturnValue = Task.FromResult<int?>(null);
            else
                invocation.Proceed();
        }
    }

    private const string CrawledPages = "in two pages of a crawl";
    private const string RecentBatches = "in two batches of the recent publish";
    private const string OneAtATime = "one at a time after a refused batch";

    /// <summary>
    /// Two documents of one dose, stored and linked as copies, in the time the sync of <paramref name="calls"/> reads.
    /// </summary>
    /// <returns>The id of the document that stays a dose, and of the one to re-type.</returns>
    private async Task<(string Kept, string Copy)> StoreLinkedCopiesAsync(string calls, bool copyNewer)
    {
        var at = calls == CrawledPages ? _started : DateTimeOffset.UtcNow.AddHours(-3);
        var (kept, copy) = (MongoObjectId.NewObjectId(), MongoObjectId.NewObjectId());
        _upstream.Add(kept, at, t => Correction(t, 5));
        _upstream.Add(copy, at.AddMinutes(copyNewer ? 1 : -1), t => Correction(t, 5));
        AddRecentCarbs();
        await ImportAsync();

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            var rows = await db.Boluses.Where(b => b.LegacyId == kept || b.LegacyId == copy).ToListAsync();
            rows.Should().HaveCount(2);
            Guid[] ids = [.. rows.Select(b => b.Id)];
            await db.LinkedRecords.Where(l => ids.Contains(l.RecordId)).ExecuteDeleteAsync();
            var canonical = Guid.CreateVersion7();
            foreach (var row in rows)
            {
                row.IsDuplicate = row.LegacyId == kept;
                db.LinkedRecords.Add(new LinkedRecordEntity
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = Fixture.TenantId,
                    CanonicalId = canonical,
                    RecordType = RecordTypeKeys.Key(RecordType.Bolus),
                    RecordId = row.Id,
                    SourceTimestamp = new DateTimeOffset(row.Timestamp).ToUnixTimeMilliseconds(),
                    DataSource = "nightscout-connector",
                    IsPrimary = !row.IsDuplicate,
                });
            }

            await db.SaveChangesAsync();
        }

        _refusesBatches = calls == OneAtATime;
        _config.MaxCount = calls == OneAtATime ? _config.MaxCount : 1;
        return (kept, copy);
    }

    private Task ReadAgainAsync(string calls) => calls == CrawledPages ? CrawlAsync() : CatchUpAsync();

    private static void Retype(JsonObject treatment)
    {
        treatment.Remove("insulin");
        treatment["eventType"] = "Note";
        treatment["notes"] = "synthetic text";
    }

    [Theory]
    [InlineData(CrawledPages, false)]
    [InlineData(CrawledPages, true)]
    [InlineData(RecentBatches, false)]
    [InlineData(RecentBatches, true)]
    [InlineData(OneAtATime, false)]
    [InlineData(OneAtATime, true)]
    public async Task A_bolus_the_source_still_serves_stays_and_leads_when_another_call_of_the_sync_retypes_its_copy(
        string calls, bool copyNewer)
    {
        var (kept, copy) = await StoreLinkedCopiesAsync(calls, copyNewer);
        var before = (await DosesAsync(kept)).Boluses;

        _upstream.Edit(copy, Retype);
        await ReadAgainAsync(calls);

        (await DosesAsync(kept)).Boluses.Should().ContainSingle().And.Equal(before);
        (await DosesAsync(copy)).Boluses.Should().BeEmpty();
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Notes.CountAsync(n => n.LegacyId == copy)).Should().Be(1);
        (await db.Boluses.Where(b => b.LegacyId == kept).Select(b => b.IsDuplicate).SingleAsync()).Should().BeFalse();
        (await db.LinkedRecords.Where(l => l.RecordId == before[0].Id).Select(l => l.IsPrimary).SingleAsync()).Should().BeTrue();
    }

    [Theory]
    [InlineData(CrawledPages)]
    [InlineData(RecentBatches)]
    [InlineData(OneAtATime)]
    public async Task A_bolus_the_source_no_longer_holds_goes_with_its_retyped_copy(string calls)
    {
        var (gone, copy) = await StoreLinkedCopiesAsync(calls, copyNewer: true);

        _upstream.Edit(copy, Retype);
        _upstream.Remove(gone);
        await ReadAgainAsync(calls);

        (await DosesAsync(gone)).Boluses.Should().BeEmpty();
        (await DosesAsync(copy)).Boluses.Should().BeEmpty();
    }

    private const string Suspend = "Pump Suspend";
    private const string Resume = "Pump Resume";

    private readonly DateTimeOffset _suspended = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-6).ToUnixTimeMilliseconds());

    private DateTimeOffset Minute(int minutes) => _suspended.AddMinutes(minutes);

    private string AddPumpEvent(string eventType, int minute)
    {
        var id = MongoObjectId.NewObjectId();
        _upstream.Add(id, Minute(minute), t => (t["eventType"], t["enteredBy"]) = (eventType, "Loop"));
        return id;
    }

    private void MovePumpEvent(string id, int minute) => _upstream.Edit(id, t => _upstream.MoveTo(t, Minute(minute)));

    /// <summary>The live pump suspensions as minutes from <see cref="_suspended"/>, the end null while one is open.</summary>
    private async Task<List<(double From, double? To)>> SuspendedMinutesAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var spans = await db.StateSpans.AsNoTracking()
            .Where(s => s.Category == nameof(StateSpanCategory.PumpMode) && s.State == nameof(PumpModeState.Suspended)
                && (s.EndTimestamp == null || s.EndTimestamp > s.StartTimestamp))
            .OrderBy(s => s.StartTimestamp).ToListAsync();
        double MinuteOf(DateTime at) => (at - _suspended.UtcDateTime).TotalMinutes;
        return [.. spans.Select(s => (MinuteOf(s.StartTimestamp), s.EndTimestamp is { } end ? MinuteOf(end) : (double?)null))];
    }

    private async Task<List<(DateTime At, DateTime Changed)>> PumpEventsAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return [.. (await db.DeviceEvents.AsNoTracking().OrderBy(e => e.Id).ToListAsync()).Select(e => (e.Timestamp, e.SysUpdatedAt))];
    }

    private async Task<List<DateTime>> SuspensionStampsAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.StateSpans.AsNoTracking().OrderBy(s => s.Id).Select(s => s.SysUpdatedAt).ToListAsync();
    }

    /// <summary>
    /// Each case edits one event of a suspension of 30 minutes. A later suspension, open now, stays as it is.
    /// </summary>
    [Theory]
    [InlineData(Suspend, -10, -10, 30)]
    [InlineData(Suspend, 10, 10, 30)]
    [InlineData(Resume, 20, 0, 20)]
    [InlineData(Resume, 45, 0, 45)]
    [InlineData(Suspend, 40, 40, 200)]
    [InlineData(Resume, -10, 0, 200)]
    public async Task A_pump_suspend_or_resume_moved_upstream_takes_its_suspension_along(
        string eventType, int movedTo, double from, double to)
    {
        var suspend = AddPumpEvent(Suspend, 0);
        var resume = AddPumpEvent(Resume, 30);
        AddPumpEvent(Suspend, 200);
        AddRecentCarbs();
        await ImportAsync();
        (await SuspendedMinutesAsync()).Should().Equal((0, 30), (200, null));

        MovePumpEvent(eventType == Suspend ? suspend : resume, movedTo);
        await CatchUpAsync();

        (await SuspendedMinutesAsync()).Should().Equal((from, to), (200, null));
        (await PumpEventsAsync()).Select(e => e.At).Should().Contain(Minute(movedTo).UtcDateTime);

        var (events, spans) = (await PumpEventsAsync(), await SuspensionStampsAsync());
        await CatchUpAsync();
        (await PumpEventsAsync()).Should().Equal(events, "a second read without a change writes nothing");
        (await SuspensionStampsAsync()).Should().Equal(spans);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(null)]
    public async Task A_suspend_moved_past_its_resume_ends_at_the_next_one(int? next)
    {
        var suspend = AddPumpEvent(Suspend, 0);
        AddPumpEvent(Resume, 30);
        if (next is { } resumed)
            AddPumpEvent(Resume, resumed);
        AddRecentCarbs();
        await ImportAsync();

        MovePumpEvent(suspend, 40);
        await CatchUpAsync();

        (await SuspendedMinutesAsync()).Should().Equal((40, next));
    }

    [Fact]
    public async Task Both_events_of_a_suspension_moved_in_one_sync_take_it_along()
    {
        var suspend = AddPumpEvent(Suspend, 0);
        var resume = AddPumpEvent(Resume, 30);
        AddPumpEvent(Resume, 200);
        AddRecentCarbs();
        await ImportAsync();

        MovePumpEvent(suspend, 60);
        MovePumpEvent(resume, 90);
        await CatchUpAsync();

        (await SuspendedMinutesAsync()).Should().Equal((60, 90));
    }

    [Fact]
    public async Task A_resume_moved_back_opens_the_suspend_its_suspension_covered()
    {
        AddPumpEvent(Suspend, 0);
        var resume = AddPumpEvent(Resume, 30);
        AddPumpEvent(Resume, 200);
        AddRecentCarbs();
        await ImportAsync();
        AddPumpEvent(Suspend, 20);
        await CatchUpAsync();
        (await SuspendedMinutesAsync()).Should().Equal((0, 30));

        MovePumpEvent(resume, 10);
        await CatchUpAsync();

        (await SuspendedMinutesAsync()).Should().Equal((0, 10), (20, 200));
    }

    [Fact]
    public async Task An_open_suspension_moves_with_its_suspend()
    {
        var suspend = AddPumpEvent(Suspend, 0);
        AddRecentCarbs();
        await ImportAsync();

        MovePumpEvent(suspend, 15);
        await CatchUpAsync();

        (await SuspendedMinutesAsync()).Should().Equal((15, null));
    }

    /// <summary>The first resume ended nothing, or a suspension before.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_suspend_moved_back_past_a_resume_ends_there(bool suspendedBefore)
    {
        if (suspendedBefore)
            AddPumpEvent(Suspend, 0);
        AddPumpEvent(Resume, 50);
        var suspend = AddPumpEvent(Suspend, 100);
        AddPumpEvent(Resume, 130);
        AddRecentCarbs();
        await ImportAsync();

        MovePumpEvent(suspend, 40);
        await CatchUpAsync();

        var suspended = await SuspendedMinutesAsync();
        suspended.Should().Contain((40, 50)).And.OnlyContain(s => s.To <= 50);
    }

    [Fact]
    public async Task A_suspend_moved_back_from_the_time_of_a_resume_ends_at_that_resume()
    {
        AddPumpEvent(Resume, 100);
        AddRecentCarbs();
        await ImportAsync();
        var suspend = AddPumpEvent(Suspend, 100);
        AddPumpEvent(Resume, 130);
        await CatchUpAsync();
        (await SuspendedMinutesAsync()).Should().Equal((100, 130));

        MovePumpEvent(suspend, 40);
        await CatchUpAsync();

        (await SuspendedMinutesAsync()).Should().Equal((40, 100));
    }

    /// <summary>The suspension before it, which the suspend had ended, runs to the resume and not to where the suspend now is.</summary>
    [Fact]
    public async Task A_suspend_moved_away_leaves_the_suspension_it_ended_to_the_resume_after_it()
    {
        AddPumpEvent(Suspend, 0);
        var repeated = AddPumpEvent(Suspend, 60);
        AddPumpEvent(Resume, 90);
        AddRecentCarbs();
        await ImportAsync();
        (await SuspendedMinutesAsync()).Should().Equal((0, 60), (60, 90));

        MovePumpEvent(repeated, 200);
        await CatchUpAsync();

        (await SuspendedMinutesAsync()).Should().Equal((0, 90), (200, null));
    }

    [Theory]
    [InlineData(Suspend, 10)]
    [InlineData(Resume, 45)]
    [InlineData(Resume, 20)]
    public async Task An_event_whose_time_a_person_set_stays_with_its_suspension_when_the_source_moves_it(string eventType, int movedTo)
    {
        var suspend = AddPumpEvent(Suspend, 0);
        var resume = AddPumpEvent(Resume, 30);
        AddRecentCarbs();
        await ImportAsync();
        var edited = eventType == Suspend ? suspend : resume;
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            await db.DeviceEvents.Where(e => e.LegacyId == edited)
                .ExecuteUpdateAsync(e => e.SetProperty(x => x.EditedFields, new[] { "Timestamp" }));

        MovePumpEvent(edited, movedTo);
        await CatchUpAsync();

        (await SuspendedMinutesAsync()).Should().Equal((0, 30));
        (await PumpEventsAsync()).Select(e => e.At).Should().BeEquivalentTo([Minute(0).UtcDateTime, Minute(30).UtcDateTime]);
    }

    [Theory]
    [InlineData(25)]
    [InlineData(null)]
    public async Task Times_a_person_set_on_the_suspension_stay_when_its_suspend_moves(int? end)
    {
        var suspend = AddPumpEvent(Suspend, 0);
        if (end is not null)
            AddPumpEvent(Resume, 30);
        AddRecentCarbs();
        await ImportAsync();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            var span = await db.StateSpans.SingleAsync();
            (span.StartTimestamp, span.EndTimestamp) = (Minute(5).UtcDateTime, end is { } at ? Minute(at).UtcDateTime : null);
            await db.SaveChangesAsync();
        }

        MovePumpEvent(suspend, 10);
        await CatchUpAsync();

        (await SuspendedMinutesAsync()).Should().Equal((5, end));
    }

    [Fact]
    public async Task A_suspend_the_source_retyped_as_a_resume_is_left_as_stored()
    {
        var suspend = AddPumpEvent(Suspend, 0);
        AddPumpEvent(Resume, 30);
        AddRecentCarbs();
        await ImportAsync();

        _upstream.Edit(suspend, t => t["eventType"] = Resume);
        await CatchUpAsync();

        (await SuspendedMinutesAsync()).Should().Equal((0, 30));
    }

    /// <summary>
    /// Carbs of three hours ago that hold the one sync identifier of the test, in a document the source stored
    /// <paramref name="storedAfter"/> that time.
    /// </summary>
    private string AddVersion(double grams, TimeSpan storedAfter, Action<JsonObject>? fill = null)
    {
        var at = _doseAt;
        var id = $"{(at + storedAfter).ToUnixTimeSeconds():x8}aabbccddee{Random.Shared.Next(0xFFFFFF):x6}";
        _upstream.Add(id, at, t =>
        {
            t["eventType"] = "Carb Correction";
            t["carbs"] = grams;
            t["enteredBy"] = "Loop";
            t["syncIdentifier"] = $"sync-{_config.Url}";
            fill?.Invoke(t);
        });
        return id;
    }

    private readonly DateTimeOffset _doseAt = DateTimeOffset.UtcNow.AddHours(-3);

    private async Task<List<(string? LegacyId, double Carbs, Guid Row)>> VersionsAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var key = $"sync-{_config.Url}";
        return [.. (await db.CarbIntakes.AsNoTracking().Where(c => c.SyncIdentifier == key).ToListAsync())
            .Select(c => (c.LegacyId, c.Carbs, c.Id))];
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Of_two_documents_of_one_dose_the_one_stored_last_counts_at_every_sync(bool newerFirst)
    {
        _config.MaxCount = 1;
        var first = newerFirst ? AddVersion(45, TimeSpan.FromMinutes(2)) : AddVersion(30, TimeSpan.FromMinutes(1));
        AddRecentCarbs();
        await ImportAsync();
        await CatchUpAsync();
        var row = (await VersionsAsync()).Should().ContainSingle().Subject;
        row.LegacyId.Should().Be(first);

        var second = newerFirst ? AddVersion(30, TimeSpan.FromMinutes(1)) : AddVersion(45, TimeSpan.FromMinutes(2));

        for (var sync = 0; sync < 3; sync++)
        {
            await CatchUpAsync();
            (await VersionsAsync()).Should().Equal((newerFirst ? first : second, 45, row.Row));
        }
        await CrawlAsync();
        (await VersionsAsync()).Should().Equal((newerFirst ? first : second, 45, row.Row));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_dose_follows_the_document_that_is_left_when_the_other_is_deleted(bool newerDeleted)
    {
        var older = AddVersion(30, TimeSpan.FromMinutes(1));
        var newer = AddVersion(45, TimeSpan.FromMinutes(2));
        AddRecentCarbs();
        await ImportAsync();
        await CatchUpAsync();

        _upstream.Remove(newerDeleted ? newer : older);
        await CatchUpAsync();

        (await VersionsAsync()).Select(v => (v.LegacyId, v.Carbs)).Should().Equal(newerDeleted ? (older, 30.0) : (newer, 45.0));
    }

    /// <summary>
    /// The older document keeps a part that the newer one never took, so that it looks unchanged when the newer one goes.
    /// </summary>
    [Theory]
    [MemberData(nameof(LeftDocuments))]
    public async Task A_dose_comes_back_from_the_document_that_is_left_whatever_else_that_one_holds(
        string documents, string end, bool together)
    {
        void Older(JsonObject t) => Fill(t, documents == "note" ? null : 5, 30, documents == "note" ? "lunch" : null);
        void Newer(JsonObject t) => Fill(
            t, documents == "meal and bolus" ? 6 : null, documents == "meal and bolus" ? null : 45, documents == "note" ? "lunch" : null);
        AddVersion(30, TimeSpan.FromMinutes(1), Older);
        AddRecentCarbs();
        if (!together)
            await ImportAsync();
        var newer = AddVersion(45, TimeSpan.FromMinutes(2), Newer);
        if (together)
            await ImportAsync();
        await CatchUpAsync();
        (await AmountsAsync()).Should().Be(documents switch
        {
            "note" => (null, 45),
            "meal and carbs" => (5, 45),
            _ => ((double?)6, (double?)30),
        });

        if (end == "deleted")
            _upstream.Remove(newer);
        else
            _upstream.Edit(newer, t =>
            {
                if (end == "invalid")
                    t["isValid"] = false;
                else
                    Fill(t, null, null, "re-typed");
            });

        for (var sync = 0; sync < 2; sync++)
        {
            await CatchUpAsync();
            (await AmountsAsync()).Should().Be((documents == "note" ? null : (double?)5, (double?)30));
        }

        static void Fill(JsonObject t, double? insulin, double? carbs, string? notes)
        {
            foreach (var field in (string[])["insulin", "carbs", "notes"])
                t.Remove(field);
            t["eventType"] = (insulin, carbs) switch
            {
                (null, null) => "Note",
                (null, _) => "Carb Correction",
                (_, null) => "Correction Bolus",
                _ => "Meal Bolus",
            };
            if (insulin is { } units)
                t["insulin"] = units;
            if (carbs is { } grams)
                t["carbs"] = grams;
            if (notes is not null)
                t["notes"] = notes;
        }
    }

    /// <summary>
    /// The edit does not reach the source, which still serves the whole document. What the person took out of the
    /// treatment stays out, and what they corrected beside it stays corrected.
    /// </summary>
    [Theory]
    [InlineData("carbs", 3.0, null, "lunch")]
    [InlineData("notes", 3.0, 30.0, null)]
    [InlineData("insulin", null, 20.0, "lunch")]
    public async Task A_part_a_person_took_out_of_a_treatment_stays_out(string removed, double? insulin, double? carbs, string? notes)
    {
        AddVersion(30, TimeSpan.FromMinutes(1), t =>
        {
            t["eventType"] = "Meal Bolus";
            t["insulin"] = 5;
            t["notes"] = "lunch";
        });
        AddRecentCarbs();
        await ImportAsync();
        await CatchUpAsync();
        var edited = (await ServedNearAsync(_doseAt)).Should().ContainSingle().Subject;
        edited.Remove(removed);
        if (insulin is { } units)
            edited["insulin"] = units;
        if (carbs is { } grams)
            edited["carbs"] = grams;
        (await AuthenticatedClient.PutAsJsonAsync("/api/v1/treatments", edited)).IsSuccessStatusCode.Should().BeTrue();
        (await AmountsAsync()).Should().Be((insulin, carbs));

        for (var sync = 0; sync < 2; sync++)
        {
            await CatchUpAsync();
            (await AmountsAsync()).Should().Be((insulin, carbs));
            (await NotesAsync()).Should().Equal(notes is null ? [] : [notes]);
        }
    }

    /// <summary>Both documents are still served, and each keeps a part of its own, so neither is what the other left.</summary>
    [Theory]
    [InlineData("carbs", true)]
    [InlineData("carbs", false)]
    [InlineData("notes", true)]
    public async Task A_part_a_person_took_out_of_the_newer_document_does_not_come_back_from_the_older(string removed, bool together)
    {
        AddVersion(30, TimeSpan.FromMinutes(1), t =>
        {
            t["eventType"] = "Meal Bolus";
            t["insulin"] = 5;
            if (removed == "notes")
                t["notes"] = "lunch";
        });
        AddRecentCarbs();
        if (!together)
            await ImportAsync();
        AddVersion(45, TimeSpan.FromMinutes(2), t => t["notes"] = "lunch");
        if (together)
            await ImportAsync();
        await CatchUpAsync();
        (await AmountsAsync()).Should().Be((5, 45));

        foreach (var treatment in await ServedNearAsync(_doseAt))
        {
            if (treatment["insulin"] is not null)
            {
                treatment["insulin"] = 3;
            }
            else
            {
                treatment.Remove(removed);
                if (removed == "carbs")
                    treatment["eventType"] = "Note";
            }

            (await AuthenticatedClient.PutAsJsonAsync("/api/v1/treatments", treatment)).IsSuccessStatusCode.Should().BeTrue();
        }

        (double?, double?) edited = (3, removed == "carbs" ? null : 45);
        string[] notes = removed == "notes" ? [] : ["lunch"];
        (await AmountsAsync()).Should().Be(edited);
        (await NotesAsync()).Should().Equal(notes);
        for (var sync = 0; sync < 2; sync++)
        {
            await CatchUpAsync();
            (await AmountsAsync()).Should().Be(edited);
            (await NotesAsync()).Should().Equal(notes);
        }
    }

    private async Task<List<string>> NotesAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var key = $"sync-{_config.Url}";
        return await db.Notes.Where(n => n.SyncIdentifier == key).Select(n => n.Text).ToListAsync();
    }

    public static TheoryData<string, string, bool> LeftDocuments()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var documents in (string[])["note", "meal and carbs", "meal and bolus"])
            foreach (var end in (string[])["deleted", "invalid", "re-typed"])
                foreach (var together in (bool[])[true, false])
                    data.Add(documents, end, together);
        return data;
    }

    /// <summary>The insulin and the carbs of the one dose that <see cref="AddVersion"/> adds documents of.</summary>
    private async Task<(double? Insulin, double? Carbs)> AmountsAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var key = $"sync-{_config.Url}";
        return (
            await db.Boluses.Where(b => b.SyncIdentifier == key).Select(b => (double?)b.Insulin).SingleOrDefaultAsync(),
            await db.CarbIntakes.Where(c => c.SyncIdentifier == key).Select(c => (double?)c.Carbs).SingleOrDefaultAsync());
    }
}
