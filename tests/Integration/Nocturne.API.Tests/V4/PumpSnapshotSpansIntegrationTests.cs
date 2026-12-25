using System.Net.Http.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.V4;

/// <summary>
/// What a pump says of its suspension and its mode gives the same state spans, and the same alerts, whichever
/// API it was uploaded through.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class PumpSnapshotSpansIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Device = "pump://spans";

    /// <summary>What the pump said, that many minutes after <see cref="_start"/>.</summary>
    private sealed record Said(int Minute, bool Suspended, string Mode);

    private static readonly Said[] Series =
    [
        new(0, false, "Automatic"),
        new(5, true, "Automatic"),
        new(10, true, "Automatic"),
        new(15, false, "Manual"),
        new(20, false, "Manual"),
        new(25, true, "Automatic"),
    ];

    private static readonly string[] SeriesSpans =
    [
        "Automatic 0-15",
        "Suspended 5-15",
        "Manual 15-25",
        "Automatic 25-",
        "Suspended 25-",
    ];

    private readonly DateTime _start = WholeMinute(DateTime.UtcNow.AddMinutes(-60));

    private static DateTime WholeMinute(DateTime at) => new(at.Ticks - at.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);

    private string Iso(int minute) => _start.AddMinutes(minute).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private Task PostAsync(string path, object body) => PostAsync(AuthenticatedClient, path, body);

    private static async Task PostAsync(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private object Legacy(Said said) => new
    {
        _id = $"6a1b2c3d4e5f6a1b2c3d{said.Minute:x4}",
        device = Device,
        app = "spans",
        created_at = Iso(said.Minute),
        date = new DateTimeOffset(_start.AddMinutes(said.Minute)).ToUnixTimeMilliseconds(),
        utcOffset = 0,
        pump = new { clock = Iso(said.Minute), pumpMode = said.Mode, status = new { suspended = said.Suspended } },
    };

    private object Native(Said said) => new
    {
        timestamp = Iso(said.Minute),
        device = Device,
        dataSource = "spans",
        syncIdentifier = $"spans-{said.Minute}",
        clock = Iso(said.Minute),
        pumpMode = said.Mode,
        suspended = said.Suspended,
    };

    private Task UploadAsync(string api, params Said[] upload) => api switch
    {
        "v1" => PostAsync("/api/v1/devicestatus", upload.Select(Legacy)),
        "v3" => PostEachAsync("/api/v3/devicestatus", upload.Select(Legacy)),
        _ => PostAsync("/api/v4/device-status/pump", upload.Select(Native)),
    };

    private async Task PostEachAsync(string path, IEnumerable<object> bodies)
    {
        foreach (var body in bodies)
            await PostAsync(path, body);
    }

    /// <summary>Each live pump-mode span as "state start-end", in minutes after <see cref="_start"/>.</summary>
    private async Task<List<string>> SpansAsync()
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        var rows = await conn.QueryAsync(
            """
            SELECT state, start_timestamp, end_timestamp FROM state_spans
            WHERE category = 'PumpMode' AND source = @source AND deleted_at IS NULL
            ORDER BY start_timestamp, state
            """,
            reader => (State: reader.GetString(0), Start: reader.GetDateTime(1), End: reader.IsDBNull(2) ? (DateTime?)null : reader.GetDateTime(2)),
            ("source", Device));
        return [.. rows.Select(r => $"{r.State} {(r.Start - _start).TotalMinutes}-{(r.End - _start)?.TotalMinutes}")];
    }

    private async Task<List<string>> SpanVersionsAsync()
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        return [.. await conn.QueryAsync(
            "SELECT id::text || '@' || xmin::text FROM state_spans WHERE category = 'PumpMode' ORDER BY id",
            reader => reader.GetString(0))];
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    [InlineData("v4")]
    public async Task One_upload_of_a_series_gives_its_spans(string api)
    {
        await UploadAsync(api, Series);

        (await SpansAsync()).Should().BeEquivalentTo(SeriesSpans);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    [InlineData("v4")]
    public async Task A_series_uploaded_a_snapshot_at_a_time_gives_the_same_spans(string api)
    {
        foreach (var said in Series)
            await UploadAsync(api, said);

        (await SpansAsync()).Should().BeEquivalentTo(SeriesSpans);
    }

    /// <summary>The resume, and then the first snapshots, arrive after the suspension at minute 25.</summary>
    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    [InlineData("v4")]
    public async Task A_series_that_arrives_out_of_order_gives_the_suspensions_it_reports(string api)
    {
        await UploadAsync(api, Series[5]);
        await UploadAsync(api, Series[3], Series[4]);
        await UploadAsync(api, Series[0], Series[1], Series[2]);

        (await SpansAsync()).Where(s => s.StartsWith("Suspended", StringComparison.Ordinal))
            .Should().BeEquivalentTo("Suspended 5-15", "Suspended 25-");
    }

    [Fact]
    public async Task The_same_v4_batch_sent_twice_writes_no_span_again()
    {
        await UploadAsync("v4", Series);
        var before = await SpanVersionsAsync();

        await UploadAsync("v4", Series);

        before.Should().HaveCount(SeriesSpans.Length);
        (await SpanVersionsAsync()).Should().Equal(before);
    }

    /// <summary>The suspension and its resume are both older than the writer's window.</summary>
    [Fact]
    public async Task A_history_clamped_writer_ends_a_suspension_from_before_its_window()
    {
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Pump Uploader");
        object[] backlog = [Native(new(-1800, true, "Automatic")), Native(new(-1740, false, "Automatic")), Native(new(0, false, "Automatic"))];

        await PostAsync(clamped, "/api/v4/device-status/pump", backlog);
        (await SpansAsync()).Should().BeEquivalentTo("Automatic -1800-", "Suspended -1800--1740");

        await PostAsync(clamped, "/api/v4/device-status/pump", backlog);
        (await SpansAsync()).Should().BeEquivalentTo("Automatic -1800-", "Suspended -1800--1740");

        var writers = await WritersAsync("pump_snapshots");
        writers.Should().ContainSingle().Which.Should().NotBeNull("the credential is a grant");
        (await WritersAsync("state_spans")).Should().Equal(writers);
    }

    private async Task<List<Guid?>> WritersAsync(string table)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        return [.. await conn.QueryAsync(
            $"SELECT DISTINCT writer_grant_id FROM {table}",
            reader => reader.IsDBNull(0) ? (Guid?)null : reader.GetGuid(0))];
    }

    [Theory]
    [InlineData("0001-01-01T00:00:00", 600)]
    [InlineData("9999-12-31T23:59:59", -600)]
    [InlineData("not a time", 600)]
    public async Task A_v4_clock_that_names_no_instant_is_stored_as_sent(string clock, int utcOffset)
    {
        await PostAsync("/api/v4/device-status/pump", new[] { new { timestamp = Iso(0), device = Device, clock, utcOffset } });

        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        (await conn.QueryAsync("SELECT clock FROM pump_snapshots", reader => reader.GetString(0))).Should().Equal(clock);
    }

    [Theory]
    [InlineData(-300, true)]
    [InlineData(-300, false)]
    [InlineData(600, true)]
    [InlineData(600, false)]
    [InlineData(345, false)]
    public async Task A_v4_clock_sent_as_the_pumps_local_time_starts_the_suspension_when_it_began(int offset, bool offsetSent)
    {
        await PostAsync("/api/v4/device-status/pump", new[]
        {
            new
            {
                timestamp = Iso(6),
                device = Device,
                utcOffset = offsetSent ? offset : (int?)null,
                clock = _start.AddMinutes(5 + offset).ToString("yyyy-MM-ddTHH:mm:ss"),
                suspended = true,
            },
        });

        (await SpansAsync()).Should().BeEquivalentTo("Suspended 5-");
    }

    [Fact]
    public async Task A_v4_batch_that_says_nothing_of_the_pumps_state_opens_no_span()
    {
        await PostAsync("/api/v4/device-status/pump", new[] { new { timestamp = Iso(0), device = Device, reservoir = 80.0 } });

        (await SpansAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_pump_suspended_rule_opens_for_a_suspension_sent_through_v4_and_ends_when_the_pump_resumes()
    {
        await PostAsync("/api/v4/glucose/sensor", new
        {
            timestamp = DateTime.UtcNow.AddMinutes(-1),
            mgdl = 110.0,
            device = "cgm://spans",
            dataSource = "spans",
            syncIdentifier = "cgm-1",
        });
        await PostAsync("/api/v4/alert-rules", new
        {
            name = "Pump suspended",
            conditionType = "pump_suspended",
            conditionParams = new { schema_version = 2, is_active = true, for_minutes = 30 },
            severity = "critical",
            channels = Array.Empty<object>(),
        });
        await UploadAsync("v4", new Said(0, false, "Automatic"), new Said(5, true, "Automatic"), new Said(58, true, "Automatic"));

        await Eventually.UntilAsync("the suspension to open an alert", async () => await RuleStateAsync() == "active");

        await UploadAsync("v4", new Said(59, false, "Automatic"));

        await Eventually.UntilAsync("the resume to end the condition", async () => await RuleStateAsync() == "hysteresis");
    }

    /// <summary>The engine's state of the one rule: <c>hysteresis</c> once its condition is false, until its alert closes.</summary>
    private async Task<string?> RuleStateAsync()
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        return (await conn.QueryAsync("SELECT state FROM alert_tracker_state", reader => reader.GetString(0))).SingleOrDefault();
    }
}
