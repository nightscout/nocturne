using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A v1 read whose <c>count</c> is not a whole number of documents answers 400 "Bad count", as
/// Nightscout 15.0.9 does, through the real pipeline and the real routes. A <c>count=0</c> read whose
/// <c>find</c> bounds a date from both sides serves the whole window.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class LegacyCountIntegrationTests : ApiIntegrationTestBase
{
    public LegacyCountIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    [Theory]
    [InlineData("/api/v1/entries?count=-1")]
    [InlineData("/api/v1/entries/sgv?count=abc")]
    [InlineData("/api/v1/entries.json?count=1e2")]
    [InlineData("/api/v1/treatments?count=-1")]
    [InlineData("/api/v1/treatments?count=3x")]
    [InlineData("/api/v1/devicestatus?count=-1")]
    [InlineData("/api/v1/profile?count=-1")]
    [InlineData("/api/v1/food?count=-1")]
    [InlineData("/api/v1/activity?count=-1")]
    [InlineData("/api/v1/times/2024-01/T12?count=-1")]
    [InlineData("/api/v1/slice/entries/dateString?count=-1")]
    [InlineData("/api/v2/entries?count=-1")]
    public async Task A_ReadWithABadCount_AnswersBadCount(string url)
    {
        var response = await AuthenticatedClient.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("status").GetInt32().Should().Be(400);
        body.RootElement.GetProperty("message").GetString().Should().Be("Bad count");
        body.RootElement.GetProperty("description").GetString()
            .Should().Be("count must be a whole number of documents, 0 or greater");
    }

    [Theory]
    [InlineData("/api/v1/entries?count=0")]
    [InlineData("/api/v1/entries?count=2")]
    [InlineData("/api/v1/treatments?count=0")]
    [InlineData("/api/v1/entries?count=")]
    public async Task A_ReadWithAWholeCount_IsAnswered(string url)
    {
        var response = await AuthenticatedClient.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private const int Seeded = 15;
    private const int SeededTreatments = 1005;
    private static readonly DateTimeOffset WindowStart = new(2015, 3, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset WindowEnd = WindowStart.AddHours(20);

    private static string Iso(DateTimeOffset time) => Uri.EscapeDataString(time.ToString("O"));

    private static string TreatmentWindow() =>
        $"find[created_at][$gte]={Iso(WindowStart.AddMinutes(-1))}&find[created_at][$lte]={Iso(WindowEnd)}";

    private static string EntryWindow() =>
        $"find[date][$gte]={WindowStart.AddMinutes(-1).ToUnixTimeMilliseconds()}"
        + $"&find[date][$lte]={WindowStart.AddHours(2).ToUnixTimeMilliseconds()}";

    private async Task SeedEntriesAsync()
    {
        var times = Enumerable.Range(0, Seeded).Select(i => WindowStart.AddMinutes(i * 5))
            .Concat(Enumerable.Range(0, 3).Select(i => WindowStart.AddHours(-3).AddMinutes(i * 5)))
            .Concat(Enumerable.Range(0, 3).Select(i => WindowStart.AddHours(4).AddMinutes(i * 5)));
        var entries = times.Select((time, i) => new
        {
            type = "sgv",
            sgv = 100 + i,
            date = time.ToUnixTimeMilliseconds(),
            dateString = time.ToString("O"),
            device = "count-window-test",
        });
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/entries", entries)).EnsureSuccessStatusCode();
    }

    private async Task SeedTreatmentsAsync(int inWindow)
    {
        var times = Enumerable.Range(0, inWindow).Select(i => WindowStart.AddMinutes(i))
            .Concat(Enumerable.Range(0, 3).Select(i => WindowStart.AddHours(-3).AddMinutes(i)))
            .Concat(Enumerable.Range(0, 3).Select(i => WindowStart.AddHours(30).AddMinutes(i)));

        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(
            new TenantContext(Fixture.TenantId, "count-window", "Count window", true, false));
        await using var context = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
        context.Notes.AddRange(times.Select((time, i) => new NoteEntity
        {
            Id = Guid.CreateVersion7(),
            Timestamp = time.UtcDateTime,
            EventType = "Note",
            Text = $"count window {i}",
            DataSource = "count-window-test",
        }));
        await context.SaveChangesAsync();
    }

    private async Task<(JsonElement[] Rows, HttpResponseMessage Response)> ReadAsync(string url)
    {
        var response = await AuthenticatedClient.GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (body.RootElement.EnumerateArray().Select(row => row.Clone()).ToArray(), response);
    }

    private static void AssertEntriesInWindow(JsonElement[] rows)
    {
        var from = WindowStart.AddMinutes(-1).ToUnixTimeMilliseconds();
        var to = WindowStart.AddHours(2).ToUnixTimeMilliseconds();
        rows.Should().HaveCount(Seeded);
        rows.Select(row => row.GetProperty("date").GetInt64()).Should().OnlyContain(date => date >= from && date <= to);
    }

    [Fact]
    public async Task ZeroCountOverAWindowOnDate_ServesTheWholeWindowOfEntries()
    {
        await SeedEntriesAsync();

        var (rows, response) = await ReadAsync($"/api/v1/entries.json?count=0&{EntryWindow()}");

        AssertEntriesInWindow(rows);
        response.Headers.GetValues("Deprecation").Should().Equal("true");
        response.Headers.GetValues("Warning").Single().Should().StartWith("299 - \"count=0 is deprecated");
    }

    [Fact]
    public async Task ZeroCountOverAWindowOnDateString_ServesTheWholeWindowOfEntries()
    {
        await SeedEntriesAsync();
        var window = $"find[dateString][$gte]={Iso(WindowStart.AddMinutes(-1))}&find[dateString][$lte]={Iso(WindowStart.AddHours(2))}";

        var (rows, _) = await ReadAsync($"/api/v1/entries.json?count=0&{window}");

        AssertEntriesInWindow(rows);
    }

    [Fact]
    public async Task ZeroCountOverAOneSidedWindow_ServesTheDefaultPageOfEntries()
    {
        await SeedEntriesAsync();
        var upper = $"find[date][$lte]={WindowStart.AddHours(5).ToUnixTimeMilliseconds()}";

        var (rows, response) = await ReadAsync($"/api/v1/entries.json?count=0&{upper}");

        rows.Should().HaveCount(10);
        response.Headers.GetValues("Deprecation").Should().Equal("true");
    }

    [Fact]
    public async Task ASetCountOverAWindow_StillLimitsEntries()
    {
        await SeedEntriesAsync();

        var (rows, response) = await ReadAsync($"/api/v1/entries.json?count=4&{EntryWindow()}");

        rows.Should().HaveCount(4);
        response.Headers.Contains("Deprecation").Should().BeFalse();
    }

    [Fact]
    public async Task ZeroCountOverAWindow_ServesTheWholeWindowOfTreatments()
    {
        await SeedTreatmentsAsync(SeededTreatments);

        var (rows, response) = await ReadAsync($"/api/v1/treatments.json?count=0&{TreatmentWindow()}");

        rows.Should().HaveCount(SeededTreatments, "more than the 1,000 a read with no count serves");
        rows.Select(row => DateTimeOffset.Parse(row.GetProperty("created_at").GetString()!))
            .Should().OnlyContain(time => time >= WindowStart.AddMinutes(-1) && time <= WindowEnd);
        response.Headers.GetValues("Deprecation").Should().Equal("true");
    }

    [Fact]
    public async Task ZeroCountOverAOneSidedWindow_ServesWhatNoCountServesOfTreatments()
    {
        await SeedTreatmentsAsync(Seeded);
        var upper = $"find[created_at][$lte]={Iso(WindowEnd)}";

        var (rows, response) = await ReadAsync($"/api/v1/treatments.json?count=0&{upper}");
        var (noCountRows, _) = await ReadAsync($"/api/v1/treatments.json?{upper}");

        rows.Should().HaveCount(noCountRows.Length);
        response.Headers.GetValues("Deprecation").Should().Equal("true");
    }

    [Fact]
    public async Task ALeadingNumberCount_IsReadAsThatNumberAndAnsweredWithTheDeprecationHeaders()
    {
        await SeedEntriesAsync();

        var (rows, response) = await ReadAsync($"/api/v1/entries.json?count=3%3Ftoken%3Dx&{EntryWindow()}");

        rows.Should().HaveCount(3);
        response.Headers.GetValues("Warning").Single().Should().Contain("API_V1_COUNT_LEADING_NUMBER");
    }
}
