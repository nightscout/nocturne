using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The <c>refold-carelink-pump-clock-spans</c> job against Postgres, run as the scheduler runs it. CareLink
/// snapshots are stored through the real folds with the pump's wall clock written without its offset, as
/// the connector wrote it, so every suspension and loop-mode span starts off by the pump's offset; the job
/// corrects the clocks and rebuilds the spans from the snapshots alone.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class RefoldCareLinkPumpClockSpansJobIntegrationTests : ApiIntegrationTestBase
{
    private const string JobName = RefoldCareLinkPumpClockSpansJob.JobName;
    private const string Automatic = nameof(PumpModeState.Automatic);
    private const string Manual = nameof(PumpModeState.Manual);
    private const string Suspended = nameof(PumpModeState.Suspended);

    private readonly DateTime _t0 = AtMillisecond(DateTime.UtcNow.AddDays(-3));

    public RefoldCareLinkPumpClockSpansJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private DateTime A1 => _t0;
    private DateTime S1 => _t0.AddMinutes(10);
    private DateTime R1 => _t0.AddMinutes(20);
    private DateTime M1 => _t0.AddMinutes(30);
    private DateTime A2 => _t0.AddMinutes(60);

    [Fact]
    public void The_job_is_registered_for_every_tenant() =>
        Fixture.Services.GetServices<IScheduledJob>().Should().ContainSingle(j => j.Name == JobName)
            .Which.Enrolment.Should().Be(JobEnrolment.PerTenant);

    /// <summary>Central Europe in winter (an hour ahead of UTC) and the US west coast in summer (seven behind).</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(-7)]
    public async Task Every_span_starts_at_its_snapshots_instant_under_its_key(int offsetHours)
    {
        var offset = TimeSpan.FromHours(offsetHours);
        var tenant = await HistoryAsync(offset);
        var before = await PumpModeSpansAsync(tenant);
        before.Select(s => s.Start).Should().Equal(
            [A1 + offset, S1 + offset, M1 + offset, A2 + offset], "the folds started each span at the misdated clock");

        await RunJobAsync(tenant);

        var spans = await PumpModeSpansAsync(tenant);
        spans.Select(s => (s.State, s.Start, s.End)).Should().Equal(
            (Automatic, A1, M1), (Suspended, S1, R1), (Manual, M1, A2), (Automatic, A2, null));
        spans.Select(s => s.Key).Should().BeEquivalentTo(before.Select(s => s.Key), "a rebuilt span keeps its key");
        spans.Select(s => s.Key).Should().OnlyHaveUniqueItems();
        (await ClocksAsync(tenant)).Should().Equal(
            new[] { A1, S1, R1, M1, A2 }.Select(at => PumpTime(at, offset)));
        (await IobTimeAsync(tenant, A1)).Should().Be(PumpTime(A1.AddMinutes(-4), offset));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-7)]
    public async Task A_second_run_changes_nothing(int offsetHours)
    {
        var tenant = await HistoryAsync(TimeSpan.FromHours(offsetHours));
        await RunJobAsync(tenant);
        var rebuilt = await AllSpansAsync(tenant);
        var clocks = await ClocksAsync(tenant);

        (await RunJobAsync(tenant)).Should().Be(1, "the first run finds nothing to correct");

        (await AllSpansAsync(tenant)).Should().Equal(rebuilt);
        (await ClocksAsync(tenant)).Should().Equal(clocks);
    }

    /// <summary>A span the user deleted is not opened again under its key; the others are rebuilt.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(-7)]
    public async Task A_span_the_user_deleted_stays_deleted(int offsetHours)
    {
        var tenant = await HistoryAsync(TimeSpan.FromHours(offsetHours));
        var manual = (await PumpModeSpansAsync(tenant)).Single(s => s.State == Manual);
        await DeleteAsUserAsync(tenant, manual.Id);

        await RunJobAsync(tenant);

        var spans = await PumpModeSpansAsync(tenant);
        spans.Should().NotContain(s => s.Key == manual.Key);
        spans.Should().Contain(s => s.State == Suspended && s.Start == S1 && s.End == R1);
        spans.Should().Contain(s => s.State == Automatic && s.Start == A2 && s.End == null);
        spans.Select(s => s.Key).Should().OnlyHaveUniqueItems();
        (await UserDeletedAsync(tenant, manual.Key!)).Should().Be(1);
    }

    /// <summary>A user's note on a span is on its rebuilt row.</summary>
    [Fact]
    public async Task A_note_on_a_rebuilt_span_survives_the_job()
    {
        var offset = TimeSpan.FromHours(1);
        var tenant = await HistoryAsync(offset);
        var manual = (await PumpModeSpansAsync(tenant)).Single(s => s.State == Manual);
        await NoteAsync(tenant, manual.Id);

        await RunJobAsync(tenant);

        var rebuilt = (await PumpModeSpansAsync(tenant)).Single(s => s.State == Manual);
        rebuilt.Id.Should().NotBe(manual.Id);
        rebuilt.Start.Should().Be(M1);
        (await NoteOfAsync(tenant, rebuilt.Id)).Should().Be("site change");
    }

    [Fact]
    public async Task While_the_cut_short_rebuild_has_still_to_run_the_job_waits_and_writes_nothing()
    {
        var tenant = await HistoryAsync(TimeSpan.FromHours(1));
        await Fixture.Services.GetRequiredService<IJobLedger>()
            .RequestAsync(RefoldCutShortPumpModeSpansJob.JobName, tenant.TenantId, default);
        var before = await AllSpansAsync(tenant);

        await using (var scope = TenantJobScope.Open(Fixture.Services, tenant, $"job:{JobName}"))
        {
            var startedAt = DateTimeOffset.UtcNow;
            (await Job().RunAsync(new JobRun(tenant, null, 0, scope.ServiceProvider, startedAt), default))
                .Should().Be(JobOutcome.Resume(null, startedAt + RefoldCareLinkPumpClockSpansJob.CutShortRecheck));
        }

        (await AllSpansAsync(tenant)).Should().Equal(before);
    }

    private static DateTime AtMillisecond(DateTime at) => new(at.Ticks - at.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

    /// <summary>The pump's wall clock at <paramref name="at"/>, as CareLink writes it.</summary>
    private static string WallClock(DateTime at, TimeSpan offset) => (at + offset).ToString("yyyy-MM-ddTHH:mm:ss.fff") + "-00:00";

    /// <summary>The instant <paramref name="at"/> in the pump's offset, as the connector writes it now.</summary>
    private static string PumpTime(DateTime at, TimeSpan offset) =>
        new DateTimeOffset(at, TimeSpan.Zero).ToOffset(offset).ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz");

    private static DeviceStatus Status(string id, DateTime at, TimeSpan offset, string mode, bool suspended) => new()
    {
        Id = (id + Guid.NewGuid().ToString("N"))[..24],
        CreatedAt = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        Mills = new DateTimeOffset(at).ToUnixTimeMilliseconds(),
        Device = "CareLink MiniMed 780G",
        Pump = new PumpStatus
        {
            Clock = WallClock(at, offset),
            Iob = new PumpIob { Iob = 1.5, Timestamp = WallClock(at.AddMinutes(-4), offset) },
            Manufacturer = "Medtronic",
            Status = new PumpStatusDetails { Suspended = suspended },
            PumpMode = mode,
        },
    };

    /// <summary>
    /// Automatic at <see cref="A1"/>, suspended at <see cref="S1"/> and resumed at <see cref="R1"/>, Manual at
    /// <see cref="M1"/> and Automatic again at <see cref="A2"/>, each stored as its own upload with a misdated
    /// clock, from the CareLink connector, and arrived when it was dated.
    /// </summary>
    private async Task<TenantContext> HistoryAsync(TimeSpan offset)
    {
        var tenant = await NewTenantAsync();
        foreach (var status in new[]
                 {
                     Status("a1", A1, offset, Automatic, suspended: false),
                     Status("s1", S1, offset, Automatic, suspended: true),
                     Status("r1", R1, offset, Automatic, suspended: false),
                     Status("m1", M1, offset, Manual, suspended: false),
                     Status("a2", A2, offset, Automatic, suspended: false),
                 })
        {
            await StoreStatusesAsync(tenant, status);
        }

        await using var conn = await OpenPostgresAsync();
        (await conn.ExecuteAsync(
            """
            UPDATE pump_snapshots SET data_source = @source, sys_created_at = timestamp + interval '30 seconds'
            WHERE tenant_id = @tenant
            """,
            ("source", DataSources.CareLinkConnector), ("tenant", tenant.TenantId))).Should().Be(5);
        return tenant;
    }

    private async Task<TenantContext> NewTenantAsync()
    {
        var slug = "clock-" + Guid.NewGuid().ToString("N")[..8];
        var id = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Pump clock");
        return new TenantContext(id, slug, "Pump clock", true, false);
    }

    private async Task StoreStatusesAsync(TenantContext tenant, params DeviceStatus[] statuses)
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        await scope.ServiceProvider.GetRequiredService<IDeviceStatusService>().CreateDeviceStatusesAsync(statuses);
    }

    private static RefoldCareLinkPumpClockSpansJob Job() =>
        new(NullLogger<RefoldCareLinkPumpClockSpansJob>.Instance, clocksPerRun: 2);

    /// <summary>The job as the scheduler runs it, each run resuming from the cursor the last one left.</summary>
    /// <returns>How many runs it took.</returns>
    private async Task<int> RunJobAsync(TenantContext tenant)
    {
        var job = Job();
        JobCursor? cursor = null;
        for (var runs = 1; ; runs++)
        {
            runs.Should().BeLessThan(50);
            await using var scope = TenantJobScope.Open(Fixture.Services, tenant, $"job:{JobName}");
            var outcome = await job.RunAsync(new JobRun(tenant, cursor, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), default);
            if (outcome is not JobOutcome.Resumed resumed)
            {
                outcome.Should().Be(JobOutcome.Done);
                return runs;
            }

            cursor = resumed.Cursor;
            cursor.Should().NotBeNull("the job never waits here: no cut-short rebuild is pending");
        }
    }

    private sealed record SpanRow(Guid Id, string State, DateTime Start, DateTime? End, string? Key);

    private async Task<List<SpanRow>> PumpModeSpansAsync(TenantContext tenant)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            """
            SELECT id, state, start_timestamp, end_timestamp, original_id
            FROM state_spans WHERE tenant_id = @tenant AND deleted_at IS NULL AND category = 'PumpMode'
            ORDER BY start_timestamp, id
            """,
            r => new SpanRow(r.GetGuid(0), r.GetString(1), r.GetDateTime(2), Nullable(r, 3), r.IsDBNull(4) ? null : r.GetString(4)),
            ("tenant", tenant.TenantId));
    }

    private async Task<List<string>> AllSpansAsync(TenantContext tenant)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            """
            SELECT id::text || '|' || state || '|' || start_timestamp::text || '|' || coalesce(end_timestamp::text, '')
                   || '|' || coalesce(original_id, '') || '|' || updated_at::text
            FROM state_spans WHERE tenant_id = @tenant AND deleted_at IS NULL
            ORDER BY start_timestamp, id
            """,
            r => r.GetString(0),
            ("tenant", tenant.TenantId));
    }

    private async Task<List<string>> ClocksAsync(TenantContext tenant)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            "SELECT clock FROM pump_snapshots WHERE tenant_id = @tenant ORDER BY timestamp",
            r => r.GetString(0),
            ("tenant", tenant.TenantId));
    }

    private async Task<string?> IobTimeAsync(TenantContext tenant, DateTime at)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.ScalarAsync<string?>(
            """
            SELECT additional_properties -> 'uploaded:pump' -> 'iob' ->> 'timestamp'
            FROM pump_snapshots WHERE tenant_id = @tenant AND timestamp = @at
            """,
            ("tenant", tenant.TenantId), ("at", at));
    }

    private async Task DeleteAsUserAsync(TenantContext tenant, Guid id)
    {
        await using var conn = await OpenPostgresAsync();
        (await conn.ExecuteAsync(
            "UPDATE state_spans SET deleted_at = now(), deleted_by_user = true WHERE tenant_id = @tenant AND id = @id",
            ("tenant", tenant.TenantId), ("id", id))).Should().Be(1);
    }

    private async Task<long> UserDeletedAsync(TenantContext tenant, string key)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.ScalarAsync<long>(
            """
            SELECT count(*) FROM state_spans
            WHERE tenant_id = @tenant AND original_id = @key AND deleted_at IS NOT NULL AND deleted_by_user
            """,
            ("tenant", tenant.TenantId), ("key", key));
    }

    private async Task NoteAsync(TenantContext tenant, Guid id)
    {
        await using var conn = await OpenPostgresAsync();
        (await conn.ExecuteAsync(
            """
            UPDATE state_spans SET metadata = coalesce(metadata, '{}'::jsonb) || '{"note": "site change"}'::jsonb
            WHERE tenant_id = @tenant AND id = @id
            """,
            ("tenant", tenant.TenantId), ("id", id))).Should().Be(1);
    }

    private async Task<string?> NoteOfAsync(TenantContext tenant, Guid id)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.ScalarAsync<string?>(
            "SELECT metadata ->> 'note' FROM state_spans WHERE tenant_id = @tenant AND id = @id",
            ("tenant", tenant.TenantId), ("id", id));
    }

    private static DateTime? Nullable(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetDateTime(ordinal);
}
