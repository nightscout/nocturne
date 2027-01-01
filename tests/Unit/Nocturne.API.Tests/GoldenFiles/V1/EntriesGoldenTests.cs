using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.GoldenFiles.Infrastructure;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.GoldenFiles.V1;

public class EntriesGoldenTests : GoldenFileTestBase, IClassFixture<FixedClockGoldenFileWebAppFactory>
{
    private static readonly Guid TestTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    // Fixed timestamps for deterministic tests
    // 2024-03-26T12:00:00Z = 1711454400000
    private const long BaseMillis = 1711454400000;

    public EntriesGoldenTests(FixedClockGoldenFileWebAppFactory factory) : base(factory) { }

    #region Helper Methods

    private static SensorGlucoseEntity CreateSgvEntry(
        int index,
        double sgv = 120,
        string direction = "Flat",
        string? legacyId = null)
    {
        var mills = BaseMillis - (index * 300_000); // 5 min apart, descending
        return new SensorGlucoseEntity
        {
            Id = Guid.Parse($"00000000-0000-0000-0000-{(index + 1):D12}"),
            TenantId = TestTenantId,
            LegacyId = legacyId ?? $"aaaaaaaaaaaaaaaaaaaaa{(index + 1):D3}",
            Mgdl = sgv,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime,
            Direction = direction,
            Device = "xDrip-DexcomG6",
            SysCreatedAt = new DateTime(2024, 3, 26, 12, 0, 0, DateTimeKind.Utc),
            SysUpdatedAt = new DateTime(2024, 3, 26, 12, 0, 0, DateTimeKind.Utc),
        };
    }

    private static SensorGlucoseEntity CreateFullSgvEntry()
    {
        return new SensorGlucoseEntity
        {
            Id = Guid.Parse("00000000-0000-0000-0000-000000000099"),
            TenantId = TestTenantId,
            LegacyId = "aaaaaaaaaaaaaaaaaaaaa099",
            Mgdl = 145,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(BaseMillis).UtcDateTime,
            Direction = "FortyFiveUp",
            Device = "xDrip-DexcomG6",
            Noise = 1,
            Filtered = 162000,
            Unfiltered = 163000,
            Delta = 3.5,
            TrendRate = 1.5,
            UtcOffset = 0,
            SysCreatedAt = new DateTime(2024, 3, 26, 12, 0, 0, DateTimeKind.Utc),
            SysUpdatedAt = new DateTime(2024, 3, 26, 12, 0, 0, DateTimeKind.Utc),
        };
    }

    private static SensorGlucoseEntity CreateMinimalSgvEntry()
    {
        return new SensorGlucoseEntity
        {
            Id = Guid.Parse("00000000-0000-0000-0000-000000000088"),
            TenantId = TestTenantId,
            LegacyId = "aaaaaaaaaaaaaaaaaaaaa088",
            Mgdl = 100,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(BaseMillis).UtcDateTime,
            Device = "xDrip-DexcomG6",
            SysCreatedAt = new DateTime(2024, 3, 26, 12, 0, 0, DateTimeKind.Utc),
            SysUpdatedAt = new DateTime(2024, 3, 26, 12, 0, 0, DateTimeKind.Utc),
            // All optional fields left null: Noise, Filtered, Unfiltered, Delta, Direction, TrendRate
        };
    }

    private static MeterGlucoseEntity CreateMbgEntry(int index)
    {
        var mills = BaseMillis - (index * 300_000);
        return new MeterGlucoseEntity
        {
            Id = Guid.Parse($"00000000-0000-0000-0001-{(index + 1):D12}"),
            TenantId = TestTenantId,
            LegacyId = $"bbbbbbbbbbbbbbbbbbbbb{(index + 1):D3}",
            Mgdl = 130,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime,
            Device = "Contour Next",
            SysCreatedAt = new DateTime(2024, 3, 26, 12, 0, 0, DateTimeKind.Utc),
            SysUpdatedAt = new DateTime(2024, 3, 26, 12, 0, 0, DateTimeKind.Utc),
        };
    }

    #endregion

    #region GET /api/v1/entries/current

    [Fact]
    public async Task Current_WithOneSgvEntry_ReturnsArrayWrappedSingleEntry()
    {
        await SeedSensorGlucose(CreateSgvEntry(0, sgv: 120, direction: "Flat"));

        var response = await Client.GetAsync("/api/v1/entries/current");
        var captured = await CaptureResponse(response);

        await Verify(captured);
    }

    [Fact]
    public async Task Current_WithNoEntries_ReturnsEmptyArray()
    {
        // No seeding - empty database

        var response = await Client.GetAsync("/api/v1/entries/current");
        var captured = await CaptureResponse(response);

        await Verify(captured);
    }

