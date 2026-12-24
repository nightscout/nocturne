using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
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
public class RefoldOverlappingPumpSuspensionsJobIntegrationTests : PumpModeRefoldIntegrationTestBase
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

    /// <summary>
    /// A suspension a jumped pump clock left open ends once the next status repeats that the pump delivers. The rebuild
    /// folds that status again too, or the next resume would end the suspension.
    /// </summary>
    [Fact]
    public async Task A_suspension_a_repeated_delivering_status_ended_ends_there_again()
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant,
            Status("a", At(80), suspended: true), Status("b", At(100), suspended: false), Status("c", At(30), suspended: true));
        await StoreStatusesAsync(tenant,
            Status("d", At(101), suspended: false), Status("e", At(40), suspended: true, sent: At(20)));
        await StoreStatusesAsync(tenant, Status("f", At(51), suspended: false), Status("g", At(81), suspended: false));
        await StoreStatusesAsync(tenant, Status("h", At(71), suspended: true, sent: At(61)));
        await StoreStatusesAsync(tenant, Status("i", At(130), suspended: false));
        await StoreStatusesAsync(tenant, Status("j", At(135), suspended: false));
        await StoreStatusesAsync(tenant, Status("k", At(200), suspended: true));
        await StoreStatusesAsync(tenant, Status("l", At(230), suspended: false));
        var folded = await SuspensionsAsync(tenant);
        folded.Select(s => (s.Start, s.End)).Should().Equal(
            (At(30), At(51)), (At(80), At(81)), (At(100), At(101)), (At(101), At(101)), (At(200), At(230)));

        await RunToDoneAsync(
            new RefoldOverlappingPumpSuspensionsJob(NullLogger<RefoldOverlappingPumpSuspensionsJob>.Instance), tenant,
            new JobCursor(Page: PumpModeSpanRefold.WholeMinutes(At(-10))));

        var rebuilt = await SuspensionsAsync(tenant);
        rebuilt.Select(Content).Should().Equal(folded.Select(Content));
        rebuilt.Select(s => s.Id).Should().NotIntersectWith(folded.Select(s => s.Id));
    }

    /// <summary>
    /// Statuses that do not say whether the pump is suspended, one of them sent more than a day after the last that said
    /// suspended, each in an upload of its own. The rebuild folds the uploads that open and end the suspension again.
    /// </summary>
    [Theory]
    [InlineData("in-order")]
    [InlineData("suspend-late")]
    [InlineData("first-unset-late")]
    public async Task A_suspension_statuses_that_do_not_say_expired_ends_there_again(string order)
    {
        var tenant = await NewTenantAsync();
        var start = -2000;
        var delivering = Status("a", At(start - 5), suspended: false);
        var suspend = Status("b", At(start), suspended: true);
        var unset = Status("c", At(start + 5), suspended: null);
        var dayLater = Status("d", At(start + 1500), suspended: null);
        var resume = Status("e", At(start + 1510), suspended: false);
        DeviceStatus[] uploads = order switch
        {
            "suspend-late" => [delivering, unset, dayLater, suspend, resume],
            "first-unset-late" => [delivering, suspend, dayLater, unset, resume],
            _ => [delivering, suspend, unset, dayLater, resume],
        };
        foreach (var status in uploads)
            await StoreStatusesAsync(tenant, status);
        var folded = await SuspensionsAsync(tenant);
        folded.Select(s => (s.Start, s.End)).Should().Equal((At(start), At(start + 5)));

        await RunToDoneAsync(
            new RefoldOverlappingPumpSuspensionsJob(NullLogger<RefoldOverlappingPumpSuspensionsJob>.Instance), tenant,
            new JobCursor(Page: PumpModeSpanRefold.WholeMinutes(At(start - 10))));

        var rebuilt = await SuspensionsAsync(tenant);
        rebuilt.Select(Content).Should().Equal(folded.Select(Content));
        rebuilt.Select(s => s.Id).Should().NotIntersectWith(folded.Select(s => s.Id));
    }

    /// <summary>
    /// A suspension that nothing confirmed for more than a day, ended by a status that says delivering or suspended, and
    /// one with a suspended status that came after it expired, and a delivering one hours after that. The rebuild gives the same
    /// spans, each with the mark of its expired end.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_suspension_that_expired_is_rebuilt_with_its_marked_end(bool lateSuspended)
    {
        var tenant = await NewTenantAsync();
        var start = -4000;
        var suspend = Status("b", At(start), suspended: true);
        var silent = Status("c", At(start + 600), suspended: null);
        var dayLater = Status("d", At(start + 1500), suspended: null);
        DeviceStatus[] uploads = lateSuspended
            ? [suspend, silent, dayLater, Status("e", At(start + 300), suspended: true), Status("f", At(start + 1600), suspended: false)]
            : [suspend, Status("e", At(start + 2400), suspended: true), Status("f", At(start + 2420), suspended: false)];
        (DateTime Start, DateTime? End)[] expected = lateSuspended
            ? [(At(start), At(start + 600))]
            : [(At(start), At(start + 1440)), (At(start + 2400), At(start + 2420))];
        bool[] marked = lateSuspended ? [true] : [true, false];
        foreach (var status in uploads)
            await StoreStatusesAsync(tenant, status);
        var folded = await SuspensionsAsync(tenant);
        folded.Select(s => (s.Start, s.End)).Should().Equal(expected);
        (await ExpiredEndsAsync(tenant)).Should().Equal(marked);

        await RunToDoneAsync(
            new RefoldOverlappingPumpSuspensionsJob(NullLogger<RefoldOverlappingPumpSuspensionsJob>.Instance), tenant,
            new JobCursor(Page: PumpModeSpanRefold.WholeMinutes(At(start - 10))));

        var rebuilt = await SuspensionsAsync(tenant);
        rebuilt.Select(Content).Should().Equal(folded.Select(Content));
        rebuilt.Select(s => s.Id).Should().NotIntersectWith(folded.Select(s => s.Id));
        (await ExpiredEndsAsync(tenant)).Should().Equal(marked);
    }

    /// <summary>
    /// A treatment suspended the pump after the status's suspension could expire, and no treatment resumed it. The status
    /// that ends the silence ends it, live and in the rebuild.
    /// </summary>
    [Fact]
    public async Task A_status_that_ends_a_silence_ends_the_suspension_of_a_treatment_in_it()
    {
        var tenant = await NewTenantAsync();
        var start = -4000;
        await StoreStatusesAsync(tenant, Status("b", At(start), suspended: true));
        await StoreStatusesAsync(tenant, Status("c", At(start + 600), suspended: null));
        using (var scope = Fixture.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
            await scope.ServiceProvider.GetRequiredService<ITreatmentService>().CreateTreatmentsAsync(
                [
                    new Treatment
                    {
                        Id = "suspend" + Guid.NewGuid().ToString("N")[..12],
                        EventType = "Pump Suspend",
                        Mills = new DateTimeOffset(At(start + 2100)).ToUnixTimeMilliseconds(),
                        EnteredBy = "AndroidAPS",
                    },
                ],
                WriteOrigin.Live, default);
        }

        await StoreStatusesAsync(tenant, Status("d", At(start + 2400), suspended: false));
        var folded = await SuspensionsAsync(tenant);
        folded.Select(s => (s.Start, s.End)).Should().Equal(
            (At(start), At(start + 600)), (At(start + 2100), At(start + 2400)));

        await RunToDoneAsync(
            new RefoldOverlappingPumpSuspensionsJob(NullLogger<RefoldOverlappingPumpSuspensionsJob>.Instance), tenant,
            new JobCursor(Page: PumpModeSpanRefold.WholeMinutes(At(start - 10))));

        var rebuilt = await SuspensionsAsync(tenant);
        rebuilt.Select(Content).Should().Equal(folded.Select(Content));
        rebuilt.Select(s => s.Id).Should().NotIntersectWith(folded.Select(s => s.Id));
    }

    private async Task<List<bool>> ExpiredEndsAsync(TenantContext tenant)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, "test:read");
        var spans = await scope.ServiceProvider.GetRequiredService<IStateSpanRepository>()
            .GetStateSpansAsync(category: StateSpanCategory.PumpMode, descending: false);
        return [.. spans.Select(s => s.EndedByExpiry())];
    }

    /// <summary>
    /// Two statuses that say delivering would end the suspension at 70. A person ended it at 30 before they arrived, so
    /// the live fold leaves it, and the rebuild, which opens it again, keeps that end.
    /// </summary>
    [Fact]
    public async Task An_end_a_person_set_before_the_delivering_statuses_end_the_suspension_stays()
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, Status("first", At(0), suspended: false));
        await StoreStatusesAsync(tenant,
            Status("behind", At(60), suspended: false, sent: At(61)), Status("late", At(0), suspended: true));
        await ShapeAsync(tenant, At(0), start: At(0), end: At(30));
        await StoreStatusesAsync(tenant, Status("one", At(70), suspended: false));
        await StoreStatusesAsync(tenant, Status("two", At(80), suspended: false));
        var folded = await SuspensionsAsync(tenant);
        folded.Select(s => (s.Start, s.End)).Should().Equal((At(0), At(30)));

        await RunToDoneAsync(
            new RefoldOverlappingPumpSuspensionsJob(NullLogger<RefoldOverlappingPumpSuspensionsJob>.Instance), tenant,
            new JobCursor(Page: PumpModeSpanRefold.WholeMinutes(At(-10))));

        var rebuilt = await SuspensionsAsync(tenant);
        rebuilt.Select(Content).Should().Equal(folded.Select(Content));
        rebuilt.Select(s => s.Id).Should().NotIntersectWith(folded.Select(s => s.Id));
    }

    [Theory]
    [InlineData(Stored.LateSuspendInsideAnEndedOne)]
    [InlineData(Stored.OverAnotherWritersSuspension)]
    [InlineData(Stored.WithALaterSuspensionEndedByHand)]
    public async Task A_second_run_changes_nothing(Stored stored)
    {
        var (tenant, _) = await HistoryAsync(stored);
        await RunJobAsync(tenant);
        var rebuilt = await ReadSpansAsync(tenant, liveOnly: false);

        var runs = await RunJobAsync(tenant);

        runs.Should().Be(1, "nothing overlaps, so the first run is done");
        (await ReadSpansAsync(tenant, liveOnly: false)).Should().Equal(rebuilt);
    }

    [Fact]
    public async Task With_no_overlap_the_first_run_is_done_and_writes_nothing()
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, Status("s1", At(0), suspended: true));
        await StoreStatusesAsync(tenant, Status("r1", At(30), suspended: false));
        await StoreStatusesAsync(tenant, Status("s2", At(30), suspended: true));
        await StoreStatusesAsync(tenant, Status("r2", At(40), suspended: false));
        var before = await ReadSpansAsync(tenant, liveOnly: false);

        (await RunJobAsync(tenant)).Should().Be(1);

        (await ReadSpansAsync(tenant, liveOnly: false)).Should().Equal(before);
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
    /// one of a pair, and whether the other has an end or not; of two starting together, the one first by id. A span
    /// inside a long one is found past a short one between them.
    /// </summary>
    [Theory]
    [InlineData("inside-another-writers", 20)]
    [InlineData("over-another-writers", 0)]
    [InlineData("open-before-a-folded-one", -30)]
    [InlineData("two-from-one-start", -40)]
    [InlineData("inside-a-long-one-past-a-short-one", 30)]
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
            "inside-a-long-one-past-a-short-one" =>
                [(OtherWriters, At(0), At(100)), ("another-upload", At(10), At(20)), (Folded("e"), At(30), At(35))],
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

    private async Task<int> RunJobAsync(TenantContext tenant) =>
        (await RunToDoneAsync(new RefoldOverlappingPumpSuspensionsJob(NullLogger<RefoldOverlappingPumpSuspensionsJob>.Instance), tenant)).Runs;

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
                }, WriteOrigin.Live);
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

    private async Task<List<SpanRow>> SuspensionsAsync(TenantContext tenant) =>
        [.. (await ReadSpansAsync(tenant, liveOnly: true)).Where(s => s.Category == "PumpMode" && s.State == Suspended)];
}
