using System.Net;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Analytics;

/// <summary>
/// A sensor that uploads readings without a value for half an hour, with an hour of values before and after it, and a BG
/// check without a value: no report shows a 0 or counts them, and the line breaks where they are.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class ValuelessGlucoseIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const int Each = 12;
    private const int Valueless = 6;
    private const double Value = 120;

    private DateTimeOffset _now;
    private HttpClient _owner = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _now = DateTimeOffset.UtcNow;

        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var slug = await conn.ScalarAsync<string>("SELECT slug FROM tenants WHERE id = @id;", ("id", tenantId));
        var (subject, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Valueless owner");
        _owner = AuthTestHelpers.CreateTenantBearerClient(
            Fixture, slug!, AuthTestHelpers.GetBaseDomain(ApiClient), await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subject));

        var entries = Enumerable.Range(1, 2 * Each + Valueless).Select(i =>
        {
            var entry = new Dictionary<string, object> { ["type"] = "sgv", ["date"] = Mills(i) };
            if (i is <= Each or > Each + Valueless)
                entry["sgv"] = Value;
            return entry;
        }).ToArray();
        (await _owner.PostAsJsonAsync("/api/v1/entries", entries)).EnsureSuccessStatusCode();
        (await _owner.PostAsJsonAsync("/api/v1/treatments", new object[]
        {
            new { eventType = "BG Check", created_at = At(3).UtcDateTime.ToString("O") },
            new { eventType = "BG Check", created_at = At(2).UtcDateTime.ToString("O"), glucose = 130, units = "mg/dl", glucoseType = "Finger" },
        })).EnsureSuccessStatusCode();
    }

    public override async Task DisposeAsync()
    {
        _owner.Dispose();
        await base.DisposeAsync();
    }

    private DateTimeOffset At(int i) => _now.AddMinutes(-5 * i);

    private long Mills(int i) => At(i).ToUnixTimeMilliseconds();

    private string Window => $"startTime={_now.AddHours(-3).ToUnixTimeMilliseconds()}&endTime={_now.ToUnixTimeMilliseconds()}";

    [Fact]
    public async Task The_uploads_without_a_value_are_stored_as_0()
    {
        await using var conn = await OpenPostgresAsync();
        (await conn.ScalarAsync<long>("SELECT count(*) FROM sensor_glucose WHERE mgdl = 0;")).Should().Be(Valueless);
        (await conn.ScalarAsync<long>("SELECT count(*) FROM bg_checks WHERE glucose = 0;")).Should().Be(1);
    }

    [Theory]
    [InlineData("/api/v4/chartdata/dashboard?", "glucoseData")]
    [InlineData("/api/v4/actogram?", "glucose")]
    public async Task A_line_breaks_where_the_readings_have_no_value(string path, string series)
    {
        var points = (await GetAsync(path + Window)).GetProperty(series).EnumerateArray()
            .Select(p => (Time: p.GetProperty("time").GetInt64(), Sgv: p.GetProperty("sgv").GetDouble(), Starts: p.GetProperty("startsRun").GetBoolean()))
            .OrderBy(p => p.Time).ToList();

        points.Should().HaveCount(2 * Each).And.OnlyContain(p => p.Sgv == Value);
        points.Where(p => p.Starts).Select(p => p.Time).Should().Equal(Mills(Each));
    }

    [Fact]
    public async Task The_count_of_the_statistics_leaves_them_out()
    {
        var window = $"startDate={_now.AddHours(-3).UtcDateTime:O}&endDate={_now.UtcDateTime:O}";

        var analytics = await GetAsync($"/api/v4/statistics/range-analytics?{window}");

        analytics.GetProperty("analysis").GetProperty("basicStats").GetProperty("count").GetInt32().Should().Be(2 * Each);
    }

    [Fact]
    public async Task A_custom_report_has_no_row_and_no_count_for_them()
    {
        object Table(string dataset) => new { kind = "table", dataset = new { name = dataset }, range = new { hours = 3 } };
        var spec = new { version = 1, title = "Valueless", panels = new[] { Table("glucose_series"), Table("treatments") } };

        var panels = (await PostAsync("/api/v4/reports/custom/run", new { spec })).GetProperty("result").GetProperty("panels");

        var glucose = panels[0].GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("glucoseMgdl").GetDouble()).ToList();
        glucose.Should().HaveCount(2 * Each).And.OnlyContain(v => v == Value);
        panels[1].GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("bgCheck").GetDouble()).Should().Equal(130);
        panels[1].GetProperty("summary").GetString().Should().Contain("BG checks: 1.");
    }

    [Fact]
    public async Task A_clock_face_summary_does_not_count_them()
    {
        var face = new { rows = new[] { new { elements = new[] { new { type = "summary", hours = 3 } } } } };

        var summary = (await PostAsync("/api/v4/clockfaces/preview/data", face)).GetProperty("summaries")[0];

        summary.GetProperty("readings").GetInt32().Should().Be(2 * Each);
    }

    [Fact]
    public async Task The_glucose_beside_a_profile_change_does_not_average_them()
    {
        var from = _now.AddHours(-3).ToUnixTimeMilliseconds();
        var trace = await GetAsync($"/api/v4/profile/history/glucose?from={from}&to={_now.ToUnixTimeMilliseconds()}&buckets=3");
        var before = (await GetAsync($"/api/v4/profile/history/glucose-around?at={_now.ToUnixTimeMilliseconds()}&days=1")).GetProperty("before");

        trace.GetProperty("points").EnumerateArray().Should().NotBeEmpty()
            .And.OnlyContain(p => p.GetProperty("min").GetDouble() == Value && p.GetProperty("average").GetDouble() == Value);
        before.GetProperty("readings").GetInt32().Should().Be(2 * Each);
        before.GetProperty("average").GetDouble().Should().Be(Value);
    }

    private async Task<JsonElement> GetAsync(string path) => await ReadAsync(await _owner.GetAsync(path));

    private async Task<JsonElement> PostAsync(string path, object body) => await ReadAsync(await _owner.PostAsJsonAsync(path, body));

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }
}
