using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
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
public partial class PumpSuspensionCorrectionIntegrationTests : ApiIntegrationTestBase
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
    public async Task A_status_that_reports_a_suspension_after_it_was_deleted_opens_one_from_there()
    {
        await SendAsync(Status(At(-5), suspended: false));
        await SendAsync(Status(At(0), suspended: true));
        await DeleteOnlySuspensionAsync();

        await SendAsync(Status(At(5), suspended: true));
        await SendAsync(Status(At(10), suspended: false));

        (await SuspensionsAsync()).Should().Equal([(At(5), (DateTime?)At(10))]);
    }

    /// <summary>
    /// A status that arrives after a suspension expired opens a second one. A person deletes that one, and the statuses
    /// after it, which say the pump is still suspended, open none.
    /// </summary>
    [Fact]
    public async Task A_suspension_opened_after_one_that_expired_stays_deleted_while_the_statuses_repeat_it()
    {
        const int hour = 60;
        await SendAsync(Status(At(0), suspended: true));
        await SendAsync(Status(At(10 * hour), suspended: null));
        await SendAsync(Status(At(25 * hour), suspended: null));
        await SendAsync(Status(At(20 * hour), suspended: true));
        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(10 * hour)), (At(20 * hour), null)]);
        var second = (await SpansAsync("id", r => r.GetGuid(0)))[1];
        (await AuthenticatedClient.DeleteAsync($"/api/v4/state-spans/{second}")).EnsureSuccessStatusCode();

        await SendAsync(Status(At(26 * hour), suspended: true));
        await SendAsync(Status(At(27 * hour), suspended: true));

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(10 * hour))]);
    }

    /// <summary>
    /// As above, when a pump event opened the second suspension just before the first status that repeats it.
    /// </summary>
    [Fact]
    public async Task A_suspension_an_event_opened_after_one_that_expired_stays_deleted_while_the_statuses_repeat_it()
    {
        const int hour = 60;
        await SendAsync(Status(At(0), suspended: true));
        await SendAsync(Status(At(10 * hour), suspended: null));
        await SendAsync(Status(At(25 * hour), suspended: null));
        await SendAsync(PumpEvent("Pump Suspend", At(23 * hour)));
        await SendAsync(Status(At((23 * hour) + 1), suspended: true));
        var second = (await SpansAsync("id", r => r.GetGuid(0)))[1];
        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(10 * hour)), (At(23 * hour), null)]);
        (await AuthenticatedClient.DeleteAsync($"/api/v4/state-spans/{second}")).EnsureSuccessStatusCode();

        await SendAsync(Status(At((23 * hour) + 6), suspended: true));

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(10 * hour))]);
    }

    /// <summary>The event is after the only status that repeats the suspension, which arrives after the delete.</summary>
    [Fact]
    public async Task A_suspension_an_event_opened_after_one_that_expired_stays_deleted_when_an_earlier_status_arrives()
    {
        const int hour = 60;
        await SendAsync(Status(At(0), suspended: true));
        await SendAsync(Status(At(10 * hour), suspended: null));
        await SendAsync(Status(At(25 * hour), suspended: null));
        await SendAsync(PumpEvent("Pump Suspend", At(26 * hour)));
        var second = (await SpansAsync("id", r => r.GetGuid(0)))[1];
        (await AuthenticatedClient.DeleteAsync($"/api/v4/state-spans/{second}")).EnsureSuccessStatusCode();

        await SendAsync(Status(At(20 * hour), suspended: true));

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(10 * hour))]);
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

    /// <summary>The live fold and the rebuild of the suspensions agree on what a person deleted.</summary>
    [Fact]
    public async Task A_rebuild_leaves_a_deleted_suspension_deleted()
    {
        await SendAsync(Status(At(-5), suspended: false));
        await SendAsync(Status(At(0), suspended: true));
        await SendAsync(Status(At(5), suspended: true));
        await SendAsync(Status(At(10), suspended: false));
        await DeleteOnlySuspensionAsync();
        await SendAsync(Status(At(20), suspended: true));
        await SendAsync(Status(At(25), suspended: true));
        await SendAsync(Status(At(30), suspended: false));

        await RebuildAsync();

        (await SuspensionsAsync()).Should().Equal([(At(20), (DateTime?)At(30))]);
    }

    private async Task RebuildAsync()
    {
        var cursor = new JobCursor(Page: PumpModeSpanRefold.WholeMinutes(At(-10)));
        var job = new RefoldOverlappingPumpSuspensionsJob(NullLogger<RefoldOverlappingPumpSuspensionsJob>.Instance);
        for (JobOutcome? outcome = null; outcome != JobOutcome.Done;)
        {
            await using var scope = TenantJobScope.Open(Fixture.Services, Tenant, JobScheduler.AuditEndpointOf(job.Name));
            outcome = await job.RunAsync(new JobRun(Tenant, cursor, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), default);
            cursor = (outcome as JobOutcome.Resumed)?.Cursor ?? cursor;
        }
    }

    /// <summary>
    /// The statuses of a suspension, and a resume that the app sends only after they ended it. It cuts the suspension, the
    /// statuses sent again leave it so, and so does a rebuild. Deleted, it leaves the end the statuses gave.
    /// </summary>
    [Theory]
    [MemberData(nameof(Deletes))]
    public async Task A_late_resume_cuts_a_suspension_the_statuses_ended_until_it_is_deleted(Delete delete)
    {
        StatusUpload[] statuses =
        [
            Status(At(-5), suspended: false), Status(At(0), suspended: true), Status(At(50), suspended: true),
            Status(At(100), suspended: true), Status(At(150), suspended: true), Status(At(160), suspended: false),
        ];
        foreach (var status in statuses)
            await SendAsync(status);
        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(160))]);

        var resume = PumpEvent("Pump Resume", At(60));
        await SendAsync(resume);
        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(60))]);

        foreach (var status in statuses)
            await SendAsync(status);
        await SendAsync(statuses);
        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(60))]);

        await RebuildAsync();
        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(60))]);

        await DeleteAsync(resume, delete);
        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(160))]);
    }

    /// <summary>The resume comes before the statuses it cuts, some of which a later upload brings.</summary>
    [Fact]
    public async Task Statuses_that_arrive_after_the_resume_suspend_no_time_past_it()
    {
        await SendAsync(PumpEvent("Pump Resume", At(60)));
        await SendAsync(Status(At(100), suspended: true), Status(At(160), suspended: false));
        await SendAsync(Status(At(-5), suspended: false), Status(At(0), suspended: true), Status(At(50), suspended: true));
        (await SuspensionsAsync()).Where(s => s.End != s.Start).Should().Equal([(At(0), (DateTime?)At(60))]);

        await RebuildAsync();

        (await SuspensionsAsync()).Where(s => s.End != s.Start).Should().Equal([(At(0), (DateTime?)At(60))]);
    }

    /// <summary>Only the audit log tells an end a person set at the time of a delivering status from one that status gave.</summary>
    [Fact]
    public async Task A_late_resume_leaves_an_end_a_person_set_at_the_time_of_a_delivering_status()
    {
        await SendAsync(Status(At(-5), suspended: false));
        await SendAsync(Status(At(0), suspended: true));
        await SendAsync(Status(At(95), suspended: true));
        await SendAsync(Status(At(100), suspended: false));
        await EditOnlySuspensionAsync(new { endMills = Mills(At(120)) });
        await EditOnlySuspensionAsync(new { endMills = Mills(At(100)) });

        await SendAsync(PumpEvent("Pump Resume", At(60)));

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(100))]);
    }

    /// <summary>A note is no correction of the end.</summary>
    [Fact]
    public async Task A_late_resume_cuts_a_suspension_with_a_note()
    {
        await SendAsync(Status(At(-5), suspended: false));
        await SendAsync(Status(At(0), suspended: true));
        await SendAsync(Status(At(95), suspended: true));
        await SendAsync(Status(At(100), suspended: false));
        await EditOnlySuspensionAsync(new { metadata = new { note = "set change" } });

        await SendAsync(PumpEvent("Pump Resume", At(60)));

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(60))]);
        (await MetadataAsync()).Should().Contain("set change");
    }

    [Theory]
    [MemberData(nameof(Deletes))]
    public async Task Deleting_a_suspend_takes_its_suspension(Delete delete)
    {
        var suspend = PumpEvent("Pump Suspend", At(0));
        await SendAsync(suspend);
        await SendAsync(PumpEvent("Pump Resume", At(10)));
        await SendAsync(PumpEvent("Pump Suspend", At(60)));

        var broadcasts = Fixture.Services.GetRequiredService<BroadcastLog>();
        broadcasts.Clear();

        await DeleteAsync(suspend, delete);

        (await SuspensionsAsync()).Should().Equal([(At(60), (DateTime?)null)]);
        broadcasts.Sent.Select(sent => JsonNode.Parse(sent)).OfType<JsonObject>()
            .Where(change => change["Type"]?.GetValue<string>() == nameof(StateSpan))
            .SelectMany(change => change["Deleted"]!.AsArray())
            .Select(span => span!["OriginalId"]?.GetValue<string>() ?? span["originalId"]?.GetValue<string>())
            .Should().Equal([$"pump-suspended-tx:{suspend["_id"]!.GetValue<string>()}"], "an open dashboard reads insulin on board again");
    }

    [Theory]
    [MemberData(nameof(Deletes))]
    public async Task Deleting_a_resume_leaves_its_suspension_open(Delete delete)
    {
        await SendAsync(PumpEvent("Pump Suspend", At(0)));
        var resume = PumpEvent("Pump Resume", At(10));
        await SendAsync(resume);

        await DeleteAsync(resume, delete);

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)null)]);
    }

    [Theory]
    [InlineData("Pump Resume")]
    [InlineData("Pump Suspend")]
    public async Task Deleting_a_resume_ends_its_suspension_at_the_event_after_it(string next)
    {
        await SendAsync(PumpEvent("Pump Suspend", At(0)));
        var resume = PumpEvent("Pump Resume", At(10));
        await SendAsync(resume);
        await SendAsync(PumpEvent(next, At(30)));
        await SendAsync(PumpEvent("Pump Resume", At(40)));

        await DeleteAsync(resume, Delete.V1);

        (await SuspensionsAsync()).Should().Equal(
            next == "Pump Resume" ? [(At(0), (DateTime?)At(30))] : [(At(0), (DateTime?)At(30)), (At(30), (DateTime?)At(40))]);
    }

    [Fact]
    public async Task Deleting_a_resume_ends_a_suspension_of_a_status_at_the_status_that_resumes_it()
    {
        await SendAsync(Status(At(-5), suspended: false));
        await SendAsync(Status(At(0), suspended: true));
        var resume = PumpEvent("Pump Resume", At(7));
        await SendAsync(resume);
        await SendAsync(Status(At(10), suspended: false));
        await SendAsync(Status(At(15), suspended: false));
        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(7))]);

        await DeleteAsync(resume, Delete.V1);

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(10))]);
    }

    /// <summary>
    /// No status came for longer than a day before the delivering one, so the suspension expired: it ends at the first
    /// status after the last suspended one, or a day after its start.
    /// </summary>
    [Theory]
    [InlineData(null, 24 * 60)]
    [InlineData(300, 300)]
    public async Task Deleting_a_resume_ends_a_suspension_that_no_status_confirmed_for_a_day_at_its_limit(int? silent, int end)
    {
        await SendAsync(Status(At(-5), suspended: false));
        await SendAsync(Status(At(0), suspended: true));
        var resume = PumpEvent("Pump Resume", At(7));
        await SendAsync(resume);
        if (silent is { } at)
            await SendAsync(Status(At(at), suspended: null));
        await SendAsync(Status(At(30 * 60), suspended: false));

        await DeleteAsync(resume, Delete.V1);

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(end))]);
        (await SpansAsync("metadata", read => read.GetString(0))).Should().ContainSingle()
            .Which.Should().Contain(StateSpanMetadataExtensions.ExpiredEndKey);
    }

    /// <summary>The delivering status is hours after the last suspended one, so it does not say when the pump resumed.</summary>
    [Theory]
    [InlineData(10, 10, false)]
    [InlineData(300, 300, true)]
    public async Task Deleting_a_resume_marks_the_end_a_status_gives_after_a_gap(int delivering, int end, bool marked)
    {
        await SendAsync(Status(At(-5), suspended: false));
        await SendAsync(Status(At(0), suspended: true));
        var resume = PumpEvent("Pump Resume", At(7));
        await SendAsync(resume);
        await SendAsync(Status(At(delivering), suspended: false));

        await DeleteAsync(resume, Delete.V1);

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(end))]);
        var metadata = (await SpansAsync("coalesce(metadata::text, '')", read => read.GetString(0))).Should().ContainSingle().Subject;
        metadata.Contains(StateSpanMetadataExtensions.ExpiredEndKey, StringComparison.Ordinal).Should().Be(marked);
    }

    /// <summary>
    /// The suspended status at 12 arrived after the suspension from 0 expired, and is of the same run, so what it opened ends
    /// a day after 0 once no resume ends it, as it does with no resume at all.
    /// </summary>
    [Fact]
    public async Task Deleting_a_resume_ends_a_late_suspension_a_day_after_the_first_status_of_its_run()
    {
        const int hour = 60;
        await SendAsync(Status(At(0), suspended: true));
        await SendAsync(Status(At(10 * hour), suspended: null));
        await SendAsync(Status(At(25 * hour), suspended: null));
        await SendAsync(Status(At(12 * hour), suspended: true));
        var resume = PumpEvent("Pump Resume", At(13 * hour));
        await SendAsync(resume);
        await SendAsync(Status(At((34 * hour) + 30), suspended: false));

        await DeleteAsync(resume, Delete.V1);

        (await SuspensionsAsync()).Should().Equal(
            [(At(0), (DateTime?)At(10 * hour)), (At(12 * hour), (DateTime?)At(24 * hour))]);
    }

    /// <summary>No status says that the pump delivers after the silence: the next opens a suspension, or does not say.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task Deleting_a_resume_ends_a_suspension_that_expired_when_no_delivering_status_follows(bool? next)
    {
        await SendAsync(Status(At(-5), suspended: false));
        await SendAsync(Status(At(0), suspended: true));
        var resume = PumpEvent("Pump Resume", At(7));
        await SendAsync(resume);
        await SendAsync(Status(At(40 * 60), suspended: next));

        await DeleteAsync(resume, Delete.V1);

        (await SuspensionsAsync()).Should().Equal(
            next == true ? [(At(0), (DateTime?)At(24 * 60)), (At(40 * 60), null)] : [(At(0), (DateTime?)At(24 * 60))]);
    }

    [Fact]
    public async Task Deleting_a_resume_does_not_end_its_suspension_at_a_status_that_repeats_that_the_pump_delivers()
    {
        await SendAsync(Status(At(-5), suspended: false));
        await SendAsync(PumpEvent("Pump Suspend", At(0)));
        var resume = PumpEvent("Pump Resume", At(10));
        await SendAsync(resume);
        await SendAsync(Status(At(15), suspended: false));

        await DeleteAsync(resume, Delete.V1);

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)null)]);
    }

    [Fact]
    public async Task Deleting_a_resume_keeps_an_end_a_person_set()
    {
        await SendAsync(PumpEvent("Pump Suspend", At(0)));
        var resume = PumpEvent("Pump Resume", At(10));
        await SendAsync(resume);
        await EditOnlySuspensionAsync(new { endMills = Mills(At(8)) });

        await DeleteAsync(resume, Delete.V1);

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(8))]);
    }

    [Fact]
    public async Task Deleting_a_suspend_gives_its_time_to_the_suspension_it_ended()
    {
        await SendAsync(PumpEvent("Pump Suspend", At(0)));
        var second = PumpEvent("Pump Suspend", At(5));
        await SendAsync(second);
        await SendAsync(PumpEvent("Pump Resume", At(10)));

        var broadcasts = Fixture.Services.GetRequiredService<BroadcastLog>();
        broadcasts.Clear();

        await DeleteAsync(second, Delete.V1);

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(10))]);
        broadcasts.Sent.Select(sent => JsonNode.Parse(sent)).OfType<JsonObject>()
            .Where(change => change["Type"]?.GetValue<string>() == nameof(StateSpan))
            .Should().Contain(change => change["Updated"]!.AsArray().Count == 1, "the suspension before it is longer now");
    }

    [Fact]
    public async Task Deleting_a_suspend_opens_a_stored_suspend_its_suspension_covered()
    {
        var suspend = PumpEvent("Pump Suspend", At(0));
        await SendAsync(suspend);
        await SendAsync(PumpEvent("Pump Resume", At(10)));
        await SendAsync(PumpEvent("Pump Suspend", At(5)));
        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(10))]);

        await DeleteAsync(suspend, Delete.V1);

        (await SuspensionsAsync()).Should().Equal([(At(5), (DateTime?)At(10))]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deleting_a_suspend_keeps_what_the_statuses_say_is_suspended(bool resumed)
    {
        await SendAsync(Status(At(-5), suspended: false));
        var suspend = PumpEvent("Pump Suspend", At(0));
        await SendAsync(suspend);
        await SendAsync(Status(At(2), suspended: true));
        await SendAsync(Status(At(7), suspended: true));
        if (resumed)
            await SendAsync(Status(At(12), suspended: false));

        await DeleteAsync(suspend, Delete.V1);

        (await SuspensionsAsync()).Should().Equal([(At(2), resumed ? At(12) : null)]);
    }

    [Fact]
    public async Task A_suspend_that_becomes_valid_again_comes_back_with_its_suspension()
    {
        var suspend = PumpEvent("Pump Suspend", At(0));
        await SendAsync(suspend);
        await SendAsync(PumpEvent("Pump Resume", At(10)));
        await DeleteAsync(suspend, Delete.Invalid);
        (await SuspensionsAsync()).Should().BeEmpty();

        await SendAsync(suspend);

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(10))]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(5)]
    public async Task A_corrected_suspension_of_a_suspend_event_stays_so_when_a_status_that_resumes_is_sent(int? endedAt)
    {
        var resume = Status(At(12), suspended: false);
        await SendAsync(Status(At(-5), suspended: false));
        await SendAsync(PumpEvent("Pump Suspend", At(0)));
        await SendAsync(Status(At(2), suspended: true));
        await SendAsync(Status(At(7), suspended: true));
        if (endedAt is { } end)
        {
            await SendAsync(resume);
            await EditOnlySuspensionAsync(new { endMills = Mills(At(end)) });
        }
        else
        {
            await DeleteOnlySuspensionAsync();
        }

        await SendAsync(resume);

        (await SuspensionsAsync()).Should().Equal(endedAt is { } kept ? [(At(0), (DateTime?)At(kept))] : []);
    }

    /// <summary>The spans of an upload are written after its statuses, so a fold can be lost between the two.</summary>
    [Fact]
    public async Task A_status_sent_again_stores_a_suspension_that_was_never_written()
    {
        var resume = Status(At(10), suspended: false);
        await SendAsync(Status(At(-5), suspended: false));
        await SendAsync(Status(At(0), suspended: true));
        await SendAsync(Status(At(5), suspended: true));
        await SendAsync(resume);
        await using (var conn = await OpenPostgresAsync())
        await using (var lose = conn.CreateCommand())
        {
            lose.CommandText = "DELETE FROM state_spans WHERE tenant_id = @tenant AND category = 'PumpMode'";
            lose.Parameters.AddWithValue("tenant", Fixture.TenantId);
            (await lose.ExecuteNonQueryAsync()).Should().Be(1);
        }

        await SendAsync(resume);

        (await SuspensionsAsync()).Should().Equal([(At(5), (DateTime?)At(10))]);
    }

    [Fact]
    public async Task Deleting_a_resume_ends_its_suspension_at_the_first_status_that_resumes_past_one_that_does_not()
    {
        await SendAsync(Status(At(-5), suspended: false));
        await SendAsync(PumpEvent("Pump Suspend", At(0)));
        await SendAsync(Status(At(1), suspended: false));
        await SendAsync(Status(At(5), suspended: true));
        var resume = PumpEvent("Pump Resume", At(12));
        await SendAsync(resume);
        await SendAsync(Status(At(12), suspended: false));
        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(12))]);

        await DeleteAsync(resume, Delete.V1);

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(12))]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deleting_a_suspend_ends_what_the_statuses_say_is_suspended_at_the_stored_resume(bool delivering)
    {
        await SendAsync(Status(At(-5), suspended: false));
        var suspend = PumpEvent("Pump Suspend", At(0));
        await SendAsync(suspend);
        await SendAsync(Status(At(2), suspended: true));
        await SendAsync(Status(At(7), suspended: true));
        await SendAsync(PumpEvent("Pump Resume", At(10)));
        if (delivering)
            await SendAsync(Status(At(12), suspended: false));

        await DeleteAsync(suspend, Delete.V1);

        // The delivering status had already opened the suspension of the suspended one before it, up to the resume.
        (await SuspensionsAsync()).Should().Equal(
            delivering ? [(At(2), (DateTime?)At(7)), (At(7), (DateTime?)At(10))] : [(At(2), (DateTime?)At(10))]);
    }

    [Fact]
    public async Task Deleting_a_suspend_ends_a_covered_one_at_a_resume_that_arrived_after_it()
    {
        var suspend = PumpEvent("Pump Suspend", At(0));
        await SendAsync(suspend);
        await SendAsync(PumpEvent("Pump Resume", At(10)));
        await DeleteAsync(suspend, Delete.Invalid);
        await SendAsync(suspend);
        await SendAsync(PumpEvent("Pump Suspend", At(5)));
        await SendAsync(PumpEvent("Pump Resume", At(7)));

        await DeleteAsync(suspend, Delete.V1);

        (await SuspensionsAsync()).Should().Equal([(At(5), (DateTime?)At(7))]);
    }

    [Theory]
    [InlineData("Pump Suspend", false)]
    [InlineData("Pump Resume", false)]
    [InlineData("Pump Suspend", true)]
    public async Task Restoring_a_deleted_event_brings_back_what_it_did(string eventType, bool inBulk)
    {
        await SendAsync(PumpEvent("Pump Suspend", At(0)));
        await SendAsync(PumpEvent("Pump Resume", At(10)));
        await using var conn = await OpenPostgresAsync();
        var id = (await conn.QueryAsync(
            "SELECT id FROM device_events WHERE tenant_id = @tenant AND event_type = @type", r => r.GetGuid(0),
            ("tenant", Fixture.TenantId), ("type", eventType.Replace(" ", "")))).Should().ContainSingle().Subject;
        (await AuthenticatedClient.DeleteAsync($"/api/v4/observations/device-events/{id}")).EnsureSuccessStatusCode();
        (await SuspensionsAsync()).Should().Equal(eventType == "Pump Suspend" ? [] : [(At(0), (DateTime?)null)]);

        (inBulk
            ? await AuthenticatedClient.PostAsJsonAsync("/api/v4/observations/device-events/restore", new[] { id })
            : await AuthenticatedClient.PostAsync($"/api/v4/observations/device-events/{id}/restore", null)).EnsureSuccessStatusCode();

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(10))]);
    }

    [Theory]
    [InlineData("Pump Suspend", Delete.V1)]
    [InlineData("Pump Suspend", Delete.Window)]
    [InlineData("Pump Suspend", Delete.V4)]
    [InlineData("Pump Resume", Delete.V1)]
    [InlineData("Pump Resume", Delete.Window)]
    [InlineData("Pump Resume", Delete.V4)]
    public async Task A_deleted_event_sent_again_does_nothing(string eventType, Delete delete)
    {
        var suspend = PumpEvent("Pump Suspend", At(0));
        var resume = PumpEvent("Pump Resume", At(10));
        await SendAsync(suspend);
        await SendAsync(resume);
        var deleted = eventType == "Pump Suspend" ? suspend : resume;
        await DeleteAsync(deleted, delete);

        await SendAsync(deleted);

        (await SuspensionsAsync()).Should().Equal(eventType == "Pump Suspend" ? [] : [(At(0), (DateTime?)null)]);
    }

    [Fact]
    public async Task Deleting_one_copy_of_a_resume_takes_back_what_the_other_did()
    {
        await SendAsync(PumpEvent("Pump Suspend", At(0)));
        var first = PumpEvent("Pump Resume", At(10));
        var second = PumpEvent("Pump Resume", At(10).AddSeconds(5));
        await SendAsync(first);
        await SendAsync(second);
        await using (var conn = await OpenPostgresAsync())
        await using (var link = conn.CreateCommand())
        {
            link.CommandText =
                """
                UPDATE linked_records SET canonical_id = (
                    SELECT l.canonical_id FROM linked_records l JOIN device_events e ON e.id = l.record_id WHERE e.legacy_id = @first)
                WHERE record_id = (SELECT id FROM device_events WHERE tenant_id = @tenant AND legacy_id = @second)
                """;
            link.Parameters.AddWithValue("tenant", Fixture.TenantId);
            link.Parameters.AddWithValue("first", first["_id"]!.GetValue<string>());
            link.Parameters.AddWithValue("second", second["_id"]!.GetValue<string>());
            (await link.ExecuteNonQueryAsync()).Should().Be(1);
        }

        await DeleteAsync(second, Delete.V4);

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)null)]);
    }

    [Theory]
    [InlineData(DeviceEventType.PumpSuspend)]
    [InlineData(DeviceEventType.PumpResume)]
    public async Task Deleting_a_connectors_event_takes_back_what_it_did_and_the_next_sync_leaves_it_so(DeviceEventType type)
    {
        DeviceEvent Synced(DeviceEventType eventType, int minutes) => new()
        {
            EventType = eventType,
            Timestamp = At(minutes),
            LegacyId = $"sync-{minutes}",
            SyncIdentifier = $"sync-{minutes}",
            DataSource = "glooko-connector",
            Device = "glooko-connector",
        };
        async Task SyncAsync()
        {
            await using var scope = TenantJobScope.Open(Fixture.Services, Tenant, "test:connector");
            (await scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Device.PublishDeviceEventsAsync(
                [Synced(DeviceEventType.PumpSuspend, 0), Synced(DeviceEventType.PumpResume, 10)], "glooko-connector", WriteOrigin.Live))
                .Should().BeTrue();
        }

        await SyncAsync();
        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(10))]);
        await using var conn = await OpenPostgresAsync();
        var id = (await conn.QueryAsync(
            "SELECT id FROM device_events WHERE tenant_id = @tenant AND event_type = @type", r => r.GetGuid(0),
            ("tenant", Fixture.TenantId), ("type", type.ToString()))).Should().ContainSingle().Subject;
        List<(DateTime Start, DateTime? End)> expected = type == DeviceEventType.PumpSuspend ? [] : [(At(0), null)];

        (await AuthenticatedClient.DeleteAsync($"/api/v4/observations/device-events/{id}")).EnsureSuccessStatusCode();

        (await SuspensionsAsync()).Should().Equal(expected);
        await SyncAsync();
        (await SuspensionsAsync()).Should().Equal(expected);
    }

    /// <summary>How a treatment is taken back.</summary>
    public enum Delete
    {
        /// <summary>A v1 delete by id.</summary>
        V1,

        /// <summary>A v1 delete of a time window.</summary>
        Window,

        /// <summary>An upload with <c>isValid: false</c>.</summary>
        Invalid,

        /// <summary>A pull that finds the treatment gone upstream.</summary>
        Pull,

        /// <summary>A delete of the device event, as the app sends.</summary>
        V4,
    }

    public static TheoryData<Delete> Deletes => [.. Enum.GetValues<Delete>()];

    private async Task DeleteAsync(JsonObject treatment, Delete delete)
    {
        var id = treatment["_id"]!.GetValue<string>();
        var at = treatment["created_at"]!.GetValue<string>();
        switch (delete)
        {
            case Delete.V1:
                (await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{id}")).EnsureSuccessStatusCode();
                break;
            case Delete.Window:
                (await AuthenticatedClient.DeleteAsync(
                    $"/api/v1/treatments?find[created_at][$gte]={at}&find[created_at][$lte]={at}")).EnsureSuccessStatusCode();
                break;
            case Delete.Invalid:
                var invalid = treatment.DeepClone().AsObject();
                invalid["isValid"] = false;
                await SendAsync(invalid);
                break;
            case Delete.V4:
                await using (var conn = await OpenPostgresAsync())
                {
                    var row = (await conn.QueryAsync(
                        "SELECT id FROM device_events WHERE tenant_id = @tenant AND legacy_id = @id", r => r.GetGuid(0),
                        ("tenant", Fixture.TenantId), ("id", id))).Should().ContainSingle().Subject;
                    (await AuthenticatedClient.DeleteAsync($"/api/v4/observations/device-events/{row}")).EnsureSuccessStatusCode();
                }

                break;
            case Delete.Pull:
                await SetDataSourceAsync(treatment, "nightscout-connector");
                await using (var scope = TenantJobScope.Open(Fixture.Services, Tenant, "test:pull"))
                    await scope.ServiceProvider.GetRequiredService<ITreatmentService>()
                        .DeleteFromSourceAsync("nightscout-connector", new HashSet<string> { id });
                break;
        }
    }

    private async Task SetDataSourceAsync(JsonObject treatment, string source)
    {
        await using var conn = await OpenPostgresAsync();
        await using var claim = conn.CreateCommand();
        claim.CommandText = "UPDATE device_events SET data_source = @source WHERE tenant_id = @tenant AND legacy_id = @id";
        claim.Parameters.AddWithValue("source", source);
        claim.Parameters.AddWithValue("tenant", Fixture.TenantId);
        claim.Parameters.AddWithValue("id", treatment["_id"]!.GetValue<string>());
        (await claim.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private TenantContext Tenant => new(Fixture.TenantId, "test", "Test", true, false);

    private sealed record StatusUpload(object Body);

    private static StatusUpload Status(DateTime at, bool? suspended) => new(new
    {
        _id = Guid.NewGuid().ToString("N")[..24],
        created_at = Iso(at),
        device = "openaps://AndroidAPS",
        pump = new { clock = Iso(at), status = new { suspended, status = suspended == true ? "suspended" : "normal" } },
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
