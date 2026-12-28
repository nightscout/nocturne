using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>What a v3 read answers in: JSON, CSV or XML, by the extension of its path or its <c>Accept</c>.</summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class V3OutputFormatIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly string _device = $"it-{Guid.NewGuid():N}";

    private async Task<string> CreateAsync()
    {
        var created = await AuthenticatedClient.PostAsJsonAsync("/api/v3/entries", new
        {
            type = "sgv",
            sgv = 121,
            app = "it",
            device = _device,
            date = DateTimeOffset.UtcNow.AddHours(-Random.Shared.Next(2, 900)).ToUnixTimeMilliseconds(),
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("identifier").GetString()!;
    }

    private async Task<HttpResponseMessage> GetAsync(string url, string? accept)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (accept is not null)
            request.Headers.TryAddWithoutValidation("Accept", accept);
        return await AuthenticatedClient.SendAsync(request);
    }

    [Theory]
    [InlineData(".csv", null)]
    [InlineData("", "text/csv")]
    public async Task A_read_answers_csv(string extension, string? accept)
    {
        var id = await CreateAsync();

        foreach (var url in new[] { $"entries{extension}?device={_device}&", $"entries/{id}{extension}?", $"entries/history/0{extension}?limit=1&" })
        {
            var response = await GetAsync($"/api/v3/{url}fields=sgv,identifier", accept);

            response.StatusCode.Should().Be(HttpStatusCode.OK, url);
            response.Content.Headers.ContentType!.MediaType.Should().Be("text/csv");
            response.Headers.Vary.Should().Contain("Accept");
            var lines = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            lines[0].Split(',').Should().BeEquivalentTo(["sgv", "identifier"], url);
            lines.Should().HaveCount(2, url);
        }

        (await (await GetAsync($"/api/v3/entries{extension}?device={_device}", accept)).Content.ReadAsStringAsync()).Should().Contain(id);
    }

    [Theory]
    [InlineData(".xml", null)]
    [InlineData("", "application/xml")]
    public async Task A_read_answers_xml(string extension, string? accept)
    {
        var id = await CreateAsync();

        var list = await GetAsync($"/api/v3/entries{extension}?device={_device}", accept);
        list.Content.Headers.ContentType!.MediaType.Should().Be("application/xml");
        var item = XDocument.Parse(await list.Content.ReadAsStringAsync()).Root!.Elements().Should().ContainSingle().Subject;
        (item.Name.LocalName, item.Element("identifier")!.Value, item.Element("sgv")!.Value).Should().Be(("item", id, "121"));

        var one = await GetAsync($"/api/v3/entries/{id}{extension}", accept);
        XDocument.Parse(await one.Content.ReadAsStringAsync()).Root!.Element("identifier")!.Value.Should().Be(id);
    }

    [Theory]
    [InlineData("entries.txt", null)]
    [InlineData("entries", "text/html")]
    [InlineData("devicestatus", "image/png")]
    public async Task A_format_that_is_not_written_is_a_406(string path, string? accept)
    {
        var response = await GetAsync($"/api/v3/{path}", accept);

        response.StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString()
            .Should().Be("Unsupported output format requested");
    }

    [Theory]
    [InlineData("entries.json", null)]
    [InlineData("entries", null)]
    [InlineData("entries", "*/*")]
    [InlineData("entries", "application/json, text/plain, */*")]
    public async Task Any_other_read_answers_json(string path, string? accept) =>
        (await (await GetAsync($"/api/v3/{path}?limit=1", accept)).Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("status").GetInt32().Should().Be(200);

    [Fact]
    public async Task Filter_parameters_holds_every_filter_of_a_search()
    {
        var id = await CreateAsync();

        async Task<string?[]> SearchAsync(string filters) =>
        [
            .. (await AuthenticatedClient.GetFromJsonAsync<JsonElement>($"/api/v3/entries?filter_parameters={Uri.EscapeDataString(filters)}"))
                .GetProperty("result").EnumerateArray().Select(entry => entry.GetProperty("identifier").GetString()),
        ];

        (await SearchAsync($"sgv$gte=121 device$eq={_device}")).Should().Equal(id);
        (await SearchAsync($"sgv$gt=121 device$eq={_device}")).Should().BeEmpty();
        (await SearchAsync("device$eq=no such device")).Should().BeEmpty();
    }

    [Fact]
    public async Task A_settings_search_applies_its_filters()
    {
        foreach (var name in new[] { "a", "b" })
        {
            (await AuthenticatedClient.PutAsJsonAsync($"/api/v3/settings/{_device}-{name}", new
            {
                date = 1_796_889_600_000,
                app = "it",
                device = _device,
                name,
            })).StatusCode.Should().Be(HttpStatusCode.Created);
        }

        async Task<string?[]> SearchAsync(string filter) =>
        [
            .. (await AuthenticatedClient.GetFromJsonAsync<JsonElement>($"/api/v3/settings?{filter}"))
                .GetProperty("result").EnumerateArray().Select(document => document.GetProperty("name").GetString()),
        ];

        (await SearchAsync($"identifier={_device}-a")).Should().Equal("a");
        (await SearchAsync($"device={_device}&name$ne=a")).Should().Equal("b");
        (await SearchAsync($"device={_device}&sort$desc=identifier")).Should().Equal("b", "a");
        (await SearchAsync($"device={_device}&limit=1&skip=1")).Should().Equal("b");
    }
}