    [Fact]
    public async Task Current_WithAllOptionalFields_ReturnsAllFields()
    {
        await SeedSensorGlucose(CreateFullSgvEntry());

        var response = await Client.GetAsync("/api/v1/entries/current");
        var captured = await CaptureResponse(response);

        await Verify(captured);
    }

    [Fact]
    public async Task Current_WithMinimalEntry_OmitsNullOptionalFields()
    {
        await SeedSensorGlucose(CreateMinimalSgvEntry());

        var response = await Client.GetAsync("/api/v1/entries/current");
        var captured = await CaptureResponse(response);

        await Verify(captured);
    }

    #endregion

    #region GET /api/v1/entries

    [Fact]
    public async Task GetEntries_With15Entries_ReturnsOnly10DefaultCount()
    {
        var entries = Enumerable.Range(0, 15).Select(i => CreateSgvEntry(i)).ToArray();
        await SeedSensorGlucose(entries);

        var response = await Client.GetAsync("/api/v1/entries");
        var captured = await CaptureResponse(response);

        await Verify(captured);
    }

    [Fact]
    public async Task GetEntries_WithCount3_RespectsLimit()
    {
        var entries = Enumerable.Range(0, 10).Select(i => CreateSgvEntry(i)).ToArray();
        await SeedSensorGlucose(entries);

        var response = await Client.GetAsync("/api/v1/entries?count=3");
        var captured = await CaptureResponse(response);

        await Verify(captured);
    }

    private const int InsideWindowIndex = 1000;
    private const int OutsideWindowIndex = 1440;

    [Theory]
    [InlineData("/api/v1/entries.json?count=10", 2)]
    [InlineData("/api/v1/entries/sgv.json?count=10", 2)]
    [InlineData("/api/v1/entries.json?count=10&find[date][$gte]=0", 3)]
    [InlineData("/api/v1/entries/sgv.json?count=10&find[date][$gte]=0", 3)]
    [InlineData("/api/v1/entries.json?count=10&find[dateString][$gte]=2000-01-01", 3)]
    public async Task GetEntries_DefaultWindowDropsReadingsOlderThanFourDays(string url, int expected)
    {
        await SeedSensorGlucose(
            CreateSgvEntry(0), CreateSgvEntry(InsideWindowIndex), CreateSgvEntry(OutsideWindowIndex));

        var response = await Client.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetArrayLength().Should().Be(expected);
    }

    [Fact]
    public async Task GetEntries_WithEmptyDb_ReturnsEmptyArray()
    {
        var response = await Client.GetAsync("/api/v1/entries");
        var captured = await CaptureResponse(response);

        await Verify(captured);
    }

    [Fact]
    public async Task GetEntries_SortedByDateDescending_NewestFirst()
    {
        // Seed entries with different timestamps; index 0 = newest, index 4 = oldest
        var entries = Enumerable.Range(0, 5).Select(i => CreateSgvEntry(i, sgv: 100 + i * 10)).ToArray();
        await SeedSensorGlucose(entries);

        var response = await Client.GetAsync("/api/v1/entries");
        var captured = await CaptureResponse(response);

        await Verify(captured);
    }

    [Fact]
    public async Task GetEntries_WithCacheBustingRrParam_StillReturnsNewestFirst()
    {
        // xDrip+ appends ?rr=<timestamp> purely to bypass cached server responses; legacy
        // Nightscout ignores it, so the sort order must remain newest-first.
        var entries = Enumerable.Range(0, 5).Select(i => CreateSgvEntry(i, sgv: 100 + i * 10)).ToArray();
        await SeedSensorGlucose(entries);

        var response = await Client.GetAsync("/api/v1/entries?rr=1711454400000");
        var captured = await CaptureResponse(response);

        await Verify(captured);
    }

    #endregion

    #region GET /api/v1/entries/sgv (type filter)

    [Fact]
    public async Task GetEntriesByType_Sgv_FiltersByType()
    {
        // Seed mix of SGV and MBG entries
        var sgvEntries = Enumerable.Range(0, 3).Select(i => CreateSgvEntry(i)).ToArray();
        var mbgEntries = Enumerable.Range(0, 2).Select(i => CreateMbgEntry(i + 10)).ToArray();
        await SeedSensorGlucose(sgvEntries);
        await SeedMeterGlucose(mbgEntries);

        var response = await Client.GetAsync("/api/v1/entries/sgv");
        var captured = await CaptureResponse(response);

        await Verify(captured);
    }

