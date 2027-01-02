using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The <c>backfill-aaps-pump-modes</c> job against Postgres. The statuses are stored through the real folds and their
/// spans are then removed, as a server that did not read the AAPS texts stored none.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class BackfillAapsPumpModesJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : PumpModeRefoldIntegrationTestBase(fixture, output)
{
    private readonly DateTime _t = AtMillisecond(DateTime.UtcNow.AddHours(-6));

    private DateTime At(int minutes) => _t.AddMinutes(minutes);

    private DeviceStatus Aaps(int at, string? text, int clockAheadMs = 0) => new()
    {
        Id = Guid.NewGuid().ToString("N")[..24],
        CreatedAt = Iso(At(at)),
        Mills = new DateTimeOffset(At(at)).ToUnixTimeMilliseconds(),
        Device = "openaps://AndroidAPS",
        Pump = new PumpStatus { Clock = Iso(At(at).AddMilliseconds(clockAheadMs)), Status = text is null ? null : new PumpStatusDetails { Status = text } },
    };

    private async Task<TenantContext> HistoryAsync(params DeviceStatus[] statuses)
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, statuses);
        await ExecuteAsync(tenant, "DELETE FROM state_spans WHERE tenant_id = @tenant");
        return tenant;
    }

    private async Task ExecuteAsync(TenantContext tenant, string sql)
    {
        await using var conn = await OpenPostgresAsync();
        await using var command = conn.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("tenant", tenant.TenantId);
        await command.ExecuteNonQueryAsync();
    }

    private Task<(int Runs, JobCursor? Window)> RunJobAsync(TenantContext tenant, int pageSize = 2, JobCursor? cursor = null) =>
        RunToDoneAsync(new BackfillAapsPumpModesJob(NullLogger<BackfillAapsPumpModesJob>.Instance, pageSize), tenant, cursor);

    private string Written(IEnumerable<SpanRow> spans) => string.Join(", ", spans.Select(s =>
        $"{(s.Category == nameof(StateSpanCategory.LoopSuspension) ? "loop " : "")}{s.State} {Minute(s.Start)}-{(s.End is { } end ? Minute(end).ToString() : "")}"));

    private int Minute(DateTime at) => (int)Math.Round((at - _t).TotalMinutes);

    private DeviceStatus[] Day() =>
    [
        Aaps(0, "Closed Loop"), Aaps(5, "Closed Loop"), Aaps(10, "Pump suspended"), Aaps(15, null), Aaps(20, "Loop suspended"),
        Aaps(25, "Loop suspended"), Aaps(30, "Pompa odłączona"), Aaps(35, "Closed Loop"), Aaps(40, "Closed Loop"),
    ];

    private const string DaySpans = "Automatic 0-10, Suspended 10-20, loop Suspended 20-30, Off 30-35, Automatic 35-";

    [Fact]
    public async Task The_stored_statuses_give_the_spans_and_a_second_run_changes_nothing()
    {
        var tenant = await HistoryAsync(Day());

        await RunJobAsync(tenant);

        var spans = await ReadSpansAsync(tenant, liveOnly: true);
        Written(spans).Should().Be(DaySpans);
        await RunJobAsync(tenant);
        (await ReadSpansAsync(tenant, liveOnly: false)).Should().Equal(spans);
    }

    [Fact]
    public async Task Spans_that_a_person_made_data_exclusions_stay()
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, Day());
        await RunJobAsync(tenant);
        await ExecuteAsync(tenant, "UPDATE state_spans SET category = 'DataExclusion', state = 'Moved', end_timestamp = coalesce(end_timestamp, start_timestamp + interval '1 hour') WHERE tenant_id = @tenant");

        await RunJobAsync(tenant);

        await using var conn = await OpenPostgresAsync();
        (await conn.QueryAsync("SELECT DISTINCT category || ' ' || state FROM state_spans WHERE tenant_id = @tenant AND deleted_at IS NULL",
            r => r.GetString(0), ("tenant", tenant.TenantId))).Should().Equal("DataExclusion Moved");
    }

    [Fact]
    public async Task The_next_live_status_ends_the_mode_left_open()
    {
        var tenant = await HistoryAsync(Day());
        await RunJobAsync(tenant);

        await StoreStatusesAsync(tenant, Aaps(45, "Closed Loop"));
        await StoreStatusesAsync(tenant, Aaps(50, "Open Loop"));

        Written(await ReadSpansAsync(tenant, liveOnly: true)).Should().Be(DaySpans + "50, Manual 50-");
    }

    [Fact]
    public async Task What_the_live_fold_stored_since_the_update_is_kept_as_it_is()
    {
        var tenant = await HistoryAsync(Day());
        await StoreStatusesAsync(tenant, Aaps(45, "Open Loop"));
        await StoreStatusesAsync(tenant, Aaps(50, "Open Loop"));
        var live = await ReadSpansAsync(tenant, liveOnly: true);

        await RunJobAsync(tenant);

        var spans = await ReadSpansAsync(tenant, liveOnly: true);
        spans.Should().Contain(live);
        Written(spans).Should().Be(DaySpans + "45, Manual 45-");
    }

    /// <summary>
    /// A status that arrives after the job read the last one, and is folded before the job wrote the open mode, finds no
    /// mode to end.
    /// </summary>
    [Fact]
    public async Task A_status_folded_while_the_job_ran_ends_the_mode_it_left_open()
    {
        var tenant = await HistoryAsync(Aaps(0, "Closed Loop"), Aaps(5, "Closed Loop"), Aaps(10, "Loop suspended"));
        await ExecuteAsync(tenant, "DELETE FROM state_spans WHERE tenant_id = @tenant");

        await using var scope = Fixture.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        var job = new BackfillAapsPumpModesJob(NullLogger<BackfillAapsPumpModesJob>.Instance);
        var startedAt = new DateTimeOffset(At(7));
        (await job.RunAsync(new JobRun(tenant, new JobCursor(At: startedAt), 0, scope.ServiceProvider, startedAt), default))
            .Should().Be(JobOutcome.Done);

        Written(await ReadSpansAsync(tenant, liveOnly: true)).Should().Be("Automatic 0-10");
    }

    /// <summary>A run that failed after it wrote left the open mode stored, so the next one has none to write.</summary>
    [Fact]
    public async Task A_run_after_a_failed_one_ends_the_mode_that_one_left_open()
    {
        var tenant = await HistoryAsync(Aaps(0, "Closed Loop"), Aaps(5, "Closed Loop"));
        await RunJobAsync(tenant, cursor: new JobCursor(At: new DateTimeOffset(At(7))));
        await StoreStatusesAsync(tenant, Aaps(10, "Loop suspended"));
        await ExecuteAsync(tenant, "UPDATE state_spans SET end_timestamp = NULL WHERE tenant_id = @tenant");

        await RunJobAsync(tenant, cursor: new JobCursor(At: new DateTimeOffset(At(7))));

        Written(await ReadSpansAsync(tenant, liveOnly: true)).Should().Be("Automatic 0-10");
    }

    [Theory]
    [InlineData("Pump suspended", 3)]
    [InlineData("Pump suspended", -3)]
    [InlineData("Low Glucose Suspend", 3)]
    public async Task A_span_the_live_fold_started_at_the_pump_clock_stays_as_it_is(string text, int clockAheadMs)
    {
        var tenant = await HistoryAsync(Aaps(0, "Closed Loop"), Aaps(5, "Closed Loop"));
        await StoreStatusesAsync(tenant, Aaps(10, text, clockAheadMs));
        await StoreStatusesAsync(tenant, Aaps(15, text, clockAheadMs));
        var live = (await ReadSpansAsync(tenant, liveOnly: true)).Should().ContainSingle().Subject;

        await RunJobAsync(tenant, cursor: new JobCursor(At: new DateTimeOffset(At(7))));

        var spans = await ReadSpansAsync(tenant, liveOnly: true);
        spans.Should().HaveCount(2).And.Contain(live);
    }

    [Theory]
    [InlineData("Open Loop")]
    [InlineData("Loop suspended")]
    public async Task An_open_mode_of_another_source_is_not_ended_by_a_status_from_before_the_update(string text)
    {
        var tenant = await HistoryAsync(Aaps(300, "Closed Loop"), Aaps(350, text), Aaps(355, text));
        await using (var scope = Fixture.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
            await scope.ServiceProvider.GetRequiredService<IStateSpanRepository>().UpsertStateSpanAsync(
                new StateSpan
                {
                    Category = StateSpanCategory.PumpMode,
                    State = "Automatic",
                    StartTimestamp = At(-600),
                    Source = "glooko",
                    OriginalId = "glooko-automatic",
                },
                WriteOrigin.Live);
        }

        var stored = (await ReadSpansAsync(tenant, liveOnly: true)).Should().ContainSingle().Subject;

        await RunJobAsync(tenant);

        (await ReadSpansAsync(tenant, liveOnly: true)).Where(s => s.Category == nameof(StateSpanCategory.PumpMode))
            .Should().Equal(stored);
    }

    [Theory]
    [InlineData("end_timestamp = start_timestamp + interval '2 minutes'")]
    [InlineData("deleted_at = now(), deleted_by_user = true")]
    public async Task A_suspension_that_a_person_corrected_stays_corrected(string correction)
    {
        var tenant = await HistoryAsync(Aaps(0, "Closed Loop"), Aaps(5, "Closed Loop"));
        await StoreStatusesAsync(tenant, Aaps(10, "Pump suspended"));
        await StoreStatusesAsync(tenant, Aaps(15, "Pump suspended"));
        await StoreStatusesAsync(tenant, Aaps(25, "Loop suspended"));
        await ExecuteAsync(tenant, $"UPDATE state_spans SET {correction} WHERE tenant_id = @tenant");
        var corrected = (await ReadSpansAsync(tenant, liveOnly: false)).Should().ContainSingle().Subject;

        await RunJobAsync(tenant, cursor: new JobCursor(At: new DateTimeOffset(At(7))));

        (await ReadSpansAsync(tenant, liveOnly: false)).Where(s => s.State == "Suspended").Should().Equal(corrected);
    }

    [Fact]
    public async Task A_loop_that_stopped_after_the_update_gets_no_span()
    {
        var tenant = await HistoryAsync(Day());

        await RunJobAsync(tenant, cursor: new JobCursor(At: new DateTimeOffset(At(12))));

        Written(await ReadSpansAsync(tenant, liveOnly: true)).Should().Be(DaySpans.Replace("loop Suspended 20-30, ", ""));
    }

    [Fact]
    public async Task A_stopped_loop_is_served_as_no_treatment_and_the_status_as_it_was_sent()
    {
        var tenant = await HistoryAsync(Day());
        await RunJobAsync(tenant);

        await using var scope = Fixture.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        (await scope.ServiceProvider.GetRequiredService<ITreatmentService>().GetTreatmentsAsync(count: 100))
            .Should().BeEmpty();
        var served = await scope.ServiceProvider.GetRequiredService<Core.Contracts.DeviceStatuses.IDeviceStatusService>()
            .GetDeviceStatusesAsync(FindQuery.ParseDeviceStatus(null), 100, 0, default);
        var suspended = served.Single(s => s.Pump?.Status?.Status == "Pump suspended");
        suspended.Pump!.Status!.Suspended.Should().BeNull();
        suspended.Pump.PumpMode.Should().BeNull();
    }

    [Fact]
    public async Task A_tenant_with_no_AAPS_status_is_done_at_once()
    {
        var tenant = await HistoryAsync(Aaps(0, "normal"), Aaps(5, null));

        (await RunJobAsync(tenant)).Runs.Should().Be(1);

        (await ReadSpansAsync(tenant, liveOnly: false)).Should().BeEmpty();
    }

    /// <summary>The reads of the suspension fold ask Postgres for the texts, with SQL of their own.</summary>
    [Fact]
    public async Task The_snapshots_are_read_as_suspended_or_delivering_by_their_text()
    {
        var tenant = await HistoryAsync(Day());
        await using var scope = Fixture.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        var snapshots = scope.ServiceProvider.GetRequiredService<IPumpSnapshotRepository>();

        (await snapshots.GetFirstDeliveringAfterAsync([At(10)], [])).Single().Timestamp.Should().Be(At(20));
        (await snapshots.GetFirstSuspendedAsync(At(-5), null))!.Timestamp.Should().Be(At(10));
        (await snapshots.GetSuspendedRunAsync(At(19))).Select(s => s.At).Should().Equal(At(10));
        (await snapshots.GetNearestReportingAsync(At(20), At(10))).Select(s => s.Timestamp).Should().BeEquivalentTo([At(10), At(20)]);
        (await snapshots.GetFirstAapsModeAsync()).Should().Be(At(0));
        (await snapshots.GetArrivalsAsync(At(-5), null, 100)).Where(a => !a.Delivering).Select(a => a.At).Should().Equal(At(10), At(15));
    }
}
