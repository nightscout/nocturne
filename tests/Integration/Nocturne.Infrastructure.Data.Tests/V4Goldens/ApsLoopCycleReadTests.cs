using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.V4Goldens;

[Trait("Category", "Integration")]
[Collection("V4 goldens")]
public class ApsLoopCycleReadTests(V4GoldenFixture fixture)
{
    private static readonly DateTime Start = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);

    private const string CappedReason =
        "COB: 0, Dev: 12, BGI: -1, ISF: 50, CR: 10, Target: 100; Eventual BG 180 >= 100, insulinReq 0.9. "
        + "Microbolusing 0.4U. adj. req. rate: 3.2 to maxSafeBasal: 2.4, temp 1.2 < 2.4U/hr.";

    [Fact]
    public async Task Reads_each_cycle_and_the_nearest_beyond_each_end()
    {
        var tenant = Guid.NewGuid();
        using var scope = await fixture.BeginTenantScopeAsync(tenant);
        var repo = scope.ServiceProvider.GetRequiredService<IApsSnapshotRepository>();
        await SeedAsync(repo);

        var cycles = await repo.GetSuggestedLoopCyclesAsync(Start, Start.AddMinutes(20));

        cycles.Select(c => c.Timestamp).Should().BeInAscendingOrder("rows seeded newest-first come back oldest-first")
            .And.Equal(
            Start.AddHours(-1), Start, Start.AddMinutes(5), Start.AddMinutes(10), Start.AddMinutes(15), Start.AddHours(2));
        cycles.Select(c => c.Id).Should().OnlyHaveUniqueItems().And.NotContain(Guid.Empty, "a temp names its setter by id");

        var capped = cycles[1];
        capped.AidAlgorithm.Should().Be(AidAlgorithm.AndroidAps);
        capped.Enacted.Should().BeTrue();
        capped.EnactedRate.Should().Be(2.4);
        capped.Iob.Should().Be(1.5);
        capped.SensitivityRatio.Should().Be(1.1);
        capped.HasReason.Should().BeTrue();
        capped.SuggestedChange.Should().BeTrue();
        capped.LimitReason.Should().Be(CappedReason);

        var held = cycles[2];
        held.ClosedLoop.Should().BeFalse();
        held.HasReason.Should().BeTrue();
        held.SuggestedChange.Should().BeFalse("it asked for neither a temp nor a microbolus");
        held.LimitReason.Should().BeNull("its reason names no limit");

        cycles[3].HasReason.Should().BeFalse("an empty reason says nothing");

        var loop = cycles[4];
        loop.AidAlgorithm.Should().Be(AidAlgorithm.Loop);
        loop.HasReason.Should().BeFalse();
        loop.SuggestedChange.Should().BeNull();
    }

    [Fact]
    public async Task Reads_no_blob_column_and_the_suggestion_only_for_its_reason_and_its_keys()
    {
        var tenant = Guid.NewGuid();
        using (var scope = await fixture.BeginTenantScopeAsync(tenant))
            await SeedAsync(scope.ServiceProvider.GetRequiredService<IApsSnapshotRepository>());

        await using var conn = new NpgsqlConnection(fixture.AppConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(tenant);
        var statements = new StatementRecorder();
        await using var ctx = TestContexts.ContextOver(conn, tenant, statements);
        var repo = new ApsSnapshotRepository(
            new TestNocturneDbContextFactory(ctx), new SystemAuditContext(), NullLogger<ApsSnapshotRepository>.Instance);

        (await repo.GetSuggestedLoopCyclesAsync(Start, Start.AddMinutes(20))).Should().HaveCount(6);

        var select = statements.All.Should().ContainSingle(s => s.StartsWith("SELECT"),
            "the cycles in the window and one beyond each end come in one round trip").Subject;
        select.Should().Contain("UNION ALL");
        foreach (var blob in new[]
                 {
                     "enacted_json", "predicted_default_json", "predicted_iob_json", "predicted_zt_json",
                     "predicted_cob_json", "predicted_uam_json", "loop_json", "additional_properties",
                 })
            select.Should().NotContain(blob);
        System.Text.RegularExpressions.Regex.Matches(select, @"jsonb_extract_path_text\([a-z0-9]+\.suggested_json, 'reason'\)")
            .Count.Should().Be(3, "each part of the union reads the reason once per row: {0}", select);
        System.Text.RegularExpressions.Regex.Matches(select, @"\?\|").Count.Should().Be(3, "and tests the keys once: {0}", select);
    }

    [Fact]
    public async Task The_plain_read_returns_the_same_cycles_and_never_opens_the_suggestion()
    {
        var tenant = Guid.NewGuid();
        using (var scope = await fixture.BeginTenantScopeAsync(tenant))
            await SeedAsync(scope.ServiceProvider.GetRequiredService<IApsSnapshotRepository>());

        await using var conn = new NpgsqlConnection(fixture.AppConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(tenant);
        var statements = new StatementRecorder();
        await using var ctx = TestContexts.ContextOver(conn, tenant, statements);
        var repo = new ApsSnapshotRepository(
            new TestNocturneDbContextFactory(ctx), new SystemAuditContext(), NullLogger<ApsSnapshotRepository>.Instance);

        var plain = await repo.GetLoopCyclesAsync(Start, Start.AddMinutes(20));

        statements.All.Should().ContainSingle(s => s.StartsWith("SELECT"))
            .Which.Should().NotContain("suggested_json");
        plain.Should().HaveCount(6).And.BeEquivalentTo(
            await repo.GetSuggestedLoopCyclesAsync(Start, Start.AddMinutes(20)),
            options => options.WithStrictOrdering().ExcludingMissingMembers());
    }

    [Fact]
    public async Task A_run_uploaded_again_once_enacted_is_one_enacted_cycle_at_its_first_upload()
    {
        using var scope = await fixture.BeginTenantScopeAsync(Guid.NewGuid());
        var repo = scope.ServiceProvider.GetRequiredService<IApsSnapshotRepository>();
        var decided = Upload(Start.AddSeconds(5), Start);
        var enacted = Upload(Start.AddSeconds(16), Start, enacted: true, rate: 1.4);
        await repo.BulkCreateAsync([decided, enacted], WriteOrigin.Backfill);
        var ids = (await repo.GetAsync(null, null, null, null)).ToDictionary(s => s.Timestamp, s => s.Id);

        foreach (var cycles in await BothReadsAsync(repo, Start, Start.AddHours(1)))
        {
            var run = cycles.Should().ContainSingle().Subject;
            run.Timestamp.Should().Be(decided.Timestamp);
            run.Enacted.Should().BeTrue();
            run.EnactedRate.Should().Be(1.4);
            run.Id.Should().Be(ids[enacted.Timestamp]);
            run.OtherUploads.Should().Equal(ids[decided.Timestamp]);
        }

        (await repo.GetAsync(null, null, null, null)).Should().HaveCount(2, "both uploads stay stored");
    }

    [Fact]
    public async Task Of_two_enacted_uploads_of_a_run_the_newest_gives_the_values_and_of_none_the_first()
    {
        using var scope = await fixture.BeginTenantScopeAsync(Guid.NewGuid());
        var repo = scope.ServiceProvider.GetRequiredService<IApsSnapshotRepository>();
        var second = Start.AddMinutes(5);
        await repo.BulkCreateAsync(
        [
            Upload(Start.AddSeconds(5), Start, enacted: true, rate: 1),
            Upload(Start.AddSeconds(16), Start, enacted: true, rate: 2),
            Upload(Start.AddSeconds(27), Start, rate: 3),
            Upload(second.AddSeconds(5), second, rate: 4),
            Upload(second.AddSeconds(16), second, rate: 5),
        ], WriteOrigin.Backfill);

        foreach (var cycles in await BothReadsAsync(repo, Start, Start.AddHours(1)))
        {
            cycles.Select(c => (c.Timestamp, c.Enacted, c.EnactedRate)).Should().Equal(
                (Start.AddSeconds(5), true, 2.0), (second.AddSeconds(5), false, 4.0));
        }
    }

    [Fact]
    public async Task Uploads_that_do_not_share_a_device_and_a_decision_time_stay_apart()
    {
        using var scope = await fixture.BeginTenantScopeAsync(Guid.NewGuid());
        var repo = scope.ServiceProvider.GetRequiredService<IApsSnapshotRepository>();
        await repo.BulkCreateAsync(
        [
            Upload(Start.AddSeconds(1), Start),
            Upload(Start.AddSeconds(2), Start, device: "openaps://other"),
            Upload(Start.AddSeconds(3), Start.AddMilliseconds(1)),
            Upload(Start.AddSeconds(4), null),
            Upload(Start.AddSeconds(5), null),
            Upload(Start.AddSeconds(6), Start, device: "loop://phone", algorithm: AidAlgorithm.Loop),
            Upload(Start.AddSeconds(7), Start, device: "loop://phone", algorithm: AidAlgorithm.Loop),
        ], WriteOrigin.Backfill);

        foreach (var cycles in await BothReadsAsync(repo, Start, Start.AddHours(1)))
            cycles.Should().HaveCount(7, "Loop's prediction starts at a reading, which two of its runs can share");
    }

    [Fact]
    public async Task Native_uploads_are_one_run_by_their_own_time_and_not_by_the_start_of_their_curves()
    {
        using var scope = await fixture.BeginTenantScopeAsync(Guid.NewGuid());
        var repo = scope.ServiceProvider.GetRequiredService<IApsSnapshotRepository>();
        await repo.BulkCreateAsync(
        [
            Upload(Start.AddSeconds(20), Start, native: true),
            Upload(Start.AddSeconds(100), Start, native: true),
            Upload(Start.AddSeconds(100), null, enacted: true, native: true),
        ], WriteOrigin.Backfill);

        foreach (var cycles in await BothReadsAsync(repo, Start, Start.AddHours(1)))
        {
            cycles.Select(c => (c.Timestamp, c.Enacted)).Should().Equal(
                (Start.AddSeconds(20), false), (Start.AddSeconds(100), true));
        }
    }

    [Fact]
    public async Task A_run_uploaded_on_both_sides_of_a_bound_counts_once_and_keeps_its_neighbours()
    {
        using var scope = await fixture.BeginTenantScopeAsync(Guid.NewGuid());
        var repo = scope.ServiceProvider.GetRequiredService<IApsSnapshotRepository>();
        var bound = Start.AddHours(12);
        var (before, after) = (Start, Start.AddHours(24));
        await repo.BulkCreateAsync(
        [
            Upload(before, before),
            Upload(bound.AddSeconds(-5), bound.AddSeconds(-10)),
            Upload(bound.AddSeconds(6), bound.AddSeconds(-10), enacted: true),
            Upload(after, after),
        ], WriteOrigin.Backfill);

        foreach (var cycles in await BothReadsAsync(repo, Start.AddHours(6), bound.AddTicks(-TimeSpan.TicksPerMillisecond)))
        {
            cycles.Select(c => (c.Timestamp, c.Enacted)).Should().Equal(
                [(before, false), (bound.AddSeconds(-5), true), (after, false)],
                "the enacted upload past the end belongs to the run in the window, and the next run is the one beyond it");
        }

        foreach (var cycles in await BothReadsAsync(repo, bound, Start.AddHours(18)))
        {
            cycles.Select(c => (c.Timestamp, c.Enacted)).Should().Equal(
                [(bound.AddSeconds(-5), true), (after, false)], "the run is before this window, not in it");
        }
    }

    [Fact]
    public async Task Only_the_nearest_run_beyond_each_end_is_returned()
    {
        using var scope = await fixture.BeginTenantScopeAsync(Guid.NewGuid());
        var repo = scope.ServiceProvider.GetRequiredService<IApsSnapshotRepository>();
        await repo.BulkCreateAsync(
            [.. new[] { -10, -5, 5, 15, 20 }.Select(m => Upload(Start.AddMinutes(m), Start.AddMinutes(m)))], WriteOrigin.Backfill);

        foreach (var cycles in await BothReadsAsync(repo, Start, Start.AddMinutes(10)))
            cycles.Select(c => c.Timestamp).Should().Equal(Start.AddMinutes(-5), Start.AddMinutes(5), Start.AddMinutes(15));
    }

    private static async Task<IReadOnlyList<ApsLoopCycle>[]> BothReadsAsync(IApsSnapshotRepository repo, DateTime from, DateTime to) =>
        [await repo.GetLoopCyclesAsync(from, to), await repo.GetSuggestedLoopCyclesAsync(from, to)];

    private static ApsSnapshot Upload(
        DateTime at, DateTime? decided, bool enacted = false, double? rate = null,
        string device = "openaps://phone", AidAlgorithm algorithm = AidAlgorithm.AndroidAps, bool native = false) => new()
        {
            Timestamp = at,
            PredictedStartTimestamp = decided,
            Enacted = enacted,
            EnactedRate = rate,
            Device = device,
            AidAlgorithm = algorithm,
            DataSource = "loop-cycle-test",
            LegacyId = native ? null : Guid.NewGuid().ToString("N"),
        };

    private static async Task SeedAsync(IApsSnapshotRepository repo)
    {
        var curve = JsonSerializer.Serialize(Enumerable.Range(0, 48).Select(i => 100 + i).ToArray());
        await repo.BulkCreateAsync(
        [
            new ApsSnapshot { Timestamp = Start.AddHours(3), AidAlgorithm = AidAlgorithm.Loop, DataSource = "loop-cycle-test" },
            new ApsSnapshot { Timestamp = Start.AddHours(2), AidAlgorithm = AidAlgorithm.Loop, DataSource = "loop-cycle-test" },
            new ApsSnapshot
            {
                Timestamp = Start.AddMinutes(15), AidAlgorithm = AidAlgorithm.Loop, Enacted = true, EnactedRate = 0,
                EnactedBolusVolume = 0.3, DataSource = "loop-cycle-test", LoopJson = "{\"enacted\":{\"received\":true}}",
                PredictedDefaultJson = curve,
            },
            new ApsSnapshot
            {
                Timestamp = Start.AddMinutes(10), AidAlgorithm = AidAlgorithm.AndroidAps, Enacted = true,
                DataSource = "loop-cycle-test",
                SuggestedJson = "{\"reason\":\"\",\"duration\":30}",
            },
            new ApsSnapshot
            {
                Timestamp = Start.AddMinutes(5), AidAlgorithm = AidAlgorithm.AndroidAps, Enacted = false, ClosedLoop = false,
                DataSource = "loop-cycle-test",
                SuggestedJson = "{\"reason\":\"Eventual BG 110 > 100, temp 2.4 >~ req 2.3U/hr. \",\"bg\":110}",
            },
            new ApsSnapshot
            {
                Timestamp = Start, AidAlgorithm = AidAlgorithm.AndroidAps, Enacted = true, EnactedRate = 2.4,
                EnactedDuration = 30, Iob = 1.5, SensitivityRatio = 1.1, DataSource = "loop-cycle-test",
                SuggestedJson = JsonSerializer.Serialize(new
                {
                    reason = CappedReason, rate = 2.4, duration = 30, units = 0.4,
                    predBGs = new { IOB = Enumerable.Range(0, 48).ToArray() },
                }),
                EnactedJson = "{\"received\":true,\"rate\":2.4}",
                PredictedIobJson = curve, PredictedZtJson = curve, PredictedCobJson = curve, PredictedUamJson = curve,
            },
            new ApsSnapshot { Timestamp = Start.AddHours(-1), AidAlgorithm = AidAlgorithm.AndroidAps, DataSource = "loop-cycle-test" },
            new ApsSnapshot { Timestamp = Start.AddHours(-2), AidAlgorithm = AidAlgorithm.AndroidAps, DataSource = "loop-cycle-test" },
        ], WriteOrigin.Backfill);
    }
}
