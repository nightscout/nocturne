using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// Every legacy profile read serves one document per stored profile document, carrying all of its
/// stores, and never serves the snapshot a Profile Switch treatment stored, on real PostgreSQL.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class ProfileDocumentReadsIntegrationTests : ApiIntegrationTestBase
{
    private const string OlderId = "5f8d0c1e8a7b4c3d9e5f0101";
    private const string NewerId = "5f8d0c1e8a7b4c3d9e5f0102";
    private const string NewestId = "5f8d0c1e8a7b4c3d9e5f0103";

    public ProfileDocumentReadsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private static object StoreData(double dia) => new
    {
        dia,
        carbratio = new[] { new { time = "00:00", value = 10, timeAsSeconds = 0 } },
        sens = new[] { new { time = "00:00", value = 50, timeAsSeconds = 0 } },
        basal = new[] { new { time = "00:00", value = 1.0, timeAsSeconds = 0 } },
        target_low = new[] { new { time = "00:00", value = 80, timeAsSeconds = 0 } },
        target_high = new[] { new { time = "00:00", value = 120, timeAsSeconds = 0 } },
        units = "mg/dl",
        timezone = "UTC",
    };

    private static object Document(string id, string defaultProfile, DateTimeOffset startDate, params string[] stores) => new
    {
        _id = id,
        defaultProfile,
        startDate = startDate.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        mills = startDate.ToUnixTimeMilliseconds(),
        store = stores.ToDictionary(s => s, _ => StoreData(3)),
    };

    private static async Task PostAsync(HttpClient client, string path, object body) =>
        (await client.PostAsJsonAsync(path, body)).StatusCode.Should().Be(HttpStatusCode.OK);

    private static async Task<JsonElement> GetAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<JsonElement> GetV3Async(HttpClient client, string path) =>
        (await GetAsync(client, path)).GetProperty("result");

    private static string[] StoresOf(JsonElement profile) =>
        profile.GetProperty("store").EnumerateObject().Select(p => p.Name).ToArray();

    /// <summary>
    /// A two-store document whose default is its second store, then a Profile Switch carrying a
    /// profile inline, written after it.
    /// </summary>
    private async Task<HttpClient> SeedDocumentThenSwitchAsync()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await PostAsync(client, "/api/v1/profile", Document(NewerId, "Night", now.AddHours(-2), "Day", "Night"));
        await PostAsync(client, "/api/v1/treatments", new[]
        {
            new
            {
                eventType = "Profile Switch",
                profile = "Exercise",
                profileJson = JsonSerializer.Serialize(StoreData(5)),
                created_at = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                mills = now.ToUnixTimeMilliseconds(),
                enteredBy = "AndroidAPS",
            },
        });
        return client;
    }

    private static void ShouldBeTheSeededDocument(JsonElement profile, string id = NewerId)
    {
        profile.GetProperty("_id").GetString().Should().Be(id);
        profile.GetProperty("defaultProfile").GetString().Should().Be("Night");
        StoresOf(profile).Should().BeEquivalentTo("Day", "Night");
    }

    [Fact]
    public async Task V1List_ServesTheDocumentOnceWithEveryStore_AndNoSnapshot()
    {
        var client = await SeedDocumentThenSwitchAsync();

        var listed = await GetAsync(client, "/api/v1/profile?count=10");

        ShouldBeTheSeededDocument(listed.EnumerateArray().Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task V1ProfilesHistory_ServesTheDocumentOnceWithEveryStore_AndNoSnapshot()
    {
        var client = await SeedDocumentThenSwitchAsync();

        var listed = await GetAsync(client, "/api/v1/profiles?count=10");

        ShouldBeTheSeededDocument(listed.EnumerateArray().Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task V1Current_AfterAProfileSwitch_ServesTheNewestDocument_NotTheSnapshot()
    {
        var client = await SeedDocumentThenSwitchAsync();

        ShouldBeTheSeededDocument(await GetAsync(client, "/api/v1/profile/current"));
    }

    [Fact]
    public async Task V1ById_ServesEveryStoreOfTheDocument()
    {
        var client = await SeedDocumentThenSwitchAsync();

        var found = await GetAsync(client, $"/api/v1/profile/{NewerId}");

        ShouldBeTheSeededDocument(found.EnumerateArray().Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task V3Search_ServesTheDocumentOnceWithEveryStore_AndNoSnapshot()
    {
        var client = await SeedDocumentThenSwitchAsync();

        var listed = await GetV3Async(client, "/api/v3/profile?limit=10");

        var profile = listed.EnumerateArray().Should().ContainSingle().Subject;
        profile.GetProperty("defaultProfile").GetString().Should().Be("Night");
        StoresOf(profile).Should().BeEquivalentTo("Day", "Night");
    }

    [Fact]
    public async Task V3History_ServesTheDocumentOnceWithEveryStore_AndNoSnapshot()
    {
        var client = await SeedDocumentThenSwitchAsync();

        await SettleHistoryAsync();
        var history = await GetV3Async(client, "/api/v3/profile/history/0?limit=10");

        var profile = history.EnumerateArray().Should().ContainSingle().Subject;
        profile.GetProperty("defaultProfile").GetString().Should().Be("Night");
        StoresOf(profile).Should().BeEquivalentTo("Day", "Night");
    }

    [Fact]
    public async Task V3ById_ServesEveryStoreOfTheDocument()
    {
        var client = await SeedDocumentThenSwitchAsync();
        var identifier = (await GetV3Async(client, "/api/v3/profile?limit=10"))
            .EnumerateArray().Single().GetProperty("identifier").GetString();

        var profile = await GetV3Async(client, $"/api/v3/profile/{identifier}");

        StoresOf(profile).Should().BeEquivalentTo("Day", "Night");
    }

    [Fact]
    public async Task Count_CountsDocuments_NotStoresOrSnapshots()
    {
        var client = await SeedDocumentThenSwitchAsync();

        var counted = await GetAsync(client, "/api/v1/count/profile/where");

        counted.EnumerateArray().Should().ContainSingle().Which.GetProperty("count").GetInt64().Should().Be(1);
    }

    [Fact]
    public async Task DData_ServesTheDocumentOnceWithEveryStore_AndNoSnapshot()
    {
        var client = await SeedDocumentThenSwitchAsync();

        var ddata = await GetAsync(client, "/api/v2/ddata");

        ShouldBeTheSeededDocument(ddata.GetProperty("profiles").EnumerateArray().Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task ProfileSwitchesNewerThanTheDocument_DoNotCrowdItOutOfAPageOfTen()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await PostAsync(client, "/api/v1/profile", Document(NewerId, "Night", now.AddDays(-1), "Day", "Night"));
        await PostAsync(client, "/api/v1/treatments", Enumerable.Range(0, 12).Select(i => new
        {
            eventType = "Profile Switch",
            profile = "Exercise",
            profileJson = JsonSerializer.Serialize(StoreData(5)),
            created_at = now.AddMinutes(-i).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            mills = now.AddMinutes(-i).ToUnixTimeMilliseconds(),
            enteredBy = "AndroidAPS",
        }).ToArray());

        var listed = await GetAsync(client, "/api/v1/profile?count=10");
        var ddata = await GetAsync(client, "/api/v2/ddata");

        ShouldBeTheSeededDocument(listed.EnumerateArray().Should().ContainSingle().Subject);
        ShouldBeTheSeededDocument(ddata.GetProperty("profiles").EnumerateArray().Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task Paging_IsByDocument()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await PostAsync(client, "/api/v1/profile", Document(OlderId, "B", now.AddDays(-2), "A", "B"));
        await PostAsync(client, "/api/v1/profile", Document(NewerId, "Night", now.AddDays(-1), "Day", "Night"));

        var first = await GetAsync(client, "/api/v1/profile?count=1");
        var second = await GetV3Async(client, "/api/v3/profile?limit=1&skip=1&sort$desc=created_at");

        ShouldBeTheSeededDocument(first.EnumerateArray().Should().ContainSingle().Subject);
        var older = second.EnumerateArray().Should().ContainSingle().Subject;
        StoresOf(older).Should().BeEquivalentTo("A", "B");
        (await GetAsync(client, "/api/v1/count/profile/where"))
            .EnumerateArray().Single().GetProperty("count").GetInt64().Should().Be(2);
    }

    [Fact]
    public async Task V1Current_AfterTheOtherStoreIsReStampedThroughV4_StillNamesTheDefaultStore()
    {
        var client = await SeedDocumentThenSwitchAsync();
        var day = JsonNode.Parse(
            (await GetAsync(client, "/api/v4/profile/settings/by-name/Day")).EnumerateArray().Single().GetRawText())!;
        day["timestamp"] = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

        (await client.PutAsJsonAsync($"/api/v4/profile/settings/{day["id"]}", day))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        ShouldBeTheSeededDocument(await GetAsync(client, "/api/v1/profile/current"));
    }

    /// <summary>A store written on its own through V4, as Trio uploads one; returns its id.</summary>
    private static async Task<string> CreateV4StoreAsync(
        HttpClient client, string profileName, DateTimeOffset timestamp, bool isDefault = false, double dia = 3,
        string? units = null)
    {
        var response = await client.PostAsJsonAsync("/api/v4/profile/settings", new
        {
            timestamp = timestamp.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            profileName,
            isDefault,
            dia,
            units,
            dataSource = "trio",
        });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    /// <summary>A schedule of <paramref name="kind"/> filed under <paramref name="profileName"/> alone, as V4 reads it for every row of that name.</summary>
    private static async Task CreateV4ScheduleAsync(HttpClient client, string kind, string profileName, object entries) =>
        (await client.PostAsJsonAsync($"/api/v4/profile/{kind}", new
        {
            timestamp = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            profileName,
            entries,
            dataSource = "trio",
        })).StatusCode.Should().Be(HttpStatusCode.Created);

    private static object Entry(double value) => new[] { new { time = "00:00", value, timeAsSeconds = 0 } };

    /// <summary>A schedule of every kind filed under <paramref name="profileName"/>, newer than any a document uploads.</summary>
    private static async Task CreateEveryV4ScheduleAsync(HttpClient client, string profileName)
    {
        await CreateV4ScheduleAsync(client, "basal", profileName, Entry(1));
        await CreateV4ScheduleAsync(client, "carb-ratio", profileName, Entry(10));
        await CreateV4ScheduleAsync(client, "sensitivity", profileName, Entry(50));
        await CreateV4ScheduleAsync(
            client, "target-range", profileName, new[] { new { time = "00:00", low = 100, high = 120, timeAsSeconds = 0 } });
    }

    private static async Task SetDiaAsync(HttpClient client, string id, double dia)
    {
        var row = JsonNode.Parse((await GetAsync(client, $"/api/v4/profile/settings/{id}")).GetRawText())!;
        row["dia"] = dia;
        (await client.PutAsJsonAsync($"/api/v4/profile/settings/{id}", row)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static double DiaOf(JsonElement profile, string store) =>
        profile.GetProperty("store").GetProperty(store).GetProperty("dia").GetDouble();

    private static double FirstValue(JsonElement profile, string store, string schedule) =>
        profile.GetProperty("store").GetProperty(store).GetProperty(schedule)[0].GetProperty("value").GetDouble();

    private static long SrvModifiedOf(JsonElement profile) => profile.GetProperty("srvModified").GetInt64();

    /// <summary>The v3 history cursor a client holds once it has read everything written so far.</summary>
    private async Task<long> SyncedCursorAsync(HttpClient client)
    {
        await SettleHistoryAsync();
        return (await GetV3Async(client, "/api/v3/profile/history/0?limit=100")).EnumerateArray().Max(SrvModifiedOf);
    }

    private async Task<List<JsonElement>> HistorySinceAsync(HttpClient client, long cursor)
    {
        await SettleHistoryAsync();
        return (await GetV3Async(client, $"/api/v3/profile/history/{cursor}?limit=100")).EnumerateArray().ToList();
    }

    /// <summary>
    /// Every document a client syncing through v3 history from <paramref name="cursor"/> receives,
    /// <paramref name="limit"/> at a time, each page's newest stamp being the next cursor.
    /// </summary>
    private async Task<List<JsonElement>> SyncAsync(HttpClient client, long cursor, int limit)
    {
        await SettleHistoryAsync();
        var received = new List<JsonElement>();
        for (var pages = 0; pages < 20; pages++)
        {
            var page = (await GetV3Async(client, $"/api/v3/profile/history/{cursor}?limit={limit}")).EnumerateArray().ToList();
            if (page.Count == 0)
                return received;
            received.AddRange(page);
            cursor = page.Max(SrvModifiedOf);
        }

        throw new InvalidOperationException("The history read did not reach its end in 20 pages.");
    }

    /// <summary>The newest copy of the document written at <paramref name="at"/> a sync received.</summary>
    private static JsonElement LastWrittenAt(IEnumerable<JsonElement> received, DateTimeOffset at) =>
        received.Where(p => p.GetProperty("mills").GetInt64() == at.ToUnixTimeMilliseconds())
            .Should().NotBeEmpty("the client must receive the document").And.Subject.Last();

    private static async Task<string> IdByNameAsync(HttpClient client, string profileName) =>
        (await GetAsync(client, $"/api/v4/profile/settings/by-name/{profileName}"))
            .EnumerateArray().Single().GetProperty("id").GetString()!;

    /// <summary>The one document of <paramref name="profiles"/> written at <paramref name="at"/>.</summary>
    private static JsonElement WrittenAt(IEnumerable<JsonElement> profiles, DateTimeOffset at) =>
        profiles.Should().ContainSingle(p => p.GetProperty("mills").GetInt64() == at.ToUnixTimeMilliseconds()).Subject;

    [Fact]
    public async Task V1Current_ForAnUploaderWritingEachStoreThroughV4_ServesEveryStoreAndTheDefault()
    {
        var client = CreateAuthenticatedClient();
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        await CreateV4StoreAsync(client, "Night", at, isDefault: true);
        await CreateV4StoreAsync(client, "Day", at);
        await CreateV4StoreAsync(client, "Weekend", at);

        var current = await GetAsync(client, "/api/v1/profile/current");

        StoresOf(current).Should().BeEquivalentTo("Day", "Night", "Weekend");
        current.GetProperty("defaultProfile").GetString().Should().Be("Night");
    }

    [Fact]
    public async Task V1Current_AfterOneStoreIsUploadedAgainThroughV4_ServesItsNewVersionWithTheOthers()
    {
        var client = CreateAuthenticatedClient();
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        await CreateV4StoreAsync(client, "Night", at, isDefault: true);
        await CreateV4StoreAsync(client, "Day", at);
        await CreateV4StoreAsync(client, "Day", at.AddMinutes(30), dia: 5);

        var current = await GetAsync(client, "/api/v1/profile/current");

        StoresOf(current).Should().BeEquivalentTo("Day", "Night");
        current.GetProperty("defaultProfile").GetString().Should().Be("Night");
        current.GetProperty("store").GetProperty("Day").GetProperty("dia").GetDouble().Should().Be(5);
    }

    [Fact]
    public async Task AStoreWrittenThroughV4_JoinsTheDocumentInForce_UntilTheNextDocumentReplacesIt()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await PostAsync(client, "/api/v1/profile", Document(OlderId, "Night", now.AddHours(-3), "Day", "Night"));
        await CreateV4StoreAsync(client, "Exercise", now.AddHours(-2));
        await PostAsync(client, "/api/v1/profile", Document(NewerId, "Day", now.AddHours(-1), "Day"));
        await CreateV4StoreAsync(client, "Sick", now.AddMinutes(-30));

        var documents = (await GetAsync(client, "/api/v1/profile")).EnumerateArray().ToList();

        documents.Select(StoresOf).Should().SatisfyRespectively(
            sick => sick.Should().BeEquivalentTo("Day", "Sick"),
            newer => newer.Should().BeEquivalentTo("Day"),
            exercise => exercise.Should().BeEquivalentTo("Day", "Night", "Exercise"),
            older => older.Should().BeEquivalentTo("Day", "Night"));
        documents[0].GetProperty("defaultProfile").GetString().Should().Be("Day");
        documents[2].GetProperty("defaultProfile").GetString().Should().Be("Night");
    }

    [Fact]
    public async Task AJoinedStore_ServesTheSchedulesFiledUnderItsName()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await CreateV4StoreAsync(client, "Night", now.AddHours(-2), isDefault: true);
        await CreateV4StoreAsync(client, "Day", now.AddHours(-1));
        await CreateV4ScheduleAsync(client, "basal", "Night", Entry(0.7));
        await CreateV4ScheduleAsync(client, "basal", "Day", Entry(1.3));

        var current = await GetAsync(client, "/api/v1/profile/current");

        FirstValue(current, "Night", "basal").Should().Be(0.7);
        FirstValue(current, "Day", "basal").Should().Be(1.3);
    }

    [Fact]
    public async Task AJoinedStore_IsTheVersionInForceAtTheDocument_NotAnOlderOrNewerOne()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await CreateV4StoreAsync(client, "Night", now.AddHours(-4), isDefault: true, dia: 3);
        var earlyDay = now.AddHours(-3);
        await CreateV4StoreAsync(client, "Day", earlyDay);
        await CreateV4StoreAsync(client, "Night", now.AddHours(-2), dia: 5);
        var lateDay = now.AddHours(-1);
        await CreateV4StoreAsync(client, "Day", lateDay);

        var documents = (await GetAsync(client, "/api/v1/profile")).EnumerateArray().ToList();

        DiaOf(WrittenAt(documents, earlyDay), "Night").Should().Be(3);
        DiaOf(WrittenAt(documents, lateDay), "Night").Should().Be(5);
    }

    [Fact]
    public async Task AJoinedStoreWithoutUnits_IsServedInMgdl_UnderADocumentInMmol()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await CreateV4StoreAsync(client, "Night", now.AddHours(-2), isDefault: true);
        await CreateV4StoreAsync(client, "Day", now.AddHours(-1), units: "mmol/L");
        await CreateV4ScheduleAsync(client, "sensitivity", "Night", Entry(54));
        await CreateV4ScheduleAsync(client, "sensitivity", "Day", Entry(54));

        var current = await GetAsync(client, "/api/v1/profile/current");

        current.GetProperty("units").GetString().Should().Be("mmol/L");
        var night = current.GetProperty("store").GetProperty("Night");
        night.GetProperty("units").GetString().Should().Be("mg/dL");
        FirstValue(current, "Night", "sens").Should().Be(54);
        FirstValue(current, "Day", "sens").Should().Be(3);
    }

    [Fact]
    public async Task V3AndDData_ForATenantWritingOnlyThroughV4_ServeEveryStoreAndTheDefault()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await CreateV4StoreAsync(client, "Night", now.AddHours(-2), isDefault: true, dia: 4);
        var day = now.AddHours(-1);
        await CreateV4StoreAsync(client, "Day", day);

        var searched = (await GetV3Async(client, "/api/v3/profile?limit=1&sort$desc=created_at")).EnumerateArray().Single();
        var identifier = searched.GetProperty("identifier").GetString();
        var byId = await GetV3Async(client, $"/api/v3/profile/{identifier}");
        var ddata = WrittenAt((await GetAsync(client, "/api/v2/ddata")).GetProperty("profiles").EnumerateArray(), day);

        foreach (var profile in new[] { searched, byId, ddata })
        {
            StoresOf(profile).Should().BeEquivalentTo("Day", "Night");
            profile.GetProperty("defaultProfile").GetString().Should().Be("Night");
            DiaOf(profile, "Night").Should().Be(4);
        }
    }

    [Fact]
    public async Task V3History_AfterAJoinedStoreIsEdited_ReSendsTheDocumentJoiningIt_StampedByTheEdit()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        var night = await CreateV4StoreAsync(client, "Night", now.AddHours(-2), isDefault: true, dia: 3);
        var day = now.AddHours(-1);
        await CreateV4StoreAsync(client, "Day", day);
        var cursor = await SyncedCursorAsync(client);

        await SetDiaAsync(client, night, 6);

        var resent = WrittenAt(await HistorySinceAsync(client, cursor), day);
        DiaOf(resent, "Night").Should().Be(6);
        SrvModifiedOf(resent).Should().BeGreaterThan(cursor);
        var searched = (await GetV3Async(client, "/api/v3/profile?limit=1&sort$desc=created_at")).EnumerateArray().Single();
        SrvModifiedOf(searched).Should().Be(SrvModifiedOf(resent), "a read and the history agree on what stamps it");
    }

    [Fact]
    public async Task V3History_AfterAScheduleIsWrittenForAJoinedStore_ReSendsTheDocumentJoiningIt()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await CreateV4StoreAsync(client, "Night", now.AddHours(-2), isDefault: true);
        var day = now.AddHours(-1);
        await CreateV4StoreAsync(client, "Day", day);
        var cursor = await SyncedCursorAsync(client);

        await CreateV4ScheduleAsync(client, "basal", "Night", Entry(0.4));

        var resent = WrittenAt(await HistorySinceAsync(client, cursor), day);
        FirstValue(resent, "Night", "basal").Should().Be(0.4);
        SrvModifiedOf(resent).Should().BeGreaterThan(cursor);
    }

    [Fact]
    public async Task AJoinedStoreDeleted_FallsBackToTheVersionBeforeIt_AndV3HistoryReSendsTheDocumentStampedByTheDelete()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await CreateV4StoreAsync(client, "Night", now.AddHours(-3), isDefault: true, dia: 3);
        var newerNight = await CreateV4StoreAsync(client, "Night", now.AddHours(-2), dia: 5);
        var day = now.AddHours(-1);
        await CreateV4StoreAsync(client, "Day", day);
        var cursor = await SyncedCursorAsync(client);

        (await client.DeleteAsync($"/api/v4/profile/settings/{newerNight}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        DiaOf(await GetAsync(client, "/api/v1/profile/current"), "Night").Should().Be(3);
        var history = await HistorySinceAsync(client, cursor);
        var deleted = history.Where(p => p.TryGetProperty("isValid", out var valid) && !valid.GetBoolean())
            .Should().ContainSingle().Subject;
        var resent = WrittenAt(history, day);
        DiaOf(resent, "Night").Should().Be(3);
        SrvModifiedOf(resent).Should().Be(SrvModifiedOf(deleted));
    }

    [Fact]
    public async Task V3History_AfterABackdatedVersionOfAJoinedStore_ReSendsTheDocumentJoiningIt()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await CreateV4StoreAsync(client, "Night", now.AddHours(-3), isDefault: true, dia: 3);
        var day = now.AddHours(-1);
        await CreateV4StoreAsync(client, "Day", day);
        var cursor = await SyncedCursorAsync(client);

        await CreateV4StoreAsync(client, "Night", now.AddHours(-2), dia: 5);

        var resent = WrittenAt(await HistorySinceAsync(client, cursor), day);
        DiaOf(resent, "Night").Should().Be(5);
        SrvModifiedOf(resent).Should().BeGreaterThan(cursor);
    }

    [Fact]
    public async Task V3History_AfterABackdatedDocumentReplacesTheStoreSet_ReSendsTheRowsWrittenAfterIt()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await PostAsync(client, "/api/v1/profile", Document(OlderId, "Night", now.AddHours(-3), "Day", "Night"));
        var exercise = now.AddHours(-1);
        await CreateV4StoreAsync(client, "Exercise", exercise);
        // So the document's own schedules for the store, older, do not reach the row through its name.
        await CreateEveryV4ScheduleAsync(client, "Exercise");
        var cursor = await SyncedCursorAsync(client);

        await PostAsync(client, "/api/v1/profile", Document(NewerId, "Exercise", now.AddHours(-2), "Exercise"));

        var resent = WrittenAt(await HistorySinceAsync(client, cursor), exercise);
        StoresOf(resent).Should().Contain("Exercise").And.NotContain("Day");
        SrvModifiedOf(resent).Should().BeGreaterThan(cursor);
    }

    [Fact]
    public async Task V3History_AfterTheDefaultRowIsDeleted_ReSendsTheNewestDocument_WhoseDefaultItInherited()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        var firstDay = await CreateV4StoreAsync(client, "Day", now.AddHours(-4), isDefault: true);
        await CreateV4StoreAsync(client, "Night", now.AddHours(-3));
        await CreateV4StoreAsync(client, "Day", now.AddHours(-2));
        var exercise = now.AddHours(-1);
        await CreateV4StoreAsync(client, "Exercise", exercise);
        var cursor = await SyncedCursorAsync(client);

        (await client.DeleteAsync($"/api/v4/profile/settings/{firstDay}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await GetAsync(client, "/api/v1/profile/current")).GetProperty("defaultProfile").GetString().Should().Be("Night");
        var resent = WrittenAt(await HistorySinceAsync(client, cursor), exercise);
        resent.GetProperty("defaultProfile").GetString().Should().Be("Night");
        SrvModifiedOf(resent).Should().BeGreaterThan(cursor);
    }

    [Fact]
    public async Task V3History_AfterTheDefaultMovesToAnotherStore_ReSendsAnOlderDocumentWhoseDefaultItInherited()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await CreateV4StoreAsync(client, "Night", now.AddHours(-5));
        await CreateV4StoreAsync(client, "Day", now.AddHours(-4), isDefault: true);
        var day = now.AddHours(-3);
        await CreateV4StoreAsync(client, "Day", day);
        await CreateV4StoreAsync(client, "Night", now.AddHours(-2));
        await CreateV4StoreAsync(client, "Exercise", now.AddHours(-1));
        var cursor = await SyncedCursorAsync(client);
        WrittenAt(await HistorySinceAsync(client, 0), day).GetProperty("defaultProfile").GetString().Should().Be("Day");

        (await client.PostAsync("/api/v4/profile/set-default/Night", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var resent = WrittenAt(await HistorySinceAsync(client, cursor), day);
        resent.GetProperty("defaultProfile").GetString().Should().Be("Night");
        SrvModifiedOf(resent).Should().BeGreaterThan(cursor);
    }

    [Fact]
    public async Task V3SearchAndById_AfterAJoinedStoresNewestVersionIsDeleted_DoNotAnswerNotModified()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await CreateV4StoreAsync(client, "Night", now.AddHours(-3), isDefault: true, dia: 3);
        var newerNight = await CreateV4StoreAsync(client, "Night", now.AddHours(-2), dia: 5);
        await CreateV4StoreAsync(client, "Day", now.AddHours(-1));
        const string search = "/api/v3/profile?limit=1&sort$desc=created_at";
        var before = await client.GetAsync(search);
        var etag = before.Headers.ETag!.ToString();
        var etagMills = long.Parse(before.Headers.ETag.Tag.Trim('"'));
        var since = DateTimeOffset.FromUnixTimeMilliseconds(etagMills).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var identifier = (await before.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("result").EnumerateArray().Single().GetProperty("identifier").GetString();
        (await client.GetAsync($"{search}&if-none-match={Uri.EscapeDataString(etag)}"))
            .StatusCode.Should().Be(HttpStatusCode.NotModified, "nothing has changed yet");

        (await client.DeleteAsync($"/api/v4/profile/settings/{newerNight}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        foreach (var path in new[]
        {
            $"{search}&if-none-match={Uri.EscapeDataString(etag)}",
            $"{search}&if-modified-since={since}",
            $"/api/v3/profile/{identifier}?if-none-match={Uri.EscapeDataString(etag)}&if-modified-since={since}",
        })
        {
            var result = await GetV3Async(client, path);
            DiaOf(result.ValueKind == JsonValueKind.Array ? result.EnumerateArray().Single() : result, "Night")
                .Should().Be(3, path);
        }
    }

    [Fact]
    public async Task V1CurrentProfile_AfterAJoinedStoresNewestVersionIsDeleted_DoesNotAnswerNotModified()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await CreateV4StoreAsync(client, "Night", now.AddHours(-3), isDefault: true, dia: 3);
        var newerNight = await CreateV4StoreAsync(client, "Night", now.AddHours(-2), dia: 5);
        await CreateV4StoreAsync(client, "Day", now.AddHours(-1));
        // Last-Modified is sent once the second of the last write is over; the commit margin is zero here.
        await Task.Delay(TimeSpan.FromMilliseconds(1100));
        // A follower that sends the time it fetched, the second after the one Last-Modified names.
        var fetchedAt = (await client.GetAsync("/api/v1/profile/current")).Content.Headers.LastModified!.Value.AddSeconds(1);

        using (var unchanged = new HttpRequestMessage(HttpMethod.Get, "/api/v1/profile/current"))
        {
            unchanged.Headers.IfModifiedSince = fetchedAt;
            (await client.SendAsync(unchanged)).StatusCode.Should().Be(HttpStatusCode.NotModified, "nothing has changed yet");
        }

        // Past the second the follower fetched in.
        await Task.Delay(TimeSpan.FromMilliseconds(2100));
        (await client.DeleteAsync($"/api/v4/profile/settings/{newerNight}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var conditional = new HttpRequestMessage(HttpMethod.Get, "/api/v1/profile/current");
        conditional.Headers.IfModifiedSince = fetchedAt;
        var after = await client.SendAsync(conditional);

        after.StatusCode.Should().Be(HttpStatusCode.OK, "the document now serves the older Night, whose stamp is older");
        DiaOf(await after.Content.ReadFromJsonAsync<JsonElement>(), "Night").Should().Be(3);
    }

    [Fact]
    public async Task V3History_ReadTwoAtATime_DeliversAJoinedStoreEdit_PastAnUnrelatedLaterWriteAndAFullSchedulePage()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await PostAsync(client, "/api/v1/profile", Document(OlderId, "Base", now.AddHours(-5), "Base"));
        var night = await CreateV4StoreAsync(client, "Night", now.AddHours(-4), dia: 3);
        var day = now.AddHours(-3);
        await CreateV4StoreAsync(client, "Day", day);
        await PostAsync(client, "/api/v1/profile", Document(NewerId, "A", now.AddHours(-2), "A"));
        await PostAsync(client, "/api/v1/profile", Document(NewestId, "C", now.AddHours(-1), "C"));
        var cursor = await SyncedCursorAsync(client);

        // The edit, two schedule writes that fill a page of two first, then a write no V4 row depends on.
        await SetDiaAsync(client, night, 6);
        await CreateV4ScheduleAsync(client, "basal", "Unrelated", Entry(1));
        await CreateV4ScheduleAsync(client, "basal", "Unrelated", Entry(2));
        await SetDiaAsync(client, await IdByNameAsync(client, "C"), 4);

        var received = await SyncAsync(client, cursor, limit: 2);

        DiaOf(LastWrittenAt(received, day), "Night").Should().Be(6);
    }

    [Fact]
    public async Task V3History_TwoDeletesOnOnePage_ReSendTheDocumentThatJoinedTheFirstFromBehindTheSecond()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await CreateV4StoreAsync(client, "Night", now.AddHours(-4), isDefault: true, dia: 3);
        var middle = await CreateV4StoreAsync(client, "Night", now.AddHours(-3), dia: 5);
        var newest = await CreateV4StoreAsync(client, "Night", now.AddHours(-2), dia: 7);
        var day = now.AddHours(-1);
        await CreateV4StoreAsync(client, "Day", day);
        var cursor = await SyncedCursorAsync(client);

        (await client.DeleteAsync($"/api/v4/profile/settings/{newest}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.DeleteAsync($"/api/v4/profile/settings/{middle}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var onePage = WrittenAt(await HistorySinceAsync(client, cursor), day);
        DiaOf(onePage, "Night").Should().Be(3);
        DiaOf(LastWrittenAt(await SyncAsync(client, cursor, limit: 1), day), "Night").Should().Be(3);
    }

    private static async Task<JsonNode> SettingsRowAsync(HttpClient client, string id) =>
        JsonNode.Parse((await GetAsync(client, $"/api/v4/profile/settings/{id}")).GetRawText())!;

    private static async Task PutAsync(HttpClient client, string id, JsonNode row) =>
        (await client.PutAsJsonAsync($"/api/v4/profile/settings/{id}", row)).StatusCode.Should().Be(HttpStatusCode.OK);

    private static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    [Fact]
    public async Task V3History_AfterAPutMovesARowLater_ReSendsTheDocumentThatJoinedItAtItsOldTime()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        var night = await CreateV4StoreAsync(client, "Night", now.AddHours(-4));
        var day = now.AddHours(-3);
        await CreateV4StoreAsync(client, "Day", day);
        await CreateV4StoreAsync(client, "Exercise", now.AddHours(-2));
        var cursor = await SyncedCursorAsync(client);
        StoresOf(WrittenAt(await HistorySinceAsync(client, 0), day)).Should().BeEquivalentTo("Day", "Night");

        var row = await SettingsRowAsync(client, night);
        row["timestamp"] = Iso(now.AddHours(-2.5));
        await PutAsync(client, night, row);

        var history = await HistorySinceAsync(client, cursor);
        var resent = WrittenAt(history, day);
        StoresOf(resent).Should().BeEquivalentTo("Day");
        resent.GetProperty("defaultProfile").GetString().Should().Be("Day");
        SrvModifiedOf(resent).Should().BeGreaterThanOrEqualTo(SrvModifiedOf(WrittenAt(history, now.AddHours(-2.5))));
    }

    /// <summary>
    /// Settings rows are not history-clamped, so a stamper using the request's own scope passes this too.
    /// It pins the move for a clamped member against the day settings rows gain a clamp.
    /// </summary>
    [Fact]
    public async Task ShouldSettingsRowsBeClamped_AClampedMembersMove_StillStampsADependentOlderThanADay_AndAnswersNothingAboutIt()
    {
        var owner = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        var day = await CreateV4StoreAsync(owner, "Day", now.AddHours(-30));
        var night = await CreateV4StoreAsync(owner, "Night", now.AddHours(-1));
        var stampedBefore = (await SettingsRowAsync(owner, day))["modifiedAt"]!.GetValue<DateTime>();
        using var clamped = await CreateHistoryClampedClientAsync();
        var row = await SettingsRowAsync(clamped, night);
        row["timestamp"] = Iso(now.AddHours(-40));

        var moved = await clamped.PutAsJsonAsync($"/api/v4/profile/settings/{night}", row);
        var kept = await clamped.PutAsJsonAsync($"/api/v4/profile/settings/{night}", row);

        moved.StatusCode.Should().Be(HttpStatusCode.OK);
        kept.StatusCode.Should().Be(HttpStatusCode.OK);
        (await SettingsRowAsync(owner, day))["modifiedAt"]!.GetValue<DateTime>().Should().BeAfter(stampedBefore);
        moved.Headers.Select(h => h.Key).Should().BeEquivalentTo(kept.Headers.Select(h => h.Key));
        moved.Content.Headers.Select(h => h.Key).Should().BeEquivalentTo(kept.Content.Headers.Select(h => h.Key));
        var movedBody = JsonNode.Parse(await moved.Content.ReadAsStringAsync())!.AsObject();
        var keptBody = JsonNode.Parse(await kept.Content.ReadAsStringAsync())!.AsObject();
        movedBody.ToJsonString().Should().NotContain(day);
        movedBody.Remove("modifiedAt");
        keptBody.Remove("modifiedAt");
        JsonNode.DeepEquals(movedBody, keptBody).Should().BeTrue("the move answers the row as a write that restamps nothing does");
    }

    [Fact]
    public async Task APutThatKeepsTheTimestamp_RaisesNoOtherRowsStamp()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        var night = await CreateV4StoreAsync(client, "Night", now.AddHours(-4));
        var day = await CreateV4StoreAsync(client, "Day", now.AddHours(-3));
        var exercise = await CreateV4StoreAsync(client, "Exercise", now.AddHours(-2));
        var before = new[]
        {
            (await SettingsRowAsync(client, day))["modifiedAt"]!.GetValue<string>(),
            (await SettingsRowAsync(client, exercise))["modifiedAt"]!.GetValue<string>(),
        };

        await SetDiaAsync(client, night, 6);

        new[]
        {
            (await SettingsRowAsync(client, day))["modifiedAt"]!.GetValue<string>(),
            (await SettingsRowAsync(client, exercise))["modifiedAt"]!.GetValue<string>(),
        }.Should().Equal(before);
    }

    private static async Task<string> ScheduleIdAsync(HttpClient client, string kind, string profileName, string documentId) =>
        (await GetAsync(client, $"/api/v4/profile/{kind}/{profileName}"))
            .EnumerateArray()
            .Single(s => s.GetProperty("legacyId").GetString()!.StartsWith($"{documentId}:", StringComparison.Ordinal))
            .GetProperty("id").GetString()!;

    [Fact]
    public async Task V3History_AfterAScheduleRowIsDeleted_ReSendsTheDocumentThatOwnedIt_WithoutTheSchedule()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await PostAsync(client, "/api/v1/profile", Document(NewerId, "Night", now.AddHours(-2), "Day", "Night"));
        var cursor = await SyncedCursorAsync(client);
        var basal = await ScheduleIdAsync(client, "basal", "Day", NewerId);

        (await client.DeleteAsync($"/api/v4/profile/basal/{basal}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var resent = WrittenAt(await HistorySinceAsync(client, cursor), now.AddHours(-2));
        resent.GetProperty("store").GetProperty("Day").GetProperty("basal").GetArrayLength().Should().Be(0);
        FirstValue(resent, "Night", "basal").Should().Be(1);
        SrvModifiedOf(resent).Should().BeGreaterThan(cursor);
    }

    [Fact]
    public async Task V3History_AfterAScheduleRowIsDeleted_DoesNotReSendADocumentThatMerelySharesItsStoreName()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await PostAsync(client, "/api/v1/profile", Document(OlderId, "Day", now.AddHours(-3), "Day"));
        await PostAsync(client, "/api/v1/profile", Document(NewerId, "Day", now.AddHours(-2), "Day"));
        var cursor = await SyncedCursorAsync(client);
        var basal = await ScheduleIdAsync(client, "basal", "Day", NewerId);
        var other = JsonNode.Parse(JsonSerializer.Serialize(Document(OlderId, "Day", now.AddHours(-3), "Day")))!;
        other["store"]!["Day"]!["dia"] = 6;
        (await client.PutAsJsonAsync($"/api/v3/profile/{OlderId}", other)).StatusCode.Should().Be(HttpStatusCode.OK);
        var editedAt = SrvModifiedOf(WrittenAt(await HistorySinceAsync(client, cursor), now.AddHours(-3)));

        (await client.DeleteAsync($"/api/v4/profile/basal/{basal}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var history = await HistorySinceAsync(client, cursor);
        SrvModifiedOf(WrittenAt(history, now.AddHours(-3))).Should().Be(editedAt);
        SrvModifiedOf(WrittenAt(history, now.AddHours(-2))).Should().BeGreaterThan(editedAt);
    }

    /// <summary>
    /// A legacy document at <paramref name="oldTime"/>, a row written on its own through V4 after it that joins
    /// it, and a legacy document after both; a client that has read them all.
    /// </summary>
    private async Task<(HttpClient Client, DateTimeOffset Exercise, long Cursor)> SeedJoinedRowAsync(
        DateTimeOffset oldTime)
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await PostAsync(client, "/api/v1/profile", Document(OlderId, "Night", oldTime, "Day", "Night"));
        var exercise = now.AddHours(-3);
        await CreateV4StoreAsync(client, "Exercise", exercise);
        await PostAsync(client, "/api/v1/profile", Document(NewestId, "Day", now.AddHours(-1), "Day"));
        var cursor = await SyncedCursorAsync(client);
        StoresOf(WrittenAt(await HistorySinceAsync(client, 0), exercise)).Should().BeEquivalentTo("Day", "Night", "Exercise");
        return (client, exercise, cursor);
    }

    [Fact]
    public async Task V3History_AfterAV3PutMovesADocumentLater_ReSendsTheRowThatJoinedItAtItsOldTime()
    {
        var oldTime = DateTimeOffset.UtcNow.AddHours(-4);
        var (client, exercise, cursor) = await SeedJoinedRowAsync(oldTime);

        var moved = await client.PutAsJsonAsync(
            $"/api/v3/profile/{OlderId}", Document(OlderId, "Night", DateTimeOffset.UtcNow.AddHours(-2), "Day", "Night"));

        moved.StatusCode.Should().Be(HttpStatusCode.OK);
        var resent = WrittenAt(await HistorySinceAsync(client, cursor), exercise);
        StoresOf(resent).Should().BeEquivalentTo("Exercise");
        SrvModifiedOf(resent).Should().BeGreaterThan(cursor);
    }

    [Fact]
    public async Task V3History_AfterAV1PutMovesADocumentLater_ReSendsTheRowThatJoinedItAtItsOldTime()
    {
        var oldTime = DateTimeOffset.UtcNow.AddHours(-4);
        var (client, exercise, cursor) = await SeedJoinedRowAsync(oldTime);

        var moved = await client.PutAsJsonAsync(
            "/api/v1/profile", Document(OlderId, "Night", DateTimeOffset.UtcNow.AddHours(-2), "Day", "Night"));

        moved.StatusCode.Should().Be(HttpStatusCode.OK);
        StoresOf(WrittenAt(await HistorySinceAsync(client, cursor), exercise)).Should().BeEquivalentTo("Exercise");
    }

    [Fact]
    public async Task V3History_AfterAV3PostOfAStoredIdentifierMovesADocumentLater_ReSendsTheRowThatJoinedItAtItsOldTime()
    {
        var oldTime = DateTimeOffset.UtcNow.AddHours(-4);
        var (client, exercise, cursor) = await SeedJoinedRowAsync(oldTime);

        var moved = await client.PostAsJsonAsync(
            "/api/v3/profile", Document(OlderId, "Night", DateTimeOffset.UtcNow.AddHours(-2), "Day", "Night"));

        moved.IsSuccessStatusCode.Should().BeTrue();
        StoresOf(WrittenAt(await HistorySinceAsync(client, cursor), exercise)).Should().BeEquivalentTo("Exercise");
    }

    [Fact]
    public async Task V3History_AfterAV1PostOfAStoredIdMovesADocumentLater_ReSendsTheRowThatJoinedItAtItsOldTime()
    {
        var oldTime = DateTimeOffset.UtcNow.AddHours(-4);
        var (client, exercise, cursor) = await SeedJoinedRowAsync(oldTime);

        var moved = await client.PostAsJsonAsync(
            "/api/v1/profile", Document(OlderId, "Night", DateTimeOffset.UtcNow.AddHours(-2), "Day", "Night"));

        moved.IsSuccessStatusCode.Should().BeTrue();
        StoresOf(WrittenAt(await HistorySinceAsync(client, cursor), exercise)).Should().BeEquivalentTo("Exercise");
    }

    [Fact]
    public async Task V3History_AfterAV3PutKeepsADocumentsTime_ReSendsNoRowThatJoinedIt()
    {
        var oldTime = DateTimeOffset.UtcNow.AddHours(-4);
        var (client, _, _) = await SeedJoinedRowAsync(oldTime);
        var exercise = await IdByNameAsync(client, "Exercise");
        var stampedBefore = (await SettingsRowAsync(client, exercise))["modifiedAt"]!.GetValue<string>();
        var edited = JsonNode.Parse(JsonSerializer.Serialize(Document(OlderId, "Night", oldTime, "Day", "Night")))!;
        edited["store"]!["Day"]!["dia"] = 6;

        var kept = await client.PutAsJsonAsync($"/api/v3/profile/{OlderId}", edited);

        kept.StatusCode.Should().Be(HttpStatusCode.OK);
        (await SettingsRowAsync(client, exercise))["modifiedAt"]!.GetValue<string>().Should().Be(stampedBefore);
    }

    [Fact]
    public async Task V3History_RowsWrittenAfterTheNewest_LeaveItsDefault_AndAnUploadAfterThemReSendsIt()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        // The document is posted first, so the row written after it through V4 takes the default from it.
        await PostAsync(client, "/api/v1/profile", Document(OlderId, "Day", now.AddHours(-4), "Day"));
        await CreateV4StoreAsync(client, "Night", now.AddHours(-5), isDefault: true);
        var exercise = now.AddHours(-3);
        await CreateV4StoreAsync(client, "Exercise", exercise);
        var cursor = await SyncedCursorAsync(client);
        var asNewest = WrittenAt(await HistorySinceAsync(client, 0), exercise);
        StoresOf(asNewest).Should().BeEquivalentTo("Day", "Exercise", "Night");
        asNewest.GetProperty("defaultProfile").GetString().Should().Be("Night");

        await CreateV4StoreAsync(client, "A", now.AddHours(-2));
        WrittenAt(await HistorySinceAsync(client, 0), exercise).GetProperty("defaultProfile").GetString()
            .Should().Be("Night", "a row that only adds its store does not change the time before it");

        await PostAsync(client, "/api/v1/profile", Document("5f8d0c1e8a7b4c3d9e5f0fff", "Day", now.AddHours(-1), "Day"));

        var resent = WrittenAt(await HistorySinceAsync(client, cursor), exercise);
        StoresOf(resent).Should().BeEquivalentTo("Day", "Exercise");
        resent.GetProperty("defaultProfile").GetString().Should().Be("Day");
        SrvModifiedOf(resent).Should().BeGreaterThan(cursor);
    }

    [Fact]
    public async Task V3History_ForATenantWritingOnlyThroughV4_SeveralRowsWrittenAfterTheNewest_ReSendNoOlderDocument()
    {
        var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await CreateV4StoreAsync(client, "Night", now.AddHours(-5), isDefault: true);
        await CreateV4StoreAsync(client, "Day", now.AddHours(-4));
        await CreateV4StoreAsync(client, "Exercise", now.AddHours(-3));
        var cursor = await SyncedCursorAsync(client);

        var a = now.AddHours(-2);
        var b = now.AddHours(-1);
        await CreateV4StoreAsync(client, "A", a);
        await CreateV4StoreAsync(client, "B", b);

        (await HistorySinceAsync(client, cursor)).Select(p => p.GetProperty("mills").GetInt64())
            .Should().BeEquivalentTo([a.ToUnixTimeMilliseconds(), b.ToUnixTimeMilliseconds()]);
    }

    private async Task SeedTwelveDocumentsAndTwelveSwitchesAsync(HttpClient client)
    {
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 12; i++)
            await PostAsync(client, "/api/v1/profile", Document($"5f8d0c1e8a7b4c3d9e5f02{i:x2}", "Night", now.AddDays(i - 12), "Day", "Night"));
        await PostAsync(client, "/api/v1/treatments", Enumerable.Range(0, 12).Select(i => new
        {
            eventType = "Profile Switch",
            profile = "Exercise",
            profileJson = JsonSerializer.Serialize(StoreData(5)),
            created_at = now.AddMinutes(-i).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            mills = now.AddMinutes(-i).ToUnixTimeMilliseconds(),
            enteredBy = "AndroidAPS",
        }).ToArray());
    }

    [Fact]
    public async Task Current_RanksAndLoadsOnlyTheNewestDocument()
    {
        await SeedTwelveDocumentsAndTwelveSwitchesAsync(CreateAuthenticatedClient());

        using var reads = new TherapySettingsRowReads();
        var current = await WithTenantScopeAsync(services =>
            services.GetRequiredService<IProfileProjectionService>().GetCurrentProfileAsync());

        current!.Id.Should().Be("5f8d0c1e8a7b4c3d9e5f020b");
        current.Store.Keys.Should().BeEquivalentTo("Day", "Night");
        reads.RankedIds.Should().Be(1);
        reads.FullRows.Should().Be(2);
    }

    [Fact]
    public async Task APage_RanksAndLoadsOnlyItsDocuments()
    {
        await SeedTwelveDocumentsAndTwelveSwitchesAsync(CreateAuthenticatedClient());

        using var reads = new TherapySettingsRowReads();
        var page = await WithTenantScopeAsync(async services =>
            (await services.GetRequiredService<IProfileProjectionService>().GetProfilesAsync(count: 3, skip: 2)).ToList());

        page.Select(p => p.Id).Should().Equal(
            "5f8d0c1e8a7b4c3d9e5f0209", "5f8d0c1e8a7b4c3d9e5f0208", "5f8d0c1e8a7b4c3d9e5f0207");
        reads.RankedIds.Should().Be(3);
        reads.FullRows.Should().Be(6);
    }

    [Fact]
    public async Task Count_IsOneRowCountedInTheDatabase()
    {
        await SeedTwelveDocumentsAndTwelveSwitchesAsync(CreateAuthenticatedClient());

        using var reads = new TherapySettingsRowReads();
        var count = await WithTenantScopeAsync(services =>
            services.GetRequiredService<IProfileProjectionService>().CountProfilesAsync());

        count.Should().Be(12);
        reads.Rows.Should().Be(1);
    }

    [Fact]
    public async Task DocumentIdsRankedInTheDatabase_MatchDocumentIdOf_OrdinallyOrdered()
    {
        var at = new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc);
        TherapySettings Row(string? legacyId, string store, DateTime timestamp) =>
            new() { LegacyId = legacyId, ProfileName = store, Timestamp = timestamp };
        var rows = new[]
        {
            Row("aDoc:Day", "Day", at),
            Row("aDoc:Night", "Night", at.AddHours(-1)),
            Row("BDoc:Day", "Day", at),
            Row("plain", "Day", at.AddHours(-2)),
            Row("colon:b:c", "b:c", at.AddHours(-3)),
            Row(null, "V4Only", at.AddHours(-4)),
        };

        var (stored, ranked) = await WithTenantScopeAsync(async services =>
        {
            var repository = services.GetRequiredService<ITherapySettingsRepository>();
            var created = new List<TherapySettings>();
            foreach (var row in rows)
                created.Add(await repository.CreateAsync(row, WriteOrigin.Live));
            return (created, await repository.GetDocumentIdsAsync());
        });

        ranked.Should().Equal(
            "aDoc", "BDoc", "plain", "colon",
            TherapySettings.DocumentIdOf(stored.Single(r => r.ProfileName == "V4Only")));
        string.CompareOrdinal("aDoc", "BDoc").Should().BePositive("the tie between them is broken ordinally, descending");
    }

    /// <summary>
    /// Counts the <c>therapy_settings</c> rows EF reads in the async flow that created it (all rows,
    /// whole rows, and ranked document ids), from
    /// EF's diagnostic events, so reads by other tests running in parallel are not counted. A reader's
    /// read count includes the read that finds the end of the rows.
    /// </summary>
    private sealed class TherapySettingsRowReads
        : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private static readonly AsyncLocal<TherapySettingsRowReads?> Current = new();
        private readonly List<IDisposable> _subscriptions = [];
        private long _fullRows;
        private long _rankedIds;
        private long _rows;

        public TherapySettingsRowReads()
        {
            Current.Value = this;
            _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }

        public long FullRows => Interlocked.Read(ref _fullRows);

        public long RankedIds => Interlocked.Read(ref _rankedIds);

        public long Rows => Interlocked.Read(ref _rows);

        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == DbLoggerCategory.Name)
                lock (_subscriptions)
                    _subscriptions.Add(listener.Subscribe(this));
        }

        public void OnNext(KeyValuePair<string, object?> e)
        {
            if (e.Key != RelationalEventId.DataReaderDisposing.Name
                || e.Value is not DataReaderDisposingEventData data
                || Current.Value != this
                || !data.Command.CommandText.Contains("therapy_settings"))
            {
                return;
            }

            var rows = data.ReadCount - 1;
            Interlocked.Add(ref _rows, rows);
            if (data.Command.CommandText.Contains("loop_settings_json"))
                Interlocked.Add(ref _fullRows, rows);
            else if (data.Command.CommandText.Contains("GROUP BY"))
                Interlocked.Add(ref _rankedIds, rows);
        }

        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void Dispose()
        {
            Current.Value = null;
            lock (_subscriptions)
                _subscriptions.ForEach(s => s.Dispose());
        }
    }
}