    [Fact]
    public async Task GetEntriesByType_WithCount_ReturnsThatManyNewestFirst()
    {
        await SeedSensorGlucose(Enumerable.Range(0, 300).Select(i => CreateSgvEntry(i)).ToArray());

        var entries = await GetEntryArrayAsync("/api/v1/entries/sgv.json?count=288");

        entries.Should().HaveCount(288);
        entries.Select(DateOf).Should().BeInDescendingOrder();
        DateOf(entries[0]).Should().Be(BaseMillis);
    }

    [Fact]
    public async Task GetEntriesByType_WithoutCount_ReturnsTenNewest()
    {
        await SeedSensorGlucose(Enumerable.Range(0, 15).Select(i => CreateSgvEntry(i)).ToArray());

        var entries = await GetEntryArrayAsync("/api/v1/entries/sgv.json");

        entries.Should().HaveCount(10);
        DateOf(entries[0]).Should().Be(BaseMillis);
    }

    [Fact]
    public async Task GetEntriesByType_WithFindDateRange_NarrowsToTheRangeAndTheType()
    {
        await SeedSensorGlucose(Enumerable.Range(0, 20).Select(i => CreateSgvEntry(i)).ToArray());
        await SeedMeterGlucose(Enumerable.Range(0, 3).Select(CreateMbgEntry).ToArray());
        var from = BaseMillis - 4 * 300_000;

        var entries = await GetEntryArrayAsync(
            $"/api/v1/entries/sgv.json?count=100&find[date][$gte]={from}");

        entries.Should().HaveCount(5);
        entries.Select(DateOf).Should().OnlyContain(date => date >= from);
        entries.Select(e => e.GetProperty("type").GetString()).Should().OnlyContain(t => t == "sgv");
    }

    [Fact]
    public async Task GetEntriesByType_PathTypeConstrainsACountedRead()
    {
        await SeedSensorGlucose(Enumerable.Range(0, 20).Select(i => CreateSgvEntry(i)).ToArray());
        await SeedMeterGlucose(Enumerable.Range(0, 12).Select(CreateMbgEntry).ToArray());

        var entries = await GetEntryArrayAsync("/api/v1/entries/mbg.json?count=50");

        entries.Should().HaveCount(12);
        entries.Select(e => e.GetProperty("type").GetString()).Should().OnlyContain(t => t == "mbg");
    }

    [Fact]
    public async Task GetEntriesById_WithCount_StillReturnsTheOneEntry()
    {
        await SeedSensorGlucose(Enumerable.Range(0, 5).Select(i => CreateSgvEntry(i)).ToArray());

        var entries = await GetEntryArrayAsync("/api/v1/entries/aaaaaaaaaaaaaaaaaaaaa003.json?count=50");

        entries.Should().ContainSingle();
        entries[0].GetProperty("_id").GetString().Should().Be("aaaaaaaaaaaaaaaaaaaaa003");
    }

