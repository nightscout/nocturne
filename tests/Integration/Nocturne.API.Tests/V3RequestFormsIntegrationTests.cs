using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The request forms Nightscout 15.0.9's v3 API reads on every collection: the date formats of a write, the
/// <c>fields</c> and filter parameters, <c>If-Unmodified-Since</c> and the <c>Location</c> of a written document.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class V3RequestFormsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Past = "Sat, 01 Jan 2000 00:00:00 GMT";

    private static readonly string[] Collections = ["entries", "treatments", "devicestatus", "profile", "food"];

    private static DateTimeOffset NewTime() =>
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - Random.Shared.Next(3_600, 5_000_000));

    private static Dictionary<string, object?> Document(string collection, object? date, string device = "it-forms") => new(
        collection switch
        {
            "entries" => new() { ["type"] = "sgv", ["sgv"] = 120 },
            "treatments" => new() { ["eventType"] = "Correction Bolus", ["insulin"] = 1.5 },
            "devicestatus" => new() { ["pump"] = new { reservoir = 50.5, battery = new { percent = 60 } } },
            "profile" => new()
            {
                ["defaultProfile"] = "Day",
                ["store"] = new { Day = new { dia = 5, units = "mg/dl", basal = new[] { new { time = "00:00", value = 0.8 } } } },
            },
            "food" => new Dictionary<string, object?> { ["type"] = "food", ["name"] = "apple", ["carbs"] = 14 },
            _ => throw new ArgumentOutOfRangeException(nameof(collection)),
        })
    {
        ["date"] = date,
        ["app"] = "it",
        ["device"] = device,
    };

    public static TheoryData<string, string> DateForms()
    {
        var data = new TheoryData<string, string>();
        foreach (var collection in new[] { "entries", "treatments", "devicestatus", "profile" })
        {
            foreach (var form in new[] { "seconds", "seconds text", "ISO 8601", "RFC 2822" })
                data.Add(collection, form);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(DateForms))]
    public async Task A_create_is_stored_at_the_time_its_date_names(string collection, string form)
    {
        var time = NewTime();
        var east = time.ToOffset(TimeSpan.FromHours(2));
        object date = form switch
        {
            "seconds" => time.ToUnixTimeSeconds(),
            "seconds text" => time.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            "ISO 8601" => east.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
            _ => time.ToString("ddd, dd MMM yyyy HH:mm:ss", CultureInfo.InvariantCulture) + " +0000",
        };

        var stored = await CreateAndReadAsync(collection, Document(collection, date));

        stored.GetProperty("date").GetInt64().Should().Be(time.ToUnixTimeMilliseconds());
        stored.GetProperty("utcOffset").GetInt32().Should().Be(form == "ISO 8601" ? 120 : 0);
    }

    [Fact]
    public async Task A_sent_utcOffset_is_kept_beside_a_text_date()
    {
        var document = Document("entries", NewTime().ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture));
        document["utcOffset"] = -300;

        (await CreateAndReadAsync("entries", document)).GetProperty("utcOffset").GetInt32().Should().Be(-300);
    }

    [Theory]
    [InlineData("entries", false)]
    [InlineData("entries", true)]
    [InlineData("treatments", false)]
    [InlineData("treatments", true)]
    public async Task A_created_at_in_seconds_dates_a_document_without_a_date(string collection, bool asText)
    {
        var time = NewTime();
        var seconds = time.ToUnixTimeSeconds();
        var document = Document(collection, null);
        document.Remove("date");
        document["created_at"] = asText ? seconds.ToString(CultureInfo.InvariantCulture) : seconds;
        var id = await CreateAsync(collection, document);
        (await ReadAsync(collection, id)).GetProperty("date").GetInt64().Should().Be(time.ToUnixTimeMilliseconds());

        var replaced = await SendAsync(HttpMethod.Put, $"/api/v3/{collection}/{id}", document);

        replaced.StatusCode.Should().Be(HttpStatusCode.OK, await replaced.Content.ReadAsStringAsync());
        (await ReadAsync(collection, id)).GetProperty("date").GetInt64().Should().Be(time.ToUnixTimeMilliseconds());
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("treatments")]
    public async Task A_date_wins_over_a_created_at_that_is_a_number(string collection)
    {
        var time = NewTime();
        var document = Document(collection, time.ToUnixTimeMilliseconds());
        document["created_at"] = time.AddDays(-3).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var id = await CreateAsync(collection, document);
        (await ReadAsync(collection, id)).GetProperty("date").GetInt64().Should().Be(time.ToUnixTimeMilliseconds());

        var replaced = await SendAsync(HttpMethod.Put, $"/api/v3/{collection}/{id}", document);

        replaced.StatusCode.Should().Be(HttpStatusCode.OK, await replaced.Content.ReadAsStringAsync());
        (await ReadAsync(collection, id)).GetProperty("date").GetInt64().Should().Be(time.ToUnixTimeMilliseconds());
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("treatments")]
    public async Task A_create_with_a_date_alone_is_served_with_a_created_at(string collection)
    {
        var time = NewTime();

        var stored = await CreateAndReadAsync(collection, Document(collection, time.ToUnixTimeMilliseconds()));

        stored.GetProperty("created_at").GetDateTimeOffset().Should().Be(time);
    }

    [Fact]
    public async Task A_text_json_body_has_its_date_read_too()
    {
        var time = NewTime();
        var body = JsonSerializer.Serialize(Document("entries", time.ToUnixTimeSeconds()));

        var created = await AuthenticatedClient.PostAsync("/api/v3/entries", new StringContent(body, Encoding.UTF8, "text/json"));

        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("identifier").GetString()!;
        (await ReadAsync("entries", id)).GetProperty("date").GetInt64().Should().Be(time.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task A_body_with_half_a_surrogate_pair_is_a_400()
    {
        var body = $$"""{"date":{{NewTime().ToUnixTimeSeconds()}},"type":"sgv","sgv":100,"app":"it","notes":"cut \ud83d"}""";

        var refused = await AuthenticatedClient.PostAsync("/api/v3/entries", new StringContent(body, Encoding.UTF8, "application/json"));

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("treatments")]
    public async Task A_replace_with_its_date_in_another_form_is_not_a_changed_date(string collection)
    {
        var time = NewTime();
        var id = await CreateAsync(collection, Document(collection, time.ToUnixTimeMilliseconds()));

        var answer = await SendAsync(HttpMethod.Put, $"/api/v3/{collection}/{id}", Document(collection, time.ToUnixTimeSeconds()));

        answer.StatusCode.Should().Be(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync());
        (await ReadAsync(collection, id)).GetProperty("date").GetInt64().Should().Be(time.ToUnixTimeMilliseconds());
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("treatments")]
    public async Task A_replace_without_a_time_is_refused_and_the_document_stays(string collection)
    {
        var id = await CreateAsync(collection, Document(collection, NewTime().ToUnixTimeMilliseconds()));
        var before = (await ReadAsync(collection, id)).GetRawText();
        var undated = Document(collection, null);
        undated.Remove("date");

        await ExpectRefusalAsync(
            await SendAsync(HttpMethod.Put, $"/api/v3/{collection}/{id}", undated), 400, "Bad or missing date field");
        undated["created_at"] = "not-a-date";
        await ExpectRefusalAsync(
            await SendAsync(HttpMethod.Put, $"/api/v3/{collection}/{id}", undated), 400, "Bad or missing date field");
        await ExpectRefusalAsync(
            await SendAsync(HttpMethod.Put, $"/api/v3/{collection}/{id}", new { }), 400, "Bad or missing request body");
        await ExpectRefusalAsync(
            await SendAsync(HttpMethod.Patch, $"/api/v3/{collection}/{id}", new { }), 400, "Bad or missing request body");

        (await ReadAsync(collection, id)).GetRawText().Should().Be(before);
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("treatments")]
    [InlineData("devicestatus")]
    [InlineData("profile")]
    [InlineData("food")]
    public async Task Fields_cut_every_read_to_the_names_given(string collection)
    {
        var device = $"it-{Guid.NewGuid():N}";
        var id = await CreateAsync(collection, Document(collection, NewTime().ToUnixTimeMilliseconds(), device));

        foreach (var url in new[] { $"{collection}/{id}", $"{collection}?limit=1", $"{collection}/history/0?limit=1" })
        {
            var separator = url.Contains('?') ? '&' : '?';
            var cut = await ResultAsync($"/api/v3/{url}{separator}fields=identifier,srvModified");
            cut.EnumerateObject().Select(field => field.Name).Should().BeEquivalentTo(["identifier", "srvModified"], url);

            var whole = await ResultAsync($"/api/v3/{url}{separator}fields=_all");
            whole.GetRawText().Should().Be((await ResultAsync($"/api/v3/{url}")).GetRawText(), url);
        }
    }

    [Fact]
    public async Task A_dotted_field_names_one_field_of_an_object()
    {
        var id = await CreateAsync("devicestatus", Document("devicestatus", NewTime().ToUnixTimeMilliseconds()));

        var cut = await ResultAsync($"/api/v3/devicestatus/{id}?fields=pump.battery.percent,app");

        JsonSerializer.Serialize(cut.EnumerateObject().OrderBy(field => field.Name).ToDictionary(field => field.Name, field => field.Value))
            .Should().Be("""{"app":"it","pump":{"battery":{"percent":60}}}""");
    }

    [Fact]
    public async Task A_search_refuses_an_operator_Nightscout_does_not_know()
    {
        foreach (var collection in Collections)
        {
            await ExpectRefusalAsync(
                await AuthenticatedClient.GetAsync($"/api/v3/{collection}?app$foo=1"), 400, "Unsupported filter operator foo");
        }

        await ExpectRefusalAsync(
            await AuthenticatedClient.GetAsync("/api/v3/entries?sgv$GT=1"), 400, "Unsupported filter operator GT");
    }

    [Theory]
    [InlineData("treatments")]
    [InlineData("devicestatus")]
    [InlineData("food")]
    public async Task A_search_ignores_an_isValid_filter(string collection)
    {
        await CreateAsync(collection, Document(collection, NewTime().ToUnixTimeMilliseconds()));

        (await SearchAsync($"/api/v3/{collection}?isValid=true")).Should().NotBeEmpty();
        (await SearchAsync($"/api/v3/{collection}?isValid$ne=false")).Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_date_filter_reads_seconds()
    {
        var time = NewTime();
        var device = $"it-{Guid.NewGuid():N}";
        var id = await CreateAsync("entries", Document("entries", time.ToUnixTimeMilliseconds(), device));

        (await SearchAsync($"/api/v3/entries?device={device}&date$gte={time.ToUnixTimeSeconds()}"))
            .Should().ContainSingle().Which.GetProperty("identifier").GetString().Should().Be(id);
        (await SearchAsync($"/api/v3/entries?device={device}&date$gt={time.ToUnixTimeSeconds()}")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("treatments")]
    [InlineData("devicestatus")]
    [InlineData("profile")]
    [InlineData("food")]
    public async Task An_update_of_a_document_written_since_is_refused(string collection)
    {
        var document = Document(collection, NewTime().ToUnixTimeMilliseconds());
        var id = await CreateAsync(collection, document);
        var url = $"/api/v3/{collection}/{id}";
        var later = DateTimeOffset.UtcNow.AddMinutes(5).ToString("R", CultureInfo.InvariantCulture);

        await ExpectRefusalAsync(await SendAsync(HttpMethod.Put, url, document, Past), 412, message: null);
        if (collection is "entries" or "treatments")
            await ExpectRefusalAsync(await SendAsync(HttpMethod.Patch, url, new { notes = "x" }, Past), 412, message: null);

        await ExpectRefusalAsync(
            await SendAsync(HttpMethod.Put, url, document, "2000-01-01T00:00:00Z"), 412, message: null);

        foreach (var condition in new[] { later, "not a date", null })
        {
            var answer = await SendAsync(HttpMethod.Put, url, document, condition);
            answer.StatusCode.Should().Be(HttpStatusCode.OK, $"{condition}: {await answer.Content.ReadAsStringAsync()}");
        }
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("treatments")]
    [InlineData("devicestatus")]
    [InlineData("profile")]
    [InlineData("food")]
    public async Task A_create_names_the_document_in_Location(string collection)
    {
        var created = await SendAsync(
            HttpMethod.Post, $"/api/v3/{collection}", Document(collection, NewTime().ToUnixTimeMilliseconds()));

        var identifier = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("identifier").GetString();
        created.Headers.Location!.OriginalString.Should().Be($"/api/v3/{collection}/{identifier}");
        (await AuthenticatedClient.GetAsync(created.Headers.Location)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_replace_that_creates_the_document_names_its_own_path_in_Location()
    {
        var url = $"/api/v3/settings/it-{Guid.NewGuid():N}";

        var created = await SendAsync(HttpMethod.Put, url, new { date = NewTime().ToUnixTimeMilliseconds(), app = "it", utcOffset = 0 });

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        created.Headers.Location!.OriginalString.Should().Be(url);
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("treatments")]
    [InlineData("devicestatus")]
    public async Task A_date_wins_over_a_created_at_that_names_another_time(string collection)
    {
        var time = NewTime();
        var document = Document(collection, time.ToUnixTimeMilliseconds());
        document["created_at"] = time.AddDays(-3).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        var stored = await CreateAndReadAsync(collection, document);

        stored.GetProperty("date").GetInt64().Should().Be(time.ToUnixTimeMilliseconds());
        stored.GetProperty("created_at").GetDateTimeOffset().Should().Be(time);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    public async Task An_entry_of_a_type_that_is_not_stored_is_refused(string method)
    {
        var time = NewTime().ToUnixTimeMilliseconds();
        var url = "/api/v3/entries" + (method == "PUT" ? "/" + await CreateAsync("entries", Document("entries", time)) : "");
        var document = Document("entries", time);
        document["type"] = "foo";

        await ExpectRefusalAsync(
            await SendAsync(new HttpMethod(method), url, document), 400, "Bad or missing type field");
    }

    [Fact]
    public async Task A_device_status_with_nothing_Nocturne_reads_is_read_changed_and_deleted_by_its_identifier()
    {
        var document = new Dictionary<string, object?>
        {
            ["date"] = NewTime().ToUnixTimeMilliseconds(),
            ["app"] = "it",
            ["device"] = "bare",
            ["uploaderBattery"] = "x",
        };
        var id = await CreateAsync("devicestatus", document);
        (await ReadAsync("devicestatus", id)).GetProperty("identifier").GetString().Should().Be(id);

        var repeated = await SendAsync(HttpMethod.Post, "/api/v3/devicestatus", document);
        repeated.StatusCode.Should().Be(HttpStatusCode.OK, await repeated.Content.ReadAsStringAsync());
        (await repeated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("identifier").GetString().Should().Be(id);
        (await CreateAsync("devicestatus", new Dictionary<string, object?>(document) { ["device"] = "another" })).Should().NotBe(id);

        document["note"] = "changed";
        var replaced = await SendAsync(HttpMethod.Put, $"/api/v3/devicestatus/{id}", document);
        replaced.StatusCode.Should().Be(HttpStatusCode.OK, await replaced.Content.ReadAsStringAsync());
        (await ReadAsync("devicestatus", id)).GetProperty("note").GetString().Should().Be("changed");

        document["pump"] = new { reservoir = 12 };
        await SendAsync(HttpMethod.Put, $"/api/v3/devicestatus/{id}", document);
        (await ReadAsync("devicestatus", id)).GetProperty("pump").GetProperty("reservoir").GetDouble().Should().Be(12);

        var deleted = await AuthenticatedClient.DeleteAsync($"/api/v3/devicestatus/{id}");
        deleted.StatusCode.Should().Be(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync());
        (await AuthenticatedClient.GetAsync($"/api/v3/devicestatus/{id}")).StatusCode.Should().Be(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task A_device_status_that_loses_its_last_field_keeps_its_device()
    {
        var at = NewTime();
        var stored = await SendAsync(HttpMethod.Post, "/api/v1/devicestatus", new { device = "it-rig", created_at = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), mmtune = new { x = 1 } });
        stored.IsSuccessStatusCode.Should().BeTrue(await stored.Content.ReadAsStringAsync());
        var found = await AuthenticatedClient.GetFromJsonAsync<JsonElement>($"/api/v3/devicestatus?date$eq={at.ToUnixTimeMilliseconds()}");
        var id = found.GetProperty("result").EnumerateArray().Should().ContainSingle().Subject.GetProperty("identifier").GetString()!;

        var patched = await SendAsync(HttpMethod.Patch, $"/api/v3/devicestatus/{id}", new { mmtune = (object?)null });

        patched.StatusCode.Should().Be(HttpStatusCode.OK, await patched.Content.ReadAsStringAsync());
        (await ReadAsync("devicestatus", id)).GetProperty("device").GetString().Should().Be("it-rig");
    }

    [Fact]
    public async Task A_settings_create_is_stored_under_its_identifier_and_sent_again_replaces_it()
    {
        var id = $"it-{Guid.NewGuid():N}";
        var time = NewTime().ToUnixTimeMilliseconds();

        var created = await SendAsync(
            HttpMethod.Post, "/api/v3/settings", new { identifier = id, date = time, utcOffset = 0, app = "it", color = "red" });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        created.Headers.Location!.OriginalString.Should().Be($"/api/v3/settings/{id}");
        (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("identifier").GetString().Should().Be(id);

        var again = await SendAsync(
            HttpMethod.Post, "/api/v3/settings", new { identifier = id, date = time, utcOffset = 0, app = "it", size = 3 });
        again.StatusCode.Should().Be(HttpStatusCode.OK, await again.Content.ReadAsStringAsync());
        var answer = await again.Content.ReadFromJsonAsync<JsonElement>();
        answer.GetProperty("identifier").GetString().Should().Be(id);
        answer.GetProperty("isDeduplication").GetBoolean().Should().BeTrue();

        var stored = await ReadAsync("settings", id);
        stored.GetProperty("size").GetInt32().Should().Be(3);
        stored.TryGetProperty("color", out _).Should().BeFalse();
        await ExpectRefusalAsync(
            await SendAsync(HttpMethod.Post, "/api/v3/settings", new { identifier = id, date = time + 1, app = "it" }),
            400, "Field date cannot be modified by the client");
    }

    [Fact]
    public async Task A_settings_create_without_a_date_or_an_app_is_refused()
    {
        await ExpectRefusalAsync(
            await SendAsync(HttpMethod.Post, "/api/v3/settings", new { identifier = "it-x", app = "it" }), 400, "Bad or missing date field");
        await ExpectRefusalAsync(
            await SendAsync(HttpMethod.Post, "/api/v3/settings", new { identifier = "it-x", date = NewTime().ToUnixTimeMilliseconds() }),
            400, "Bad or missing app field");
    }

    [Fact]
    public async Task A_food_sent_again_replaces_it_and_another_food_of_that_date_is_its_own()
    {
        var time = NewTime().ToUnixTimeMilliseconds();
        var food = Document("food", time);
        food["name"] = $"apple {Guid.NewGuid():N}";
        var id = await CreateAsync("food", food);

        food["carbs"] = 20;
        var again = await SendAsync(HttpMethod.Post, "/api/v3/food", food);

        again.StatusCode.Should().Be(HttpStatusCode.OK, await again.Content.ReadAsStringAsync());
        var answer = await again.Content.ReadFromJsonAsync<JsonElement>();
        answer.GetProperty("identifier").GetString().Should().Be(id);
        answer.GetProperty("isDeduplication").GetBoolean().Should().BeTrue();
        (await ReadAsync("food", id)).GetProperty("carbs").GetDouble().Should().Be(20);

        food["name"] = $"pear {Guid.NewGuid():N}";
        (await CreateAsync("food", food)).Should().NotBe(id);
    }

    private async Task<JsonElement> CreateAndReadAsync(string collection, object document) =>
        await ReadAsync(collection, await CreateAsync(collection, document));

    private async Task<string> CreateAsync(string collection, object document)
    {
        var created = await SendAsync(HttpMethod.Post, $"/api/v3/{collection}", document);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("identifier").GetString()!;
    }

    private Task<JsonElement> ReadAsync(string collection, string id) => ResultAsync($"/api/v3/{collection}/{id}");

    /// <summary>The document a read answers with, or the first of a list.</summary>
    private async Task<JsonElement> ResultAsync(string url)
    {
        var result = await EnvelopeResultAsync(url);
        return result.ValueKind == JsonValueKind.Array ? result[0] : result;
    }

    private async Task<List<JsonElement>> SearchAsync(string url) => [.. (await EnvelopeResultAsync(url)).EnumerateArray()];

    private async Task<JsonElement> EnvelopeResultAsync(string url)
    {
        var response = await AuthenticatedClient.GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"{url}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result");
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string url, object document, string? ifUnmodifiedSince = null)
    {
        var request = new HttpRequestMessage(method, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(document), Encoding.UTF8, "application/json"),
        };
        if (ifUnmodifiedSince is not null)
            request.Headers.TryAddWithoutValidation("If-Unmodified-Since", ifUnmodifiedSince);
        return await AuthenticatedClient.SendAsync(request);
    }

    private static async Task ExpectRefusalAsync(HttpResponseMessage response, int status, string? message)
    {
        var text = await response.Content.ReadAsStringAsync();
        ((int)response.StatusCode).Should().Be(status, text);
        var body = JsonDocument.Parse(text).RootElement;
        body.GetProperty("status").GetInt32().Should().Be(status, text);
        (body.TryGetProperty("message", out var sent) ? sent.GetString() : null).Should().Be(message, text);
    }
}
