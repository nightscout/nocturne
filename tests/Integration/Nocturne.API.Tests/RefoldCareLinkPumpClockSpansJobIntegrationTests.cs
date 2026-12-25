using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The <c>refold-carelink-pump-clock-spans</c> job against Postgres, run as the scheduler runs it. CareLink
/// snapshots are stored through the real folds with the pump's wall clock written without its offset, as
/// the connector wrote it, so every suspension and loop-mode span starts off by the pump's offset; the job
/// corrects the clocks and rebuilds the spans from the snapshots alone.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class RefoldCareLinkPumpClockSpansJobIntegrationTests : PumpModeRefoldIntegrationTestBase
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

    /// <summary>
    /// A suspension whose resume snapshot was deleted keeps the end its replaced row had, moved as its start
    /// moved: unmoved, a US pump's end would fall before the corrected start and leave it open, and a
    /// Central European one's would be an hour late.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(-7)]
    public async Task A_suspension_whose_resume_was_deleted_keeps_its_end_corrected(int offsetHours)
    {
        var offset = TimeSpan.FromHours(offsetHours);
        var tenant = await StoreAsync(
            offset, ("a1", A1, Automatic, false), ("s1", S1, Automatic, true), ("r1", R1, Automatic, false));
        (await PumpModeSpansAsync(tenant)).Should().Contain(s => s.State == Suspended && s.End == R1 + offset);
        await using (var conn = await OpenPostgresAsync())
        {
            (await conn.ExecuteAsync(
                "UPDATE pump_snapshots SET deleted_at = now() WHERE tenant_id = @tenant AND timestamp = @at",
                ("tenant", tenant.TenantId), ("at", R1))).Should().Be(1);
        }

        await RunJobAsync(tenant);

        (await PumpModeSpansAsync(tenant)).Select(s => (s.State, s.Start, s.End)).Should().Equal(
            (Automatic, A1, (DateTime?)null), (Suspended, S1, R1));
    }

    /// <summary>
    /// A pump in the UK: its clock was right in winter, when its offset was zero, and misdated from the
    /// first summer snapshot on. The winter loop-mode spans follow one another with starts off the minute,
    /// and the window stops at the one the summer's first span ended, rather than walking back through them.
    /// </summary>
    [Fact]
    public async Task A_pump_right_in_winter_and_misdated_in_summer_is_rebuilt_from_the_summer_on()
    {
        var summer = TimeSpan.FromHours(1);
        var winterStep = TimeSpan.FromSeconds(433.5);
        var winter = Enumerable.Range(0, 30)
            .Select(i => (Name: $"w{i}", At: A1 - TimeSpan.FromHours(6) + winterStep * i, Mode: i % 2 == 0 ? Automatic : Manual))
            .ToList();
        winter[^1].Mode.Should().Be(Manual, "the summer's first snapshot changes the mode");
        var tenant = await NewTenantAsync();
        foreach (var w in winter)
            await StoreStatusesAsync(tenant, Status(w.Name, w.At, TimeSpan.Zero, w.Mode, suspended: false));
        foreach (var status in History(summer))
            await StoreStatusesAsync(tenant, status);
        await MarkFromCareLinkAsync(tenant);
        var lastWinter = winter[^1].At;
        var winterIds = (await PumpModeSpansAsync(tenant)).Where(s => s.Start < lastWinter).Select(s => s.Id).ToList();
        winterIds.Should().HaveCount(winter.Count - 1);

        var cursors = new List<JobCursor>();
        await RunJobAsync(tenant, cursors);

        cursors[0].Page.Should().Be(Minute(lastWinter), "the window starts at the winter span the summer's first span ended");
        var spans = await PumpModeSpansAsync(tenant);
        spans.Where(s => s.Start < lastWinter).Select(s => s.Id).Should().Equal(winterIds, "no winter span is rebuilt");
        spans.Where(s => s.Start >= lastWinter).Select(s => (s.State, s.Start, s.End)).Should().Equal(
            (Manual, lastWinter, A1), (Automatic, A1, M1), (Suspended, S1, R1), (Manual, M1, A2), (Automatic, A2, (DateTime?)null));
    }

    /// <summary>
    /// The rebuild folds again only the uploads holding a change of pump state, and its spans are those of a
    /// rebuild that folds every upload again. Two snapshots arrived late, after those dated after them: the
    /// snapshot after each is folded again too, as its prior when it was stored is not the snapshot before it.
    /// </summary>
    [Fact]
    public async Task The_uploads_folded_again_make_the_spans_of_every_upload_folded_again()
    {
        var offset = TimeSpan.FromHours(1);
        var states = new (string Mode, bool Suspended)[]
        {
            (Automatic, false), (Automatic, false), (Automatic, false), (Automatic, true), (Automatic, true),
            (Automatic, false), (Automatic, false), (Manual, false), (Manual, false), (Manual, true),
            (Manual, true), (Manual, false), (Automatic, false), (Automatic, false), (Automatic, false),
            (Manual, false), (Manual, false), (Automatic, false), (Automatic, false), (Automatic, false),
            (Automatic, false), (Automatic, false), (Automatic, false), (Automatic, false), (Automatic, false),
        };
        var dated = states.Select((_, i) => A1 + TimeSpan.FromMinutes(5 * i)).ToList();
        var tenant = await StoreAsync(
            offset, [.. states.Select((state, i) => ($"x{i}", dated[i], state.Mode, state.Suspended))]);
        int[] late = [7, 13];
        await using (var conn = await OpenPostgresAsync())
        {
            foreach (var i in late)
            {
                (await conn.ExecuteAsync(
                    """
                    UPDATE pump_snapshots SET sys_created_at = timestamp + interval '3 hours'
                    WHERE tenant_id = @tenant AND timestamp = @at
                    """,
                    ("tenant", tenant.TenantId), ("at", dated[i]))).Should().Be(1);
            }
        }

        var cursors = new List<JobCursor>();
        await RunJobAsync(tenant, cursors);
        var from = DateTime.UnixEpoch.AddMinutes(cursors[0].Page!.Value);
        var skipping = await PumpModeSpansAsync(tenant);

        var expected = Enumerable.Range(0, states.Length)
            .Where(i => i == 0 || states[i] != states[i - 1] || late.Contains(i - 1))
            .Select(i => dated[i])
            .ToList();
        expected.Should().HaveCountLessThan(states.Length / 2);
        await using (var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(JobName)))
        {
            var transitions = await scope.ServiceProvider.GetRequiredService<IDeviceStatusService>()
                .GetPumpModeTransitionsAsync(from, null, DateTime.UtcNow.AddDays(1));
            (await TimestampsOfAsync(tenant, transitions)).Should().Equal(expected);
        }

        await RefoldEveryUploadAsync(tenant, from);

        var full = await PumpModeSpansAsync(tenant);
        full.Select(s => (s.State, s.Start, s.End, s.Key)).Should().Equal(skipping.Select(s => (s.State, s.Start, s.End, s.Key)));
        full.Select(s => s.Start).Should().Contain([dated[3], dated[9], dated[15]]);
    }

    /// <summary>
    /// A span an upload opened again after the reset holds nothing of the row it replaced. The rebuild, whose fold
    /// finds it stored, gives it the note and the arrival.
    /// </summary>
    [Fact]
    public async Task A_span_opened_again_since_the_reset_is_carried_when_its_record_is_folded()
    {
        var offset = TimeSpan.FromHours(1);
        var tenant = await HistoryAsync(offset);
        await NoteAsync(tenant, (await PumpModeSpansAsync(tenant)).Single(s => s.State == Manual).Id);
        var cursor = await RunJobFromAsync(tenant, stopAt: c => c.At == PumpModeSpanRefold.ResetDone);
        cursor.Should().NotBeNull();

        await using (var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(JobName)))
        {
            var statuses = scope.ServiceProvider.GetRequiredService<IDeviceStatusService>();
            foreach (var id in await SnapshotIdsByArrivalAsync(tenant))
                await statuses.ReplayPumpModesAsync([id], WriteOrigin.Live);
        }

        await RunJobFromAsync(tenant, start: cursor);

        var manual = (await PumpModeSpansAsync(tenant)).Single(s => s.State == Manual);
        manual.Start.Should().Be(M1);
        (await NoteOfAsync(tenant, manual.Id)).Should().Be("site change");
        (await CreatedAtAsync(tenant, manual.Id)).Should().Be(M1.AddSeconds(30), "the span reads as arriving with its snapshot");
    }

    /// <summary>
    /// The rebuild after a clock correction, stopped once a transaction committed and run again: the loop-mode span and
    /// the suspension each keep the note and the arrival, and the suspension, whose resume was deleted, the end its
    /// replaced row had, moved once.
    /// </summary>
    [Theory]
    [InlineData(nameof(IStateSpanRepository.ResetPumpModeSpansAsync), 1)]
    [InlineData(nameof(IDeviceStatusService.ReplayPumpModesAsync), 1)]
    [InlineData(nameof(IDeviceStatusService.ReplayPumpModesAsync), 2)]
    [InlineData(nameof(IDeviceStatusService.ReplayPumpModesAsync), 3)]
    [InlineData(nameof(IStateSpanRepository.CarryPumpModeSpansFromAsync), 1)]
    [InlineData(nameof(IStateSpanRepository.KeepPumpModeSpanEndsAsync), 1)]
    public async Task A_rebuild_of_status_spans_stopped_and_run_again_keeps_notes_arrivals_and_moved_ends(string step, int call)
    {
        var manualAt = A1.AddMinutes(5);
        var tenant = await StoreAsync(
            TimeSpan.FromHours(1),
            ("a1", A1, Automatic, false), ("m1", manualAt, Manual, false), ("s1", S1, Manual, true), ("r1", R1, Manual, false));
        foreach (var span in (await PumpModeSpansAsync(tenant)).Where(s => s.State != Automatic))
            await NoteAsync(tenant, span.Id);
        await using (var conn = await OpenPostgresAsync())
        {
            (await conn.ExecuteAsync(
                "UPDATE pump_snapshots SET deleted_at = now() WHERE tenant_id = @tenant AND timestamp = @at",
                ("tenant", tenant.TenantId), ("at", R1))).Should().Be(1);
        }

        var calls = 0;
        await RunFailingOnceAsync(Job(), tenant, _ => false, stopsAfter: method => method.Name == step && ++calls == call);

        var spans = await PumpModeSpansAsync(tenant);
        spans.Select(s => (s.State, s.Start, s.End)).Should().Equal(
            (Automatic, A1, manualAt), (Manual, manualAt, (DateTime?)null), (Suspended, S1, R1));
        foreach (var (span, noted) in spans.Zip(new[] { false, true, true }))
        {
            (await NoteOfAsync(tenant, span.Id)).Should().Be(noted ? "site change" : null);
            (await CreatedAtAsync(tenant, span.Id)).Should().Be(span.Start.AddSeconds(30));
        }
    }

    [Fact]
    public async Task While_the_cut_short_rebuild_has_still_to_run_the_job_waits_and_writes_nothing()
    {
        var tenant = await HistoryAsync(TimeSpan.FromHours(1));
        await Fixture.Services.GetRequiredService<IJobLedger>()
            .RequestAsync(RefoldCutShortPumpModeSpansJob.JobName, tenant.TenantId, default);
        var before = await AllSpansAsync(tenant);

        await using (var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(JobName)))
        {
            var startedAt = DateTimeOffset.UtcNow;
            (await Job().RunAsync(new JobRun(tenant, null, 0, scope.ServiceProvider, startedAt), default))
                .Should().Be(JobOutcome.Resume(null, startedAt + PumpModeSpanRefold.PendingRecheck));
        }

        (await AllSpansAsync(tenant)).Should().Equal(before);
    }

    private static int Minute(DateTime at) => (int)((at - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerMinute);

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
    private Task<TenantContext> HistoryAsync(TimeSpan offset) =>
        StoreAsync(
            offset,
            ("a1", A1, Automatic, false), ("s1", S1, Automatic, true), ("r1", R1, Automatic, false),
            ("m1", M1, Manual, false), ("a2", A2, Automatic, false));

    private DeviceStatus[] History(TimeSpan offset) =>
    [
        Status("a1", A1, offset, Automatic, suspended: false),
        Status("s1", S1, offset, Automatic, suspended: true),
        Status("r1", R1, offset, Automatic, suspended: false),
        Status("m1", M1, offset, Manual, suspended: false),
        Status("a2", A2, offset, Automatic, suspended: false),
    ];

    /// <summary>Each status stored as its own upload with a misdated clock, from the CareLink connector.</summary>
    private async Task<TenantContext> StoreAsync(
        TimeSpan offset, params (string Id, DateTime At, string Mode, bool Suspended)[] statuses)
    {
        var tenant = await NewTenantAsync();
        foreach (var (id, at, mode, suspended) in statuses)
            await StoreStatusesAsync(tenant, Status(id, at, offset, mode, suspended));
        (await MarkFromCareLinkAsync(tenant)).Should().Be(statuses.Length);
        return tenant;
    }

    /// <summary>Every snapshot of the tenant from the CareLink connector, and arrived 30 seconds after it was dated.</summary>
    private async Task<int> MarkFromCareLinkAsync(TenantContext tenant)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.ExecuteAsync(
            """
            UPDATE pump_snapshots SET data_source = @source, sys_created_at = timestamp + interval '30 seconds'
            WHERE tenant_id = @tenant
            """,
            ("source", DataSources.CareLinkConnector), ("tenant", tenant.TenantId));
    }

    /// <summary>
    /// The rebuild from <paramref name="from"/> with every upload folded again, each in the order it arrived,
    /// through the store the job uses.
    /// </summary>
    private async Task RefoldEveryUploadAsync(TenantContext tenant, DateTime from)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(JobName));
        var store = scope.ServiceProvider.GetRequiredService<IStateSpanRepository>();
        var statuses = scope.ServiceProvider.GetRequiredService<IDeviceStatusService>();
        const PumpFoldSpans spans = PumpFoldSpans.SuspensionsAndLoopModes;
        await store.ResetPumpModeSpansAsync(from, WriteOrigin.Live, spans);
        foreach (var record in await statuses.GetPumpSuspensionInputsAsync(from, null, 1_000))
        {
            await statuses.ReplayPumpModesAsync([record.Id], WriteOrigin.Live, rebuilt: spans);
        }

        await store.CarryPumpModeSpansFromAsync(from, WriteOrigin.Live, spans);
        await store.KeepPumpModeSpanEndsAsync(from, WriteOrigin.Live, spans, moveWithStart: true);
    }

    private static RefoldCareLinkPumpClockSpansJob Job() =>
        new(NullLogger<RefoldCareLinkPumpClockSpansJob>.Instance, clocksPerRun: 2);

    /// <summary>The job as the scheduler runs it, each run resuming from the cursor the last one left.</summary>
    /// <param name="cursors">Given, receives the cursor each run left.</param>
    /// <returns>How many runs it took.</returns>
    private async Task<int> RunJobAsync(TenantContext tenant, List<JobCursor>? cursors = null)
    {
        var runs = 0;
        await RunJobFromAsync(tenant, cursors: cursors, counted: () => runs++);
        return runs;
    }

    /// <summary>
    /// The job run from <paramref name="start"/> as the scheduler runs it, until it is done or leaves a cursor
    /// <paramref name="stopAt"/> holds true for.
    /// </summary>
    /// <returns>The last cursor left, null once done.</returns>
    private async Task<JobCursor?> RunJobFromAsync(
        TenantContext tenant, JobCursor? start = null, Func<JobCursor, bool>? stopAt = null,
        List<JobCursor>? cursors = null, Action? counted = null)
    {
        var job = Job();
        var cursor = start;
        for (var runs = 1; ; runs++)
        {
            runs.Should().BeLessThan(50);
            counted?.Invoke();
            await using var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(JobName));
            var outcome = await job.RunAsync(new JobRun(tenant, cursor, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), default);
            if (outcome is not JobOutcome.Resumed resumed)
            {
                outcome.Should().Be(JobOutcome.Done);
                return null;
            }

            cursor = resumed.Cursor;
            cursor.Should().NotBeNull("the job never waits here: no cut-short rebuild is pending");
            cursors?.Add(cursor!);
            if (stopAt?.Invoke(cursor!) == true)
                return cursor;
        }
    }

    private async Task<List<Guid>> SnapshotIdsByArrivalAsync(TenantContext tenant)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            "SELECT id FROM pump_snapshots WHERE tenant_id = @tenant AND deleted_at IS NULL ORDER BY sys_created_at, timestamp",
            r => r.GetGuid(0),
            ("tenant", tenant.TenantId));
    }

    private async Task<List<DateTime>> TimestampsOfAsync(TenantContext tenant, IReadOnlySet<Guid> ids)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            "SELECT timestamp FROM pump_snapshots WHERE tenant_id = @tenant AND id = ANY(@ids) ORDER BY timestamp",
            r => r.GetDateTime(0),
            ("tenant", tenant.TenantId), ("ids", ids.ToArray()));
    }

    private async Task<DateTime> CreatedAtAsync(TenantContext tenant, Guid id)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.ScalarAsync<DateTime>(
            "SELECT created_at FROM state_spans WHERE tenant_id = @tenant AND id = @id",
            ("tenant", tenant.TenantId), ("id", id));
    }

    private sealed record ModeSpanRow(Guid Id, string State, DateTime Start, DateTime? End, string? Key);

    private async Task<List<ModeSpanRow>> PumpModeSpansAsync(TenantContext tenant)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            """
            SELECT id, state, start_timestamp, end_timestamp, original_id
            FROM state_spans WHERE tenant_id = @tenant AND deleted_at IS NULL AND category = 'PumpMode'
            ORDER BY start_timestamp, id
            """,
            r => new ModeSpanRow(r.GetGuid(0), r.GetString(1), r.GetDateTime(2), Nullable(r, 3), r.IsDBNull(4) ? null : r.GetString(4)),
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
}