    [Fact]
    public async Task GetEntriesById_IfModifiedSinceAtTheEntry_AnswersNotModified()
    {
        await SeedSensorGlucose(Enumerable.Range(0, 5).Select(i => CreateSgvEntry(i)).ToArray());
        var entryMills = BaseMillis - 2 * 300_000;

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/entries/aaaaaaaaaaaaaaaaaaaaa003.json");
        request.Headers.IfModifiedSince = DateTimeOffset.FromUnixTimeMilliseconds(entryMills);
        var response = await Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotModified);
        (await response.Content.ReadAsStringAsync()).Should().BeEmpty();
        response.Content.Headers.LastModified.Should()
            .Be(DateTimeOffset.FromUnixTimeMilliseconds(entryMills));
    }

    [Fact]
    public async Task GetEntriesById_IfModifiedSinceBeforeTheEntry_ReturnsTheEntry()
    {
        await SeedSensorGlucose(Enumerable.Range(0, 5).Select(i => CreateSgvEntry(i)).ToArray());
        var entryMills = BaseMillis - 2 * 300_000;

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/entries/aaaaaaaaaaaaaaaaaaaaa003.json");
        request.Headers.IfModifiedSince = DateTimeOffset.FromUnixTimeMilliseconds(entryMills - 60_000);
        var response = await Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task Current_IfModifiedSinceAtTheNewestEntry_AnswersNotModified()
    {
        await SeedSensorGlucose(Enumerable.Range(0, 3).Select(i => CreateSgvEntry(i)).ToArray());

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/entries/current");
        request.Headers.IfModifiedSince = DateTimeOffset.FromUnixTimeMilliseconds(BaseMillis);
        var response = await Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotModified);
        (await response.Content.ReadAsStringAsync()).Should().BeEmpty();
        response.Content.Headers.LastModified.Should()
            .Be(DateTimeOffset.FromUnixTimeMilliseconds(BaseMillis));
    }

    [Fact]
    public async Task Current_IfModifiedSinceBeforeTheNewestEntry_ReturnsTheEntry()
    {
        await SeedSensorGlucose(Enumerable.Range(0, 3).Select(i => CreateSgvEntry(i)).ToArray());

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/entries/current");
        request.Headers.IfModifiedSince = DateTimeOffset.FromUnixTimeMilliseconds(BaseMillis - 60_000);
        var response = await Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetArrayLength().Should().Be(1);
    }

    [Theory]
    [InlineData("/api/v1/entries/current", 0, HttpStatusCode.NotModified)]
    [InlineData("/api/v1/entries/current", 250, HttpStatusCode.OK)]
    [InlineData("/api/v1/entries/sgv.json", 0, HttpStatusCode.NotModified)]
    [InlineData("/api/v1/entries/sgv.json", 250, HttpStatusCode.OK)]
    public async Task ConditionalOnTheLastModifiedItSent_SendsANewestReadingAtAFractionOfASecondAgain(
        string url, int millisecond, HttpStatusCode expected)
    {
        var newest = CreateSgvEntry(0);
        newest.Timestamp = newest.Timestamp.AddMilliseconds(millisecond);
        await SeedSensorGlucose(newest);
        var sent = (await Client.GetAsync(url)).Content.Headers.LastModified;

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.IfModifiedSince = sent;
        var response = await Client.SendAsync(request);

        response.StatusCode.Should().Be(expected);
        var body = await response.Content.ReadAsStringAsync();
        (body.Length > 0).Should().Be(expected == HttpStatusCode.OK, "the reading is sent whole, or not at all");
    }

    [Theory]
    [InlineData("/api/v1/entries/current")]
    [InlineData("/api/v1/entries/bbbbbbbbbbbbbbbbbbbbbbbb.json")]
    public async Task EmptyResult_IfModifiedSinceInTheFuture_NeverAnswersNotModified(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.IfModifiedSince = DateTimeOffset.UtcNow.AddHours(1);
        var response = await Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be("[]");
    }

    [Fact]
    public async Task GetEntriesByType_PathTypeReplacesFindTypeAlongsideAFieldFilter()
    {
        await SeedSensorGlucose(Enumerable.Range(0, 6).Select(i => CreateSgvEntry(i, sgv: 100 + i * 10)).ToArray());
        await SeedMeterGlucose(Enumerable.Range(0, 3).Select(CreateMbgEntry).ToArray());

        var entries = await GetEntryArrayAsync(
            "/api/v1/entries/sgv.json?find[type]=mbg&find[sgv][$gte]=130");

        entries.Select(e => e.GetProperty("sgv").GetInt32()).Should().Equal(130, 140, 150);
        entries.Select(e => e.GetProperty("type").GetString()).Should().OnlyContain(t => t == "sgv");
    }

    [Fact]
    public async Task GetEntriesByType_PathTypeReplacesAnEncodedFindTypeOperator()
    {
        await SeedSensorGlucose(Enumerable.Range(0, 4).Select(i => CreateSgvEntry(i)).ToArray());
        await SeedMeterGlucose(Enumerable.Range(0, 2).Select(CreateMbgEntry).ToArray());

        var entries = await GetEntryArrayAsync(
            "/api/v1/entries/sgv.json?find%5Btype%5D%5B%24ne%5D=sgv&find[sgv][$gte]=1");

        entries.Should().HaveCount(4);
        entries.Select(e => e.GetProperty("type").GetString()).Should().OnlyContain(t => t == "sgv");
    }

    [Fact]
    public async Task GetEntriesByType_WithCountZero_ReturnsTheDefaultPage()
    {
        await SeedSensorGlucose(Enumerable.Range(0, 12).Select(i => CreateSgvEntry(i)).ToArray());

        var entries = await GetEntryArrayAsync("/api/v1/entries/sgv.json?count=0");

        entries.Should().HaveCount(10);
    }

    [Fact]
    public async Task GetEntriesByType_WithNegativeCount_AnswersBadCount()
    {
        await SeedSensorGlucose(Enumerable.Range(0, 3).Select(i => CreateSgvEntry(i)).ToArray());

        var response = await Client.GetAsync("/api/v1/entries/sgv.json?count=-1");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Be(
            """{"status":400,"message":"Bad count","description":"count must be a whole number of documents, 0 or greater"}""");
    }

    [Fact]
    public async Task GetEntriesByType_IfModifiedSinceAtTheNewestEntry_AnswersNotModified()
    {
        await SeedSensorGlucose(Enumerable.Range(0, 3).Select(i => CreateSgvEntry(i)).ToArray());

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/entries/sgv.json?count=2");
        request.Headers.IfModifiedSince = DateTimeOffset.FromUnixTimeMilliseconds(BaseMillis);
        var response = await Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotModified);
        (await response.Content.ReadAsStringAsync()).Should().BeEmpty();
        response.Content.Headers.LastModified.Should()
            .Be(DateTimeOffset.FromUnixTimeMilliseconds(BaseMillis));
    }

    [Fact]
    public async Task GetEntriesByType_IfModifiedSinceBeforeTheNewestEntry_ReturnsTheEntries()
    {
        await SeedSensorGlucose(Enumerable.Range(0, 3).Select(i => CreateSgvEntry(i)).ToArray());

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/entries/sgv.json?count=2");
        request.Headers.IfModifiedSince = DateTimeOffset.FromUnixTimeMilliseconds(BaseMillis - 60_000);
        var response = await Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.LastModified.Should()
            .Be(DateTimeOffset.FromUnixTimeMilliseconds(BaseMillis));
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task GetEntriesByType_EmptyResult_SendsNoLastModifiedAndNeverNotModified()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/entries/sgv.json");
        request.Headers.IfModifiedSince = DateTimeOffset.UtcNow.AddYears(1);
        var response = await Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.LastModified.Should().BeNull();
        (await response.Content.ReadAsStringAsync()).Should().Be("[]");
    }

    private async Task<JsonElement[]> GetEntryArrayAsync(string url)
    {
        var response = await Client.GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.EnumerateArray().Select(e => e.Clone()).ToArray();
    }

    private static long DateOf(JsonElement entry) => entry.GetProperty("date").GetInt64();

    #endregion

    #region POST /api/v1/entries

    [Fact]
    public async Task PostEntries_SingleEntry_ReturnsCreatedResponseShape()
    {
        var payload = new
        {
            type = "sgv",
            sgv = 180,
            dateString = "2024-03-26T12:00:00.000Z",
            date = 1711454400000L,
            device = "xDrip-DexcomG6",
            direction = "SingleUp",
        };

        var response = await PostJsonAsync("/api/v1/entries", payload);
        var captured = await CaptureResponse(response);

        await Verify(captured)
            .ScrubMembers("_id", "mills", "date", "sysTime", "created_at");
    }

    [Fact]
    public async Task PostThenGetById_AapsSgv_StoresNoCreatedAt()
    {
        var payload = new
        {
            app = "AAPS",
            date = 1711456215863L,
            device = "Libre3",
            sgv = 100,
            type = "sgv",
            units = "mg/dl",
        };

        var posted = await PostJsonAsync("/api/v1/entries", payload);
        await posted.ShouldSucceedAsync();
        using var body = System.Text.Json.JsonDocument.Parse(await posted.Content.ReadAsStringAsync());
        var id = body.RootElement[0].GetProperty("_id").GetString();

        var v1 = await CaptureResponse(await Client.GetAsync($"/api/v1/entries/{id}"));
        var v3 = await CaptureResponse(await Client.GetAsync($"/api/v3/entries/{id}"));

        await Verify(new { V1 = v1, V3 = v3 }).DontScrubDateTimes().ScrubMembers("_id", "identifier", "srvModified", "srvCreated");
    }

    [Fact]
    public async Task PostThenList_AapsSgv_ServesTheKeptFieldsOnEveryRead()
    {
        var payload = new
        {
            app = "AAPS",
            date = 1711456215863L,
            device = "Libre3",
            direction = "Flat",
            filtered = 0,
            isReadOnly = false,
            isValid = true,
            sgv = 100,
            type = "sgv",
            unfiltered = 0,
            units = "mg/dl",
            utcOffset = 120,
        };

        var posted = await PostJsonAsync("/api/v1/entries", payload);
        await posted.ShouldSucceedAsync();
        using var body = JsonDocument.Parse(await posted.Content.ReadAsStringAsync());
        var id = body.RootElement[0].GetProperty("_id").GetString();

        var byId = await Client.GetAsync($"/api/v1/entries/{id}");
        var list = await Client.GetAsync("/api/v1/entries");
        var current = await Client.GetAsync("/api/v1/entries/current");
        var v3List = await Client.GetAsync("/api/v3/entries");
        var v3ById = await Client.GetAsync($"/api/v3/entries/{id}");

        var expected = JsonNode.Parse(await byId.Content.ReadAsStringAsync())!.AsArray().Single()!;
        expected["units"]!.GetValue<string>().Should().Be("mg/dl");
        expected["isReadOnly"]!.GetValue<bool>().Should().BeFalse();
        JsonNode.DeepEquals(Single(await list.Content.ReadAsStringAsync()), expected).Should().BeTrue();
        JsonNode.DeepEquals(Single(await current.Content.ReadAsStringAsync()), expected).Should().BeTrue();

        var v3Expected = JsonNode.Parse(await v3ById.Content.ReadAsStringAsync())!["result"]!;
        var v3Listed = JsonNode.Parse(await v3List.Content.ReadAsStringAsync())!["result"]!.AsArray().Single()!;
        JsonNode.DeepEquals(v3Listed, v3Expected).Should().BeTrue();

        await Verify(new { List = await CaptureResponse(list), Current = await CaptureResponse(current), V3List = await CaptureResponse(v3List) })
            .DontScrubDateTimes()
            .ScrubMembers("_id", "identifier", "srvModified", "srvCreated");

        static JsonNode Single(string json) => JsonNode.Parse(json)!.AsArray().Single()!;
    }

    [Fact]
    public async Task PostThenRead_FlaggedSgv_ServesQualityAndSensorStatusAsSentOnEveryRead()
    {
        var payload = new
        {
            date = 1711456215863L,
            device = "xDrip-DexcomG7",
            sgv = 100,
            type = "sgv",
            quality = "uncertain",
            sensorStatus = "G7:info14",
        };

        var posted = await PostJsonAsync("/api/v1/entries", payload);
        await posted.ShouldSucceedAsync();
        using var body = JsonDocument.Parse(await posted.Content.ReadAsStringAsync());
        var id = body.RootElement[0].GetProperty("_id").GetString();

        var reads = new[]
        {
            Single(await Client.GetStringAsync($"/api/v1/entries/{id}")),
            Single(await Client.GetStringAsync("/api/v1/entries")),
            Single(await Client.GetStringAsync("/api/v1/entries/current")),
            JsonNode.Parse(await Client.GetStringAsync("/api/v3/entries"))!["result"]!.AsArray().Single()!,
            JsonNode.Parse(await Client.GetStringAsync($"/api/v3/entries/{id}"))!["result"]!,
        };

        reads.Should().AllSatisfy(read =>
        {
            read["quality"]!.GetValue<string>().Should().Be("uncertain");
            read["sensorStatus"]!.GetValue<string>().Should().Be("G7:info14");
        });

        static JsonNode Single(string json) => JsonNode.Parse(json)!.AsArray().Single()!;
    }

    /// <summary>
    /// NIGHTSCOUT-COMPAT: a reading the sensor marked invalid is stored, but no v1 or v3 read serves it:
    /// the lists, current and the count leave it out, a v1 by-id read finds nothing, and history delivers
    /// it as deleted. The v3 by-id 410 is pinned by <c>EntryReadServiceTombstoneTests</c>, since the
    /// tombstone lookup of an ObjectId runs SQL this database does not have.
    /// </summary>
    [Fact]
    public async Task PostThenRead_InvalidSgv_IsHiddenFromEveryLegacyRead()
    {
        var trusted = await PostJsonAsync("/api/v1/entries",
            new { date = 1711456215863L, device = "xDrip-DexcomG7", sgv = 100, type = "sgv" });
        await trusted.ShouldSucceedAsync();
        var invalid = await PostJsonAsync("/api/v1/entries",
            new { date = 1711456515863L, device = "xDrip-DexcomG7", sgv = 40, type = "sgv", quality = "invalid" });
        await invalid.ShouldSucceedAsync();
        using var body = JsonDocument.Parse(await invalid.Content.ReadAsStringAsync());
        var id = body.RootElement[0].GetProperty("_id").GetString();

        Sgvs(await Client.GetStringAsync("/api/v1/entries")).Should().Equal(100);
        Sgvs(await Client.GetStringAsync("/api/v1/entries/current")).Should().Equal(100);
        Sgvs(JsonNode.Parse(await Client.GetStringAsync("/api/v3/entries"))!["result"]!.ToJsonString()).Should().Equal(100);
        (await Client.GetStringAsync("/api/v1/count/entries/where")).Should().Be("""[{"_id":null,"count":1}]""");
        Sgvs(await Client.GetStringAsync($"/api/v1/entries/{id}")).Should().BeEmpty();

        var history = JsonNode.Parse(await Client.GetStringAsync("/api/v3/entries/history/0"))!["result"]!.AsArray();
        history.Single(e => e!["sgv"]!.GetValue<int>() == 40)!["isValid"]!.GetValue<bool>().Should().BeFalse();
        history.Single(e => e!["sgv"]!.GetValue<int>() == 100)!["isValid"]?.GetValue<bool>().Should().NotBe(false);

        static List<int> Sgvs(string json) =>
            [.. JsonNode.Parse(json)!.AsArray().Select(e => e!["sgv"]!.GetValue<int>())];
    }

    [Fact]
    public async Task PostEntries_QualityAndSensorStatusSentAsNumbers_StoresTheReading()
    {
        var posted = await PostJsonAsync("/api/v1/entries", new { date = 1711456215863L, sgv = 100, type = "sgv", quality = 1, sensorStatus = 2 });

        await posted.ShouldSucceedAsync();
        var read = JsonNode.Parse(await Client.GetStringAsync("/api/v1/entries"))!.AsArray().Single()!;
        read["sgv"]!.GetValue<double>().Should().Be(100);
        read["quality"]!.GetValue<string>().Should().Be("1");
        read["sensorStatus"]!.GetValue<string>().Should().Be("2");
    }

    [Fact]
    public async Task PostEntries_QualityAndSensorStatusSentAsObjectAndArray_StoresTheReading()
    {
        var posted = await PostJsonAsync("/api/v1/entries", new
        {
            date = 1711456215863L,
            sgv = 100,
            type = "sgv",
            quality = new { code = 2 },
            sensorStatus = new[] { "warmup" },
        });

        await posted.ShouldSucceedAsync();
        var read = JsonNode.Parse(await Client.GetStringAsync("/api/v1/entries"))!.AsArray().Single()!;
        read["sgv"]!.GetValue<double>().Should().Be(100);
        read["quality"].Should().BeNull();
        read["sensorStatus"].Should().BeNull();
    }

    public static TheoryData<string, string, string?> NonStringLegacyKeys()
    {
        var data = new TheoryData<string, string, string?>();
        foreach (var key in new[] { "units", "device", "notes", "app", "subject" })
        {
            data.Add(key, "5", "5");
            data.Add(key, "true", "true");
            data.Add(key, """{"code":2}""", null);
            data.Add(key, """["warmup"]""", null);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(NonStringLegacyKeys))]
    public async Task PostEntries_LegacyStringKeySentAsNonString_StoresEveryEntryOfTheBatch(string key, string json, string? expected)
    {
        var batch = $$"""
            [
              {"date":1711456215863,"sgv":100,"type":"sgv"},
              {"date":1711456515863,"sgv":110,"type":"sgv","{{key}}":{{json}}}
            ]
            """;

        var posted = await Client.PostAsync("/api/v1/entries", new StringContent(batch, System.Text.Encoding.UTF8, "application/json"));

        posted.EnsureSuccessStatusCode();
        var read = JsonNode.Parse(await Client.GetStringAsync("/api/v1/entries"))!.AsArray();
        read.Should().HaveCount(2);
        read.Single(e => e!["sgv"]!.GetValue<double>() == 110)![key]?.GetValue<string>().Should().Be(expected);
    }

    [Theory]
    [InlineData("sysTime", "5")]
    [InlineData("sysTime", "true")]
    [InlineData("sysTime", """{"code":2}""")]
    [InlineData("sysTime", """["warmup"]""")]
    [InlineData("dateString", "5")]
    [InlineData("dateString", "true")]
    [InlineData("dateString", """{"code":2}""")]
    [InlineData("dateString", """["warmup"]""")]
    public async Task PostEntries_ServerDerivedStringKeySentAsNonString_StoresEveryEntryWithTheDerivedValue(string key, string json)
    {
        var batch = $$"""
            [
              {"date":1711456215863,"sgv":100,"type":"sgv"},
              {"date":1711456515863,"sgv":110,"type":"sgv","{{key}}":{{json}}}
            ]
            """;

        var posted = await Client.PostAsync("/api/v1/entries", new StringContent(batch, System.Text.Encoding.UTF8, "application/json"));

        posted.EnsureSuccessStatusCode();
        var read = JsonNode.Parse(await Client.GetStringAsync("/api/v1/entries"))!.AsArray();
        read.Should().HaveCount(2);
        var sent = read.Single(e => e!["sgv"]!.GetValue<double>() == 110)!;
        var derived = IsoTimestamp.Format(DateTimeOffset.FromUnixTimeMilliseconds(1711456515863));
        sent[key]!.GetValue<string>().Should().Be(derived);
    }

    [Theory]
    [InlineData("1", "DoubleUp")]
    [InlineData("true", null)]
    [InlineData("""{"code":2}""", null)]
    [InlineData("""["Flat"]""", null)]
    public async Task PostEntries_DirectionSentAsNonString_StoresEveryEntryOfTheBatch(string json, string? expected)
    {
        var batch = $$"""
            [
              {"date":1711456215863,"sgv":100,"type":"sgv"},
              {"date":1711456515863,"sgv":110,"type":"sgv","direction":{{json}}}
            ]
            """;

        var posted = await Client.PostAsync("/api/v1/entries", new StringContent(batch, System.Text.Encoding.UTF8, "application/json"));

        posted.EnsureSuccessStatusCode();
        var read = JsonNode.Parse(await Client.GetStringAsync("/api/v1/entries"))!.AsArray();
        read.Should().HaveCount(2);
        read.Single(e => e!["sgv"]!.GetValue<double>() == 110)!["direction"]?.GetValue<string>().Should().Be(expected);
    }

    [Theory]
    [InlineData("5")]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("""{"code":2}""")]
    [InlineData("""["sgv"]""")]
    [InlineData("null")]
    public async Task PostEntries_TypeSentAsNonString_StoresEveryEntryOfTheBatchAsSgv(string json)
    {
        var batch = $$"""
            [
              {"date":1711456215863,"sgv":100,"type":"sgv"},
              {"date":1711456515863,"sgv":110,"type":{{json}}}
            ]
            """;

        var posted = await Client.PostAsync("/api/v1/entries", new StringContent(batch, System.Text.Encoding.UTF8, "application/json"));

        posted.EnsureSuccessStatusCode();
        var read = JsonNode.Parse(await Client.GetStringAsync("/api/v1/entries"))!.AsArray();
        read.Should().HaveCount(2);
        read.Single(e => e!["sgv"]!.GetValue<double>() == 110)!["type"]!.GetValue<string>().Should().Be("sgv");
    }

    [Theory]
    [InlineData("true")]
    [InlineData("5")]
    [InlineData("\"not a date\"")]
    public async Task PostEntries_AnEntryWhoseOnlyDataIsAnUnparsableDateString_IsNotStored(string json)
    {
        var batch = $$"""
            [
              {"date":1711456215863,"sgv":100,"type":"sgv"},
              {"dateString":{{json}}}
            ]
            """;

        var posted = await Client.PostAsync("/api/v1/entries", new StringContent(batch, System.Text.Encoding.UTF8, "application/json"));

        posted.EnsureSuccessStatusCode();
        JsonNode.Parse(await Client.GetStringAsync("/api/v1/entries"))!.AsArray().Should().ContainSingle();
    }

    [Fact]
    public async Task PostEntries_Batch_ReturnsCreatedResponseShape()
    {
        var payload = new[]
        {
            new
            {
                type = "sgv",
                sgv = 150,
                dateString = "2024-03-26T12:00:00.000Z",
                date = 1711454400000L,
                device = "xDrip-DexcomG6",
                direction = "Flat",
            },
            new
            {
                type = "sgv",
                sgv = 155,
                dateString = "2024-03-26T12:05:00.000Z",
                date = 1711454700000L,
                device = "xDrip-DexcomG6",
                direction = "FortyFiveUp",
            },
        };

        var response = await PostJsonAsync("/api/v1/entries", payload);
        var captured = await CaptureResponse(response);

        await Verify(captured)
            .ScrubMembers("_id", "mills", "date", "sysTime", "created_at");
    }

    // NightscoutKit fails any upload that does not answer exactly 200 and requeues the batch.
    [Fact]
    public async Task PostEntries_EmptyArray_AnswersOkWithEmptyArray()
    {
        var response = await PostJsonAsync("/api/v1/entries", Array.Empty<object>());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.ValueKind.Should().Be(JsonValueKind.Array);
        body.GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task PostEntries_EveryEntryRefused_AnswersOkWithOneEchoPerEntry()
    {
        var response = await PostJsonAsync("/api/v1/entries", new[] { new { type = "sgv" }, new { type = "sgv" } });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.ValueKind.Should().Be(JsonValueKind.Array);
        body.GetArrayLength().Should().Be(2);
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("deflate")]
    public async Task PostEntries_CompressedBody_IsInflatedAndStored(string encoding)
    {
        var json = JsonSerializer.Serialize(new[]
        {
            new
            {
                type = "sgv",
                sgv = 142,
                dateString = "2024-03-26T12:00:00.000Z",
                date = BaseMillis,
                device = "xDrip-DexcomG6",
                direction = "Flat",
            },
        });
        using var packed = new MemoryStream();
        await using (Stream compressor = encoding == "gzip"
            ? new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true)
            : new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            await compressor.WriteAsync(Encoding.UTF8.GetBytes(json));
        }
        var content = new ByteArrayContent(packed.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Headers.ContentEncoding.Add(encoding);

        var response = await Client.PostAsync("/api/v1/entries", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var stored = await Client.GetAsync("/api/v1/entries.json?count=10");
        var body = await stored.Content.ReadAsStringAsync();
        stored.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var entries = JsonDocument.Parse(body).RootElement;
        entries.EnumerateArray().Select(e => e.GetProperty("sgv").GetDouble()).Should().Contain(142);
    }

    [Fact]
    public async Task PostEntries_UnparseableBody_AnswersBadRequest()
    {
        var content = new StringContent("{not json", Encoding.UTF8, "application/json");

        var response = await Client.PostAsync("/api/v1/entries", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    #endregion
}
