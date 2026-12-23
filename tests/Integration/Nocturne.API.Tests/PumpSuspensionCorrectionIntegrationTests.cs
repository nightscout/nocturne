using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// What a person or a client corrected on a pump suspension, through the API: a suspension a person deleted or edited
/// stays so when its records are sent again, and deleting a suspend or a resume takes back what it did.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class PumpSuspensionCorrectionIntegrationTests : ApiIntegrationTestBase
{
    private readonly DateTime _t0 = AtMillisecond(DateTime.UtcNow.AddDays(-3));

    public PumpSuspensionCorrectionIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private DateTime At(int minutes) => _t0.AddMinutes(minutes);

    [Fact]
    public async Task A_deleted_suspension_stays_deleted_when_the_delivering_status_after_it_is_sent_again()
    {
        var resume = Status(At(10), suspended: false);
        await SendAsync(Status(At(-5), suspended: false));
        await SendAsync(Status(At(0), suspended: true));
        await SendAsync(Status(At(5), suspended: true));
        await SendAsync(resume);
        await DeleteOnlySuspensionAsync();

        await SendAsync(resume);

        (await SuspensionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_suspension_deleted_while_it_runs_stays_deleted_when_the_pump_resumes()
    {
        await SendAsync(Status(At(-5), suspended: false));
        await SendAsync(Status(At(0), suspended: true));
        await SendAsync(Status(At(5), suspended: true));
        await DeleteOnlySuspensionAsync();

        await SendAsync(Status(At(10), suspended: false));

        (await SuspensionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_suspension_a_late_upload_opened_stays_deleted_when_another_status_of_that_upload_is_sent_again()
    {
        var second = Status(At(5), suspended: true);
        await SendAsync(Status(At(-5), suspended: false));
        await SendAsync(Status(At(10), suspended: false));
        await SendAsync(Status(At(0), suspended: true), second);
        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(10))]);
        await DeleteOnlySuspensionAsync();

        await SendAsync(second);

        (await SuspensionsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(-3)]
    [InlineData(3)]
    [InlineData(7)]
    public async Task A_suspension_whose_start_was_moved_stays_so_when_the_delivering_status_after_it_is_sent_again(int start)
    {
        var resume = Status(At(10), suspended: false);
        await SendAsync(Status(At(-5), suspended: false));
        await SendAsync(Status(At(0), suspended: true));
        await SendAsync(Status(At(5), suspended: true));
        await SendAsync(resume);
        await EditOnlySuspensionAsync(new { startMills = Mills(At(start)) });

        await SendAsync(resume);

        (await SuspensionsAsync()).Should().Equal([(At(start), (DateTime?)At(10))]);
    }

    [Theory]
    [InlineData(-3, 8)]
    [InlineData(-3, 3)]
    [InlineData(2, 4)]
    [InlineData(6, 12)]
    [InlineData(12, 15)]
    public async Task A_suspension_whose_times_were_moved_stays_so_when_the_delivering_status_after_it_is_sent_again(
        int start, int end)
    {
        var resume = Status(At(10), suspended: false);
        await SendAsync(Status(At(-5), suspended: false));
        await SendAsync(Status(At(0), suspended: true));
        await SendAsync(Status(At(5), suspended: true));
        await SendAsync(resume);
        await EditOnlySuspensionAsync(new { startMills = Mills(At(start)), endMills = Mills(At(end)) });

        await SendAsync(resume);

        (await SuspensionsAsync()).Should().Equal([(At(start), (DateTime?)At(end))]);
    }

    [Fact]
    public async Task A_running_suspension_is_recorded_beside_an_old_status_whose_suspension_was_deleted()
    {
        var old = Status(At(0), suspended: true);
        await SendAsync(Status(At(-5), suspended: false));
        await SendAsync(old);
        await SendAsync(Status(At(5), suspended: true));
        await SendAsync(Status(At(10), suspended: false));
        await DeleteOnlySuspensionAsync();

        await SendAsync(old, Status(At(100), suspended: true));

        (await SuspensionsAsync()).Should().Equal([(At(100), (DateTime?)null)]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task A_note_on_an_open_suspension_stays_when_its_suspend_is_sent_again(int moved)
    {
        var suspend = PumpEvent("Pump Suspend", At(0));
        await SendAsync(suspend);
        await EditOnlySuspensionAsync(new { metadata = new { note = "set change", site = "left" } });
        await EditOnlySuspensionAsync(new { metadata = new { note = "set change" } });

        suspend["created_at"] = Iso(At(moved));
        await SendAsync(suspend);

        (await SuspensionsAsync()).Should().Equal([(At(moved), (DateTime?)null)]);
        JsonNode.DeepEquals(JsonNode.Parse((await MetadataAsync())!), JsonNode.Parse("""{"note":"set change"}""")).Should().BeTrue();
    }

    [Theory]
    [InlineData(Delete.V1)]
    [InlineData(Delete.Invalid)]
    public async Task Deleting_a_suspend_takes_its_suspension(Delete delete)
    {
        var suspend = PumpEvent("Pump Suspend", At(0));
        await SendAsync(suspend);

        await DeleteAsync(suspend, delete);

        (await SuspensionsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(Delete.V1)]
    [InlineData(Delete.Invalid)]
    public async Task Deleting_a_resume_leaves_its_suspension_open(Delete delete)
    {
        await SendAsync(PumpEvent("Pump Suspend", At(0)));
        var resume = PumpEvent("Pump Resume", At(10));
        await SendAsync(resume);

        await DeleteAsync(resume, delete);

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)null)]);
    }

    /// <summary>How a client takes a treatment back.</summary>
    public enum Delete
    {
        /// <summary>A v1 delete.</summary>
        V1,

        /// <summary>An upload with <c>isValid: false</c>.</summary>
        Invalid,
    }

    private async Task DeleteAsync(JsonObject treatment, Delete delete)
    {
        if (delete == Delete.V1)
        {
            (await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{treatment["_id"]!.GetValue<string>()}")).EnsureSuccessStatusCode();
            return;
        }

        var invalid = treatment.DeepClone().AsObject();
        invalid["isValid"] = false;
        await SendAsync(invalid);
    }

    private sealed record StatusUpload(object Body);

    private static StatusUpload Status(DateTime at, bool suspended) => new(new
    {
        _id = Guid.NewGuid().ToString("N")[..24],
        created_at = Iso(at),
        device = "openaps://AndroidAPS",
        pump = new { clock = Iso(at), status = new { suspended, status = suspended ? "suspended" : "normal" } },
    });

    private static JsonObject PumpEvent(string eventType, DateTime at) => new()
    {
        ["_id"] = Guid.NewGuid().ToString("N")[..24],
        ["eventType"] = eventType,
        ["created_at"] = Iso(at),
        ["enteredBy"] = "AndroidAPS",
    };

    private async Task SendAsync(params StatusUpload[] statuses) =>
        await PostAsync("/api/v1/devicestatus", statuses.Select(s => s.Body).ToArray());

    private async Task SendAsync(params JsonObject[] treatments) => await PostAsync("/api/v1/treatments", treatments);

    private async Task PostAsync(string path, object body)
    {
        var response = await AuthenticatedClient.PostAsJsonAsync(path, body);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task DeleteOnlySuspensionAsync() =>
        (await AuthenticatedClient.DeleteAsync($"/api/v4/state-spans/{await OnlySuspensionIdAsync()}")).EnsureSuccessStatusCode();

    private async Task EditOnlySuspensionAsync(object edit)
    {
        var response = await AuthenticatedClient.PutAsJsonAsync($"/api/v4/state-spans/{await OnlySuspensionIdAsync()}", edit);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task<Guid> OnlySuspensionIdAsync() =>
        (await SpansAsync("id", r => r.GetGuid(0))).Should().ContainSingle().Subject;

    private async Task<string?> MetadataAsync() =>
        (await SpansAsync("metadata", r => r.IsDBNull(0) ? null : r.GetString(0))).Should().ContainSingle().Subject;

    private Task<List<(DateTime Start, DateTime? End)>> SuspensionsAsync() =>
        SpansAsync(
            "start_timestamp, end_timestamp", r => (r.GetDateTime(0), r.IsDBNull(1) ? (DateTime?)null : r.GetDateTime(1)));

    private async Task<List<T>> SpansAsync<T>(string columns, Func<Npgsql.NpgsqlDataReader, T> read)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            $"""
            SELECT {columns} FROM state_spans
            WHERE tenant_id = @tenant AND deleted_at IS NULL AND NOT is_duplicate AND category = 'PumpMode' AND state = 'Suspended'
            ORDER BY start_timestamp, id
            """,
            read, ("tenant", Fixture.TenantId));
    }

    private static DateTime AtMillisecond(DateTime at) => new(at.Ticks - at.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

    private static string Iso(DateTime at) => at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private static long Mills(DateTime at) => new DateTimeOffset(at).ToUnixTimeMilliseconds();
}
