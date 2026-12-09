using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The <c>refold-overlapping-pump-suspensions</c> job and the read that finds where it starts, against Postgres.
/// The records are stored through the real folds and the spans are then set by SQL to a shape the folds stored
/// before late data was kept from overlapping a suspension; the job rebuilds the suspensions from the records.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class RefoldOverlappingPumpSuspensionsJobIntegrationTests : ApiIntegrationTestBase
{
    private const string JobName = RefoldOverlappingPumpSuspensionsJob.JobName;
    private const string Suspended = nameof(PumpModeState.Suspended);
    private const string OtherWriters = "uploaded-suspension";

    private readonly DateTime _t = AtMillisecond(DateTime.UtcNow.AddHours(-6));

    public RefoldOverlappingPumpSuspensionsJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private DateTime At(int minutes) => _t.AddMinutes(minutes);

    /// <summary>How the suspensions overlapped before the rebuild.</summary>
    public enum Stored
    {
        /// <summary>A late suspend, uploaded with its resume, opened a span inside the suspension it is dated in.</summary>
        LateSuspendInsideAnEndedOne,

        /// <summary>A suspension a resume ended runs over a suspension another writer uploaded inside it.</summary>
        OverAnotherWritersSuspension,

        /// <summary>As <see cref="LateSuspendInsideAnEndedOne"/>, with a later suspension a person ended and no resume stored.</summary>
        WithALaterSuspensionEndedByHand,
    }

    [Fact]
    public async Task A_late_suspend_stored_inside_an_ended_suspension_is_folded_again_into_nothing()
    {
        var (tenant, folded) = await HistoryAsync(Stored.LateSuspendInsideAnEndedOne);

        await RunJobAsync(tenant);

        var spans = await SuspensionsAsync(tenant);
        spans.Select(Content).Should().Equal(folded.Select(Content), "the rebuild makes what the folds make of the records");
        spans.Select(s => (s.Start, s.End)).Should().Equal((At(0), At(30)));
    }

    [Fact]
    public async Task A_suspension_over_another_writers_suspension_ends_where_that_one_starts_and_that_one_is_untouched()
    {
        var (tenant, _) = await HistoryAsync(Stored.OverAnotherWritersSuspension);
        var other = (await SuspensionsAsync(tenant)).Single(s => s.Key == OtherWriters);

        await RunJobAsync(tenant);

        var spans = await SuspensionsAsync(tenant);
        spans.Should().ContainSingle(s => s.Key == OtherWriters).Which.Should().Be(other);
        var folded = spans.Single(s => s.Key != OtherWriters);
        (folded.Start, folded.End).Should().Be((At(0), At(60)));
        folded.SupersededBy.Should().Be(other.Id);
        AssertNoOverlap(spans);
    }

    [Fact]
    public async Task A_suspension_a_person_ended_with_no_resume_stored_keeps_that_end()
    {
        var (tenant, _) = await HistoryAsync(Stored.WithALaterSuspensionEndedByHand);

        await RunJobAsync(tenant);

        var spans = await SuspensionsAsync(tenant);
        spans.Select(s => (s.Start, s.End)).Should().Equal((At(0), At(30)), (At(200), At(230)));
        AssertNoOverlap(spans);
    }

    [Theory]
    [InlineData(Stored.LateSuspendInsideAnEndedOne)]
    [InlineData(Stored.OverAnotherWritersSuspension)]
    [InlineData(Stored.WithALaterSuspensionEndedByHand)]
    public async Task A_second_run_changes_nothing(Stored stored)
    {
        var (tenant, _) = await HistoryAsync(stored);
        await RunJobAsync(tenant);
        var rebuilt = await AllSpansAsync(tenant, liveOnly: false);

        var runs = await RunJobAsync(tenant);

        runs.Should().Be(1, "nothing overlaps, so the first run is done");
        (await AllSpansAsync(tenant, liveOnly: false)).Should().Equal(rebuilt);
    }

    [Fact]
    public async Task With_no_overlap_the_first_run_is_done_and_writes_nothing()
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, Status("s1", At(0), suspended: true));
        await StoreStatusesAsync(tenant, Status("r1", At(30), suspended: false));
        await StoreStatusesAsync(tenant, Status("s2", At(30), suspended: true));
        await StoreStatusesAsync(tenant, Status("r2", At(40), suspended: false));
        var before = await AllSpansAsync(tenant, liveOnly: false);

        (await RunJobAsync(tenant)).Should().Be(1);

        (await AllSpansAsync(tenant, liveOnly: false)).Should().Equal(before);
    }

    [Fact]
    public async Task Touching_ends_and_a_suspension_ended_at_its_own_start_overlap_nothing()
    {
        var tenant = await NewTenantAsync();
        await SpansAsync(tenant,
            (Folded("a"), At(0), At(10)), (Folded("b"), At(10), At(20)), (Folded("c"), At(5), At(5)),
            (Folded("d"), At(20), At(20)), (OtherWriters, At(15), At(15)));

        (await FirstOverlapAsync(tenant)).Should().BeNull();
    }

    [Fact]
    public async Task A_deleted_or_duplicate_flagged_suspension_overlaps_nothing()
    {
        var tenant = await NewTenantAsync();
        await SpansAsync(tenant,
            (Folded("a"), At(0), At(10)), (Folded("deleted"), At(5), At(15)), (Folded("copy"), At(0), At(10)));
        await using (var conn = await OpenPostgresAsync())
        {
            await conn.ExecuteAsync(
                "UPDATE state_spans SET deleted_at = now() WHERE tenant_id = @tenant AND original_id = @key",
                ("tenant", tenant.TenantId), ("key", Folded("deleted")));
            await conn.ExecuteAsync(
                "UPDATE state_spans SET is_duplicate = true WHERE tenant_id = @tenant AND original_id = @key",
                ("tenant", tenant.TenantId), ("key", Folded("copy")));
        }

        (await FirstOverlapAsync(tenant)).Should().BeNull();
    }

    [Fact]
    public async Task Suspensions_no_fold_opened_overlapping_each_other_are_not_found()
    {
        var tenant = await NewTenantAsync();
        await SpansAsync(tenant,
            (OtherWriters, At(0), At(10)), ("another-upload", At(5), null), (Folded("a"), At(-20), At(-10)));

        (await FirstOverlapAsync(tenant)).Should().BeNull();
    }

    /// <summary>
    /// The first fold's span in an overlap, whether it is the later one, inside another writer's, or the earlier
    /// one of a pair, and whether the other has an end or not; of two starting together, the one first by id.
    /// </summary>
    [Theory]
    [InlineData("inside-another-writers", 20)]
    [InlineData("over-another-writers", 0)]
    [InlineData("open-before-a-folded-one", -30)]
    [InlineData("two-from-one-start", -40)]
    public async Task The_first_suspension_a_fold_opened_in_an_overlap_is_found(string shape, int expected)
    {
        var tenant = await NewTenantAsync();
        List<(string, DateTime, DateTime?)> spans =
        [
            (Folded("alone"), At(-60), At(-50)), (Folded("f"), At(40), At(60)), (Folded("g"), At(50), At(70)),
        ];
        spans.AddRange(shape switch
        {
            "inside-another-writers" => [(OtherWriters, At(0), At(30)), (Folded("e"), At(20), At(25))],
            "over-another-writers" => [(Folded("e"), At(0), At(30)), (OtherWriters, At(10), At(20))],
            "open-before-a-folded-one" => [(Folded("open"), At(-30), null)],
            _ => [(Folded("h"), At(-40), At(-35)), (Folded("i"), At(-40), At(-30))],
        });
        await SpansAsync(tenant, [.. spans]);

        var first = await FirstOverlapAsync(tenant);

        first!.Start.Should().Be(At(expected));
        first.Id.Should().Be((await SuspensionsAsync(tenant)).Where(s => s.Start == At(expected)).Min(s => s.Id));
    }

    /// <summary>
    /// The records, each stored as the folds store them now, with the spans then set to <paramref name="stored"/>.
    /// </summary>
    /// <returns>The tenant, and the suspensions the folds stored before the spans were set.</returns>
    private async Task<(TenantContext Tenant, List<SpanRow> Folded)> HistoryAsync(Stored stored)
    {
        var tenant = await NewTenantAsync();
        if (stored == Stored.OverAnotherWritersSuspension)
        {
            await StoreStatusesAsync(tenant, Status("s1", At(0), suspended: true));
            await StoreStatusesAsync(tenant, Status("r1", At(120), suspended: false));
            var foldedFirst = await SuspensionsAsync(tenant);
            await SpansAsync(tenant, (OtherWriters, At(60), At(90)));
            await ShapeAsync(tenant, At(0), start: At(0), end: At(120));
            (await FirstOverlapAsync(tenant))!.Start.Should().Be(At(0));
            return (tenant, foldedFirst);
        }

        await StoreStatusesAsync(tenant, Status("s1", At(0), suspended: true));
        await StoreStatusesAsync(tenant, Status("r1", At(30), suspended: false));
        await StoreStatusesAsync(tenant, Status("s2", At(20), suspended: true), Status("r2", At(40), suspended: false));
        if (stored == Stored.WithALaterSuspensionEndedByHand)
            await StoreStatusesAsync(tenant, Status("s3", At(200), suspended: true));
        var folded = await SuspensionsAsync(tenant);
        folded.Select(s => s.Start).Should().NotContain(At(20), "the late suspend opens nothing inside the ended suspension");

        await SpansAsync(tenant, (PumpSuspensionSpanKeys.OfStatus(await SnapshotIdAsync(tenant, "s2")), At(20), At(40)));
        if (stored == Stored.WithALaterSuspensionEndedByHand)
            await ShapeAsync(tenant, At(200), start: At(200), end: At(230));
        (await FirstOverlapAsync(tenant))!.Start.Should().Be(At(0));
        return (tenant, folded);
    }

    private async Task<Guid> SnapshotIdAsync(TenantContext tenant, string prefix)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.ScalarAsync<Guid>(
            "SELECT id FROM pump_snapshots WHERE tenant_id = @tenant AND legacy_id LIKE @prefix",
            ("tenant", tenant.TenantId), ("prefix", prefix + "%"));
    }

    private static string Folded(string name) => PumpSuspensionSpanKeys.StatusPrefix + name;

    private static void AssertNoOverlap(List<SpanRow> spans)
    {
        var lasting = spans.Where(s => s.End is not { } end || end > s.Start).ToList();
        foreach (var a in lasting)
        {
            lasting.Should().NotContain(
                b => b.Id != a.Id && a.Start < (b.End ?? DateTime.MaxValue) && b.Start < (a.End ?? DateTime.MaxValue),
                $"the suspension from {a.Start:O} overlaps no other");
        }
    }

    private async Task<OverlappingPumpSuspension?> FirstOverlapAsync(TenantContext tenant)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(JobName));
        return await scope.ServiceProvider.GetRequiredService<IStateSpanRepository>().GetFirstOverlappingPumpSuspensionAsync();
    }

    /// <summary>The job as the scheduler runs it, each run resuming from the cursor the last one left.</summary>
    /// <returns>How many runs it took.</returns>
    private async Task<int> RunJobAsync(TenantContext tenant)
    {
        var job = new RefoldOverlappingPumpSuspensionsJob(NullLogger<RefoldOverlappingPumpSuspensionsJob>.Instance);
        JobCursor? cursor = null;
        for (var runs = 1; ; runs++)
        {
            await using var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(JobName));
            var outcome = await job.RunAsync(new JobRun(tenant, cursor, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), default);
            if (outcome is not JobOutcome.Resumed resumed)
            {
                outcome.Should().Be(JobOutcome.Done);
                return runs;
            }

            resumed.Cursor.Should().NotBeNull("a rebuild with no other still to run never waits");
            cursor = resumed.Cursor;
        }
    }

    private static DateTime AtMillisecond(DateTime at) => new(at.Ticks - at.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

    private static string Iso(DateTime at) => at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private static DeviceStatus Status(string id, DateTime clock, bool suspended) => new()
    {
        Id = (id + Guid.NewGuid().ToString("N"))[..24],
        CreatedAt = Iso(clock),
        Mills = new DateTimeOffset(clock).ToUnixTimeMilliseconds(),
        Device = "openaps://AndroidAPS",
        Pump = new PumpStatus
        {
            Clock = Iso(clock),
            Status = new PumpStatusDetails { Suspended = suspended, Status = suspended ? "suspended" : "normal" },
        },
    };

    private async Task<TenantContext> NewTenantAsync()
    {
        var slug = "overlap-" + Guid.NewGuid().ToString("N")[..8];
        var id = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Overlap");
        return new TenantContext(id, slug, "Overlap", true, false);
    }

    private async Task StoreStatusesAsync(TenantContext tenant, params DeviceStatus[] statuses)
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        await scope.ServiceProvider.GetRequiredService<IDeviceStatusService>().CreateDeviceStatusesAsync(statuses);
    }

    /// <summary>
    /// Writes a suspension under each key through the store, then sets each to its start and end with nothing
    /// named as what ended it and not flagged as a copy of another.
    /// </summary>
    private async Task SpansAsync(TenantContext tenant, params (string Key, DateTime Start, DateTime? End)[] spans)
    {
        await using (var scope = TenantJobScope.Open(Fixture.Services, tenant, "test:upload"))
        {
            var store = scope.ServiceProvider.GetRequiredService<IStateSpanRepository>();
            foreach (var (key, start, end) in spans)
            {
                await store.UpsertStateSpanAsync(new StateSpan
                {
                    Category = StateSpanCategory.PumpMode,
                    State = Suspended,
                    StartTimestamp = start,
                    EndTimestamp = end,
                    OriginalId = key,
                });
            }
        }

        await using var conn = await OpenPostgresAsync();
        foreach (var (key, start, end) in spans)
        {
            (await conn.ExecuteAsync(
                $"""
                UPDATE state_spans SET start_timestamp = @start, end_timestamp = {(end is null ? "NULL" : "@end")},
                  superseded_by_id = NULL, is_duplicate = false
                WHERE tenant_id = @tenant AND original_id = @key AND deleted_at IS NULL
                """,
                ("tenant", tenant.TenantId), ("key", key), ("start", start), ("end", end ?? start))).Should().Be(1);
        }
    }

    /// <summary>
    /// Sets the suspension starting at <paramref name="at"/> to run from <paramref name="start"/> to
    /// <paramref name="end"/>, with nothing named as what ended it.
    /// </summary>
    private async Task ShapeAsync(TenantContext tenant, DateTime at, DateTime start, DateTime end)
    {
        await using var conn = await OpenPostgresAsync();
        (await conn.ExecuteAsync(
            """
            UPDATE state_spans SET start_timestamp = @start, end_timestamp = @end, superseded_by_id = NULL
            WHERE tenant_id = @tenant AND category = 'PumpMode' AND state = @state AND deleted_at IS NULL
              AND start_timestamp = @at
            """,
            ("tenant", tenant.TenantId), ("state", Suspended), ("at", at), ("start", start), ("end", end))).Should().Be(1);
    }

    private sealed record SpanRow(
        Guid Id, string Category, string State, DateTime Start, DateTime? End, Guid? SupersededBy, DateTime UpdatedAt,
        string? Key, DateTime CreatedAt, DateTime? DeletedAt);

    /// <summary>What a span says apart from its row: a rebuilt span is a new row under the same key.</summary>
    private static (string? Key, DateTime Start, DateTime? End, bool Superseded) Content(SpanRow row) =>
        (row.Key, row.Start, row.End, row.SupersededBy is not null);

    private async Task<List<SpanRow>> SuspensionsAsync(TenantContext tenant) =>
        [.. (await AllSpansAsync(tenant, liveOnly: true)).Where(s => s.Category == "PumpMode" && s.State == Suspended)];

    private async Task<List<SpanRow>> AllSpansAsync(TenantContext tenant, bool liveOnly)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            $"""
            SELECT id, category, state, start_timestamp, end_timestamp, superseded_by_id, updated_at, original_id, created_at,
              deleted_at
            FROM state_spans WHERE tenant_id = @tenant {(liveOnly ? "AND deleted_at IS NULL" : "")}
            ORDER BY start_timestamp, id
            """,
            r => new SpanRow(
                r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetDateTime(3), Nullable(r, 4),
                r.IsDBNull(5) ? null : r.GetGuid(5), r.GetDateTime(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetDateTime(8),
                Nullable(r, 9)),
            ("tenant", tenant.TenantId));
    }

    private static DateTime? Nullable(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetDateTime(ordinal);
}
