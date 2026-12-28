using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The one-time removal of the suspensions that a delete or an edit of their record left, as the scheduler runs it. A
/// record's delete is written past the API here, which leaves the suspension as an older version left it.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class RemoveUnsupportedPumpSuspensionsJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : PumpModeRefoldIntegrationTestBase(fixture, output)
{
    private readonly DateTime _t0 = AtMillisecond(DateTime.UtcNow.AddDays(-20));

    private TenantContext Tenant => new(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false);

    private DateTime At(int minutes) => _t0.AddMinutes(minutes);

    private Task RunAsync(int pageSize = 1) => RunToDoneAsync(
        new RemoveUnsupportedPumpSuspensionsJob(NullLogger<RemoveUnsupportedPumpSuspensionsJob>.Instance, pageSize), Tenant);

    /// <summary>
    /// One claim of the tenant's ledger row by a scheduler that has the host's own job, with its page size, and no other.
    /// </summary>
    private async Task<JobLedgerEntry> RunScheduledAsync()
    {
        const string name = RemoveUnsupportedPumpSuspensionsJob.JobName;
        var ledger = Fixture.Services.GetRequiredService<IJobLedger>();
        await ledger.RequestAsync(name, Fixture.TenantId, default);
        IScheduledJob[] jobs = [Fixture.Services.GetServices<IScheduledJob>().Single(j => j.Name == name)];
        var scheduler = ActivatorUtilities.CreateInstance<JobScheduler>(Fixture.Services, (object)jobs);
        (await scheduler.PollAsync(default)).Should().Be(1, "the requested row is due");
        await scheduler.DrainAsync();
        return (await ledger.FindAsync(name, Fixture.TenantId, default))!;
    }

    /// <summary>Stores one status after the other, each a minute and whether it says suspended.</summary>
    private async Task StatusesAsync(params (int Minute, bool Suspended)[] statuses)
    {
        foreach (var (minute, suspended) in statuses)
            (await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new[]
            {
                new
                {
                    _id = Guid.NewGuid().ToString("N")[..24], created_at = Iso(At(minute)), device = "openaps://AndroidAPS",
                    pump = new { clock = Iso(At(minute)), status = new { suspended } },
                },
            })).EnsureSuccessStatusCode();
    }

    private async Task EventAsync(string id, string eventType, int minute) =>
        (await AuthenticatedClient.PostAsJsonAsync(
            "/api/v1/treatments",
            new[] { new { _id = id, eventType, created_at = Iso(At(minute)), enteredBy = "AndroidAPS" } })).EnsureSuccessStatusCode();

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync(sql, [("tenant", Fixture.TenantId), .. parameters]);
    }

    private Task DeleteStatusesAsync(int from, int to) => ExecuteAsync(
        """UPDATE pump_snapshots SET deleted_at = now(), deleted_by_user = true WHERE tenant_id = @tenant AND "timestamp" BETWEEN @from AND @to""",
        ("from", At(from)), ("to", At(to)));

    private async Task<List<(double, double?)>> SuspensionsAsync()
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            """
            SELECT start_timestamp, end_timestamp FROM state_spans
            WHERE tenant_id = @tenant AND deleted_at IS NULL AND category = 'PumpMode' AND state = 'Suspended' ORDER BY start_timestamp
            """,
            r => ((r.GetDateTime(0) - _t0).TotalMinutes, r.IsDBNull(1) ? (double?)null : (r.GetDateTime(1) - _t0).TotalMinutes),
            ("tenant", Fixture.TenantId));
    }

    private async Task EditOnlySuspensionAsync(object edit)
    {
        await using var conn = await OpenPostgresAsync();
        var id = (await conn.QueryAsync(
            "SELECT id FROM state_spans WHERE tenant_id = @tenant AND deleted_at IS NULL AND category = 'PumpMode' AND state = 'Suspended'",
            r => r.GetGuid(0), ("tenant", Fixture.TenantId))).Should().ContainSingle().Subject;
        (await AuthenticatedClient.PutAsJsonAsync($"/api/v4/state-spans/{id}", edit)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_suspension_whose_status_is_deleted_goes_and_its_time_follows_the_statuses_left()
    {
        await StatusesAsync((-5, false), (0, true), (5, true), (10, false), (20, true), (30, false), (40, true), (50, false));
        await DeleteStatusesAsync(0, 0);
        await DeleteStatusesAsync(40, 40);

        await RunAsync();

        (await SuspensionsAsync()).Should().Equal((5, 10), (20, 30));
        await RunAsync();
        (await SuspensionsAsync()).Should().Equal([(5, 10), (20, 30)], "a second run finds nothing to remove");
    }

    [Fact]
    public async Task A_suspension_a_person_edited_stays()
    {
        await StatusesAsync((-5, false), (0, true), (10, false));
        await EditOnlySuspensionAsync(new { endMills = new DateTimeOffset(At(8)).ToUnixTimeMilliseconds() });
        await DeleteStatusesAsync(0, 0);

        await RunAsync();

        (await SuspensionsAsync()).Should().Equal((0, 8));
    }

    /// <summary>A cleanup of old statuses kept the suspensions, and so does the job, or old basal totals would change.</summary>
    [Fact]
    public async Task The_suspensions_of_statuses_that_a_cleanup_took_stay()
    {
        await StatusesAsync((-5, false), (0, true), (10, false), (3000, false));
        await DeleteStatusesAsync(-5, 10);

        await RunAsync();

        (await SuspensionsAsync()).Should().Equal((0, 10));
    }

    [Fact]
    public async Task The_suspensions_of_statuses_deleted_by_date_stay_when_others_of_that_day_are_left()
    {
        await StatusesAsync((-5, false), (0, true), (5, true), (10, false));
        (await AuthenticatedClient.DeleteAsync(
            $"/api/v1/devicestatus?find[created_at][$gte]={Iso(At(-1))}&find[created_at][$lte]={Iso(At(6))}")).EnsureSuccessStatusCode();

        await RunAsync();

        (await SuspensionsAsync()).Should().Equal((0, 10));
    }

    /// <summary>A sweep that no person asked for, or one that left only the statuses of another device, was a cleanup.</summary>
    [Theory]
    [InlineData("deleted_by_user = false WHERE deleted_at IS NOT NULL")]
    [InlineData("device = 'another pump' WHERE deleted_at IS NULL")]
    public async Task The_suspension_of_a_status_that_a_source_lost_stays(string swept)
    {
        await StatusesAsync((-5, false), (0, true), (10, false));
        await DeleteStatusesAsync(0, 0);
        await ExecuteAsync($"UPDATE pump_snapshots SET {swept} AND tenant_id = @tenant");

        await RunAsync();

        (await SuspensionsAsync()).Should().Equal((0, 10));
    }

    [Theory]
    [InlineData("deleted_at = now(), deleted_by_user = true")]
    [InlineData("event_type = 'SiteChange'")]
    public async Task A_suspension_whose_event_is_deleted_or_of_another_type_goes(string change)
    {
        var (gone, stays) = (Guid.NewGuid().ToString("N")[..24], Guid.NewGuid().ToString("N")[..24]);
        await EventAsync(gone, "Pump Suspend", 0);
        await EventAsync(Guid.NewGuid().ToString("N")[..24], "Pump Resume", 10);
        await EventAsync(stays, "Pump Suspend", 20);
        await EventAsync(Guid.NewGuid().ToString("N")[..24], "Pump Resume", 30);
        await ExecuteAsync($"UPDATE device_events SET {change} WHERE tenant_id = @tenant AND legacy_id = @id", ("id", gone));

        await RunAsync();

        (await SuspensionsAsync()).Should().Equal((20, 30));
    }

    /// <summary>Ten suspensions in one page, since a list of nine or more is read in a transaction planned for it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_scheduled_job_removes_the_unsupported_one_among_ten_suspensions(bool ofStatuses)
    {
        const int gone = 5;
        int[] starts = [.. Enumerable.Range(0, 10).Select(i => i * 20)];
        if (ofStatuses)
        {
            await StatusesAsync([(-5, false), .. starts.SelectMany(at => new[] { (at, true), (at + 10, false) })]);
            await DeleteStatusesAsync(starts[gone], starts[gone]);
        }
        else
        {
            string[] ids = [.. starts.Select(_ => Guid.NewGuid().ToString("N")[..24])];
            foreach (var (id, at) in ids.Zip(starts))
            {
                await EventAsync(id, "Pump Suspend", at);
                await EventAsync(Guid.NewGuid().ToString("N")[..24], "Pump Resume", at + 10);
            }

            await ExecuteAsync(
                "UPDATE device_events SET deleted_at = now(), deleted_by_user = true WHERE tenant_id = @tenant AND legacy_id = @id",
                ("id", ids[gone]));
        }

        (await SuspensionsAsync()).Should().HaveCount(starts.Length);

        var row = await RunScheduledAsync();

        row.LastError.Should().BeNull();
        row.NextDueAt.Should().BeNull("the job is done for the tenant");
        (await SuspensionsAsync()).Should().Equal(
            starts.Where((_, i) => i != gone).Select(at => ((double)at, (double?)(at + 10))));
    }
}
