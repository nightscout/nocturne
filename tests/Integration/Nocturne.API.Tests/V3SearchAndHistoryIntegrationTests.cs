using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// What a v3 search finds by the fields it names, and what <c>/history</c> answers to a cursor in the
/// <c>Last-Modified</c> request header, on every collection.
/// </summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class V3SearchAndHistoryIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly DateTimeOffset Noon = new(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);

    private static string Iso(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private static object Store(double dia = 5) => new Dictionary<string, object>
    {
        ["Default"] = new
        {
            dia,
            units = "mg/dl",
            timezone = "UTC",
            basal = new[] { new { time = "00:00", value = 0.8 } },
            carbratio = new[] { new { time = "00:00", value = 10 } },
            sens = new[] { new { time = "00:00", value = 50 } },
            target_low = new[] { new { time = "00:00", value = 100 } },
            target_high = new[] { new { time = "00:00", value = 100 } },
        },
    };

    private static Dictionary<string, object?> V1Document(string collection, string id) => new(collection switch
    {
        "entries" => new Dictionary<string, object?> { ["type"] = "sgv", ["sgv"] = 120, ["date"] = Noon.ToUnixTimeMilliseconds(), ["dateString"] = Iso(Noon) },
        "treatments" => new() { ["eventType"] = "Note", ["notes"] = "007", ["created_at"] = Iso(Noon) },
        "devicestatus" => new() { ["created_at"] = Iso(Noon), ["pump"] = new { reservoir = 50.5, battery = new { percent = 60 } } },
        "profile" => new() { ["defaultProfile"] = "Default", ["startDate"] = Iso(Noon), ["store"] = Store() },
        _ => new() { ["type"] = "food", ["name"] = "007", ["carbs"] = 14 },
    })
    {
        ["_id"] = id,
        ["device"] = "it-search",
    };

    public static TheoryData<string, string> NumberLikeIds()
    {
        var data = new TheoryData<string, string>();
        foreach (var collection in new[] { "entries", "treatments", "devicestatus", "profile", "food" })
        {
            data.Add(collection, "1234567890e1234567890123");
            data.Add(collection, "123456789012345678901234");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(NumberLikeIds))]
    public async Task A_document_is_found_by_an_id_that_looks_like_a_number(string collection, string id)
    {
        var stored = await AuthenticatedClient.PostAsJsonAsync($"/api/v1/{collection}", V1Document(collection, id));
        stored.IsSuccessStatusCode.Should().BeTrue(await stored.Content.ReadAsStringAsync());

        // A treatment is served under the id of its row. The one it was sent with is read from _id, where a filter asks for it.
        var servedUnderIt = collection != "treatments";
        string[] fields = servedUnderIt ? ["_id", "identifier"] : ["_id"];
        foreach (var filter in fields.SelectMany(field => new[] { $"{field}$eq={id}", $"{field}={id}", $"{field}$in={id}", $"{field}$in=5f8d0c1e8a7b4c3d9e5f0001|{id}" }))
            (await SearchAsync(collection, filter)).Should().ContainSingle(filter);

        foreach (var filter in fields.SelectMany(field => new[] { $"{field}$ne={id}", $"{field}$nin={id}", $"{field}$eq={id[..^1]}9" }).Where(_ => servedUnderIt))
            (await SearchAsync(collection, filter)).Should().BeEmpty(filter);
    }

    [Fact]
    public async Task A_setting_is_found_by_an_identifier_that_looks_like_a_number()
    {
        const string id = "1234567890e1234567890123";
        var stored = await AuthenticatedClient.PutAsJsonAsync(
            $"/api/v3/settings/{id}", new { date = Noon.ToUnixTimeMilliseconds(), app = "it", utcOffset = 0 });
        stored.StatusCode.Should().Be(HttpStatusCode.Created, await stored.Content.ReadAsStringAsync());

        (await SearchAsync("settings", $"identifier$eq={id}")).Should().ContainSingle();
    }

    private async Task CreateProfileAsync(string id, DateTimeOffset start, DateTimeOffset? date, string name = "Default", double dia = 5)
    {
        var profile = new Dictionary<string, object?>
        {
            ["_id"] = id,
            ["defaultProfile"] = name,
            ["startDate"] = Iso(start),
            ["store"] = Store(dia),
        };
        if (date is { } dated)
            profile["date"] = dated.ToUnixTimeMilliseconds();
        var created = await AuthenticatedClient.PostAsJsonAsync("/api/v1/profile", profile);
        created.StatusCode.Should().Be(HttpStatusCode.OK, await created.Content.ReadAsStringAsync());
    }

    private const string First = "5f8d0c1e8a7b4c3d9e5f7a01";
    private const string Second = "5f8d0c1e8a7b4c3d9e5f7a02";
    private const string Third = "5f8d0c1e8a7b4c3d9e5f7a03";

    [Fact]
    public async Task A_profile_search_reads_the_date_or_the_start_and_not_the_time_of_the_import()
    {
        await CreateProfileAsync(Second, Noon, Noon.AddDays(5), "Beta");
        await CreateProfileAsync(Third, Noon.AddDays(1), date: null, "Alpha");
        await CreateProfileAsync(First, Noon.AddDays(-9), date: null, "Beta");

        (await ProfilesAsync("")).Should().Equal(First, Second, Third);
        (await ProfilesAsync("sort=date")).Should().Equal(First, Third, Second);
        (await ProfilesAsync("sort$desc=date&limit=1")).Should().Equal(Second);
        (await ProfilesAsync($"date$lte={Noon.AddDays(4).ToUnixTimeMilliseconds()}&sort$desc=date&limit=1")).Should().Equal(Third);
        (await ProfilesAsync($"date$lte={Uri.EscapeDataString(Iso(Noon))}&sort$desc=date&limit=1")).Should().Equal(First);
        (await ProfilesAsync("sort$desc=defaultProfile")).Should().Equal(Second, First, Third);
        (await ProfilesAsync("defaultProfile$eq=Beta&sort=date&skip=1&limit=1")).Should().Equal(Second);
        (await ProfilesAsync("defaultProfile$eq=Gamma")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("sort$desc=date")]
    [InlineData("sort=date")]
    [InlineData("sort$desc=defaultProfile")]
    [InlineData("sort=defaultProfile")]
    [InlineData("sort$desc=date&limit=1")]
    [InlineData("sort=date&skip=1&limit=1")]
    public async Task The_remote_control_fields_stay_on_the_profile_with_the_newest_start(string query)
    {
        await CreateProfileAsync(First, Noon, Noon.AddDays(5), "Beta");
        await CreateProfileAsync(Second, Noon.AddDays(1), Noon, "Alpha");
        var registered = await AuthenticatedClient.PutAsJsonAsync(
            "/api/v4/profile/remote-control/trio",
            new { bundleIdentifier = "org.example.Trio", deviceToken = new string('a', 64), teamID = "ABCDE12345", isAPNSProduction = true });
        registered.StatusCode.Should().Be(HttpStatusCode.Created, await registered.Content.ReadAsStringAsync());

        foreach (var profile in await SearchAsync("profile", query))
            profile.TryGetProperty("deviceToken", out _).Should().Be(profile.GetProperty("identifier").GetString() == Second);
    }

    /// <summary>
    /// The dates the search reads are those of the documents it serves, also of one whose stores no longer start
    /// together.
    /// </summary>
    [Fact]
    public async Task The_dates_a_search_reads_are_those_of_the_documents_served()
    {
        await CreateProfileAsync(First, Noon, Noon.AddDays(5));
        await CreateProfileAsync(Second, Noon.AddDays(1), date: null);
        var twoStores = await AuthenticatedClient.PostAsJsonAsync("/api/v1/profile", new Dictionary<string, object?>
        {
            ["_id"] = Third,
            ["defaultProfile"] = "Day",
            ["startDate"] = Iso(Noon.AddDays(3)),
            ["store"] = new Dictionary<string, object> { ["Day"] = new { dia = 5, units = "mg/dl" }, ["Night"] = new { dia = 5, units = "mg/dl" } },
        });
        twoStores.StatusCode.Should().Be(HttpStatusCode.OK, await twoStores.Content.ReadAsStringAsync());
        await WithTenantScopeAsync(async services =>
        {
            var rows = services.GetRequiredService<ITherapySettingsRepository>();
            var stores = (await rows.GetDocumentRowsAsync(Third)).ToDictionary(store => store.ProfileName);
            var night = stores["Night"];
            night.Timestamp = night.Timestamp.AddDays(1);
            await rows.UpdateAsync(night.Id, night, WriteOrigin.Live);
            await rows.SetDefaultAsync(stores["Day"].Id);
            return true;
        });
        var row = await AuthenticatedClient.PostAsJsonAsync(
            "/api/v4/profile/settings", new { timestamp = Iso(Noon.AddDays(2)), profileName = "Alone", dia = 4 });
        row.StatusCode.Should().Be(HttpStatusCode.Created, await row.Content.ReadAsStringAsync());

        var (dates, profiles) = await WithTenantScopeAsync(async services =>
        {
            var projection = services.GetRequiredService<IProfileProjectionService>();
            return (await projection.GetProfileDatesAsync(), (await projection.GetProfilesAsync(100)).ToList());
        });

        dates.Select(d => (d.Id, d.Date, d.Start)).Should().BeEquivalentTo(profiles.Select(p => (p.Id!, p.Date ?? p.Mills, p.Mills)));
        dates.Should().HaveCount(4);
        dates.Single(d => d.Id == Third).Start.Should().Be(Noon.AddDays(3).ToUnixTimeMilliseconds());
    }

    private static readonly string[] Collections = ["entries", "treatments", "devicestatus", "profile", "food", "settings"];

    public static TheoryData<string> AllCollections() => [.. Collections];

    private async Task WriteAsync(string collection)
    {
        var date = Noon.ToUnixTimeMilliseconds();
        var document = V1Document(collection, "");
        document.Remove("_id");
        document["date"] = date;
        document["app"] = "it";
        var written = await AuthenticatedClient.PostAsJsonAsync($"/api/v3/{collection}", document);
        written.StatusCode.Should().Be(HttpStatusCode.Created, await written.Content.ReadAsStringAsync());
        await SettleHistoryAsync();
    }

    [Theory]
    [MemberData(nameof(AllCollections))]
    public async Task History_by_header_returns_the_changes_of_the_second_it_names(string collection)
    {
        await WriteAsync(collection);
        var byPath = await AuthenticatedClient.GetAsync($"/api/v3/{collection}/history/0");
        var modified = byPath.Content.Headers.LastModified!.Value;

        var byHeader = await HistoryAsync(collection, modified.ToString("R"));
        var body = await byHeader.Content.ReadAsStringAsync();

        byHeader.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().Be(await byPath.Content.ReadAsStringAsync());
        JsonDocument.Parse(body).RootElement.GetProperty("result").GetArrayLength().Should().Be(1);
        byHeader.Headers.ETag.Should().Be(byPath.Headers.ETag);
        byHeader.Content.Headers.LastModified.Should().Be(modified);
        (await ResultOf(await HistoryAsync(collection, modified.ToString("R"), "?fields=app"))).Single()
            .EnumerateObject().Select(field => field.Name).Should().BeSubsetOf(["app"]);
    }

    [Theory]
    [MemberData(nameof(AllCollections))]
    public async Task History_by_header_with_nothing_new_sends_the_time_of_the_header_back_where_a_client_needs_one(string collection)
    {
        var later = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());

        var response = await HistoryAsync(collection, later.ToString("R"));

        (await ResultOf(response)).Should().BeEmpty();
        response.Headers.ETag?.ToString().Should().Be(
            collection is "food" or "profile" or "settings" ? $"W/\"{later.ToUnixTimeMilliseconds()}\"" : null);
    }

    [Theory]
    [MemberData(nameof(AllCollections))]
    public async Task History_without_a_readable_header_is_refused(string collection)
    {
        foreach (var header in new[] { null, "yesterday", "Fri, 31 Dec 1999 23:59:59 GMT", "253402300800000" })
        {
            var response = await HistoryAsync(collection, header);

            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            JsonDocument.Parse(body).RootElement.EnumerateObject().Select(field => field.Name).Should().Equal("status", "message");
        }
    }

    [Fact]
    public async Task The_profile_history_holds_more_than_a_hundred_profiles()
    {
        var profiles = Enumerable.Range(0, 105).Select(i => new Dictionary<string, object?>
        {
            ["_id"] = $"5f8d0c1e8a7b4c3d9e5f8{i:x3}",
            ["defaultProfile"] = "Default",
            ["startDate"] = Iso(Noon.AddHours(i)),
            ["store"] = Store(),
        });
        var created = await AuthenticatedClient.PostAsJsonAsync("/api/v1/profile", profiles);
        created.StatusCode.Should().Be(HttpStatusCode.OK, await created.Content.ReadAsStringAsync());
        await SettleHistoryAsync();

        (await ResultOf(await AuthenticatedClient.GetAsync("/api/v3/profile/history/0"))).Should().HaveCount(105);
    }

    [Fact]
    public async Task A_device_status_sent_without_created_at_is_served_with_the_time_of_its_date()
    {
        var status = new { date = Noon.ToUnixTimeMilliseconds(), app = "it", device = "it-search", utcOffset = 0, pump = new { reservoir = 50.5 } };
        var created = await AuthenticatedClient.PostAsJsonAsync("/api/v3/devicestatus", status);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        (await CreatedAtAsync()).Should().Be(Noon);

        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("identifier").GetString();
        var replaced = await AuthenticatedClient.PutAsJsonAsync(
            $"/api/v3/devicestatus/{id}", new { status.date, status.app, status.device, status.utcOffset, pump = new { reservoir = 12 } });

        replaced.StatusCode.Should().Be(HttpStatusCode.OK, await replaced.Content.ReadAsStringAsync());
        (await CreatedAtAsync()).Should().Be(Noon);

        async Task<DateTimeOffset> CreatedAtAsync() =>
            (await SearchAsync("devicestatus", "")).Should().ContainSingle().Subject.GetProperty("created_at").GetDateTimeOffset();
    }

    private async Task<HttpResponseMessage> HistoryAsync(string collection, string? lastModified, string query = "")
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v3/{collection}/history{query}");
        if (lastModified is not null)
        {
            // .NET keeps this name for content headers
            request.Content = new ByteArrayContent([]);
            request.Content.Headers.TryAddWithoutValidation("Last-Modified", lastModified);
        }

        return await AuthenticatedClient.SendAsync(request);
    }

    private async Task<string[]> ProfilesAsync(string query) =>
        [.. (await SearchAsync("profile", query)).Select(profile => profile.GetProperty("identifier").GetString()!)];

    private async Task<List<JsonElement>> SearchAsync(string collection, string query) =>
        await ResultOf(await AuthenticatedClient.GetAsync($"/api/v3/{collection}?{query}"));

    private static async Task<List<JsonElement>> ResultOf(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return [.. JsonDocument.Parse(body).RootElement.GetProperty("result").EnumerateArray()];
    }
}
